# Hosting unkernel in .NET with Wasmtime

[한국어](README.ko.md)

The `Unkernel.Sdk` library and `Unkernel.Host` CLI boot unkernel `v0.3.0-261202-b033dc7`, the latest stable GitHub release verified on December 7, 2026. They use .NET 10 and Wasmtime 50.0.1 to run Linux and AArch64 BusyBox from the release's bundled initramfs. [unkernel release](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7), [Wasmtime NuGet package](https://www.nuget.org/packages/Wasmtime/50.0.1)

## Linux sessions from a .NET application

Run `pwsh -NoProfile -File scripts/Prepare.ps1` and reference `sdk/Unkernel.Sdk/Unkernel.Sdk.csproj` from a .NET 10 project. To build a local NuGet package, run `dotnet pack sdk/Unkernel.Sdk -c Release`. The example compiles the kernel, boots Linux, writes a guest file and pipes it through a Linux command. [unkernel program and pipe API](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/2.programs.md)

```csharp
using Unkernel.Sdk;

await using var kernel = await UnkernelKernel.CompileAsync(".artifacts", Console.Error.WriteLine);
await using var linux = await kernel.BootAsync(console: Console.OpenStandardError());

using var input = new MemoryStream("Hello from .NET\n"u8.ToArray());
await linux.WriteFileAsync("/tmp/input.txt", input);

using var file = new MemoryStream();
await linux.ReadFileAsync("/tmp/input.txt", file);
file.Position = 0;

int exitCode = await linux.RunAsync("/bin/cat",
    standardInput: file,
    standardOutput: Console.OpenStandardOutput(),
    standardError: Console.OpenStandardError());
```

`BootAsync` completes when the guest can execute commands. It supports a startup timeout and an optional Linux console stream for live boot output. `RunAsync` takes a program and argument list. It streams binary stdin, stdout and stderr concurrently over vsock and returns the Linux exit code. Pass a shell explicitly for shell syntax. The caller owns the streams. File operations use absolute guest paths and the session runs one command at a time. Each new boot starts with a fresh initramfs filesystem. [unkernel kwtty protocol](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/src/kwtty.c)

## Portable boot files and host-native compilation

