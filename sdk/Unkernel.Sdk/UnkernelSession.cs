using System.Text;
using Wasmtime;

namespace Unkernel.Sdk;

/// <summary>A running Linux guest with a session-local filesystem.</summary>
public sealed class UnkernelSession : IAsyncDisposable
{
    private const string InitScript = "set -e\n/bin/mount -t proc proc /proc\n" +
        "/bin/mount -t devtmpfs devtmpfs /dev\nexec /usr/bin/kwbox tty serve";

    private readonly GuestControl _control = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _lifetime;
    private readonly SemaphoreSlim _commands = new(1);
    private readonly object _gate = new();
    private Task? _disposal;

    internal UnkernelSession(Engine engine, Module module, string bootDirectory, Stream? console, Action<string> report)
    {
        _lifetime = _stop.Token;
        Completion = Task.Factory.StartNew(() => RunGuest(engine, module, bootDirectory, console, report),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Completes when Linux stops and reports unexpected guest failures.</summary>
    public Task Completion { get; }

    /// <summary>Runs a Linux program with independent binary streams and returns its exit code.</summary>
    /// <remarks>A session runs one command at a time. Null input sends EOF. Null output sinks discard bytes.
    /// The caller owns the streams and their async operations should honor cancellation.
    /// A signaled process returns 128 plus the Linux signal number.</remarks>
    public async Task<int> RunAsync(string executable, IReadOnlyList<string>? arguments = null,
        Stream? standardInput = null, Stream? standardOutput = null, Stream? standardError = null,
        string? workingDirectory = null, CancellationToken cancellationToken = default)
    {
        byte[] open = GuestCommand.CreateOpen(executable, arguments, workingDirectory);
        if (standardInput is { CanRead: false }) throw new ArgumentException("The stream must be readable.", nameof(standardInput));
        if (standardOutput is { CanWrite: false }) throw new ArgumentException("The stream must be writable.", nameof(standardOutput));
        if (standardError is { CanWrite: false }) throw new ArgumentException("The stream must be writable.", nameof(standardError));

        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
        await _commands.WaitAsync(running.Token).ConfigureAwait(false);
        try
        {
            return await GuestCommand.RunAsync(_control, open, standardInput, standardOutput, standardError, running.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            _commands.Release();
        }
    }

    /// <summary>Copies a Linux file from an absolute guest path into a caller-owned stream.</summary>
    public Task ReadFileAsync(string path, Stream destination, CancellationToken cancellationToken = default)
    {
        ValidateGuestPath(path);
        ArgumentNullException.ThrowIfNull(destination);
        return CopyFileAsync(path, "/bin/cat", ["--", path], null, destination, cancellationToken);
    }

    /// <summary>Creates or truncates a Linux file and copies bytes from a caller-owned stream into it.</summary>
    public Task WriteFileAsync(string path, Stream source, CancellationToken cancellationToken = default)
    {
        ValidateGuestPath(path);
        ArgumentNullException.ThrowIfNull(source);
        return CopyFileAsync(path, "/bin/sh", ["-c", "exec /bin/cat > \"$1\"", "unkernel-write", path], source, null,
            cancellationToken);
    }

    private async Task CopyFileAsync(string path, string executable, string[] arguments, Stream? input, Stream? output,
        CancellationToken cancellationToken)
    {
        using var error = new MemoryStream();
        int exit = await RunAsync(executable, arguments, input, output, error, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (exit != 0)
        {
            string message = Encoding.UTF8.GetString(error.ToArray()).TrimEnd();
            throw new IOException($"Linux file operation failed for '{path}' (exit {exit}). {message}");
        }
    }

    private static void ValidateGuestPath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (path[0] != '/' || path.Contains('\0'))
        {
            throw new ArgumentException("An absolute Linux path without NUL is required.", nameof(path));
        }
    }

    internal async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                try
                {
                    int exit = await RunAsync("/bin/true", cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (exit != 0) throw new IOException($"The Linux readiness check exited with code {exit}.");
                    return;
                }
                catch (GuestConnectionRefusedException)
                {
                    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime);
                    await Task.Delay(100, waiting.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (_lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await Completion.ConfigureAwait(false);
            throw new IOException("Linux stopped before its command service was ready.", ex);
        }
    }

    private void RunGuest(Engine engine, Module module, string bootDirectory, Stream? console, Action<string> report)
    {
        using var control = _control;
        using var wake = _lifetime.Register(control.Wake);
        try
        {
            report("Preparing the guest boot environment.");
            using var boot = MountBoot.Create(bootDirectory, InitScript);
            KernelBoot.Run(engine, module, boot.DirectoryPath, MountBoot.BootArgs, new KernelScheduler(),
                new Dictionary<string, DirectoryExport>(), inheritInput: false, console, control, report, _lifetime);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (WasmtimeException ex) when (ex.ExitCode == 0) { }
        finally
        {
            _stop.Cancel();
        }
    }

    /// <summary>Stops Linux and releases the session's boot resources.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        _stop.Cancel();
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch
        {
            // Completion exposes the guest failure even if it happened before disposal.
        }
        _stop.Dispose();
    }
}
