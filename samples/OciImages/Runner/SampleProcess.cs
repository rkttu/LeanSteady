using System.Diagnostics;
using System.Text;

namespace LeanSteady.Samples.OciImages;

internal static class SampleProcess
{
    internal static ProcessStartInfo StartInfo(string assemblyName, params string[] arguments)
    {
        string directory = AppContext.BaseDirectory;
        var info = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add(Path.Combine(directory, assemblyName + ".dll"));
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }

    internal static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // The child exited between the status check and the kill request.
        }
    }
}
