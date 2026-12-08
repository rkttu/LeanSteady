using System.Text;
using LeanSteady.Sdk;
using Wasmtime;

internal static class HostBoot
{
    private const string GuestScript = "set -e; /bin/mount -t proc proc /proc; test -r /proc/version; " +
        "/bin/uname -sr; /bin/uname -m; /bin/sleep 0.02 & wait $!; " +
        "echo LEANSTEADY_BOOT_OK; exec /bin/poweroff -f";
    private const string ShellSetup = "set -e; /bin/mount -t proc proc /proc; /bin/mount -t devtmpfs devtmpfs /dev; " +
        "export TERM=xterm; test -c /dev/hvc0; ";
    private const string ShellScript = "/bin/setsid -c /bin/sh -i </dev/hvc0 >/dev/hvc0 2>&1 || :; exec /bin/poweroff -f";

    public static void CheckPrepared(string artifactDirectory)
    {
        if (!File.Exists(KernelBoot.KernelPath(artifactDirectory)) ||
            !File.Exists(Path.Combine(artifactDirectory, "boot", "initrd")))
        {
            throw new FileNotFoundException($"Run leansteady --prepare \"{artifactDirectory}\" to prepare the kernel and initramfs.");
        }
    }

    public static int Run(string artifactDirectory, bool interactive, List<MountOption> mountOptions,
        Action<string> report, Stream? console = null, bool enableNetwork = false,
        IReadOnlyList<(int HostPort, int GuestPort)>? forwardOptions = null, RootfsImage? rootfs = null)
    {
        CheckPrepared(artifactDirectory);
        string bootDirectory = Path.Combine(artifactDirectory, "boot");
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
        bool hasRootfs = rootfs is not null;
        const string loopback = "/bin/busybox ip link set lo up\n";
        const string tty = "/usr/bin/kwbox tty serve </dev/null >/dev/null 2>&1 &\n";
        string guestScript = interactive
            ? ShellSetup + (enableNetwork ? GuestNetwork.SetupScript : forwardTcp ? loopback : "") +
                string.Concat(mountCommands) + (forwardTcp ? tty : "") + ShellScript
            : GuestScript;
        using var mountBoot = hasRootfs || (exports.Count == 0 && !enableNetwork && !forwardTcp)
            ? null : MountBoot.Create(bootDirectory, guestScript);
        string bootArgs = hasRootfs ? RootfsImage.BootArguments
            : mountBoot is null ? $"console=hvc0 rdinit=/bin/sh -- -c \"{guestScript}\"" : MountBoot.BootArgs;
        using var engine = KernelBoot.CreateEngine(artifactDirectory, mountOptions, report);
        using var module = KernelBoot.LoadKernel(engine, KernelBoot.KernelPath(artifactDirectory), report);
        using var timeout = interactive ? new CancellationTokenSource() : new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var control = forwardTcp || hasRootfs ? new GuestControl() : null;
        var forwards = new List<LeanSteadyTcpForward>();
        Task? configureRootfs = null;
        try
        {
            if (forwardOptions is not null)
            {
                foreach (var (hostPort, guestPort) in forwardOptions)
                {
                    var forward = new LeanSteadyTcpForward(control!, guestPort, hostPort, timeout.Token, report);
                    forwards.Add(forward);
                    report($"Forwarding TCP 127.0.0.1:{forward.HostPort} to guest 127.0.0.1:{guestPort}.");
                }
            }
            if (rootfs is not null)
            {
                report($"Attaching the read-only rootfs '{rootfs.ImagePath}'.");
                configureRootfs = ConfigureRootfsAsync(control!, mountCommands, report, timeout);
            }
            KernelBoot.Run(engine, module, mountBoot?.DirectoryPath ?? bootDirectory, bootArgs, scheduler,
                exports, interactive, console, control, report, timeout.Token,
                interactive ? HostTerminal.Open : null, enableNetwork, rootfs);
            return 1;
        }
        catch (OperationCanceledException) when (!hasRootfs)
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
            configureRootfs?.GetAwaiter().GetResult();
        }
    }

    private static async Task ConfigureRootfsAsync(GuestControl control, List<string> mountCommands,
        Action<string> report, CancellationTokenSource lifetime)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(60));
        const string errorMessage = $"The selected root filesystem did not boot {RootfsImage.SupportedDistributions}.";
        string script = $"{RootfsImage.CheckCommand} || {{ echo '{errorMessage}' >&2; exit 1; }}; " +
            string.Concat(mountCommands);
        byte[] command = GuestCommand.CreateOpen("/bin/sh", ["-ec", script], null);
        using var error = new MemoryStream();
        try
        {
            while (true)
            {
                try
                {
                    int code = await GuestCommand.RunAsync(control, command, null, null, error, startup.Token)
                        .ConfigureAwait(false);
                    if (code != 0)
                    {
                        throw new IOException($"Rootfs guest setup failed (exit {code}). {Encoding.UTF8.GetString(error.ToArray()).TrimEnd()}");
                    }
                    if (mountCommands.Count > 0) report("Rootfs host mounts are ready.");
                    return;
                }
                catch (GuestConnectionRefusedException)
                {
                    await Task.Delay(100, startup.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (lifetime.IsCancellationRequested && ex is OperationCanceledException or IOException) { }
        catch (OperationCanceledException ex)
        {
            lifetime.Cancel();
            throw new TimeoutException("The rootfs guest did not start its command service before the startup timeout.", ex);
        }
        catch
        {
            lifetime.Cancel();
            throw;
        }
    }
}
