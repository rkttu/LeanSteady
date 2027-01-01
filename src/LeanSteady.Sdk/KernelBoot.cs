using System.Diagnostics;
using System.Security.Cryptography;
using Wasmtime;

namespace LeanSteady.Sdk;

internal static class KernelBoot
{
    public static string KernelPath(string artifactDirectory) =>
        Path.Combine(artifactDirectory, "unkernel-asyncify.wasm");

    public static CompiledKernel Compile(string artifactDirectory, IEnumerable<MountOption> mounts,
        KwemuExecutionMode mode, Action<string> report, CancellationToken cancellationToken = default)
    {
        string path = KernelPath(artifactDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? wasm = mode == KwemuExecutionMode.Jit ? File.ReadAllBytes(path) : null;
        bool enableJit = wasm is not null && SHA256.HashData(wasm).AsSpan().SequenceEqual(Convert.FromHexString(KwemuJit.KernelHash));
        if (wasm is not null && !enableJit)
        {
            report("kwemu JIT requires the pinned Asyncify kernel. Using the interpreter.");
        }

        using var config = CreateConfig();
        bool hasCache = KernelCache.Configure(config, artifactDirectory, mounts, report);
        var engine = new Engine(config);
        Module? module = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            module = LoadKernel(engine, path, wasm, report);
            cancellationToken.ThrowIfCancellationRequested();
            if (enableJit && hasCache)
            {
                // Preserve the trusted kernel cache while keeping generated code out of it.
                // Transfer only native bytes just serialized by this process.
                using var runtimeConfig = CreateConfig();
                var runtimeEngine = new Engine(runtimeConfig);
                Module? runtimeModule;
                try
                {
                    runtimeModule = Module.Deserialize(runtimeEngine, module.Name, module.Serialize());
                }
                catch (Exception ex) when (ex is WasmtimeException or EntryPointNotFoundException)
                {
                    runtimeEngine.Dispose();
                    runtimeModule = null;
                    enableJit = false;
                    report($"kwemu JIT could not isolate generated code from the cache. Using the interpreter. {ex.Message}");
                }
                catch
                {
                    runtimeEngine.Dispose();
                    throw;
                }
                if (runtimeModule is not null)
                {
                    Module cachedModule = module;
                    Engine cachedEngine = engine;
                    // The outer handler owns the new pair while the old pair is being released.
                    module = runtimeModule;
                    engine = runtimeEngine;
                    Release(cachedModule, cachedEngine);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new CompiledKernel(engine, module, enableJit);
        }
        catch
        {
            Release(module, engine);
            throw;
        }
    }

    private static void Release(Module? module, Engine engine)
    {
        try
        {
            module?.Dispose();
        }
        finally
        {
            engine.Dispose();
        }
    }

    private static Config CreateConfig() =>
        new Config()
            .WithMultiMemory(true)
            .WithTailCalls(true)
            .WithEpochInterruption(true);

    internal sealed class CompiledKernel(Engine engine, Module module, bool enableJit) : IDisposable
    {
        public Engine Engine { get; } = engine;
        public Module Module { get; } = module;
        public bool EnableJit { get; } = enableJit;

        public void Dispose() => Release(Module, Engine);
    }

    private static Module LoadKernel(Engine engine, string path, byte[]? wasm, Action<string> report)
    {
        report("Loading the WebAssembly kernel with Wasmtime.");
        var elapsed = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var progress = ReportKernelLoadAsync(timer, elapsed, report);
        Module? module = null;
        try
        {
            try
            {
                module = wasm is null ? Module.FromFile(engine, path)
                    : Module.FromBytes(engine, Path.GetFileNameWithoutExtension(path), wasm);
            }
            finally
            {
                timer.Dispose();
                progress.GetAwaiter().GetResult();
            }
            report(FormattableString.Invariant($"Kernel loaded in {elapsed.Elapsed.TotalSeconds:F3} s."));
            return module;
        }
        catch
        {
            module?.Dispose();
            throw;
        }
    }

    private static async Task ReportKernelLoadAsync(PeriodicTimer timer, Stopwatch elapsed, Action<string> report)
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            report(FormattableString.Invariant($"Kernel loading in progress ({elapsed.Elapsed.TotalSeconds:F0} s elapsed)."));
        }
    }

