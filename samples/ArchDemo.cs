#!/usr/bin/env -S dotnet --
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property UseRootfsCatalog=true
#:project ../src/LeanSteady.Sdk/LeanSteady.Sdk.csproj

using System.Text;
using LeanSteady.Sdk;

if (await RootfsCatalog.TryDownloadAsync("arch", args))
    return 0;

if (args is not [var artifacts, var imagePath])
{
    Console.Error.WriteLine("Usage: ArchDemo.cs <artifact-directory> <rootfs-path|--download>");
    return 2;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
using var console = Console.OpenStandardError();
await using var kernel = await LeanSteadyKernel.CompileAsync(artifacts, Console.Error.WriteLine, timeout.Token);
await using var linux = await kernel.BootRootfsAsync(imagePath, console: console, cancellationToken: timeout.Token);

using var release = new MemoryStream();
await linux.ReadFileAsync("/etc/os-release", release, timeout.Token);
Console.Write(Encoding.UTF8.GetString(release.ToArray()));

using var output = Console.OpenStandardOutput();
using var input = new MemoryStream("Arch Linux ARM pipe round trip\n"u8.ToArray());
const string command = ". /etc/os-release; case \"$ID\" in arch|archarm) : ;; *) false ;; esac; uname -m; cat";
return await linux.RunAsync("/bin/sh", ["-ec", command],
    standardInput: input, standardOutput: output, standardError: console, cancellationToken: timeout.Token);
