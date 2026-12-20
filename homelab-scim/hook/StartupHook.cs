using System.Runtime.InteropServices;

// Loaded in the application process, including self-contained .NET distributions.
internal static class StartupHook
{
    [DllImport("/opt/scim/directory.so", EntryPoint = "StartDirectory")]
    private static extern int StartDirectory();

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("SCIM_APP") is not null && StartDirectory() != 0)
            throw new InvalidOperationException("SCIM directory failed to start.");
    }
}
