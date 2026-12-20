using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MediaOAuth
{
    public static class ServiceOAuth
    {
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, CheckCertificateRevocationList = true }) { Timeout = TimeSpan.FromSeconds(10) };
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1);
        private static readonly Dictionary<string, (string Token, DateTimeOffset Until)> Tokens = new Dictionary<string, (string, DateTimeOffset)>();

        private static string Setting(string name) => Environment.GetEnvironmentVariable("MEDIA_OAUTH_" + name) ?? string.Empty;

        private static string Required(string name)
        {
            var value = Setting(name);
            return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException("Missing MEDIA_OAUTH_" + name);
        }

        private static Uri Endpoint(string name)
        {
            var uri = new Uri(Required(name), UriKind.Absolute);
            if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new InvalidOperationException("OAuth requires HTTPS");
            }

            return uri;
        }

        private static async Task<JsonElement> PostAsync(Uri url, AuthenticationHeaderValue auth, Dictionary<string, string> data, CancellationToken cancellation)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, url);
            message.Headers.Authorization = auth;
            message.Content = new FormUrlEncodedContent(data);
            using var response = await Client.SendAsync(message, cancellation).ConfigureAwait(false);
            var body = await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            return JsonSerializer.Deserialize<JsonElement>(body);
        }

        private static async Task<AuthenticationHeaderValue> BearerAsync(string resource, string scope, CancellationToken cancellation)
        {
            var key = resource + "\n" + scope;
            await Gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (Tokens.TryGetValue(key, out var cached) && cached.Until > now)
                {
                    return new AuthenticationHeaderValue("Bearer", cached.Token);
                }

                var credentials = WebUtility.UrlEncode(Required("CLIENT_ID")) + ":" + WebUtility.UrlEncode(Required("CLIENT_SECRET"));
                var basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
                var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["scope"] = scope };
                if (resource.Length > 0)
                {
                    form["resource"] = resource;
                }

                var result = await PostAsync(Endpoint("TOKEN_URL"), basic, form, cancellation).ConfigureAwait(false);
                var token = result.GetProperty("access_token").GetString();
                if (string.IsNullOrWhiteSpace(token) || !string.Equals(result.GetProperty("token_type").GetString(), "Bearer", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Invalid OAuth token response");
                }

                if (result.TryGetProperty("expires_in", out var lifetime) && lifetime.TryGetInt32(out var seconds) && seconds > 30)
                {
                    Tokens[key] = (token, now.AddSeconds(Math.Min(seconds, 3600) - 30));
                }

                return new AuthenticationHeaderValue("Bearer", token);
            }
            finally
            {
                Gate.Release();
            }
        }

        public static async Task<bool> AcceptAsync(string header, CancellationToken cancellation)
        {
            if (Setting("ALLOWED_CLIENTS").Length == 0 || !AuthenticationHeaderValue.TryParse(header, out var auth) ||
                !string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
            {
                return false;
            }

            try
            {
                var credential = await BearerAsync(string.Empty, "introspection", cancellation).ConfigureAwait(false);
                var form = new Dictionary<string, string> { ["token"] = auth.Parameter, ["token_type_hint"] = "access_token" };
                var data = await PostAsync(Endpoint("INTROSPECTION_URL"), credential, form, cancellation).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var audience = data.GetProperty("aud");
                var resource = Required("RESOURCE");
                var id = data.GetProperty("client_id").GetString();
                return data.GetProperty("active").ValueKind == JsonValueKind.True &&
                    !string.IsNullOrWhiteSpace(id) && Required("ALLOWED_CLIENTS").Split(',').Contains(id) &&
                    data.GetProperty("iss").GetString() == Required("ISSUER") &&
                    data.GetProperty("exp").GetInt64() > now &&
                    (!data.TryGetProperty("nbf", out var nbf) || nbf.GetInt64() <= now) &&
                    (!data.TryGetProperty("token_type", out var type) || string.Equals(type.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase)) &&
                    (!data.TryGetProperty("grant_type", out var grant) || grant.GetString() == "client_credentials") &&
                    (audience.ValueKind == JsonValueKind.Array ? audience.EnumerateArray().Any(a => a.GetString() == resource) : audience.GetString() == resource) &&
                    (data.GetProperty("scope").GetString() ?? string.Empty).Split(' ').Contains(Required("SCOPE"));
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is JsonException ||
                ex is InvalidOperationException || ex is KeyNotFoundException || ex is FormatException || ex is ArgumentException)
            {
                return false;
            }
        }

        // Some legacy integrations allow invalid certificates. Bearer requests must
        // always use platform trust, with automatic redirects and cookies disabled.
        public static HttpClient ResourceClient { get; } = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        public static async Task<bool> ApplyAsync(HttpRequestMessage message, CancellationToken cancellation)
        {
            var headers = message.Headers;
            if (!headers.Contains("X-Api-Key") && !headers.Contains("X-MediaBrowser-Token") &&
                !headers.Contains("X-Emby-Token") && !headers.Contains("ApiKey") && !headers.Contains("Authorization"))
            {
                return false;
            }

            var marked = new[] { "X-Api-Key", "X-MediaBrowser-Token", "X-Emby-Token", "ApiKey" }
                .Where(h => headers.TryGetValues(h, out var values) && values.SequenceEqual(new[] { "oauth" })).ToList();
            if (marked.Count == 0 && (!headers.TryGetValues("Authorization", out var authorization) || !authorization.SequenceEqual(new[] { "Bearer oauth" })))
            {
                return false;
            }

            var url = message.RequestUri ?? throw new InvalidOperationException("Missing OAuth destination");
            if (!string.IsNullOrEmpty(headers.Host) && !string.Equals(headers.Host, url.Authority, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("OAuth Host override is not allowed");
            }

            var targets = JsonSerializer.Deserialize<Dictionary<string, string>>(Required("TARGETS")) ?? throw new InvalidOperationException("Missing OAuth targets");
            var target = targets.Single(pair => url.Scheme == "https" && url.UserInfo.Length == 0 &&
                (url.GetLeftPart(UriPartial.Path) == pair.Key || url.GetLeftPart(UriPartial.Path).StartsWith(pair.Key + "/", StringComparison.Ordinal)));
            foreach (var header in marked)
            {
                headers.Remove(header);
            }

            headers.Authorization = await BearerAsync(target.Key, target.Value, cancellation).ConfigureAwait(false);
            return true;
        }
    }
}