    public static void Run(CompiledKernel kernel, string bootDirectory, string bootArguments,
        KernelScheduler scheduler, IReadOnlyDictionary<string, DirectoryExport> exports, bool inheritInput,
        Stream? console, GuestControl? control, Action<string> report, CancellationToken cancellationToken,
        Func<IDisposable>? openTerminal = null, bool enableNetwork = false, RootfsImage? rootfs = null)
    {
        using var archiveBoot = rootfs?.Archive is { } archive
            ? MountBoot.Create(bootDirectory, archive.CreateBootScript(inheritInput, rootfs.IsOci), rootfs.IsOci) : null;
        report("Initializing guest memory and devices.");
        var engine = kernel.Engine;
        using var linker = new Linker(engine);
        using var store = new Store(engine);
        var wasi = new WasiConfiguration()
            .WithArgs("vmlinux", archiveBoot is null ? bootArguments : MountBoot.BootArgs)
            .WithPreopenedDirectory(archiveBoot?.DirectoryPath ?? bootDirectory, "/", mutable: false);
        if (console is not null)
        {
            wasi.WithStandardOutputCallback(console.Write).WithStandardErrorCallback(console.Write);
        }
        else if (control is null || inheritInput)
        {
            wasi.WithInheritedStandardOutput().WithInheritedStandardError();
        }
        if (inheritInput)
        {
            wasi.WithInheritedStandardInput();
        }

        store.SetWasiConfiguration(wasi);
        linker.DefineWasi();
        int guestMemoryMiB = rootfs is null ? 128 : rootfs.Archive?.MemoryMiB ?? 512;
        int guestMemoryPages = guestMemoryMiB * 16;
        var guestMemory = new Memory(store, guestMemoryPages, guestMemoryPages);
        using var disk = rootfs is null ? null : new GuestDisk(rootfs);
        using var vsock = exports.Count > 0 || control is not null ? new GuestVsock(guestMemory, exports, control) : null;
        if (enableNetwork) report("Starting the kwnet bridge.");
        using var network = enableNetwork
            ? GuestNetwork.Start(guestMemory, control is null ? null : control.Wake, cancellationToken)
            : null;
        linker.Define("env", "memory", guestMemory);
        if (control is not null && !inheritInput)
        {
            control.Define(linker, guestMemory, vsock!, network);
        }
        else if (network is not null || control is not null)
        {
            HostConsolePoll.Define(engine, store, linker, guestMemory, vsock, network);
        }
        using var jit = kernel.EnableJit ? new KwemuJit(engine, store, guestMemory, cancellationToken) : null;
        DefineKernelImports(linker, kernel.Module, scheduler, guestMemory, vsock, network, disk, jit,
            cancellationToken);

        store.SetEpochDeadline(1);
        using var interrupt = cancellationToken.Register(engine.IncrementEpoch);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instance = linker.Instantiate(store, kernel.Module);
            if (jit is not null)
            {
                report(jit.Bind(instance) ? "kwemu JIT enabled for this session."
                    : "kwemu JIT could not bind the kernel table. Using the interpreter.");
            }
            vsock?.Bind(instance);
            network?.Bind(instance);
            report("Starting Linux.");
            using var terminal = openTerminal?.Invoke();
            scheduler.Run(instance);
        }
        catch (WasmtimeException ex) when (IsCancellationInterrupt(ex, cancellationToken))
        {
            throw new OperationCanceledException("The Linux guest was stopped.", ex, cancellationToken);
        }
        finally
        {
            jit?.Report(report);
        }
    }

    internal static bool IsCancellationInterrupt(WasmtimeException exception, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested &&
        (exception is TrapException { Type: TrapCode.Interrupt } ||
         exception.InnerException is OperationCanceledException { InnerException: TrapException { Type: TrapCode.Interrupt } } stopped &&
         stopped.CancellationToken == cancellationToken);

    private static void DefineKernelImports(Linker linker, Module module, KernelScheduler scheduler, Memory guestMemory,
        GuestVsock? mount, GuestNetwork? network, GuestDisk? disk, KwemuJit? jit, CancellationToken cancellationToken)
    {
        const string ns = "unkernel";
        const int NoDevice = -19;
        scheduler.Define(linker, ns, cancellationToken);
        linker.DefineFunction(ns, "wasm_snapshot_point", (int _, long _, long _, long _) => -16);
        linker.DefineFunction(ns, "wasm_dump_stacktrace", (long buffer, long capacity) =>
        {
            if (capacity > 0)
            {
                guestMemory.WriteByte(buffer, 0);
            }
        });
        linker.DefineFunction(ns, "wasm_driver_console_size", () => 0);
        linker.DefineFunction(ns, "wasm_driver_virtio_init", (int _) => 0);
        GuestDisk.Define(linker, ns, guestMemory, disk);
        if (jit is null) linker.DefineFunction(ns, "kw_host_jit_caps", () => 0);
        else jit.Define(linker);
        mount?.Define(linker, ns);
        network?.Define(linker, ns);
        foreach (FunctionImport import in module.Imports.OfType<FunctionImport>())
        {
            if (import.ModuleName != ns ||
                (mount is not null && import.Name.StartsWith(GuestVsock.ImportPrefix, StringComparison.Ordinal)) ||
                (network is not null && import.Name.StartsWith(GuestNetwork.ImportPrefix, StringComparison.Ordinal)) ||
                (jit is not null && import.Name is "kw_host_jit_compile" or "kw_host_jit_free") || import.Name is
                "wasm_switch_to" or "wasm_snapshot_point" or "wasm_dump_stacktrace" or
                "wasm_driver_console_size" or "wasm_driver_virtio_init" or "wasm_driver_block_info" or
                "wasm_driver_block_submit" or "wasm_driver_block_reap" or "kw_host_jit_caps")
            {
                continue;
            }
            linker.DefineFunction(ns, import.Name, (_, _, results) =>
            {
                if (import.Name.StartsWith("wasm_driver_", StringComparison.Ordinal) &&
                    import.Name.EndsWith("_init", StringComparison.Ordinal) && results.Length == 1)
                {
                    results[0] = import.Results[0] switch
                    {
                        ValueKind.Int32 => (ValueBox)NoDevice,
                        ValueKind.Int64 => (ValueBox)(long)NoDevice,
                        _ => throw new InvalidOperationException($"Unexpected device probe signature for {import.Name}.")
                    };
                    return;
                }
                throw new InvalidOperationException($"Kernel invoked an unsupported import {ns}.{import.Name}.");
            }, import.Parameters, import.Results);
        }
    }
}
