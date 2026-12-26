using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using LeanSteady.Sdk;

internal static class HostVerification
{
    private static readonly string[] BootStages =
    [
        @"^\[host\] Preparing the guest boot environment\.",
        @"^\[host\] Loading the WebAssembly kernel with Wasmtime\.",
        @"^\[host\] Kernel loaded in [0-9.]+ s\.",
        @"^\[host\] Initializing guest memory and devices\.",
        @"^\[host\] Starting Linux\.",
        @"^\[\s*[0-9.]+\] Linux version "
    ];

    public static async Task RunAsync(string artifactDirectory, bool smokeOnly, bool prepare, KwemuExecutionMode executionMode)
    {
        if (prepare)
        {
            await LeanSteadyBundle.BuildAsync(artifactDirectory, report: Console.WriteLine);
        }

        string logDirectory = Path.Combine(artifactDirectory, "verification");
        Directory.CreateDirectory(logDirectory);
        using var console = Console.OpenStandardOutput();
        VerifyBoot(artifactDirectory, Path.Combine(logDirectory, "boot.log"), console, executionMode);
        if (!smokeOnly)
        {
            await VerifyMountsAsync(artifactDirectory, logDirectory, executionMode);
            using var log = new VerificationLog(Path.Combine(logDirectory, "sdk.log"), console);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await LeanSteadyDiagnostics.VerifyAsync(artifactDirectory, log, log.Report, timeout.Token, executionMode);
            log.Report("LEANSTEADY_SDK_OK");
            if (executionMode == KwemuExecutionMode.Jit)
            {
                using var jitLog = new VerificationLog(Path.Combine(logDirectory, "jit.log"), console);
                using var jitTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await KwemuJitVerification.RunAsync(artifactDirectory, jitLog.Report, jitTimeout.Token);
                jitLog.Report("LEANSTEADY_JIT_OK");
            }
        }

        Console.WriteLine($"Verification passed. Logs are in {logDirectory}.");
    }

    private static void VerifyBoot(string artifactDirectory, string logPath, Stream console, KwemuExecutionMode executionMode)
    {
        int exitCode;
        using (var log = new VerificationLog(logPath, console))
        {
            exitCode = HostBoot.Run(artifactDirectory, interactive: false, [], log.Report, log, executionMode: executionMode);
        }

        string boot = File.ReadAllText(logPath);
        if (exitCode != 0 ||
            !Regex.IsMatch(boot, string.Join(".*?", BootStages), RegexOptions.Multiline | RegexOptions.Singleline) ||
            !Regex.IsMatch(boot, @"^Linux 7\.3\.4\+\s*$", RegexOptions.Multiline) ||
            !Regex.IsMatch(boot, @"^aarch64\s*$", RegexOptions.Multiline) ||
            !Regex.IsMatch(boot, @"^LEANSTEADY_BOOT_OK\s*$", RegexOptions.Multiline) ||
            !boot.Contains("reboot: Power down", StringComparison.Ordinal) ||
            !Regex.IsMatch(boot, @"Guest exit 0, [1-9]\d* task switches, [1-9]\d* resumed stacks"))
        {
            throw new InvalidOperationException($"LeanSteady boot check failed (host exit code {exitCode}). See {logPath}.");
        }
    }

    private static async Task VerifyMountsAsync(string artifactDirectory, string logDirectory, KwemuExecutionMode executionMode)
    {
        var tools = Directory.CreateTempSubdirectory("leansteady-verify-");
        try
        {
            CopyResource("mounts.mjs", tools.FullName);
            if (OperatingSystem.IsWindows())
            {
                CopyResource("package.json", tools.FullName);
                CopyResource("package-lock.json", tools.FullName);
                string shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                await RunToolAsync(shell, ["/d", "/c", "npm.cmd", "ci", "--ignore-scripts", "--no-audit", "--no-fund"],
                    tools.FullName);
            }

            string launcher = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the host executable.");
            var arguments = new List<string>
            {
                Path.Combine(tools.FullName, "mounts.mjs"), artifactDirectory, logDirectory,
                executionMode == KwemuExecutionMode.Jit ? "jit" : "interpreter", launcher
            };
            if (Path.GetFileNameWithoutExtension(launcher).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                arguments.Add(typeof(HostVerification).Assembly.Location);
            }
            await RunToolAsync("node", arguments, tools.FullName);
        }
        finally
        {
            tools.Delete(recursive: true);
        }
    }

    private static void CopyResource(string name, string directory)
    {
        using var source = typeof(HostVerification).Assembly.GetManifestResourceStream("Verification." + name)
            ?? throw new InvalidOperationException($"Missing embedded verification resource {name}.");
        using var destination = File.Create(Path.Combine(directory, name));
        source.CopyTo(destination);
    }

    private static async Task RunToolAsync(string executable, IEnumerable<string> arguments, string directory)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = directory };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException ex)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync();
            throw new TimeoutException($"{executable} timed out during verification.", ex);
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{executable} failed during verification (exit {process.ExitCode}).");
        }
    }

    private sealed class VerificationLog(string path, Stream console) : Stream
    {
        private readonly object _gate = new();
        private readonly FileStream _file = File.Create(path);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Report(string message) => Write(Encoding.UTF8.GetBytes($"[host] {message}\n"));

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_gate)
            {
                _file.Write(buffer);
                console.Write(buffer);
                Flush();
            }
        }

        public override void Flush()
        {
            lock (_gate)
            {
                _file.Flush();
                console.Flush();
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _file.Dispose();
            base.Dispose(disposing);
        }
    }
}
