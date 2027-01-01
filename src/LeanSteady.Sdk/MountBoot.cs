using System.Text;

internal sealed class MountBoot(string directory) : IDisposable
{
    public const string InitScript = "wasmtime-mount-init";
    public const string OciLauncher = "wasmtime-oci-exec";
    public const string BootArgs = "console=hvc0 rdinit=/" + InitScript;
    public string DirectoryPath { get; } = directory;

    public static MountBoot Create(string baseBootDirectory, string script, bool includeOciLauncher = false)
    {
        var boot = new MountBoot(Directory.CreateTempSubdirectory("leansteady-boot-").FullName);
        try
        {
            using var initrd = File.Create(Path.Combine(boot.DirectoryPath, "initrd"));
            using (var source = File.OpenRead(Path.Combine(baseBootDirectory, "initrd")))
            {
                source.CopyTo(initrd);
            }

            // Linux accepts concatenated newc archives. Add the script only to this session's initramfs.
            WriteEntry(initrd, InitScript, 0x81ed, Encoding.UTF8.GetBytes("#!/bin/sh\n" + script.ReplaceLineEndings("\n") + "\n"));
            if (includeOciLauncher)
            {
                using var launcher = typeof(MountBoot).Assembly.GetManifestResourceStream("LeanSteady.Sdk.OciLauncher.arm64")
                    ?? throw new InvalidOperationException("The SDK is missing its ARM64 launcher.");
                using var contents = new MemoryStream();
                launcher.CopyTo(contents);
                WriteEntry(initrd, OciLauncher, 0x81ed, contents.GetBuffer().AsSpan(0, (int)contents.Length));
            }
            WriteEntry(initrd, "TRAILER!!!", 0, []);
            return boot;
        }
        catch
        {
            boot.Dispose();
            throw;
        }
    }

    private static void WriteEntry(Stream archive, string name, int mode, ReadOnlySpan<byte> data)
    {
        Pad(archive);
        uint[] fields = [1, (uint)mode, 0, 0, 1, 0, (uint)data.Length, 0, 0, 0, 0, (uint)name.Length + 1, 0];
        string header = "070701" + string.Concat(fields.Select(field => field.ToString("X8")));
        archive.Write(Encoding.ASCII.GetBytes(header));
        archive.Write(Encoding.ASCII.GetBytes(name));
        archive.WriteByte(0);
        Pad(archive);
        archive.Write(data);
        Pad(archive);
    }

    private static void Pad(Stream archive)
    {
        while (archive.Position % 4 != 0)
        {
            archive.WriteByte(0);
        }
    }

    public void Dispose()
    {
        File.Delete(Path.Combine(DirectoryPath, "initrd"));
        Directory.Delete(DirectoryPath);
    }
}