Distribute the prepared `unkernel-asyncify.wasm` and `boot/initrd` together. The same files and API work with Wasmtime's x64 or ARM64 native library for the host OS. The guest userspace remains AArch64. `CompileAsync` can run before the first boot, including in a separate warmup process. It stores native code in the artifact directory's Wasmtime cache when available. Each host target needs a compatible cache entry for its OS, CPU and Wasmtime configuration. Within one process, a compiled kernel supports one running session at a time and can boot again after disposal of that session. [Wasmtime precompilation](https://docs.wasmtime.dev/examples-pre-compiling-wasm.html), [Wasmtime NuGet package](https://www.nuget.org/packages/Wasmtime/50.0.1)

## Verified kernel bundles in GitHub Releases

The `Kernel bundle` workflow runs on `v*` tags and supports manual runs from the Actions tab. It builds `unkernel-kernel.zip` once. Windows x64 and Linux x64 each download that ZIP, check its SHA-256 and run the CLI and SDK verification against the extracted files. After both jobs pass, a tag run attaches the ZIP and checksum to the tag's release. It creates a draft if the release does not exist. Manual branch runs leave the bundle in the workflow artifacts for inspection. Review the kernel and initramfs license notices and source availability before publishing a draft. The ZIP includes the upstream notices and source revision. [Workflow](.github/workflows/kernel-bundle.yml), [GitHub release management](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository), [Upstream notices](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/THIRD-PARTY.md)

Local verification checked the SHA-256 of the same ZIP and ran `Verify.ps1 -SkipPrepare` against its files on Windows x64 and WSL Ubuntu x64. A separate .NET app restored the local NuGet package and generated a ZIP and checksum through `UnkernelBundle.BuildAsync`. The workflow passed `actionlint`. Tests with a mocked GitHub CLI covered draft creation, matching assets on a rerun, resuming a partial upload and preserving existing assets when their contents differ. The GitHub-hosted workflow and release attachment remain unverified because the local repository has no GitHub remote. [Verification script](scripts/Verify.ps1)

## Manual bundle builds through the SDK

With Node.js 24 or later on PATH, a .NET application can use the workflow's build API to prepare the boot files and optionally create a release ZIP and checksum. The following call writes the prepared files to `.artifacts` and the distribution files to `.artifacts/release/`. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

```csharp
using Unkernel.Sdk;

await UnkernelBundle.BuildAsync(".artifacts",
    archivePath: ".artifacts/release/unkernel-kernel.zip",
    report: Console.WriteLine);
```

From PowerShell, `pwsh -NoProfile -File scripts/Prepare.ps1 -BundlePath .artifacts/release/unkernel-kernel.zip` invokes the same API. Omitting `-BundlePath` prepares the boot files in the output directory. After extracting an existing bundle, run `pwsh -NoProfile -File scripts/Verify.ps1 -SkipPrepare -OutputDirectory <extracted-directory>` to verify those files. [Preparation script](scripts/Prepare.ps1), [Verification script](scripts/Verify.ps1)

## Reproducing verification from a fresh checkout

Install the .NET 10 SDK, PowerShell 7.2 or later, and Node.js 24 or later with npm. Linux and WSL also use `script` from util-linux and `stty` from GNU Coreutils. From the repository root, run the verification script. [unkernel SDK requirements](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/0.index.md), [util-linux `script`](https://man7.org/linux/man-pages/man1/script.1.html)

```powershell
pwsh -NoProfile -File scripts/Verify.ps1
```

`Verify.ps1` prepares the kernel, restores the locked NuGet dependencies and builds the CLI and SDK sample. It checks unattended boot, four BusyBox mounts and the SDK's guest file transfers, live command pipes, cancellation and repeat boots. The script returns a nonzero exit code on failure and writes `boot.log`, `mounts.log` and `sdk.log` under `.artifacts/verification/`. On Windows it installs the locked `node-pty` package there for the terminal test. Use `-OutputDirectory` to select a different directory for all generated files. With prepared artifacts, run the SDK sample by itself with `dotnet run -c Release --project samples/SdkDemo`. [node-pty](https://github.com/microsoft/node-pty)

`Prepare.ps1` calls the SDK to check the official `unkernel-up.wasm` SHA-256 and the Binaryen 132.0.0 package SHA-512. The SDK extracts the initramfs and instruments the kernel to produce `.artifacts/unkernel-asyncify.wasm` by default. For an unattended boot check by itself, use `scripts/Test.ps1` after preparation. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132), [Wasmtime .NET embedding](https://github.com/bytecodealliance/wasmtime-dotnet/tree/v50.0.1)

## Interactive BusyBox shell

From a terminal, start the host in interactive mode with the following command. On Unix hosts, the host uses `stty` to set and restore terminal attributes.

```powershell
dotnet run -c Release -- --interactive
```

At the BusyBox `~ #` prompt, enter commands such as `uname -m` or `ls /`. `Ctrl+C` interrupts the guest's foreground command. Enter `exit` or press `Ctrl+D` on an empty prompt to power off the guest and return to the host terminal. Interactive mode runs until guest shutdown.

The host prints preparation, kernel loading and device initialization as they happen. During a long kernel load it reports elapsed time every three seconds. After `[host] Starting Linux.`, the guest writes its own kernel messages to the terminal through WASI. `Test.ps1` also prints the boot output as it arrives.

Wasmtime stores compiled code under `wasmtime-cache/` in the artifact directory (by default, `.artifacts/wasmtime-cache/`). An empty or incompatible cache triggers compilation. A compatible cache entry speeds up the next run. The `Kernel loaded in` message reports the time for that step. If the cache directory is unavailable or overlaps a writable guest mount, the host boots with fresh compilation. [Wasmtime cache configuration](https://docs.wasmtime.dev/cli-cache.html)

## Host directory mounts and read-only access

Repeat `--mount` once per existing host directory. In the following example BusyBox can read from `/work/input` and write to `/work/output`. Each `--at` and `--read-only` applies to the mount it follows.

```powershell
dotnet run -c Release -- --interactive --mount ./samples --at /work/input --read-only --mount ./out --at /work/output
```

`--at` defaults to `/mnt/host`. Use a distinct absolute Linux path for each mount. Quote a host or guest path that contains spaces. For nested guest paths, the host mounts the parent first. The mount helper creates any missing mount-point directories in the filesystem that contains the target. In BusyBox, `ls /work/input` lists the input directory, and `printf 'hello\n' > /work/output/guest.txt` writes directly to the host's `out` directory.

The guest mount and the host file server both enforce `--read-only`. The .NET process serves the directories over 9P2000.L using unkernel's in-process vsock transport and the process account's file permissions. The PoC supports reading, writing, creating and removing regular files, as well as listing, creating and removing directories. Path lookup skips symbolic links and Windows reparse points. The bundled mount helper caches guest lookups of host names and attributes for up to one second. [unkernel host mounts](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/7.mounts.md)

## Linux task switching in the .NET process

The upstream JavaScript host suspends and resumes Wasm call stacks through JSPI. The preparation script instruments the release module with Binaryen Asyncify. When Linux calls `unkernel.wasm_switch_to`, the C# host saves the outgoing call stack to a separate Wasm memory. It enters a new task through `ret_from_fork` or rewinds a suspended task to resume it. The guest uses 128 MiB of RAM, with another 32 MiB for Asyncify stacks. Wasmtime's WASI Preview 1 implementation handles clocks and console I/O and reads the initramfs from a read-only preopened directory. The interactive shell uses `/dev/hvc0` as its controlling terminal. [unkernel host ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/js/core/kernel.ts), [Binaryen Asyncify implementation](https://github.com/WebAssembly/binaryen/blob/version_132/src/passes/Asyncify.cpp)

## Boot verification and scope

The smoke test checks that Linux mounts `/proc`, BusyBox reports `Linux 7.3.4+` and `aarch64`, a background `sleep` process completes, and the guest powers off with exit code 0. It checks the host's task-switch and stack-resume counts as well. The PoC uses a single virtual CPU and the AArch64 interpreter in the bundled BusyBox environment. [unkernel base initramfs](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/base/initramfs/init)

The smoke test passed on Windows x64. The same host DLL also ran the workload and powered off with exit code 0 on Ubuntu x64 under WSL. Both terminals accepted guest commands, forwarded `Ctrl+C` to the guest and restored the host terminal mode after shutdown.

The mounted-directory checks passed on Windows x64 and Ubuntu x64 under WSL. They covered files created from either side during the session and a 1.25 MiB file round trip.

`Verify.ps1` passed on Windows x64 and Ubuntu x64 under WSL with the `Unkernel.Host.csproj` CLI and identical prepared Wasm and initramfs files. The SDK sample checked a binary guest file round trip of more than 1 MiB, live duplex pipes with separate stderr, exit code 7, command cancellation and a second boot from the compiled kernel. A NuGet consumer published for `win-x64`, `win-arm64`, `linux-x64` and `linux-arm64` with the matching native Wasmtime library. Runtime verification covered both x64 environments. [Wasmtime NuGet package](https://www.nuget.org/packages/Wasmtime/50.0.1)

On Windows x64 and WSL Ubuntu x64, read-only and writable mounts ran in the same session. The host rejected changes to a read-only export even when the guest opened a second mount with write access enabled. The WSL test also checked four concurrent mounts, nested paths, parallel transfers and isolated unmounting.

The repository keeps the host code and preparation scripts. The scripts fetch the upstream binaries and produce local files under `.artifacts/`. The upstream project publishes license and third-party notices for those binaries. [unkernel license and notices](https://github.com/pithings/unkernel/tree/v0.3.0-261202-b033dc7#-license)

## Disk cache reuse measurements

Both environments used the same Release host DLL, Wasm kernel and initramfs. Each environment started with an empty cache and booted three times from the same artifact directory in separate `dotnet` processes. The `Kernel loaded in` message supplied the kernel load time. The first Linux log was timed from process launch.

| Environment | Run | Kernel load | First Linux log |
| --- | --- | ---: | ---: |
| Windows x64 | First | 11.621 s | 11.742 s |
| Windows x64 | Second | 0.167 s | 0.277 s |
| Windows x64 | Third | 0.163 s | 0.269 s |
| WSL Ubuntu x64 | First | 10.561 s | 10.819 s |
| WSL Ubuntu x64 | Second | 0.173 s | 0.328 s |
| WSL Ubuntu x64 | Third | 0.159 s | 0.311 s |

The first run on each platform created cache files, and all six guests exited with code 0. The multi-mount checks passed under WSL. On Windows, the guest also booted and mounted its directory successfully when the host skipped the cache because its path overlapped a writable mount.
