using System.Buffers.Binary;
using Wasmtime;

namespace LeanSteady.Sdk;

// Preserve the native WASI console poll, but let the kernel check for host I/O
// at least every 20 ms when it would otherwise sleep waiting for console input.
internal static class HostConsolePoll
{
    private const string Wasi = "wasi_snapshot_preview1";
    private const int SubscriptionSize = 48;
    private const long PollIntervalNs = 20_000_000;
    private const byte Clock = 0, Read = 1;
    private const string PollShim = """
        (module
          (import "env" "memory" (memory 1))
          (import "wasi_snapshot_preview1" "poll_oneoff" (func $native (param i32 i32 i32 i32) (result i32)))
          (export "memory" (memory 0))
          (func (export "poll") (param i32 i32 i32 i32) (result i32)
            local.get 0
            local.get 1
            local.get 2
            local.get 3
            call $native))
        """;

    public static void Define(Engine engine, Store store, Linker linker, Memory memory, GuestVsock? vsock, GuestNetwork? network)
    {
        // Native WASI obtains the caller's memory from a Wasm export.
        using var shim = Module.FromText(engine, "host-console-poll", PollShim);
        var native = linker.Instantiate(store, shim).GetFunction<int, int, int, int, int>("poll")
            ?? throw new InvalidOperationException("Missing native console poll shim.");
        linker.AllowShadowing = true;
        linker.DefineFunction<int, int, int, int, int>(Wasi, "poll_oneoff", Poll);
        linker.DefineFunction(Wasi, "sched_yield", () =>
        {
            Pump();
            Thread.Yield();
            return 0;
        });
        linker.AllowShadowing = false;

        int Poll(int input, int output, int count, int result)
        {
            Pump();
            long maximum = network?.HasFrames == true || vsock?.ReadLength() > 0 ? 0 : PollIntervalNs;
            int status = PollConsole(input, output, count, result, maximum);
            Pump();
            return status;
        }

        void Pump()
        {
            vsock?.Pump();
            network?.Pump();
        }

        int PollConsole(int input, int output, int count, int result, long maximum)
        {
            if (count is < 1 or > 2) return native(input, output, count, result);
            for (int i = 0; i < count; i++)
            {
                long entry = (uint)input + (long)i * SubscriptionSize;
                if (memory.ReadByte(entry + 8) != Clock) continue;
                long timeout = memory.ReadInt64(entry + 24);
                if (timeout <= maximum) break;
                memory.WriteInt64(entry + 24, maximum);
                try { return native(input, output, count, result); }
                finally { memory.WriteInt64(entry + 24, timeout); }
            }
            if (count != 1 || memory.ReadByte((uint)input + 8L) != Read)
            {
                return native(input, output, count, result);
            }

            // The pinned kernel allocates two subscription slots and two event slots.
            long secondSlot = (uint)input + (long)SubscriptionSize;
            Span<byte> saved = stackalloc byte[SubscriptionSize];
            var subscription = memory.GetSpan(secondSlot, SubscriptionSize);
            subscription.CopyTo(saved);
            subscription.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(subscription[16..], 1); // Monotonic clock.
            BinaryPrimitives.WriteInt64LittleEndian(subscription[24..], maximum);
            try { return native(input, output, 2, result); }
            finally { saved.CopyTo(memory.GetSpan(secondSlot, SubscriptionSize)); }
        }
    }
}
