namespace LeanSteady.Sdk;

/// <summary>A Wasmtime-compiled kernel that can boot successive Linux sessions.</summary>
public sealed class LeanSteadyKernel : IAsyncDisposable
{
    private readonly KernelBoot.CompiledKernel _kernel;
    private readonly string _bootDirectory;
    private readonly Action<string> _report;
    private readonly object _gate = new();
    private LeanSteadySession? _active;
    private Task? _disposal;

    private LeanSteadyKernel(KernelBoot.CompiledKernel kernel, string bootDirectory, Action<string> report)
    {
        _kernel = kernel;
        _bootDirectory = bootDirectory;
        _report = report;
    }

    /// <summary>Compiles or loads the prepared kernel and populates the host's Wasmtime disk cache when available.</summary>
    /// <remarks>Cancellation takes effect before or after the native compilation call.</remarks>
    public static Task<LeanSteadyKernel> CompileAsync(string artifactDirectory, Action<string>? report = null,
        CancellationToken cancellationToken = default) =>
        CompileAsync(KwemuExecutionMode.Interpreter, artifactDirectory, report, cancellationToken);

    /// <summary>Compiles or loads the prepared kernel and selects the kwemu execution mode for its sessions.</summary>
    /// <param name="executionMode">Guest execution mode. JIT uses the interpreter when the pinned ABI is unavailable.</param>
    /// <param name="artifactDirectory">Directory containing the prepared kernel and initramfs.</param>
    /// <param name="report">Receives host progress and session diagnostics.</param>
    /// <param name="cancellationToken">Cancels preparation before or after native compilation.</param>
    public static Task<LeanSteadyKernel> CompileAsync(KwemuExecutionMode executionMode,
        string artifactDirectory, Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        if (executionMode is not (KwemuExecutionMode.Interpreter or KwemuExecutionMode.Jit))
            throw new ArgumentOutOfRangeException(nameof(executionMode));
        ArgumentException.ThrowIfNullOrEmpty(artifactDirectory);
        string directory = Path.GetFullPath(artifactDirectory);
        string kernelPath = KernelBoot.KernelPath(directory);
        string bootDirectory = Path.Combine(directory, "boot");
        if (!File.Exists(kernelPath) || !File.Exists(Path.Combine(bootDirectory, "initrd")))
        {
            throw new FileNotFoundException($"No prepared kernel and initramfs in '{directory}'. Run leansteady --prepare or call LeanSteadyBundle.BuildAsync.");
        }

        report ??= _ => { };
        return Task.Run(() => new LeanSteadyKernel(
            KernelBoot.Compile(directory, [], executionMode, report, cancellationToken), bootDirectory, report),
            cancellationToken);
    }

    /// <summary>Starts Linux and waits until it can run commands. A compiled kernel supports one active session.</summary>
    /// <param name="console">Receives Linux console bytes on the guest thread. The caller owns the stream.</param>
    /// <param name="startupTimeout">Time allowed for boot and the readiness check. Defaults to 30 seconds.</param>
    /// <param name="cancellationToken">Cancels startup. After startup the returned session owns its lifetime.</param>
    public Task<LeanSteadySession> BootAsync(Stream? console = null, TimeSpan? startupTimeout = null,
        CancellationToken cancellationToken = default) =>
        BootAsync(enableNetwork: false, console, startupTimeout, cancellationToken);

    /// <summary>Starts Linux and waits until it can run commands.</summary>
    /// <param name="enableNetwork">Connects kwnet to host sockets. Requires Node.js 24 or later on PATH.</param>
    /// <param name="console">Receives Linux console bytes on the guest thread. The caller owns the stream.</param>
    /// <param name="startupTimeout">Time allowed for boot and the readiness check. Defaults to 30 seconds.</param>
    /// <param name="cancellationToken">Cancels startup. After startup the returned session owns its lifetime.</param>
    public Task<LeanSteadySession> BootAsync(bool enableNetwork, Stream? console = null, TimeSpan? startupTimeout = null,
        CancellationToken cancellationToken = default) =>
        BootCoreAsync(enableNetwork, console, startupTimeout ?? TimeSpan.FromSeconds(30), null, cancellationToken);

