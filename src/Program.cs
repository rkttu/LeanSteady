using System.ComponentModel;
using System.Diagnostics;
using Wasmtime;

const string GuestScript = "set -e; /bin/mount -t proc proc /proc; test -r /proc/version; " +
    "/bin/uname -sr; /bin/uname -m; /bin/sleep 0.02 & wait $!; " +
    "echo WASMTIME_UNKERNEL_OK; exec /bin/poweroff -f";
const string ShellSetup = "set -e; /bin/mount -t proc proc /proc; /bin/mount -t devtmpfs devtmpfs /dev; " +
    "export TERM=xterm; test -c /dev/hvc0; ";
const string ShellScript = "/bin/setsid -c /bin/sh -i </dev/hvc0 >/dev/hvc0 2>&1 || :; exec /bin/poweroff -f";
const string Usage = "Usage: dotnet run -c Release -- [--interactive [--mount host-directory [--at guest-directory] [--read-only]]...] [artifact-directory]";

if (args is ["--help"])
{
    Console.WriteLine(Usage);
    return 0;
}

bool interactive = args.Length > 0 && args[0] == "--interactive";
string[] paths = interactive ? args[1..] : args;
List<MountOption> mountOptions = [];
if (interactive)
{
    try
    {
        mountOptions = MountOption.Parse(paths, out int used);
        paths = paths[used..];
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine(ex.Message);
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
if (paths.Length > 1 || (paths.Length == 1 && paths[0].StartsWith("--", StringComparison.Ordinal)))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

if (interactive && Console.IsInputRedirected)
{
    Console.Error.WriteLine("Interactive mode requires a terminal for standard input.");
    return 2;
}

string artifactDir = Path.GetFullPath(paths.Length == 1 ? paths[0] : ".artifacts");
string kernelPath = Path.Combine(artifactDir, "unkernel-asyncify.wasm");
string bootDir = Path.Combine(artifactDir, "boot");
if (!File.Exists(kernelPath) || !File.Exists(Path.Combine(bootDir, "initrd")))
{
    Console.Error.WriteLine("Run scripts/Prepare.ps1 to prepare the kernel and initramfs.");
    return 2;
}

var scheduler = new KernelScheduler();
try
{
    WriteBootStatus("Preparing the guest boot environment.");
    var exports = new Dictionary<string, DirectoryExport>(StringComparer.Ordinal);
    var mountCommands = new List<string>();
    // Parent paths precede child paths so a later parent mount cannot hide a child mount.
    foreach (var option in mountOptions.OrderBy(option => option.GuestPath, StringComparer.Ordinal))
    {
        string name = exports.Count == 0 ? "host" : FormattableString.Invariant($"host{exports.Count + 1}");
        exports.Add(name, new DirectoryExport(new HostDirectory(option.Source), option.ReadOnly));
        string guestPath = "'" + option.GuestPath.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        mountCommands.Add($"/usr/bin/kwbox 9p {name} {guestPath}{(option.ReadOnly ? " ro" : "")}; ");
    }
    string guestScript = interactive ? ShellSetup + string.Concat(mountCommands) + ShellScript : GuestScript;
    using var mountBoot = exports.Count == 0 ? null : MountBoot.Create(bootDir, guestScript);
    string bootArgs = mountBoot is null ? $"console=hvc0 rdinit=/bin/sh -- -c \"{guestScript}\"" : MountBoot.BootArgs;
    using var config = new Config()
        .WithMultiMemory(true)
        .WithTailCalls(true)
        .WithEpochInterruption(true);
    KernelCache.Configure(config, artifactDir, mountOptions, WriteBootStatus);
    using var engine = new Engine(config);
    var loadTime = Stopwatch.StartNew();
    using var module = LoadKernel(engine, kernelPath);
    WriteBootStatus(FormattableString.Invariant($"Kernel loaded in {loadTime.Elapsed.TotalSeconds:F3} s."));
    WriteBootStatus("Initializing guest memory and devices.");
    using var linker = new Linker(engine);
    using var store = new Store(engine);
    var wasi = new WasiConfiguration()
        .WithArgs("vmlinux", bootArgs)
        .WithInheritedStandardOutput()
        .WithInheritedStandardError()
        .WithPreopenedDirectory(mountBoot?.DirectoryPath ?? bootDir, "/", mutable: false);
    if (interactive)
    {
        wasi.WithInheritedStandardInput();
    }

    store.SetWasiConfiguration(wasi);
    linker.DefineWasi();
    const int GuestMemoryPages = 2048; // 128 MiB, separate from Asyncify memory.
    var guestMemory = new Memory(store, GuestMemoryPages, GuestMemoryPages);
    using var mount = exports.Count == 0 ? null : new MountVsock(guestMemory, exports);
    linker.Define("env", "memory", guestMemory);
    DefineKernelImports(linker, module, scheduler, guestMemory, mount);

    store.SetEpochDeadline(1);
    using var timeout = interactive ? new CancellationTokenSource() : new CancellationTokenSource(TimeSpan.FromSeconds(30));
    using var interrupt = timeout.Token.Register(engine.IncrementEpoch);
    try
    {
        var instance = linker.Instantiate(store, module);
        mount?.Bind(instance);
        WriteBootStatus("Starting Linux.");
        using var terminal = interactive ? HostTerminal.Open() : null;
        scheduler.Run(instance);
    }
    catch (TrapException ex) when (ex.Type == TrapCode.Interrupt && timeout.IsCancellationRequested)
    {
        Console.Error.WriteLine("The guest timed out.");
        return 124;
    }
}
catch (WasmtimeException ex) when (ex.ExitCode is int code)
{
    Console.Error.WriteLine($"[host] Guest exit {code}, {scheduler.Switches} task switches, {scheduler.Resumes} resumed stacks.");
    return code;
}
catch (Exception ex) when (ex is WasmtimeException or IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

return 1;

static Module LoadKernel(Engine engine, string path)
{
    WriteBootStatus("Loading the WebAssembly kernel with Wasmtime.");
    var elapsed = Stopwatch.StartNew();
    var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
    var progress = ReportKernelLoadAsync(timer, elapsed);
    try
    {
        return Module.FromFile(engine, path);
    }
    finally
    {
        timer.Dispose();
        progress.GetAwaiter().GetResult();
    }
}

static async Task ReportKernelLoadAsync(PeriodicTimer timer, Stopwatch elapsed)
{
    while (await timer.WaitForNextTickAsync())
    {
        WriteBootStatus(FormattableString.Invariant($"Kernel loading in progress ({elapsed.Elapsed.TotalSeconds:F0} s elapsed)."));
    }
}

static void WriteBootStatus(string message)
{
    Console.Error.WriteLine($"[host] {message}");
    Console.Error.Flush();
}

static void DefineKernelImports(Linker linker, Module module, KernelScheduler scheduler, Memory guestMemory, MountVsock? mount)
{
    const string ns = "unkernel";
    const int NoDevice = -19;
    linker.DefineFunction<long, long, int, int, long>(ns, "wasm_switch_to", scheduler.Switch);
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
    linker.DefineFunction(ns, "wasm_driver_block_info", (int _, long _) => NoDevice);
    linker.DefineFunction(ns, "wasm_driver_block_reap", () => 0L);
    linker.DefineFunction(ns, "kw_host_jit_caps", () => 0);
    mount?.Define(linker, ns);

    foreach (FunctionImport import in module.Imports.OfType<FunctionImport>())
    {
        if (import.ModuleName != ns || (mount is not null && import.Name.StartsWith(MountVsock.ImportPrefix, StringComparison.Ordinal)) || import.Name is
            "wasm_switch_to" or "wasm_snapshot_point" or "wasm_dump_stacktrace" or
            "wasm_driver_console_size" or "wasm_driver_virtio_init" or "wasm_driver_block_info" or
            "wasm_driver_block_reap" or "kw_host_jit_caps")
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
