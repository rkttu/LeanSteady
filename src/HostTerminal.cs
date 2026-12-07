using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal sealed class HostTerminal(Action restore) : IDisposable
{
    public static HostTerminal Open()
    {
        if (OperatingSystem.IsWindows())
        {
            return OpenWindows();
        }

        string savedMode = Stty("-g");
        Stty("raw", "-echo");
        return new HostTerminal(() => Stty(savedMode));
    }

    public void Dispose() => restore();

    private static HostTerminal OpenWindows()
    {
        const int StandardInput = -10;
        const int StandardOutput = -11;
        const uint ProcessedInput = 0x0001;
        const uint LineInput = 0x0002;
        const uint EchoInput = 0x0004;
        const uint VirtualTerminalInput = 0x0200;
        const uint ProcessedOutput = 0x0001;
        const uint VirtualTerminalOutput = 0x0004;

        nint input = GetStdHandle(StandardInput);
        nint output = GetStdHandle(StandardOutput);
        if (!GetConsoleMode(input, out uint inputMode))
        {
            throw new Win32Exception();
        }

        bool consoleOutput = GetConsoleMode(output, out uint outputMode);
        SetMode(input, (inputMode & ~(ProcessedInput | LineInput | EchoInput)) | VirtualTerminalInput);
        try
        {
            if (consoleOutput)
            {
                SetMode(output, outputMode | ProcessedOutput | VirtualTerminalOutput);
            }
        }
        catch
        {
            SetConsoleMode(input, inputMode);
            throw;
        }

        return new HostTerminal(() =>
        {
            try
            {
                SetMode(input, inputMode);
            }
            finally
            {
                if (consoleOutput)
                {
                    SetMode(output, outputMode);
                }
            }
        });
    }

    private static string Stty(params string[] args)
    {
        var info = new ProcessStartInfo("stty") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start stty.");
        string mode = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("Cannot configure the host terminal with stty.");
        }

        return mode;
    }

    private static void SetMode(nint handle, uint mode)
    {
        if (!SetConsoleMode(handle, mode))
        {
            throw new Win32Exception();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(nint handle, uint mode);
}
