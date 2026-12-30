using System.Formats.Tar;
using System.Reflection;
using System.Text.Json;
using LeanSteady.Sdk;

internal static class PostgresAssets
{
    public const string KernelRelease = "v0.3.0-261211-8c60aa6";
    private const string KernelSha = "00c447f7a6ff672b773d002b7e917982f436cf188a5a858f680d78798e084b69";
    private const string AlpineUrl = "https://dl-cdn.alpinelinux.org/alpine/v3.25/";
    private const string ApkDirectory = "main/aarch64/";
    private const string RootfsInputDirectory = "releases/aarch64/";
    private const string PreparedRootfs = "postgres-rootfs.tar";
    private const string RootfsManifest = "postgres-rootfs.json";
    private const string TemplateArchive = "postgres-template.tar";
    private const string TemplateManifest = "postgres-template.json";
    private const string KernelManifest = "kernel.json";
    private const string Recipe = "postgres18-alpine-offline-apk-v2";
    private static readonly Input Base = new("alpine-minirootfs-3.25.0-aarch64.tar.gz",
        "d5b86450b26f7c28fd3a9384615e5b7054d1fb16addcabd8444478598dfb7672");
    private static readonly string[] KernelFiles = ["unkernel-up.wasm", "unkernel-asyncify.wasm", "boot/initrd"];

    public static string Kernel(string path) => Path.Combine(path, KernelRelease);

    public static FileStream Lock(string path, bool prepare)
    {
        if (prepare) Directory.CreateDirectory(path);
        string file = Path.Combine(path, ".postgres-prepare.lock");
        if (!prepare && !File.Exists(file))
            throw new InvalidDataException($"Missing prepared PostgreSQL assets in '{path}'. Run Prepare.ps1 first.");
        return new FileStream(file, prepare ? FileMode.OpenOrCreate : FileMode.Open,
            prepare ? FileAccess.ReadWrite : FileAccess.Read, prepare ? FileShare.None : FileShare.Read);
    }

    public static async Task PrepareAsync(string path, CancellationToken token)
    {
        using var gate = Lock(path, true);
        await PrepareForGuestAsync(path, useTemplate: true, token);
    }

    // The caller holds the preparation lock for the cache it owns.
    public static async Task<(string Rootfs, string? Template)> PrepareForGuestAsync(string path, bool useTemplate,
        CancellationToken token)
    {
        Input[] inputs = await ReadPackageLockAsync(token);
        string imageRecipe = GetImageRecipe(inputs);
        string kernelRecipe = GetKernelRecipe();
        if (!await CheckAsync(Kernel(path), KernelManifest, kernelRecipe, KernelFiles, token))
        {
            await LeanSteadyBundle.BuildFromReleaseAsync(Kernel(path), KernelRelease, KernelSha, Console.WriteLine, token);
            await RecordAsync(Kernel(path), KernelManifest, kernelRecipe, KernelFiles, token);
        }
        if (await CheckAsync(path, RootfsManifest, imageRecipe, [PreparedRootfs], token))
        {
            Console.WriteLine($"Reused verified {PreparedRootfs}.");
        }
        else
        {
            using var http = new HttpClient();
            await Task.WhenAll(inputs.Select(input => DownloadAsync(http, path, ApkDirectory, input, token))
                .Append(DownloadAsync(http, path, RootfsInputDirectory, Base, token)));
            await PrepareImageAsync(path, inputs, token);
            await RecordAsync(path, RootfsManifest, imageRecipe, [PreparedRootfs], token);
            Console.WriteLine($"Prepared {Path.Combine(path, PreparedRootfs)}.");
        }
        if (useTemplate)
            await PrepareTemplateAsync(path, token);
        return (Path.Combine(path, PreparedRootfs), useTemplate ? Path.Combine(path, TemplateArchive) : null);
    }

