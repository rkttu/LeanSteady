using System.Diagnostics;
using Wasmtime;

namespace LeanSteady.Sdk;

// ABI of the Binaryen-transformed UP bundle from unkernel v0.3.0-261202-b033dc7.
internal sealed class KwemuJit : IDisposable
{
    public const string KernelHash = "89F1B435263B2E2BA391BBD9C29654EF97A99E40516CABFFFF93072E2A768C1D";
    private const int TableSize = 8615;
    private const int FirstStub = 7591;
    private const int StubCount = TableSize - FirstStub;
    private const int AvailableMemory32 = 0x03;
    private const int WarmCallFlag = 1;
    private const int DoubleThresholdResponse = 2;
    private const int MaxModuleBytes = 32 * 1024;
    private const int MaxSessionBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan MaxCompileTime = TimeSpan.FromSeconds(5);
    private static ReadOnlySpan<byte> BlockType => [0x60, 4, 0x7e, 0x7e, 0x7e, 0x7e, 1, 0x7e];
    private static ReadOnlySpan<byte> HelperType => [0x60, 3, 0x7e, 0x7e, 0x7e, 1, 0x7e];

    private readonly Engine _engine;
    private readonly Store _store;
    private readonly Memory _memory;
    private readonly CancellationToken _stopping;
    private readonly Linker _moduleLinker;
    private readonly int _compileLimit;
    private readonly Function?[] _stubs = new Function?[StubCount];
    private Table? _table;
    private int _attempted;
    private int _compiled;
    private int _freed;
    private int _failed;
    private long _refused;
    private int _bytes;
    private TimeSpan _compileTime;
    private string? _firstFailure;
    private string? _budgetExhausted;

    public KwemuJit(Engine engine, Store store, Memory memory, CancellationToken stopping, int compileLimit = 256)
    {
        _engine = engine;
        _store = store;
        _memory = memory;
        _stopping = stopping;
        _compileLimit = compileLimit;
        // Wasmtime retains instances even after their functions leave the table.
        store.SetLimits(instances: (long)compileLimit + 1); // Includes Linux itself.
        _moduleLinker = new Linker(engine);
        try
        {
            _moduleLinker.Define("env", "memory", memory);
        }
        catch
        {
            _moduleLinker.Dispose();
            throw;
        }
    }

    public void Define(Linker linker)
    {
        const string ns = "unkernel";
        linker.DefineFunction(ns, "kw_host_jit_caps", () => _table is null ? 0 : AvailableMemory32);
        linker.DefineFunction<long, long, int, int, int>(ns, "kw_host_jit_compile", Compile);
        linker.DefineFunction<int>(ns, "kw_host_jit_free", Free);
    }

    public bool Bind(Instance kernel)
    {
        var table = kernel.GetTable("__indirect_function_table");
        if (_memory.Is64Bit || _memory.IsShared || table is not
            { Kind: TableKind.FuncRef, Minimum: TableSize, Maximum: TableSize } || table.GetSize() != TableSize)
        {
            return false;
        }
        _table = table;
        return true;
    }

