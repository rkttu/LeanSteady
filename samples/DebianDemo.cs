#!/usr/bin/env -S dotnet --
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property UseRootfsCatalog=true
#:project ../src/LeanSteady.Sdk/LeanSteady.Sdk.csproj

using System.Text;
using LeanSteady.Sdk;

if (await RootfsCatalog.TryDownloadAsync("debian", args))
    return;

string artifacts = args.Length > 0 ? args[0] : ".artifacts";
string? image = args.Length > 1 ? args[1] : null;
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
using var console = Console.OpenStandardError();
await using var kernel = await LeanSteadyKernel.CompileAsync(artifacts, Console.Error.WriteLine, timeout.Token);
await using var linux = await kernel.BootRootfsAsync(image, console: console, cancellationToken: timeout.Token);

using var release = new MemoryStream();
await linux.ReadFileAsync("/etc/os-release", release, timeout.Token);
Console.Write(Encoding.UTF8.GetString(release.ToArray()));

using var output = Console.OpenStandardOutput();
using var input = new MemoryStream("Debian pipe round trip\n"u8.ToArray());
int exit = await linux.RunAsync("/bin/sh", ["-ec", ". /etc/os-release; test \"$ID\" = debian; uname -m; dpkg --print-architecture; cat"],
    standardInput: input, standardOutput: output, standardError: console, cancellationToken: timeout.Token);
if (exit != 0) throw new InvalidOperationException($"Debian command failed (exit {exit}).");
