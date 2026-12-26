using System.Text;
using LeanSteady.Sdk;
using Wasmtime;

internal static class KwemuJitVerification
{
    public static async Task RunAsync(string artifactDirectory, Action<string> report, CancellationToken cancellationToken)
    {
        VerifyAdapter();
        VerifyAdapter(cancelBeforeLimit: true);
        VerifyReentrantCancellation();
        report("kwemu JIT adapter checks passed.");

        const string workload = """
            i=0
            sum=0
            while [ "$i" -lt 6000 ]; do
                sum=$((sum + i))
                i=$((i + 1))
            done
            printf '%s\n' "$sum"
            """;
        const string statsPrefix = "kwemu JIT session: compiled=";
        int installedSessions = 0;
        void Observe(string message)
        {
            if (message.StartsWith(statsPrefix, StringComparison.Ordinal) &&
                !message.AsSpan(statsPrefix.Length).StartsWith("0 ", StringComparison.Ordinal))
            {
                installedSessions++;
            }
            report(message);
        }

        bool interpreterEnabledJit = false;
        await using var baseline = await LeanSteadyKernel.CompileAsync(artifactDirectory, message =>
        {
            if (message == "kwemu JIT enabled for this session.") interpreterEnabledJit = true;
            report(message);
        }, cancellationToken);
        string interpreted;
        await using (var linux = await baseline.BootAsync(cancellationToken: cancellationToken))
        {
            interpreted = await RunWorkloadAsync(linux);
        }
        Require(interpreted == "17997000\n", "interpreter workload result");
        Require(!interpreterEnabledJit, "omitting the mode keeps JIT disabled");

        await using var accelerated = await LeanSteadyKernel.CompileAsync(KwemuExecutionMode.Jit, artifactDirectory,
            Observe, cancellationToken);
        for (int run = 1; run <= 2; run++)
        {
            await using var linux = await accelerated.BootAsync(cancellationToken: cancellationToken);
            Require(await RunWorkloadAsync(linux) == interpreted, "JIT workload matches interpreter");

            using var running = new ReadyOutput();
            var loop = linux.RunAsync("/bin/sh", ["-c", "echo ready; while :; do :; done"],
                standardOutput: running, cancellationToken: cancellationToken);
            await running.Ready.Task.WaitAsync(cancellationToken);
            await linux.DisposeAsync().AsTask().WaitAsync(cancellationToken);
            try
            {
                await loop;
                throw new InvalidOperationException("The JIT guest loop completed without cancellation.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            await linux.Completion.WaitAsync(cancellationToken);
            Require(installedSessions == run, "each JIT session installs generated modules");
        }

        async Task<string> RunWorkloadAsync(LeanSteadySession linux)
        {
            using var output = new MemoryStream();
            int exit = await linux.RunAsync("/bin/sh", ["-c", workload.ReplaceLineEndings("\n")], standardOutput: output,
                cancellationToken: cancellationToken);
            Require(exit == 0, "guest workload exit status");
            return Encoding.UTF8.GetString(output.ToArray());
        }
    }

    private static void VerifyReentrantCancellation()
    {
        using var config = new Config().WithEpochInterruption(true);
        using var engine = new Engine(config);
        using var store = new Store(engine);
        using var linker = new Linker(engine);
        using var stop = new CancellationTokenSource();
        using var interrupt = stop.Token.Register(engine.IncrementEpoch);
        var scheduler = new KernelScheduler();
        scheduler.Define(linker, "unkernel", stop.Token);
        linker.DefineFunction("test", "cancel", stop.Cancel);
        using var module = Module.FromText(engine, "reentrant-cancellation", """
            (module
              (import "unkernel" "wasm_switch_to" (func $switch (param i64 i64 i32 i32) (result i64)))
              (import "test" "cancel" (func $cancel))
              (memory (export "poc_asyncify_memory") 2)
              (func (export "_start") i64.const 0 i64.const 1 i32.const 0 i32.const 0 call $switch drop)
              (func (export "ret_from_fork") (param i64 i64))
              (func (export "asyncify_start_unwind") (param i32))
              (func (export "asyncify_stop_unwind"))
              (func (export "asyncify_start_rewind") (param i32))
              (func (export "asyncify_stop_rewind"))
              (func (export "asyncify_get_state") (result i32)
                call $cancel
                (loop $wait br $wait)
                unreachable))
            """);
        var instance = linker.Instantiate(store, module);
        store.SetEpochDeadline(1);
        try
        {
            scheduler.Run(instance);
        }
        catch (WasmtimeException ex) when (KernelBoot.IsCancellationInterrupt(ex, stop.Token))
        {
            return;
        }
        throw new InvalidOperationException("The reentrant scheduler call completed without an epoch interrupt.");
    }

    private static void VerifyAdapter(bool cancelBeforeLimit = false)
    {
        using var engine = new Engine();
        using var store = new Store(engine);
        var memory = new Memory(store, 1, 1);
        using var stop = new CancellationTokenSource();
        using var jit = new KwemuJit(engine, store, memory, stop.Token, compileLimit: 5);
        using var linker = new Linker(engine);
        jit.Define(linker);
        using var kernelModule = Module.FromText(engine, "kwemu-test-kernel", """
            (module
              (type $block (func (param i64 i64 i64 i64) (result i64)))
              (import "unkernel" "kw_host_jit_caps" (func $caps (result i32)))
              (import "unkernel" "kw_host_jit_compile" (func $compile (param i64 i64 i32 i32) (result i32)))
              (import "unkernel" "kw_host_jit_free" (func $free (param i32)))
              (export "caps" (func $caps))
              (export "compile" (func $compile))
              (export "free" (func $free))
              (table (export "__indirect_function_table") 8615 8615 funcref)
              (func $stub (type $block) i64.const 7)
              (elem (i32.const 1) $stub)
              (elem (i32.const 7591) $stub)
              (func (export "invoke") (result i64)
                i64.const 0 i64.const 0 i64.const 0 i64.const 0
                i32.const 7591 call_indirect (type $block)))
            """);
        var kernel = linker.Instantiate(store, kernelModule);
        var caps = kernel.GetFunction<int>("caps")!;
        var compile = kernel.GetFunction<long, long, int, int, int>("compile")!;
        var invoke = kernel.GetFunction<long>("invoke")!;
        var free = kernel.GetAction<int>("free")!;
        const int slot = 7591;
        byte[] generated = Module.ConvertText("""
            (module
              (import "env" "memory" (memory 0))
              (func (export "f") (param i64 i64 i64 i64) (result i64)
                i32.const 8 i32.const 44 i32.store i64.const 10))
            """);
        byte[] forbidden = Module.ConvertText("""
            (module
              (import "env" "memory" (memory 0))
              (func (export "f") (param i64 i64 i64 i64) (result i64) i64.const 10)
              (func) (start 1))
            """);
        byte[] malformed = (byte[])generated.Clone();
        malformed[^1] = 0xff;

        Require(caps() == 0 && jit.Bind(kernel) && caps() == 3, "memory32 capabilities after table bind");
        Require(invoke() == 7, "original stub");
        Require(compile(-1, generated.Length, slot, 1) == -1 && Install(generated, 1) == -1, "range and slot restrictions");
        Require(Install(forbidden, slot) == -1 && invoke() == 7, "start section rejected before installation");
        Require(Install(generated, slot) == 2 && invoke() == 10 && memory.ReadInt32(8) == 44,
            "reentrant compilation, upstream threshold hint and shared memory");
        if (cancelBeforeLimit)
        {
            stop.Cancel();
            Require(Install(generated, slot) == -1 && invoke() == 10, "cancelled compile preserves installed code");
            free(slot);
            Require(invoke() == 7, "invalidation after cancellation restores the stub");
            return;
        }
        Require(Install(malformed, slot) == -1 && invoke() == 10, "native compilation failure preserves installed code");
        Require(Install(generated, slot) == 2, "same-slot replacement");
        free(slot);
        Require(invoke() == 7, "invalidation restores the original stub");
        Require(Install(generated, slot) == 2 && invoke() == 10, "reuse after invalidation");
        Require(Install(generated, slot) == -1 && invoke() == 10,
            "rejected modules consume attempts and limit refusal preserves installed code");
        free(slot);
        Require(Install(generated, slot) == -1 && invoke() == 7, "cumulative limit survives slot release");

        int Install(byte[] bytes, int index)
        {
            const int address = 64;
            bytes.CopyTo(memory.GetSpan(address, bytes.Length));
            return compile(address, bytes.Length, index, 1);
        }
    }

    private static void Require(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException($"kwemu JIT verification failed: {check}.");
    }

    private sealed class ReadyOutput : MemoryStream
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!buffer.IsEmpty) Ready.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
