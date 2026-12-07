using System.ComponentModel;
using Unkernel.Sdk;
using Wasmtime;

const string GuestScript = "set -e; /bin/mount -t proc proc /proc; test -r /proc/version; " +
    "/bin/uname -sr; /bin/uname -m; /bin/sleep 0.02 & wait $!; " +
    "echo WASMTIME_UNKERNEL_OK; exec /bin/poweroff -f";
const string ShellSetup = "set -e; /bin/mount -t proc proc /proc; /bin/mount -t devtmpfs devtmpfs /dev; " +
    "export TERM=xterm; test -c /dev/hvc0; ";
const string ShellScript = "/bin/setsid -c /bin/sh -i </dev/hvc0 >/dev/hvc0 2>&1 || :; exec /bin/poweroff -f";
const string Usage = """
    Usage: dotnet run -c Release -- [--interactive [--mount host-directory [--at guest-directory] [--read-only]]...] [artifact-directory]
           dotnet run -c Release -- --prepare artifact-directory [bundle.zip]
    """;

if (args is ["--help"])
{
    Console.WriteLine(Usage);
    return 0;
}

if (args.Length > 0 && args[0] == "--prepare")
{
    if (args.Length is < 2 or > 3)
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }

    try
    {
        await UnkernelBundle.BuildAsync(args[1], args.Length == 3 ? args[2] : null, Console.WriteLine);
        return 0;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or
        InvalidOperationException or Win32Exception or UnauthorizedAccessException or ArgumentException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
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
string kernelPath = KernelBoot.KernelPath(artifactDir);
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
    using var engine = KernelBoot.CreateEngine(artifactDir, mountOptions, WriteBootStatus);
    using var module = KernelBoot.LoadKernel(engine, kernelPath, WriteBootStatus);
    using var timeout = interactive ? new CancellationTokenSource() : new CancellationTokenSource(TimeSpan.FromSeconds(30));
    KernelBoot.Run(engine, module, mountBoot?.DirectoryPath ?? bootDir, bootArgs, scheduler,
        exports, interactive, console: null, control: null, WriteBootStatus, timeout.Token,
        interactive ? HostTerminal.Open : null);
    return 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("The guest timed out.");
    return 124;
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

static void WriteBootStatus(string message)
{
    Console.Error.WriteLine($"[host] {message}");
    Console.Error.Flush();
}
