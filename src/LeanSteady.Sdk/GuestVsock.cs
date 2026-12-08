using System.Buffers.Binary;
using Wasmtime;

namespace LeanSteady.Sdk;

internal sealed class GuestVsock(
    Memory memory, IReadOnlyDictionary<string, DirectoryExport> exports, GuestControl? control) : IDisposable
{
    private const int HeaderSize = 44;
    private const uint NinePPort = 564, TtyPort = 1022;
    private const int VsockIrq = 1 << 6;
    private const uint HostCredit = 256 * 1024;
    private const ushort Request = 1, Response = 2, Reset = 3, Shutdown = 4;
    private const ushort Data = 5, CreditUpdate = 6, CreditRequest = 7;
    private const uint ShutdownReceive = 1, ShutdownSend = 2, ShutdownBoth = ShutdownReceive | ShutdownSend;
    private readonly Queue<(Ports Ports, byte[] Bytes, Action? Delivered)> _packets = new();
    private readonly Dictionary<Ports, Connection> _connections = new();
    private uint _nextPort = 49152;
    private long _irqAddress;
    private int _maxPayload;

    public const string ImportPrefix = "wasm_driver_vsock_";

    public void Define(Linker linker, string module)
    {
        linker.DefineFunction<int, int, int>(module, ImportPrefix + "init", Init);
        linker.DefineFunction<long, long, int, int>(module, ImportPrefix + "send", Send);
        linker.DefineFunction<int>(module, ImportPrefix + "rx_len", ReadLength);
        linker.DefineFunction<long, int, int>(module, ImportPrefix + "recv", ReadPacket);
        linker.DefineFunction(module, ImportPrefix + "keep", (int _, int _) => 0);
    }

    public void Bind(Instance instance) => _irqAddress = (long)(instance.GetGlobal("wasm_host_irqs")?.GetValue()
        ?? throw new InvalidOperationException("Missing kernel export wasm_host_irqs."));

    private int Init(int guestCid, int maxPacket)
    {
        if (guestCid != 3 || maxPacket <= HeaderSize)
        {
            return -19; // ENODEV
        }

        _maxPayload = Math.Min(maxPacket - HeaderSize, 65536);
        return 0;
    }

    public void Pump()
    {
        if (control is null || _maxPayload == 0) return;

        while (control.Connections.TryDequeue(out var stream))
        {
            if (stream.IsClosed) continue;
            var ports = new Ports(_nextPort++, TtyPort);
            _connections.Add(ports, new Connection { Stream = stream });
            QueuePacket(ports, Request, 0);
        }

        foreach (var (ports, connection) in _connections)
        {
            if (connection.Stream is not { } stream) continue;
            if (stream.IsClosed)
            {
                CloseConnection(ports);
                QueuePacket(ports, connection.Established ? Shutdown : Reset, connection.Acknowledged, flags: ShutdownBoth);
                continue;
            }

            if (!connection.Established) continue;
            if (stream.Consumed != connection.Acknowledged)
            {
                connection.Acknowledged = stream.Consumed;
                QueuePacket(ports, CreditUpdate, connection.Acknowledged);
            }
            FlushReplies(ports, connection);
        }
    }

    private int Send(long headerAddress, long dataAddress, int length)
    {
        var header = memory.GetSpan(headerAddress, HeaderSize);
        var ports = new Ports(BinaryPrimitives.ReadUInt32LittleEndian(header[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(header[16..]));
        ushort op = BinaryPrimitives.ReadUInt16LittleEndian(header[30..]);
        if (BinaryPrimitives.ReadUInt64LittleEndian(header) != 3 ||
            BinaryPrimitives.ReadUInt64LittleEndian(header[8..]) != 2 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) != 1)
        {
            return -19;
        }

        if (!_connections.TryGetValue(ports, out var connection))
        {
            if (op != Request || ports.Host != NinePPort || exports.Count == 0)
            {
                if (op != Reset) QueuePacket(ports, Reset, 0);
                return 0;
            }

            connection = new Connection { Files = new NineP(exports), Established = true };
            _connections.Add(ports, connection);
            QueuePacket(ports, Response, 0);
        }

        connection.PeerCredit = BinaryPrimitives.ReadUInt32LittleEndian(header[36..]);
        connection.PeerConsumed = BinaryPrimitives.ReadUInt32LittleEndian(header[40..]);
        switch (op)
        {
            case Response when !connection.Established:
                connection.Established = true;
                connection.Stream?.Opened();
                break;
            case CreditRequest:
                QueuePacket(ports, CreditUpdate, connection.Acknowledged);
                break;
            case Data:
                uint inFlight = unchecked(connection.Received - connection.Acknowledged);
                if (!connection.Established || length < 0 || inFlight > HostCredit || (uint)length > HostCredit - inFlight ||
                    !Receive(connection, memory.GetSpan(dataAddress, length)))
                {
                    CloseConnection(ports);
                    QueuePacket(ports, Reset, 0);
                    return 0;
                }
                connection.Received += (uint)length;
                if (connection.Files is not null)
                {
                    connection.Acknowledged = connection.Received;
                    QueuePacket(ports, CreditUpdate, connection.Acknowledged);
                }
                break;
            case Shutdown when connection.Established && connection.Stream is { } stream:
                connection.PeerShutdown |= BinaryPrimitives.ReadUInt32LittleEndian(header[32..]) & ShutdownBoth;
                if ((connection.PeerShutdown & ShutdownSend) != 0) stream.ReceiveWriteShutdown();
                if ((connection.PeerShutdown & ShutdownReceive) != 0) stream.ReceiveReadShutdown();
                if (connection.PeerShutdown == ShutdownBoth)
                {
                    CloseConnection(ports, orderly: true);
                    QueuePacket(ports, Reset, 0);
                    return 0;
                }
                break;
            case Shutdown:
            case Reset:
                CloseConnection(ports);
                if (op == Shutdown) QueuePacket(ports, Reset, 0);
                return 0;
        }

        FlushReplies(ports, connection);
        return 0;
    }

    private static bool Receive(Connection connection, ReadOnlySpan<byte> data)
    {
        if (connection.Files is { } files)
        {
            return files.Receive(data, connection.EnqueueReply);
        }

        if (!data.IsEmpty) connection.Stream!.Receive(data.ToArray());
        return true;
    }

    public int ReadLength() => _packets.TryPeek(out var packet) ? packet.Bytes.Length : 0;

    private int ReadPacket(long address, int capacity)
    {
        if (!_packets.TryDequeue(out var packet))
        {
            return 0;
        }

        if (address != 0 && capacity >= packet.Bytes.Length)
        {
            packet.Bytes.CopyTo(memory.GetSpan(address, packet.Bytes.Length));
            packet.Delivered?.Invoke();
        }

        RefillPacketQueue();
        return packet.Bytes.Length;
    }

    private void RefillPacketQueue()
    {
        if (_packets.Count != 0) return;
        foreach (var (ports, connection) in _connections)
        {
            FlushReplies(ports, connection);
        }
    }

    public void Dispose()
    {
        foreach (var connection in _connections.Values)
        {
            connection.Files?.Dispose();
            connection.Stream?.RemoteClosed(new IOException("The Linux guest stopped."));
        }
        _connections.Clear();
        _packets.Clear();
    }

    private void FlushReplies(Ports ports, Connection connection)
    {
        if (!connection.Established || (connection.PeerShutdown & ShutdownReceive) != 0) return;
        while (_packets.Count < 64 && connection.TryGetReply(out var reply))
        {
            uint inFlight = unchecked(connection.Sent - connection.PeerConsumed);
            if (inFlight >= connection.PeerCredit) return;

            int count = Math.Min(_maxPayload, reply.Length - connection.ReplyOffset);
            count = (int)Math.Min((uint)count, connection.PeerCredit - inFlight);
            QueuePacket(ports, Data, connection.Acknowledged, reply.AsSpan(connection.ReplyOffset, count));
            connection.Sent += (uint)count;
            connection.ReplyOffset += count;
            if (connection.ReplyOffset == reply.Length)
            {
                connection.AdvanceReply(reply.Length);
            }
        }
        if (_packets.Count < 64 && !connection.WriteShutdownQueued &&
            connection.Stream is { WantsWriteShutdown: true } stream)
        {
            connection.WriteShutdownQueued = true;
            QueuePacket(ports, Shutdown, connection.Acknowledged, flags: ShutdownSend, delivered: stream.DeliverWriteShutdown);
        }
    }

    private void QueuePacket(Ports ports, ushort op, uint received, ReadOnlySpan<byte> data = default,
        uint flags = 0, Action? delivered = null)
    {
        byte[] packet = new byte[HeaderSize + data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(packet, 2);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16), ports.Host);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(20), ports.Guest);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(24), data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(30), op);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(32), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(36), HostCredit);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(40), received);
        data.CopyTo(packet.AsSpan(HeaderSize));
        _packets.Enqueue((ports, packet, delivered));
        memory.WriteInt32(_irqAddress, memory.ReadInt32(_irqAddress) | VsockIrq);
    }

    private void CloseConnection(Ports ports, bool orderly = false)
    {
        if (!_connections.Remove(ports, out var connection)) return;
        connection.Files?.Dispose();
        if (connection.Stream is { IsClosed: false } stream)
        {
            stream.RemoteClosed(orderly ? null : connection.Established
                ? new IOException("The guest closed the vsock connection.")
                : new GuestConnectionRefusedException());
        }
        for (int remaining = _packets.Count; remaining > 0; remaining--)
        {
            var packet = _packets.Dequeue();
            if (packet.Ports != ports) _packets.Enqueue(packet);
        }
        RefillPacketQueue();
    }

    private readonly record struct Ports(uint Host, uint Guest);

    private sealed class Connection
    {
        private readonly Queue<byte[]> _replies = new();
        private byte[]? _streamReply;
        private int _replyBytes;

        public NineP? Files { get; init; }
        public VsockStream? Stream { get; init; }
        public bool Established;
        public bool WriteShutdownQueued;
        public uint PeerShutdown;
        public uint Sent, Received, Acknowledged, PeerCredit, PeerConsumed;
        public int ReplyOffset;

        public bool TryGetReply(out byte[] reply)
        {
            if (Stream is null) return _replies.TryPeek(out reply!);
            if (_streamReply is null) Stream.TryReadOutgoing(out _streamReply);
            reply = _streamReply!;
            return _streamReply is not null;
        }

        public void AdvanceReply(int length)
        {
            ReplyOffset = 0;
            if (Stream is null)
            {
                _replies.Dequeue();
                _replyBytes -= length;
            }
            else
            {
                _streamReply = null;
            }
        }

        public bool EnqueueReply(byte[] reply)
        {
            if (_replyBytes + reply.Length > 2 * 1024 * 1024) return false;

            _replies.Enqueue(reply);
            _replyBytes += reply.Length;
            return true;
        }
    }
}