    public static async Task<string> VerifyAsync(string path, CancellationToken token)
    {
        Input[] inputs = await ReadPackageLockAsync(token);
        if (!await CheckAsync(Kernel(path), KernelManifest, GetKernelRecipe(), KernelFiles, token) ||
            !await CheckAsync(path, RootfsManifest, GetImageRecipe(inputs), [PreparedRootfs], token))
            throw new InvalidDataException($"Missing or changed PostgreSQL assets in '{path}'. Run Prepare.ps1 again.");

        return Path.Combine(path, PreparedRootfs);
    }

    public static async Task<string> VerifyTemplateAsync(string path, CancellationToken token)
    {
        string recipe = await TemplateRecipeAsync(path, token);
        if (!await CheckAsync(path, TemplateManifest, recipe, [TemplateArchive], token))
            throw new InvalidDataException($"Missing or changed PostgreSQL cluster template in '{path}'. Run Prepare.ps1 again.");
        return Path.Combine(path, TemplateArchive);
    }

    private static async Task<string> TemplateRecipeAsync(string path, CancellationToken token)
    {
        var rootfs = await ArtifactFiles.ReadJsonAsync<Receipt>(Path.Combine(path, RootfsManifest), token);
        string hash = rootfs?.Files[PreparedRootfs] ?? throw new InvalidDataException("Missing rootfs digest.");
        return $"postgres18-c-utf8-clean-template-v1:{GetKernelRecipe()}:{hash}";
    }

    private static async Task PrepareTemplateAsync(string path, CancellationToken token)
    {
        string recipe = await TemplateRecipeAsync(path, token);
        if (await CheckAsync(path, TemplateManifest, recipe, [TemplateArchive], token))
        {
            Console.WriteLine($"Reused verified {TemplateArchive}.");
            return;
        }
        string tar = Path.Combine(path, Guid.NewGuid().ToString("N") + ".template.tar.tmp");
        try
        {
            await using var kernel = await LeanSteadyKernel.CompileAsync(Kernel(path), Console.WriteLine, token);
            await using var guest = await kernel.BootRootfsArchiveAsync(Path.Combine(path, PreparedRootfs), 512,
                startupTimeout: TimeSpan.FromMinutes(2), cancellationToken: token);
            using var stdout = Console.OpenStandardOutput();
            using var stderr = Console.OpenStandardError();
            await using (var archive = File.Create(tar))
                await PostgresCluster.CreateTemplateAsync(guest, archive, stdout, stderr, token);
            File.Move(tar, Path.Combine(path, TemplateArchive), overwrite: true);
            await RecordAsync(path, TemplateManifest, recipe, [TemplateArchive], token);
            Console.WriteLine($"Prepared a PostgreSQL cluster template without a SQL password in {path}.");
        }
        finally { File.Delete(tar); }
    }

    private static async Task PrepareImageAsync(string path, Input[] packages, CancellationToken token)
    {
        const string install = """
            set -eu
            test "$(uname -m)" = aarch64
            test "$(cat /proc/sys/kernel/randomize_va_space)" = 2
            # The PostgreSQL packaging trigger invokes apk separately.
            : > /etc/apk/repositories
            mkdir -m 700 /tmp/postgres-apks
            tar -xf - -C /tmp/postgres-apks
            /sbin/apk --no-network --repositories-file /dev/null add /tmp/postgres-apks/*.apk
            test "$(id -u postgres)" = 70
            /usr/libexec/postgresql18/postgres --version
            """;
        string bundle = Path.Combine(path, Guid.NewGuid().ToString("N") + ".apk.tar.tmp");
        string tar = Path.Combine(path, Guid.NewGuid().ToString("N") + ".rootfs.tar.tmp");
        try
        {
            await using (var output = File.Create(bundle))
            await using (var writer = new TarWriter(output))
            {
                foreach (Input package in packages)
                {
                    await using var archive = File.OpenRead(Path.Combine(path, package.File));
                    await writer.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, package.File)
                    {
                        DataStream = archive
                    }, token);
                }
            }

