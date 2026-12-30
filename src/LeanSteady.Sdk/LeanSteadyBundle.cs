using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace LeanSteady.Sdk;

/// <summary>Prepares the portable Wasm kernel and initramfs used by the SDK.</summary>
public static class LeanSteadyBundle
{
    internal const string Release = "v0.3.0-261202-b033dc7";
    private const string Revision = "b033dc7b5026b31c3eb8491ccb36559e5f2fc306";
    private const string UpstreamKernel = "unkernel-up.wasm";
    private const string KernelHash = "99e7672c4a0e9f8682cccc1b8867577b08c77b550d63d4e2866ad32021e8082a";
    private const string BinaryenVersion = "132.0.0";
    private const string BinaryenHash = "e14b20ef212fc0edc532ca373a8bfaaa438e1d2a1dd4812ff9ba0a921efb91396333e78d068baa0936ea5acc06cdb1bebc334efdbfefd82e207c48755a007d2e";
    private const string ExtractInitramfs = """
        const fs = require('node:fs');
        const kernel = new WebAssembly.Module(fs.readFileSync(process.argv[1]));
        const [initrd] = WebAssembly.Module.customSections(kernel, 'unkernel.initrd');
        if (!initrd?.byteLength) throw new Error('Missing bundled initramfs');
        fs.writeFileSync(process.argv[2], Buffer.from(initrd));
        """;

    private static readonly HttpClient Http = new();

    /// <summary>Downloads the pinned release and prepares an artifact directory for <see cref="LeanSteadyKernel"/>.</summary>
    /// <param name="artifactDirectory">Directory for the prepared kernel and boot/initrd.</param>
    /// <param name="archivePath">Optional path for a release ZIP and an accompanying .sha256 file.</param>
    /// <param name="report">Receives build progress messages.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <remarks>Requires Node.js 24 or later on PATH and access to the upstream release and Binaryen package.</remarks>
    public static Task BuildAsync(string artifactDirectory, string? archivePath = null,
        Action<string>? report = null, CancellationToken cancellationToken = default)
        => BuildCoreAsync(artifactDirectory, archivePath, Release, KernelHash, report, cancellationToken);

