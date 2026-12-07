using System.Buffers.Binary;
using Wasmtime;

// Each invocation of the guest's kwbox 9p helper opens a stream to port 564.
internal sealed class MountVsock(Memory memory, IReadOnlyDictionary<string, DirectoryExport> exports) : IDisposable
{
    private const int HeaderSize = 44;
    private const int HostPort = 564;
    private const int VsockIrq = 1 << 6;
    private const uint HostCredit = 256 * 1024;
    private const ushort Request = 1, Response = 2, Reset = 3, Shutdown = 4;
    private const ushort Data = 5, CreditUpdate = 6, CreditRequest = 7;
    private readonly Queue<(uint Port, byte[] Bytes)> _packets = new();
    private readonly Dictionary<uint, Connection> _connections = new();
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

    public int Init(int guestCid, int maxPacket)
    {
        if (guestCid != 3 || maxPacket <= HeaderSize)
        {
            return -19; // ENODEV
        }

        _maxPayload = maxPacket - HeaderSize;
        return 0;
    }

    public int Send(long headerAddress, long dataAddress, int length)
    {
        var header = memory.GetSpan(headerAddress, HeaderSize);
        uint port = BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
        var op = BinaryPrimitives.ReadUInt16LittleEndian(header[30..]);
        if (BinaryPrimitives.ReadUInt64LittleEndian(header) != 3 ||
            BinaryPrimitives.ReadUInt64LittleEndian(header[8..]) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[20..]) != HostPort ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) != 1)
        {
            return -19;
        }

        if (!_connections.TryGetValue(port, out var connection))
        {
            if (op != Request)
            {
                if (op != Reset) QueuePacket(port, Reset, 0, []);
                return 0;
            }

            connection = new Connection(new NineP(exports));
            _connections.Add(port, connection);
            QueuePacket(port, Response, 0, []);
        }

        connection.PeerCredit = BinaryPrimitives.ReadUInt32LittleEndian(header[36..]);
        connection.PeerConsumed = BinaryPrimitives.ReadUInt32LittleEndian(header[40..]);
        switch (op)
        {
            case Request:
            case CreditUpdate:
                break;
            case CreditRequest:
                QueuePacket(port, CreditUpdate, connection.Received, []);
                break;
            case Data:
                if (length < 0 || (uint)length > HostCredit ||
                    !connection.Session.Receive(memory.GetSpan(dataAddress, length), connection.EnqueueReply))
                {
                    ResetConnection(port);
                    return 0;
                }

                connection.Received += (uint)length;
                QueuePacket(port, CreditUpdate, connection.Received, []);
                break;
            case Shutdown:
                ResetConnection(port);
                return 0;
            case Reset:
                CloseConnection(port);
                return 0;
        }

        FlushReplies(port, connection);
        return 0;
    }

    public int ReadLength() => _packets.TryPeek(out var packet) ? packet.Bytes.Length : 0;

    public int ReadPacket(long address, int capacity)
    {
        if (!_packets.TryDequeue(out var packet))
        {
            return 0;
        }

        if (address != 0 && capacity >= packet.Bytes.Length)
        {
            packet.Bytes.CopyTo(memory.GetSpan(address, packet.Bytes.Length));
        }

        RefillPacketQueue();
        return packet.Bytes.Length;
    }

    private void RefillPacketQueue()
    {
        if (_packets.Count != 0) return;
        foreach (var (port, connection) in _connections)
        {
            FlushReplies(port, connection);
        }
    }

    public void Dispose()
    {
        foreach (var connection in _connections.Values)
        {
            connection.Session.Dispose();
        }
        _connections.Clear();
        _packets.Clear();
    }

    private void FlushReplies(uint port, Connection connection)
    {
        while (_packets.Count < 64 && connection.Replies.TryPeek(out var reply))
        {
            uint inFlight = unchecked(connection.Sent - connection.PeerConsumed);
            if (inFlight >= connection.PeerCredit)
            {
                return;
            }

            int count = Math.Min(_maxPayload, reply.Length - connection.ReplyOffset);
            count = (int)Math.Min((uint)count, connection.PeerCredit - inFlight);
            QueuePacket(port, Data, connection.Received, reply.AsSpan(connection.ReplyOffset, count));
            connection.Sent += (uint)count;
            connection.ReplyOffset += count;
            connection.ReplyBytes -= count;
            if (connection.ReplyOffset == reply.Length)
            {
                connection.Replies.Dequeue();
                connection.ReplyOffset = 0;
            }
        }
    }

    private void QueuePacket(uint port, ushort op, uint received, ReadOnlySpan<byte> data)
    {
        byte[] packet = new byte[HeaderSize + data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(packet, 2);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(8), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(16), HostPort);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(20), port);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(24), data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(30), op);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(36), HostCredit);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(40), received);
        data.CopyTo(packet.AsSpan(HeaderSize));
        _packets.Enqueue((port, packet));
        memory.WriteInt32(_irqAddress, memory.ReadInt32(_irqAddress) | VsockIrq);
    }

    private void ResetConnection(uint port)
    {
        CloseConnection(port);
        QueuePacket(port, Reset, 0, []);
    }

    private void CloseConnection(uint port)
    {
        if (!_connections.Remove(port, out var connection)) return;
        connection.Session.Dispose();
        for (int remaining = _packets.Count; remaining > 0; remaining--)
        {
            var packet = _packets.Dequeue();
            if (packet.Port != port) _packets.Enqueue(packet);
        }
        RefillPacketQueue();
    }

    private sealed class Connection(NineP session)
    {
        public NineP Session { get; } = session;
        public Queue<byte[]> Replies { get; } = new();
        public uint Sent, Received, PeerCredit, PeerConsumed;
        public int ReplyOffset, ReplyBytes;

        public bool EnqueueReply(byte[] reply)
        {
            if (ReplyBytes + reply.Length > 2 * 1024 * 1024) return false;

            Replies.Enqueue(reply);
            ReplyBytes += reply.Length;
            return true;
        }
    }
}