    private int Compile(long address, long length, int slot, int flags)
    {
        if (_table is null || _stopping.IsCancellationRequested || _budgetExhausted is not null)
        {
            _refused++;
            return -1;
        }
        if (slot is < FirstStub or >= TableSize || (flags & ~WarmCallFlag) != 0 ||
            length is <= 0 or > MaxModuleBytes || address < 0 || address > _memory.GetLength() - length)
        {
            return Fail("Invalid module range, flags or stub slot.");
        }
        if (_attempted >= _compileLimit || length > MaxSessionBytes - _bytes || _compileTime >= MaxCompileTime)
        {
            _budgetExhausted = _attempted >= _compileLimit ? "module count"
                : length > MaxSessionBytes - _bytes ? "module bytes" : "compilation time";
            _refused++;
            return -1;
        }

        // Charge copying and validation work even when an admitted request is rejected.
        _attempted++;
        _bytes += (int)length;
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (_table.GetElement((uint)slot) is not Function { IsNull: false } previous)
            {
                return Fail("The requested stub slot is empty.");
            }
            // The compiler only receives a bounded copy of the pinned emitter's output.
            byte[] wasm = _memory.GetSpan(address, (int)length).ToArray();
            if (!HasAllowedSections(wasm)) return Fail("Unexpected Wasm sections or imports.");

            using var module = Module.FromBytes(_engine, "kwemu", wasm);
            if (module.Exports.Count != 1 || module.Exports[0] is not FunctionExport { Name: "f" } export ||
                export.Parameters.Count != 4 || export.Parameters.Any(kind => kind != ValueKind.Int64) ||
                export.Results.Count != 1 || export.Results[0] != ValueKind.Int64)
            {
                return Fail("Unexpected function export.");
            }
            if (_stopping.IsCancellationRequested)
            {
                _refused++;
                return -1;
            }

            var instance = _moduleLinker.Instantiate(_store, module);
            if (_stopping.IsCancellationRequested)
            {
                _refused++;
                return -1;
            }

            // Wasmtime compiles eagerly. No guest code runs from this callback.
            _table.SetElement((uint)slot, instance.GetFunction("f")!);
            _stubs[slot - FirstStub] ??= previous;
            _compiled++;
            // The pinned ABI uses 2 to double the threshold for newly decoded blocks.
            return DoubleThresholdResponse;
        }
        catch (WasmtimeException ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            _compileTime += Stopwatch.GetElapsedTime(started);
        }
    }

    private void Free(int slot)
    {
        if (_table is null || slot is < FirstStub or >= TableSize || _stubs[slot - FirstStub] is not { } stub)
        {
            throw new InvalidOperationException("kwemu tried to free an uninstalled JIT slot.");
        }

        _table.SetElement((uint)slot, stub);
        _stubs[slot - FirstStub] = null;
        _freed++;
    }

    private int Fail(string reason)
    {
        _failed++;
        _firstFailure ??= reason;
        return -1;
    }

    // The emitter has no start function, defined memory or table, or segments that
    // modify the importing instance at link time. Reject other sections before
    // compiling. The only allowed import is env.memory (plain memory32, min 0)
    // and the only export is function 0. Its signature is checked after compilation.
    private static bool HasAllowedSections(ReadOnlySpan<byte> wasm)
    {
        if (!wasm.StartsWith("\0asm\u0001\0\0\0"u8)) return false;
        wasm = wasm[8..];
        bool hasMemoryImport = false;
        while (!wasm.IsEmpty)
        {
            byte id = wasm[0];
            wasm = wasm[1..];
            if (id is not (1 or 2 or 3 or 6 or 7 or 10) || !TryReadSize(ref wasm, out int size) ||
                size > wasm.Length)
            {
                return false;
            }
            var section = wasm[..size];
            if (id == 1 && !HasAllowedTypes(section)) return false;
            if (id == 2)
            {
                if (hasMemoryImport || !section.SequenceEqual("\u0001\u0003env\u0006memory\u0002\0\0"u8))
                    return false;
                hasMemoryImport = true;
            }
            if (id == 7 && !section.SequenceEqual("\u0001\u0001f\0\0"u8)) return false;
            wasm = wasm[size..];
        }
        return hasMemoryImport;
    }

    private static bool HasAllowedTypes(ReadOnlySpan<byte> section)
    {
        if (section.IsEmpty) return false;
        var types = section[1..];
        return section[0] switch
        {
            1 => types.SequenceEqual(BlockType),
            2 => types.StartsWith(BlockType) && types[BlockType.Length..].SequenceEqual(HelperType),
            _ => false,
        };
    }

    private static bool TryReadSize(ref ReadOnlySpan<byte> wasm, out int size)
    {
        size = 0;
        // Padded LEB128 lengths from the emitter are permitted.
        for (int index = 0; index < Math.Min(wasm.Length, 5); index++)
        {
            byte current = wasm[index];
            if (index == 4 && current > 7) break;
            size |= (current & 0x7f) << (7 * index);
            if ((current & 0x80) == 0)
            {
                wasm = wasm[(index + 1)..];
                return true;
            }
        }
        return false;
    }

    public void Report(Action<string> report)
    {
        if (_table is null) return;
        report(FormattableString.Invariant(
            $"kwemu JIT session: compiled={_compiled} freed={_freed} failed={_failed} refused={_refused} bytes={_bytes} compile-ms={_compileTime.TotalMilliseconds:F1}."));
        if (_budgetExhausted is not null) report($"kwemu JIT compilation stopped at the session {_budgetExhausted} limit.");
        if (_firstFailure is not null) report($"kwemu JIT first failure: {_firstFailure}");
    }

    public void Dispose() => _moduleLinker.Dispose();
}
