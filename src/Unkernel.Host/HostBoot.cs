using Unkernel.Sdk;
using Wasmtime;

internal static class HostBoot
{
    private const string GuestScript = "set -e; /bin/mount -t proc proc /proc; test -r /proc/version; " +
        "/bin/uname -sr; /bin/uname -m; /bin/sleep 0.02 & wait $!; " +
        "echo WASMTIME_UNKERNEL_OK; exec /bin/poweroff -f";
    private const string ShellSetup = "set -e; /bin/mount -t proc proc /proc; /bin/mount -t devtmpfs devtmpfs /dev; " +
        "export TERM=xterm; test -c /dev/hvc0; ";
    private const string ShellScript = "/bin/setsid -c /bin/sh -i </dev/hvc0 >/dev/hvc0 2>&1 || :; exec /bin/poweroff -f";

    public static int Run(string artifactDirectory, bool interactive, List<MountOption> mountOptions,
        Action<string> report, Stream? console = null, bool enableNetwork = false,
        IReadOnlyList<(int HostPort, int GuestPort)>? forwardOptions = null)
    {
        string kernelPath = KernelBoot.KernelPath(artifactDirectory);
        string bootDirectory = Path.Combine(artifactDirectory, "boot");
        if (!File.Exists(kernelPath) || !File.Exists(Path.Combine(bootDirectory, "initrd")))
        {
            throw new FileNotFoundException($"Run Unkernel.Host --prepare \"{artifactDirectory}\" to prepare the kernel and initramfs.");
        }

        var scheduler = new KernelScheduler();
        report("Preparing the guest boot environment.");
        var exports = new Dictionary<string, DirectoryExport>(StringComparer.Ordinal);
        var mountCommands = new List<string>();
        // Parent paths precede child paths so a later parent mount cannot hide a child mount.
        foreach (var option in mountOptions.OrderBy(option => option.GuestPath, StringComparer.Ordinal))
        {
            string name = exports.Count == 0 ? "host" : FormattableString.Invariant($"host{exports.Count + 1}");
            exports.Add(name, new DirectoryExport(new HostDirectory(option.Source), option.ReadOnly));
            string guestPath = "'" + option.GuestPath.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            mountCommands.Add($"/usr/bin/kwbox 9p {name} {guestPath}{(option.ReadOnly ? " ro" : "")}; ");
        }
        bool forwardTcp = forwardOptions is { Count: > 0 };
        const string loopback = "/bin/busybox ip link set lo up\n";
        const string tty = "/usr/bin/kwbox tty serve </dev/null >/dev/null 2>&1 &\n";
        string guestScript = interactive
            ? ShellSetup + (enableNetwork ? GuestNetwork.SetupScript : forwardTcp ? loopback : "") +
                string.Concat(mountCommands) + (forwardTcp ? tty : "") + ShellScript
            : GuestScript;
        using var mountBoot = exports.Count == 0 && !enableNetwork && !forwardTcp
            ? null : MountBoot.Create(bootDirectory, guestScript);
        string bootArgs = mountBoot is null ? $"console=hvc0 rdinit=/bin/sh -- -c \"{guestScript}\"" : MountBoot.BootArgs;
        using var engine = KernelBoot.CreateEngine(artifactDirectory, mountOptions, report);
        using var module = KernelBoot.LoadKernel(engine, kernelPath, report);
        using var timeout = interactive ? new CancellationTokenSource() : new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var control = forwardTcp ? new GuestControl() : null;
        var forwards = new List<UnkernelTcpForward>();
        try
        {
            if (forwardOptions is not null)
            {
                foreach (var (hostPort, guestPort) in forwardOptions)
                {
                    var forward = new UnkernelTcpForward(control!, guestPort, hostPort, timeout.Token, report);
                    forwards.Add(forward);
                    report($"Forwarding TCP 127.0.0.1:{forward.HostPort} to guest 127.0.0.1:{guestPort}.");
                }
            }
            KernelBoot.Run(engine, module, mountBoot?.DirectoryPath ?? bootDirectory, bootArgs, scheduler,
                exports, interactive, console, control, report, timeout.Token,
                interactive ? HostTerminal.Open : null, enableNetwork);
            return 1;
        }
        catch (OperationCanceledException)
        {
            report("The guest timed out.");
            return 124;
        }
        catch (WasmtimeException ex) when (ex.ExitCode is int code)
        {
            report($"Guest exit {code}, {scheduler.Switches} task switches, {scheduler.Resumes} resumed stacks.");
            return code;
        }
        finally
        {
            timeout.Cancel();
            Task.WhenAll(forwards.Select(forward => forward.DisposeAsync().AsTask())).GetAwaiter().GetResult();
        }
    }
}