    /// <summary>Prepares an artifact directory from a specific official single-CPU unkernel release asset.</summary>
    /// <remarks>The caller supplies the release's SHA-256. Release ZIP creation uses the default build overload.</remarks>
    public static Task BuildFromReleaseAsync(string artifactDirectory, string release, string kernelSha256,
        Action<string>? report = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(kernelSha256);
        if (kernelSha256.Length != 64 || !kernelSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("Provide a SHA-256 digest in hexadecimal.", nameof(kernelSha256));

        return BuildCoreAsync(artifactDirectory, null, release, kernelSha256.ToLowerInvariant(), report, cancellationToken);
    }

    private static async Task BuildCoreAsync(string artifactDirectory, string? archivePath, string release,
        string kernelSha256, Action<string>? report, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(artifactDirectory);
        artifactDirectory = Path.GetFullPath(artifactDirectory);
        if (archivePath is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(archivePath);
            archivePath = Path.GetFullPath(archivePath);
            if (!Path.GetExtension(archivePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The bundle archive path must end in .zip.", nameof(archivePath));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        string nodeVersion = (await RunNodeAsync(["--version"], cancellationToken).ConfigureAwait(false)).Trim();
        if (!nodeVersion.StartsWith('v') || !Version.TryParse(nodeVersion[1..].Split('-', 2)[0], out var version) || version.Major < 24)
            throw new IOException($"Kernel preparation requires Node.js 24 or later on PATH. node --version returned '{nodeVersion}'.");

        Directory.CreateDirectory(artifactDirectory);
        using var buildLock = new FileStream(Path.Combine(artifactDirectory, ".prepare.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var stage = Directory.CreateTempSubdirectory("leansteady-build-");
        try
        {
            string source = Path.Combine(stage.FullName, UpstreamKernel);
            string toolchain = Path.Combine(stage.FullName, "binaryen.tgz");
            string kernelUrl = $"https://github.com/pithings/unkernel/releases/download/{Uri.EscapeDataString(release)}/{UpstreamKernel}";
            report?.Invoke($"Downloading unkernel {release} and Binaryen {BinaryenVersion}.");
            await Task.WhenAll(
                DownloadAsync(kernelUrl, source, kernelSha256, cancellationToken),
                DownloadAsync($"https://registry.npmjs.org/binaryen/-/binaryen-{BinaryenVersion}.tgz",
                    toolchain, BinaryenHash, cancellationToken, sha512: true)).ConfigureAwait(false);

            using (var toolFile = File.OpenRead(toolchain))
            using (var gzip = new GZipStream(toolFile, CompressionMode.Decompress))
            {
                await TarFile.ExtractToDirectoryAsync(gzip, stage.FullName, overwriteFiles: false, cancellationToken)
                    .ConfigureAwait(false);
            }
            string tools = Path.Combine(stage.FullName, "package", "bin");
            string wat = Path.Combine(stage.FullName, "asyncify-memory.wat");
            using (var resource = typeof(LeanSteadyBundle).Assembly.GetManifestResourceStream("LeanSteady.Sdk.AsyncifyMemory.wat")!)
            using (var watFile = File.Create(wat))
            {
                await resource.CopyToAsync(watFile, cancellationToken).ConfigureAwait(false);
            }

            string initrd = Path.Combine(stage.FullName, "initrd");
            string memory = Path.Combine(stage.FullName, "asyncify-memory.wasm");
            string merged = Path.Combine(stage.FullName, "merged.wasm");
            string kernel = KernelBoot.KernelPath(stage.FullName);
            report?.Invoke("Extracting the initramfs and instrumenting the kernel with Binaryen.");
            await RunNodeAsync(["-e", ExtractInitramfs, source, initrd], cancellationToken).ConfigureAwait(false);
            await RunNodeAsync([Path.Combine(tools, "wasm-as"), wat, "--enable-multimemory", "-o", memory],
                cancellationToken).ConfigureAwait(false);
            await RunNodeAsync([Path.Combine(tools, "wasm-merge"), source, "kernel", memory, "adapter",
                "--enable-multimemory", "-o", merged], cancellationToken).ConfigureAwait(false);
            await RunNodeAsync([Path.Combine(tools, "wasm-opt"), merged, "--enable-multimemory", "--asyncify",
                "--pass-arg=asyncify-imports@unkernel.wasm_switch_to", "--pass-arg=asyncify-memory@poc_asyncify_memory",
                "-o", kernel], cancellationToken).ConfigureAwait(false);

            if (archivePath is not null)
            {
                report?.Invoke("Creating the release bundle and SHA-256 checksum.");
                await WriteArchiveAsync(archivePath, stage.FullName, kernel, initrd, wat, cancellationToken).ConfigureAwait(false);
            }

            string bootDirectory = Path.Combine(artifactDirectory, "boot");
            Directory.CreateDirectory(bootDirectory);
            PublishFile(source, Path.Combine(artifactDirectory, UpstreamKernel));
            PublishFile(initrd, Path.Combine(bootDirectory, "initrd"));
            PublishFile(kernel, KernelBoot.KernelPath(artifactDirectory));
            report?.Invoke($"Prepared unkernel {release} in {artifactDirectory}.");
        }
        finally
        {
            stage.Delete(recursive: true);
        }
    }

    private static async Task WriteArchiveAsync(string archivePath, string stage, string kernel, string initrd, string adapterSource,
        CancellationToken cancellationToken)
    {
        string license = Path.Combine(stage, "LICENSE");
        string notices = Path.Combine(stage, "THIRD-PARTY.md");
        string upstream = $"https://raw.githubusercontent.com/pithings/unkernel/{Revision}";
        await Task.WhenAll(
            DownloadAsync($"{upstream}/LICENSE", license,
                "231f7edcc7352d7734a96eef0b8030f77982678c516876fcb81e25b32d68564c", cancellationToken),
            DownloadAsync($"{upstream}/THIRD-PARTY.md", notices,
                "3aaf44e8680f98a5c37918f47397b3b68a5ba426b5ccce21a059b04f7cc1dab4", cancellationToken))
            .ConfigureAwait(false);
        string adapterLicense = Path.Combine(stage, "asyncify-memory-MIT.txt");
        using (var resource = typeof(LeanSteadyBundle).Assembly.GetManifestResourceStream("LeanSteady.Sdk.AsyncifyMemory.MIT.txt")!)
        using (var file = File.Create(adapterLicense))
        {
            await resource.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        }
        string sources = Path.Combine(stage, "SOURCES.txt");
        await File.WriteAllTextAsync(sources,
            $"unkernel {Release}\nhttps://github.com/pithings/unkernel/tree/{Revision}\n\n" +
            $"Input {UpstreamKernel}\nSHA-256 {KernelHash}\nBinaryen {BinaryenVersion} Asyncify\n" +
            "LeanSteady adapter source: sources/asyncify-memory.wat (MIT)\n" +
            "LeanSteady adapter license: licenses/asyncify-memory-MIT.txt\n" +
            "When redistributing, provide the complete corresponding source for the exact GPL-covered binaries, including the patches and build scripts.\n",
            cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        string temporary = archivePath + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                (string Path, string Name)[] contents =
                [
                    (kernel, Path.GetFileName(kernel)),
                    (initrd, "boot/initrd"),
                    (license, "LICENSE"),
                    (notices, "THIRD-PARTY.md"),
                    (sources, "SOURCES.txt"),
                    (adapterSource, "sources/asyncify-memory.wat"),
                    (adapterLicense, "licenses/asyncify-memory-MIT.txt")
                ];
                foreach (var (path, name) in contents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                    entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var source = File.OpenRead(path);
                    using var destination = entry.Open();
                    await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                }
            }
            string hash = await HashAsync(temporary, sha512: false, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(temporary + ".sha256", $"{hash}  {Path.GetFileName(archivePath)}\n",
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, archivePath, overwrite: true);
            File.Move(temporary + ".sha256", archivePath + ".sha256", overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(temporary + ".sha256");
        }
    }

    private static void PublishFile(string source, string destination)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(source, temporary);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static string ReleaseAsset(string fileName) =>
        $"https://github.com/pithings/unkernel/releases/download/{Release}/{fileName}";

    internal static async Task DownloadAsync(string url, string path, string expectedHash, CancellationToken cancellationToken,
        bool sha512 = false)
    {
        using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            using var file = File.Create(path);
            await response.Content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        }
        string actual = await HashAsync(path, sha512, cancellationToken).ConfigureAwait(false);
        if (!StringComparer.OrdinalIgnoreCase.Equals(expectedHash, actual))
        {
            throw new InvalidDataException($"Unexpected checksum for {url}. Expected {expectedHash}, got {actual}.");
        }
    }

    internal static async Task<string> HashAsync(string path, bool sha512, CancellationToken cancellationToken)
    {
        using var file = File.OpenRead(path);
        byte[] hash = sha512
            ? await SHA512.HashDataAsync(file, cancellationToken).ConfigureAwait(false)
            : await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task<string> RunNodeAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = StartNode(start);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            throw;
        }
        string output = await stdout.ConfigureAwait(false);
        string error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new IOException($"Node.js failed in {Path.GetFileName(arguments[0])} (exit {process.ExitCode}).\n{output}{error}");
        }
        return output;
    }

    private static Process StartNode(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new IOException("Could not start Node.js.");
        }
        catch (Win32Exception exception)
        {
            throw new IOException("Kernel preparation requires an executable Node.js 24 or later on PATH.", exception);
        }
    }
}
