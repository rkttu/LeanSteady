using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

internal static class ConsoleSignals
{
    internal const string PrivateConsole = "--private-console";
    private const uint NewConsole = 0x10;
    private const uint UseShowWindow = 0x01;
    private const uint Infinite = 0xffffffff;
    private const int SigInt = 2;

    internal static int StartInPrivateConsole(string[] args)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the verifier executable.");
        var commandLine = new StringBuilder(Quote(executable));
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            commandLine.Append(' ').Append(Quote(Assembly.GetExecutingAssembly().Location));

        commandLine.Append(' ').Append(PrivateConsole);
        foreach (string argument in args)
            commandLine.Append(' ').Append(Quote(argument));

        var startup = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(),
            Flags = UseShowWindow,
            ShowWindow = 0
        };
        if (!CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false, NewConsole,
            IntPtr.Zero, null, ref startup, out ProcessInformation process))
            throw new Win32Exception();

        try
        {
            if (WaitForSingleObject(process.Process, Infinite) != 0 ||
                !GetExitCodeProcess(process.Process, out uint exit))
                throw new Win32Exception();
            return unchecked((int)exit);
        }
        finally
        {
            CloseHandle(process.Thread);
            CloseHandle(process.Process);
        }
    }

    internal static void SendInterrupt(Process process)
    {
        if (process.HasExited)
            return;
        if (OperatingSystem.IsWindows())
        {
            // Only the verifier and its children share the private Windows console.
            uint[] attached = new uint[2];
            if (GetConsoleProcessList(attached, (uint)attached.Length) != 2 ||
                !attached.Contains((uint)process.Id))
            {
                if (process.HasExited)
                    return;
                throw new InvalidOperationException("The target is not in the isolated verification console.");
            }
            if (!GenerateConsoleCtrlEvent(0, 0))
                throw new Win32Exception();
        }
        else if (Kill(process.Id, SigInt) != 0 && !process.HasExited)
        {
            throw new Win32Exception();
        }
    }

    internal static bool IsPrivateConsole()
    {
        uint[] attached = new uint[1];
        return GetConsoleProcessList(attached, (uint)attached.Length) == 1 && attached[0] == Environment.ProcessId;
    }

    internal static void EnableControlC()
    {
        // A hosting shell can make its children ignore Ctrl+C. Clear that inherited flag here.
        if (!SetConsoleCtrlHandler(IntPtr.Zero, false))
            throw new Win32Exception();
    }

    private static string Quote(string argument)
    {
        var quoted = new StringBuilder("\"");
        int slashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }
            quoted.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            quoted.Append(character);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
        IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exit);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int processId, int signal);

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        internal int Size;
        private IntPtr _reserved;
        private IntPtr _desktop;
        private IntPtr _title;
        private uint _x;
        private uint _y;
        private uint _xSize;
        private uint _ySize;
        private uint _xChars;
        private uint _yChars;
        private uint _fill;
        internal uint Flags;
        internal ushort ShowWindow;
        private ushort _reservedSize;
        private IntPtr _reservedBytes;
        private IntPtr _stdin;
        private IntPtr _stdout;
        private IntPtr _stderr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Process;
        internal IntPtr Thread;
        private uint _processId;
        private uint _threadId;
    }
}