            await using var kernel = await LeanSteadyKernel.CompileAsync(Kernel(path), Console.WriteLine, token);
            await using var guest = await kernel.BootRootfsAsync(Path.Combine(path, Base.File),
                startupTimeout: TimeSpan.FromMinutes(2), cancellationToken: token);
            using var stdout = Console.OpenStandardOutput();
            using var stderr = Console.OpenStandardError();
            await using (var packageSource = File.OpenRead(bundle))
            {
                int installed = await guest.RunAsync("/bin/sh", ["-ec", install], packageSource, stdout, stderr,
                    cancellationToken: token);
                if (installed != 0) throw new InvalidDataException($"Offline APK installation failed (exit {installed}).");
            }

            // Export package state only. The next boot supplies devices, temporary mounts and the session data directory.
            await using (var image = File.Create(tar))
            {
                int exported = await guest.RunAsync("/bin/tar",
                    ["-C", "/", "-cf", "-", "bin", "etc", "home", "lib", "media", "mnt", "opt", "root",
                     "sbin", "srv", "usr", "var"], standardOutput: image, standardError: stderr, cancellationToken: token);
                if (exported != 0) throw new InvalidDataException($"PostgreSQL rootfs export failed (exit {exported}).");
            }
            File.Move(tar, Path.Combine(path, PreparedRootfs), overwrite: true);
        }
        finally
        {
            File.Delete(bundle);
            File.Delete(tar);
        }
    }

    private static string GetKernelRecipe() => $"leansteady-asyncify-binaryen-132-v1:{KernelRelease}:{KernelSha}";
    private static string GetImageRecipe(Input[] inputs) =>
        Recipe + ":" + Base.Sha256 + ":" + string.Join(':', inputs.Select(input => input.File + "=" + input.Sha256));

    private static async Task<Input[]> ReadPackageLockAsync(CancellationToken token)
    {
        await using var file = Assembly.GetExecutingAssembly().GetManifestResourceStream("PostgresAspire.Packages.json")
            ?? throw new InvalidOperationException("Missing embedded PostgreSQL APK lock.");
        return await JsonSerializer.DeserializeAsync<Input[]>(file,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, token)
            ?? throw new InvalidDataException("Empty PostgreSQL APK lock.");
    }

    private static async Task DownloadAsync(HttpClient http, string path, string prefix, Input input, CancellationToken token)
    {
        string destination = Path.Combine(path, input.File);
        if (await MatchesAsync(destination, input.Sha256, token)) return;
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var response = await http.GetAsync(AlpineUrl + prefix + input.File,
                HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using (var file = File.Create(temp))
                await response.Content.CopyToAsync(file, token);
            if (!await MatchesAsync(temp, input.Sha256, token))
                throw new InvalidDataException($"SHA-256 mismatch for {input.File}.");
            File.Move(temp, destination, overwrite: true);
            Console.WriteLine($"Verified official input {input.File}.");
        }
        finally { File.Delete(temp); }
    }

    private static async Task<bool> CheckAsync(string root, string name, string recipe, string[] files, CancellationToken token)
    {
        var receipt = await ArtifactFiles.ReadJsonAsync<Receipt>(Path.Combine(root, name), token);
        if (receipt?.Recipe != recipe || receipt.Files is null || receipt.Files.Count != files.Length) return false;
        foreach (string file in files)
        {
            if (!receipt.Files.TryGetValue(file, out string? hash) ||
                (file == "unkernel-up.wasm" && hash != KernelSha) ||
                !await MatchesAsync(Path.Combine(root, file), hash, token)) return false;
        }
        return true;
    }

    private static async Task RecordAsync(string root, string name, string recipe, string[] files, CancellationToken token)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in files)
            hashes.Add(file, await ArtifactFiles.HashAsync(Path.Combine(root, file), token));
        await ArtifactFiles.WriteJsonAsync(Path.Combine(root, name), new Receipt(recipe, hashes), token);
    }

    private static async Task<bool> MatchesAsync(string path, string? expected, CancellationToken token) =>
        File.Exists(path) && expected is not null && await ArtifactFiles.HashAsync(path, token) == expected;

    private sealed record Input(string File, string Sha256);
    private sealed record Receipt(string Recipe, Dictionary<string, string> Files);
}
