using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;
using Wasmtime;

namespace LeanSteady.Sdk;

// The Node process owns host sockets. Only the kernel thread accesses Wasm memory.
internal sealed class GuestNetwork : IDisposable
{
    public const string ImportPrefix = "wasm_driver_net_";
    public const string SetupScript = "/bin/busybox ip link set lo up\n" +
        "/bin/busybox ip link set eth0 up\n" +
        "/bin/busybox ip addr add 10.0.2.15/24 dev eth0\n" +
        "/bin/busybox ip route add default via 10.0.2.2 dev eth0\n" +
        "printf 'nameserver 10.0.2.3\\n' > /etc/resolv.conf\n";
    private const int MaxFrame = 14 + 65535;
    private const int NetworkIrq = 1 << 2;
    private static readonly string[] BridgeFiles =
    [
        "bridge.mjs", "package.json", "upstream/js/core/net.ts", "upstream/js/core/net-tunnel.ts",
        "upstream/js/core/output.ts", "upstream/js/node/net.ts", "upstream/LICENSE-MIT"
    ];

    private readonly Memory _memory;
    private readonly Process _process;
    private readonly DirectoryInfo _directory;
    private readonly byte[] _mac;
    private readonly Action? _wake;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte[]> _received = CreateQueue();
    private readonly Channel<byte[]> _transmit = CreateQueue();
    private readonly Task _reader;
    private readonly Task _writer;
    private Exception? _failure;
    private long _irqAddress;

    private GuestNetwork(Memory memory, Process process, DirectoryInfo directory, byte[] mac, Action? wake)
    {
        _memory = memory;
        _process = process;
        _directory = directory;
        _mac = mac;
        _wake = wake;
        _reader = Task.Run(ReadFramesAsync);
        _writer = Task.Run(WriteFramesAsync);
    }

    public bool HasFrames => _received.Reader.TryPeek(out _);

    public static GuestNetwork Start(Memory memory, Action? wake, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("leansteady-network-");
        Process? process = null;
        try
        {
            foreach (string file in BridgeFiles)
            {
                string target = Path.Combine(directory.FullName, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string resource = "LeanSteady.Sdk.Network." + file.Replace('/', '.');
                using var source = typeof(GuestNetwork).Assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidOperationException($"Missing kwnet bridge resource {resource}.");
                using var destination = File.Create(target);
                source.CopyTo(destination);
            }

            var start = new ProcessStartInfo("node")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(Path.Combine(directory.FullName, "bridge.mjs"));
            try
            {
                process = Process.Start(start) ?? throw new IOException("Could not start Node.js.");
            }
            catch (Win32Exception ex)
            {
                throw new IOException("kwnet requires Node.js 24 or later on PATH.", ex);
            }

            byte[] ready = new byte[10];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                process.StandardOutput.BaseStream.ReadExactlyAsync(ready, timeout.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is EndOfStreamException ||
                (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw new IOException("The kwnet bridge failed to start. Check that Node.js 24 or later is available.", ex);
            }
            if (!ready.AsSpan(0, 4).SequenceEqual("KWN1"u8))
            {
                throw new IOException("The kwnet bridge sent an invalid handshake.");
            }
            return new GuestNetwork(memory, process, directory, ready[4..], wake);
        }
        catch
        {
            if (process is not null)
            {
                using (process) StopProcess(process);
            }
            directory.Delete(recursive: true);
            throw;
        }
    }

    public void Define(Linker linker, string module)
    {
        linker.DefineFunction<long, long>(module, ImportPrefix + "init", Initialize);
        linker.DefineFunction<long, long, long>(module, ImportPrefix + "send", Send);
        linker.DefineFunction<long>(module, ImportPrefix + "rx_len", ReadLength);
        linker.DefineFunction<long, long, long>(module, ImportPrefix + "recv", Receive);
    }

    public void Bind(Instance instance) => _irqAddress = (long)(instance.GetGlobal("wasm_host_irqs")?.GetValue()
        ?? throw new InvalidOperationException("Missing kernel export wasm_host_irqs."));

    public void Pump()
    {
        if (Volatile.Read(ref _failure) is { } error) throw new IOException("The kwnet bridge stopped.", error);
        if (HasFrames)
        {
            _memory.WriteInt32(_irqAddress, _memory.ReadInt32(_irqAddress) | NetworkIrq);
        }
    }

    private long Initialize(long address)
    {
        _mac.CopyTo(_memory.GetSpan(address, _mac.Length));
        return 0;
    }

    private long Send(long address, long length)
    {
        if (length is >= 14 and <= MaxFrame)
        {
            _transmit.Writer.TryWrite(_memory.GetSpan(address, (int)length).ToArray());
        }
        return 0;
    }

    private long ReadLength() => _received.Reader.TryPeek(out var frame) ? frame.Length : 0;

    private long Receive(long address, long capacity)
    {
        if (!_received.Reader.TryRead(out var frame)) return 0;
        if (address == 0 || capacity < frame.Length) return 0;
        frame.CopyTo(_memory.GetSpan(address, frame.Length));
        return frame.Length;
    }

    private async Task ReadFramesAsync()
    {
        var stream = _process.StandardOutput.BaseStream;
        byte[] header = new byte[4];
        try
        {
            while (true)
            {
                await stream.ReadExactlyAsync(header, _stop.Token).ConfigureAwait(false);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 14 or > MaxFrame) throw new InvalidDataException("Invalid kwnet frame length.");
                byte[] frame = new byte[length];
                await stream.ReadExactlyAsync(frame, _stop.Token).ConfigureAwait(false);
                _received.Writer.TryWrite(frame);
                _wake?.Invoke();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        {
            ReportFailure(ex);
        }
    }

    private async Task WriteFramesAsync()
    {
        var stream = _process.StandardInput.BaseStream;
        byte[] header = new byte[4];
        try
        {
            await foreach (byte[] frame in _transmit.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                BinaryPrimitives.WriteInt32LittleEndian(header, frame.Length);
                await stream.WriteAsync(header, _stop.Token).ConfigureAwait(false);
                await stream.WriteAsync(frame, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            ReportFailure(ex);
        }
    }

    private void ReportFailure(Exception error)
    {
        if (_stop.IsCancellationRequested) return;
        Interlocked.CompareExchange(ref _failure, error, null);
        _wake?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _transmit.Writer.TryComplete();
        StopProcess(_process);
        try
        {
            Task.WhenAll(_reader, _writer).GetAwaiter().GetResult();
        }
        finally
        {
            _process.Dispose();
            _stop.Dispose();
            _directory.Delete(recursive: true);
        }
    }

    private static void StopProcess(Process process)
    {
        if (!process.HasExited)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        process.WaitForExit();
    }

    private static Channel<byte[]> CreateQueue() => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(128)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
}