    /// <summary>Boots Linux from a root filesystem image or archive and waits for the guest command service.</summary>
    /// <param name="imagePath">Path to a supported ARM64 rootfs archive (.tar, .tar.gz, .tgz, .wsl)
    /// or a compatible unkernel EROFS or ext4 image labelled kwroot. See the README for supported distributions.
    /// Null downloads and caches the pinned upstream Debian image.</param>
    /// <param name="enableNetwork">Connects kwnet to host sockets. Requires Node.js 24 or later on PATH.</param>
    /// <param name="console">Receives Linux console bytes on the guest thread. The caller owns the stream.</param>
    /// <param name="startupTimeout">Time allowed for guest boot and readiness after resolving the image or inspecting the archive. Defaults to 60 seconds.</param>
    /// <param name="cancellationToken">Cancels the download or startup. After startup the returned session owns its lifetime.</param>
    /// <remarks>The image is read-only. Guest root filesystem changes stay in memory for the session.</remarks>
    public Task<LeanSteadySession> BootRootfsAsync(string? imagePath = null, bool enableNetwork = false,
        Stream? console = null, TimeSpan? startupTimeout = null,
        CancellationToken cancellationToken = default) =>
        BootRootfsCoreAsync(imagePath, null, enableNetwork, console, startupTimeout, cancellationToken);

    /// <summary>Boots an ARM64 rootfs archive with a fixed amount of guest RAM.</summary>
    /// <param name="archivePath">Path to a supported rootfs archive.</param>
    /// <param name="memoryMiB">Guest RAM from 256 to 2048 MiB in multiples of 64.</param>
    /// <param name="enableNetwork">Connects the guest's outbound network to host sockets.</param>
    /// <param name="console">Receives Linux console output.</param>
    /// <param name="startupTimeout">Time allowed for guest boot after inspecting the archive.</param>
    /// <param name="cancellationToken">Cancels archive inspection or guest startup.</param>
    /// <remarks>The archive and writable root filesystem share the specified guest RAM with Linux and its processes.</remarks>
    public Task<LeanSteadySession> BootRootfsArchiveAsync(string archivePath, int memoryMiB, bool enableNetwork = false,
        Stream? console = null, TimeSpan? startupTimeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        RootfsArchive.ValidateMemorySize(memoryMiB);
        return BootRootfsCoreAsync(archivePath, memoryMiB, enableNetwork, console, startupTimeout, cancellationToken);
    }

    internal Task<LeanSteadySession> BootOciRootfsAsync(string archivePath, CancellationToken cancellationToken) =>
        BootRootfsCoreAsync(archivePath, null, false, null, TimeSpan.FromMinutes(3), cancellationToken, isOci: true);

    private async Task<LeanSteadySession> BootRootfsCoreAsync(string? imagePath, int? memoryMiB, bool enableNetwork,
        Stream? console, TimeSpan? startupTimeout, CancellationToken cancellationToken, bool isOci = false)
    {
        lock (_gate) CheckAvailable();
        var rootfs = await RootfsImage.ResolveAsync(Path.GetDirectoryName(_bootDirectory)!, imagePath, _report,
            cancellationToken, memoryMiB, isOci).ConfigureAwait(false);
        try
        {
            return await BootCoreAsync(enableNetwork, console, startupTimeout ?? TimeSpan.FromSeconds(60), rootfs,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            rootfs.Dispose();
            throw;
        }
    }

    private async Task<LeanSteadySession> BootCoreAsync(bool enableNetwork, Stream? console, TimeSpan startupTimeout,
        RootfsImage? rootfs, CancellationToken cancellationToken)
    {
        if (console is { CanWrite: false }) throw new ArgumentException("The stream must be writable.", nameof(console));
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(startupTimeout);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        LeanSteadySession session;
        lock (_gate)
        {
            CheckAvailable();
            _active = session = new LeanSteadySession(_kernel, _bootDirectory, console, _report, enableNetwork, rootfs);
        }

        try
        {
            await session.WaitUntilReadyAsync(startup.Token).ConfigureAwait(false);
            return session;
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException("Linux did not start its command service before the startup timeout.", ex);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void CheckAvailable()
    {
        ObjectDisposedException.ThrowIf(_disposal is not null, this);
        if (_active is { Completion.IsCompleted: false })
        {
            throw new InvalidOperationException("This kernel already has an active Linux session.");
        }
    }

    /// <summary>Stops the active session and releases the compiled kernel.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_disposal ??= DisposeCoreAsync(_active));
        }
    }

    private async Task DisposeCoreAsync(LeanSteadySession? session)
    {
        try
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _kernel.Dispose();
        }
    }
}
