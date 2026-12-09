using Wasmtime;

namespace LeanSteady.Sdk;

/// <summary>A Wasmtime-compiled kernel that can boot successive Linux sessions.</summary>
public sealed class LeanSteadyKernel : IAsyncDisposable
{
    private readonly Engine _engine;
    private readonly Module _module;
    private readonly string _bootDirectory;
    private readonly Action<string> _report;
    private readonly object _gate = new();
    private LeanSteadySession? _active;
    private Task? _disposal;

    private LeanSteadyKernel(Engine engine, Module module, string bootDirectory, Action<string> report)
    {
        _engine = engine;
        _module = module;
        _bootDirectory = bootDirectory;
        _report = report;
    }

    /// <summary>Compiles or loads the prepared kernel and populates the host's Wasmtime disk cache when available.</summary>
    /// <remarks>Cancellation takes effect before or after the native compilation call.</remarks>
    public static Task<LeanSteadyKernel> CompileAsync(string artifactDirectory, Action<string>? report = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(artifactDirectory);
        string directory = Path.GetFullPath(artifactDirectory);
        string kernelPath = KernelBoot.KernelPath(directory);
        string bootDirectory = Path.Combine(directory, "boot");
        if (!File.Exists(kernelPath) || !File.Exists(Path.Combine(bootDirectory, "initrd")))
        {
            throw new FileNotFoundException($"No prepared kernel and initramfs in '{directory}'. Run leansteady --prepare or call LeanSteadyBundle.BuildAsync.");
        }

        report ??= _ => { };
        return Task.Run(() =>
        {
            var engine = KernelBoot.CreateEngine(directory, [], report);
            try
            {
                var module = KernelBoot.LoadKernel(engine, kernelPath, report);
                if (cancellationToken.IsCancellationRequested)
                {
                    module.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return new LeanSteadyKernel(engine, module, bootDirectory, report);
            }
            catch
            {
                engine.Dispose();
                throw;
            }
        }, cancellationToken);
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
    public async Task<LeanSteadySession> BootRootfsAsync(string? imagePath = null, bool enableNetwork = false,
        Stream? console = null, TimeSpan? startupTimeout = null,
        CancellationToken cancellationToken = default)
    {
        lock (_gate) CheckAvailable();
        var rootfs = await RootfsImage.ResolveAsync(Path.GetDirectoryName(_bootDirectory)!, imagePath, _report,
            cancellationToken).ConfigureAwait(false);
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
            _active = session = new LeanSteadySession(_engine, _module, _bootDirectory, console, _report, enableNetwork, rootfs);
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
            _module.Dispose();
            _engine.Dispose();
        }
    }
}
