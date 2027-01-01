# LeanSteady usage guide

[Project README](../README.md) | [한국어](usage.ko.md) | [FAQ](../FAQ.md)

Run the source-based examples from the repository root. The [quick start](../README.md#quick-start) covers release binaries and the first BusyBox boot.

## Docker Hub images and loopback services

With the CLI on PATH, pull an image and run a one-shot command. From a source checkout, substitute `dotnet run --project src/LeanSteady.Cli -c Release --` for `leansteady`.

```sh
leansteady pull alpine
leansteady images
leansteady run alpine uname -m
```

`alpine` resolves to `docker.io/library/alpine:latest`. The commands also accept `namespace/image:tag` and `repository@sha256:<64 hex digits>` for an image index or Linux ARM64 manifest. Use the digest in the `images` table to invoke the exact manifest. `pull` resolves the current tag and updates the reference after verifying the objects. `run` reuses verified local objects and pulls automatically when the image is missing or the cache needs repair. `images` reads the local reference list offline. It reports the tag, shortened config ID, compressed layer and config size, and the selected ARM64 manifest digest. [OCI descriptors](https://github.com/opencontainers/image-spec/blob/v1.1.1/descriptor.md)

The default cache is `LeanSteady/Oci` inside the per-user .NET LocalApplicationData directory. Set `LEANSTEADY_OCI_CACHE` to an absolute directory to use an isolated cache. The first run gets the pinned official unkernel build from the prepared kernel release and verifies the archive, Wasm, and initramfs. Set `LEANSTEADY_KERNEL_ASSET_DIRECTORY` to an absolute directory containing `leansteady-aspire-alpha.3-kernel.zip` to provision the same kernel from a local file. With the verified kernel and image already cached, `run` can work offline. This path uses the kwemu interpreter and requires no host Python, Node.js, or Docker. [Prepared kernel release and source](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets)

### Foreground services on IPv4 loopback

Use separate terminals to run a service and its client. Pick unused host ports. Each `-p HOST:CONTAINER` maps TCP on `127.0.0.1`. Host port `0` asks the operating system for a free port, which the CLI prints to stderr. The guest gets an ephemeral writable filesystem. Other local processes can connect to the forwarded port.

```sh
leansteady run -p 16379:6379 redis:alpine
# In a second terminal
redis-cli -h 127.0.0.1 -p 16379 PING
redis-cli -h 127.0.0.1 -p 16379 SET greeting hello
redis-cli -h 127.0.0.1 -p 16379 GET greeting
redis-cli -h 127.0.0.1 -p 16379 SHUTDOWN NOSAVE NOW
```

Redis can delay signal-based shutdown in this guest. For a disposable Redis session, `SHUTDOWN NOSAVE NOW` asks Redis to exit directly and discards session data. Ctrl+C cancels the CLI and releases the forward. Run Nginx with `leansteady run -p 18080:80 nginx:alpine`, then request `http://127.0.0.1:18080/` in a separate terminal. [Redis SHUTDOWN](https://redis.io/docs/latest/commands/shutdown/)

### PostgreSQL with SCRAM authentication

The port forward connects to guest loopback. Set `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256` explicitly so PostgreSQL requires a password on that path. In Bash, enter a temporary password without echoing it and pass only the variable name to LeanSteady.

```bash
read -rsp 'Temporary PostgreSQL password: ' POSTGRES_PASSWORD
printf '\n'
export POSTGRES_PASSWORD
leansteady run -p 15432:5432 -e POSTGRES_PASSWORD \
  -e POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256 postgres:alpine
unset POSTGRES_PASSWORD
```

In PowerShell 7, use `$env:POSTGRES_PASSWORD = Read-Host -MaskInput 'Temporary PostgreSQL password'`, then run the same command on one line and remove the variable with `Remove-Item Env:POSTGRES_PASSWORD`. From another terminal, `psql -h 127.0.0.1 -p 15432 -U postgres -W -c 'SELECT 1;'` prompts for the password. A wrong password should fail. [PostgreSQL initdb authentication](https://www.postgresql.org/docs/current/app-initdb.html) [Docker Official PostgreSQL image](https://hub.docker.com/_/postgres)

### Image configuration and runtime scope

Arguments after `IMAGE` replace the image Cmd and retain its Entrypoint. The CLI applies the image Env, WorkingDir, and User. Repeat `-e KEY=VALUE` to set values or use `-e KEY` to inherit the corresponding host variable. If the host variable is absent, this form removes the image's value. The CLI does not echo values from `-e`. The foreground program controls its stdout and stderr, and the CLI forwards both streams and its exit code.

The CLI accepts public Docker Hub images for `linux/arm64` with supported OCI tar or gzip layers and a root filesystem that can boot in LeanSteady. Supported run options are `-p` and `-e`. The execution model provides temporary guest storage and explicit IPv4 loopback TCP forwards. It lacks Docker runtime policies, volumes, privileged mode, UDP, a tty, and a background mode. Use images from publishers you trust. [Layer formats](../samples/OciImages/Runner/README.md#layer-format-and-guest-scope)

## Linux sessions from a .NET application

Prepare the boot files with `leansteady --prepare .artifacts` or `LeanSteadyBundle.BuildAsync`, then reference `src/LeanSteady.Sdk/LeanSteady.Sdk.csproj` from a .NET 10 project. To build a local NuGet package, run `dotnet pack src/LeanSteady.Sdk -c Release`. The example compiles the kernel, boots Linux, writes a guest file and pipes it through a Linux command. [unkernel program and pipe API](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/2.programs.md)

```csharp
using LeanSteady.Sdk;

await using var kernel = await LeanSteadyKernel.CompileAsync(".artifacts", Console.Error.WriteLine);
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

## Optional kwemu JIT acceleration

To opt in, place `--jit` after the other boot options and before the kernel directory. The flag also works with `--ssh`, `--mcp`, `--test`, and `--verify`.

```sh
leansteady --interactive --jit .artifacts
```

### SDK execution mode

Select the mode when compiling the kernel. It applies to each subsequent BusyBox or rootfs session on that kernel. The existing `CompileAsync(".artifacts")` overload and CLI commands without `--jit` use the interpreter.

```csharp
await using var kernel = await LeanSteadyKernel.CompileAsync(KwemuExecutionMode.Jit, ".artifacts", Console.Error.WriteLine);
await using var linux = await kernel.BootAsync();
```

### Kernel compatibility and session limits

The host enables JIT for the verified single-CPU Asyncify kernel produced from the pinned unkernel release. Other kernel builds continue in interpreter mode. Wasmtime validates the generated modules and gives them access to the kernel's non-shared guest memory. The existing kernel disk cache still applies when available. Generated modules stay in memory, and Wasmtime releases their instances when the session's Store closes. [Pinned bundle build](../src/LeanSteady.Sdk/LeanSteadyBundle.cs), [kwemu JIT ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/src/emu/jitcore.zig), [Wasmtime Store lifetime](https://docs.wasmtime.dev/api/wasmtime/struct.Store.html)

Each session accepts up to 256 compilation attempts, 2 MiB of Wasm input in total, and a 32 KiB maximum per module. Admitted requests count toward the attempt and byte limits even if validation or compilation fails. The host stops accepting compilation requests after five seconds of cumulative callback work. An in-progress native compile can finish after the budget or a cancellation request. Compilation failures and limit refusals send the affected blocks back to the interpreter. Valid installed blocks can keep running until kwemu invalidates them. After the host reaches a limit, kwemu may still translate hot blocks and send requests that the host declines immediately. [Host adapter and limits](../src/LeanSteady.Sdk/KwemuJit.cs), [Upstream compile and fallback path](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/src/emu/jitcore.zig#L1858)

### Workload performance and reuse

After its first successful installation, the host asks kwemu through the upstream ABI to double the execution threshold for newly decoded blocks. This lets short-lived blocks run longer in the interpreter before they take up the session's compilation budget. [Host adapter](../src/LeanSteady.Sdk/KwemuJit.cs), [Upstream threshold contract](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/src/emu/jitcore.zig#L329)

Reusing a live `LeanSteadySession` or MCP guest avoids another guest boot. When a fresh guest filesystem is needed, shut down the session and boot again from the same `LeanSteadyKernel`. The MCP server keeps its compiled kernel across `guest_shutdown` and `guest_boot`. A fresh session starts with a fresh Store and JIT budget. [SDK kernel and session lifecycle](../src/LeanSteady.Sdk/LeanSteadyKernel.cs), [MCP lifecycle](../src/LeanSteady.Cli/HostMcp.cs)

Guest ASLR stays enabled. A new guest process can place the same program at a different guest address, which can make kwemu translate the same file-backed code again. Short commands and repeated launches can spend more time compiling than they save. A hot loop in one long-running guest process has more opportunity to reuse code. Compare wall time and peak memory on your workload before opting in. Address-independent translation and reuse across guest processes are tracked separately. [LeanSteady issue #3](https://github.com/rkttu/LeanSteady/issues/3)

## Manual bundle builds through the SDK

With Node.js 24 or later on PATH, a .NET application can use the workflow's build API to prepare the boot files and optionally create a release ZIP and checksum. The following call writes the prepared files to `.artifacts` and the distribution files to `.artifacts/release/`. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

```csharp
using LeanSteady.Sdk;

await LeanSteadyBundle.BuildAsync(".artifacts",
    archivePath: ".artifacts/release/leansteady-kernel.zip",
    report: Console.WriteLine);
```

From the repository root, `dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts .artifacts/release/leansteady-kernel.zip` invokes the same API. The ZIP path is optional. `--prepare` checks the official `unkernel-up.wasm` SHA-256 and the Binaryen 132.0.0 package SHA-512 before producing the boot files. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

## Interactive BusyBox shell

From a terminal, start the host in interactive mode with the following command. On Unix hosts, the host uses `stty` to set and restore terminal attributes.

```powershell
dotnet run -c Release --project src/LeanSteady.Cli -- --interactive
```

At the BusyBox `~ #` prompt, enter commands such as `uname -m` or `ls /`. `Ctrl+C` interrupts the guest's foreground command. Enter `exit` or press `Ctrl+D` on an empty prompt to power off the guest and return to the host terminal. Interactive mode runs until guest shutdown.

The host prints preparation, kernel loading and device initialization as they happen. During a long kernel load it reports elapsed time every three seconds. After `[host] Starting Linux.`, the guest writes its own kernel messages to the terminal through WASI. `--test` also prints boot output as it arrives.

Wasmtime stores compiled code under `wasmtime-cache/` in the artifact directory (by default, `.artifacts/wasmtime-cache/`). An empty or incompatible cache triggers compilation. A compatible cache entry speeds up the next run. The `Kernel loaded in` message reports the time for that step. If the cache directory is unavailable or overlaps a writable guest mount, the host boots with fresh compilation. [Wasmtime cache configuration](https://docs.wasmtime.dev/cli-cache.html)

## Booting Debian in the host terminal

With the existing kernel bundle prepared, start a Debian login shell with `--debian`.

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --debian
```

The host downloads the matching unkernel release's Debian 13.7 ARM64 image, checks its SHA-256 and reuses it under `distros/<unkernel-release>/debian.erofs` in the artifact directory. Use `--interactive --rootfs <path>` to boot a local image, including `alpine.erofs` from that same release. The CLI also accepts the existing `--interactive --debian --image <path>` form. Supported disk images contain a Debian or Alpine ARM64 root filesystem with unkernel's boot files and use EROFS or ext4 with the `kwroot` volume label. [unkernel release](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7), [unkernel disks](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/6.disks.md)

At the Debian shell, try `cat /etc/os-release` and `dpkg --print-architecture`. A disk-backed Debian guest starts a new login shell after `exit`. Use `sudo /usr/local/sbin/poweroff` to shut it down. The `--network`, `--forward` and `--mount` options also work after `--debian` or `--rootfs <path>`. Host directory mounts are available after the `Rootfs host mounts are ready.` message.

## Booting a root filesystem from the SDK

`BootRootfsAsync` boots from a root filesystem image or archive, waits for the guest command service and returns a `LeanSteadySession`. It replaces `BootDebianAsync`. Omitting `imagePath` selects the cached upstream Debian image used by the CLI's `--debian` option. [SDK boot API](../src/LeanSteady.Sdk/LeanSteadyKernel.cs)

```csharp
await using var kernel = await LeanSteadyKernel.CompileAsync(".artifacts");
await using var linux = await kernel.BootRootfsAsync();
await linux.ReadFileAsync("/etc/os-release", Console.OpenStandardOutput());
```

Root filesystem sessions support `RunAsync`, `ReadFileAsync`, `WriteFileAsync` and `ForwardTcp`. Disk-backed sessions use 512 MiB of guest memory. The host opens the base image read-only and keeps root filesystem changes in memory for the session. `StartSshAsync` provisions the bundled BusyBox guest. For an SSH server you run in an imported guest, use `ForwardTcp`. [SDK session API](../src/LeanSteady.Sdk/LeanSteadySession.cs)

## Booting from a rootfs archive

The CLI and SDK accept supported ARM64 root filesystems as `.tar`, `.tar.gz` or `.tgz` archives. Debian's gzip tar `.wsl` files also work. The archive root contains paths such as `etc`, `usr` and `bin/sh`. With the kernel bundle prepared, pass the archive path to the CLI. [Alpine ARM64 minirootfs](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/aarch64/), [Debian WSL distribution files](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json#L160-L172), [Fedora Minimal container image](https://quay.io/repository/fedora/fedora-minimal)

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --rootfs ./alpine-minirootfs-3.24.4-aarch64.tar.gz
```

From the SDK, pass the same path to `BootRootfsAsync(imagePath: "./alpine-minirootfs-3.24.4-aarch64.tar.gz")`. In Alpine, `apk --print-arch` reports `aarch64`. Linux extracts the tar into memory and restores numeric ownership, mode bits, modification times, symbolic links and hard links. Compressed inputs use a temporary tar file on the host. Both guest filesystem changes and the temporary tar are discarded when the session ends. Use a disk-backed EROFS or ext4 image for large root filesystems. [SDK boot API](../src/LeanSteady.Sdk/LeanSteadyKernel.cs), [FAQ on root filesystem imports](../FAQ.md#root-filesystem-imports-and-session-lifetime)

Archive boots reserve up to 768 MiB for the writable root overlay. Larger archives receive a smaller overlay within the guest's 2 GiB memory limit. Run `df -h /` inside the guest to see the available space for package operations. [Archive boot sizing](../src/LeanSteady.Sdk/RootfsArchive.cs)

`BootRootfsArchiveAsync(archivePath, memoryMiB)` sets an explicit RAM budget for an archive boot. It accepts 256 to 2048 MiB in 64 MiB steps and rejects archives that leave less than 192 MiB for the runtime and 16 MiB for the writable overlay. The overlay has a limit of up to 768 MiB within that budget. `BootRootfsAsync` continues to size archive boots automatically and also accepts disk images. [SDK boot API](../src/LeanSteady.Sdk/LeanSteadyKernel.cs), [Archive boot sizing](../src/LeanSteady.Sdk/RootfsArchive.cs)

For archive boots, unkernel starts the login shell and SDK command service. Enter `exit` in the Host console to shut down the guest. The `--network`, `--forward` and `--mount` options also work with archive boots.

The upstream `alpine.erofs` image starts its regular login user. Run `/usr/local/sbin/poweroff` to shut down that image. Guest permissions apply to host mounts. A write that requires guest root privileges can use `sudo -n` with the upstream image. [unkernel Alpine boot configuration](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/distro/alpine/rootfs/etc/inittab)

For Ubuntu, download an ARM64 Ubuntu Base archive such as `ubuntu-base-24.04.5-base-arm64.tar.gz`. Pass it directly to `--interactive --rootfs` or use it as the SDK's `imagePath`. In the guest, `dpkg --print-architecture` reports `arm64`. [Ubuntu Base 24.04 LTS downloads](https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/)

## Exporting a Fedora ARM64 root filesystem

Run these commands in a POSIX shell with Podman to export the Fedora Minimal 44 filesystem as a tar archive. Pass `./fedora-44-aarch64-rootfs.tar` to `--interactive --rootfs` or `BootRootfsAsync(imagePath: ...)`. [Fedora Minimal container image](https://quay.io/repository/fedora/fedora-minimal), [Podman export](https://docs.podman.io/en/latest/markdown/podman-export.1.html)

```sh
container=$(podman create --platform linux/arm64 quay.io/fedora/fedora-minimal:44 /bin/sh)
podman export --output ./fedora-44-aarch64-rootfs.tar "$container"
podman rm "$container"
```

## ARM64 archives for openSUSE, Azure Linux, Arch, Kali, and Gentoo

Use the same `--interactive --rootfs <path>` CLI option or pass the prepared archive to `BootRootfsAsync`. For the container images below, use the Fedora export procedure with the corresponding image reference and output name.

| Distribution | ARM64 source | Example archive name |
| --- | --- | --- |
| openSUSE Tumbleweed | `registry.opensuse.org/opensuse/tumbleweed:latest` [openSUSE registry](https://registry.opensuse.org/) | `opensuse-arm64-rootfs.tar` |
| Azure Linux 4.0 | `mcr.microsoft.com/azurelinux/core:4` [Microsoft image documentation](https://learn.microsoft.com/en-us/azure/azure-linux/container-images-overview) | `azurelinux-4-arm64-rootfs.tar` |
| Kali Linux | `docker.io/kalilinux/kali-rolling:latest` [Kali images](https://www.kali.org/docs/containers/official-kalilinux-docker-images/) | `kali-arm64-rootfs.tar` |
| Arch Linux ARM | Generic AArch64 archive [Arch Linux ARM downloads](https://archlinuxarm.org/platforms/armv8/generic) | `arch-arm64-rootfs.tar` |
| Gentoo | ARM64 OpenRC Stage 3 [Gentoo builds](https://distfiles-cdn.gentoo.org/releases/arm64/autobuilds/current-stage3-arm64-openrc/) | `gentoo-arm64-rootfs.tar` |

The generic Arch Linux ARM download includes the board kernel and firmware. Copy the userspace entries to a GNU-format tar to fit the in-memory import limit. The copy retains ownership and permission bits and discards PAX extended attributes. Use `bsdtar`, or Windows `tar.exe` with the same options. For Gentoo, decompress the Stage 3 `.tar.xz` to a plain tar.

```sh
bsdtar --format=gnutar -cf arch-arm64-rootfs.tar --exclude './boot' --exclude './usr/lib/firmware' "@ArchLinuxARM-aarch64-latest.tar.gz"
xz -dc stage3-arm64-openrc-20261227T234611Z.tar.xz > gentoo-arm64-rootfs.tar
```

## RHEL-family ARM64 container exports

Use the same export procedure as Fedora with the image reference and output name below. Pass the resulting tar to `--interactive --rootfs <path>` or `BootRootfsAsync(imagePath: ...)`. [Fedora export procedure](#exporting-a-fedora-arm64-root-filesystem)

| Distribution | ARM64 image reference | Example archive name |
| --- | --- | --- |
| Oracle Linux | `docker.io/library/oraclelinux:9-slim` [Oracle image documentation](https://docs.oracle.com/en/operating-systems/oracle-linux/docker/docker-WorkingWithContainersandImages.html) | `oracle-linux-9-arm64-rootfs.tar` |
| CentOS Stream | `quay.io/centos/centos:stream9` [CentOS registry](https://quay.io/repository/centos/centos) | `centos-stream-9-arm64-rootfs.tar` |
| AlmaLinux | `quay.io/almalinuxorg/9-minimal:latest` [AlmaLinux image documentation](https://wiki.almalinux.org/containers/docker-images) | `almalinux-9-arm64-rootfs.tar` |
| Rocky Linux | `quay.io/rockylinux/rockylinux:9-minimal` [Rocky Linux registry](https://quay.io/repository/rockylinux/rockylinux) | `rocky-linux-9-arm64-rootfs.tar` |

## Downloading sample root filesystems

The samples share a catalog of ARM64 root filesystems. Each entry specifies the download URL, local file name and SHA-256 checksum. Run a sample with `--download` to fetch or reuse the verified file under `<artifact-directory>/rootfs/<distribution>/` and print its path. Kali and Oracle Linux use anonymous Docker Hub tokens for their pinned registry layers. The samples read the catalog with `Utf8JsonReader`, and builds and publishes copy it alongside the app. [Root filesystem catalog](../samples/rootfs.json), [Docker registry authentication](https://docs.docker.com/reference/api/registry/auth/)

Download Alpine and pass the resulting path to the same sample to boot it.

```sh
dotnet run --file samples/AlpineDemo.cs -- .artifacts --download
dotnet run --file samples/AlpineDemo.cs -- .artifacts .artifacts/rootfs/alpine/alpine-minirootfs-3.25.0-aarch64.tar.gz
```

The Arch Linux ARM mirror uses a moving URL. If it publishes a new tarball, check the new archive and update the catalog checksum. Prepare the Arch Linux ARM and Gentoo downloads before passing them to the boot samples. [Arch Linux ARM and Gentoo preparation](#arm64-archives-for-opensuse-azure-linux-arch-kali-and-gentoo)

## Root filesystem samples

From the repository root, run a file-based app against your prepared kernel and root filesystem. Each sample reads `/etc/os-release`, prints the guest architecture and pipes input through a guest command. The Debian sample can omit the image path to use the default Debian image. On Unix, the shebang lets you execute each `.cs` file directly with the same arguments.

```sh
dotnet run --file samples/DebianDemo.cs -- .artifacts
dotnet run --file samples/AlpineDemo.cs -- .artifacts ./alpine-minirootfs-3.24.4-aarch64.tar.gz
dotnet run --file samples/FedoraDemo.cs -- .artifacts ./fedora-44-aarch64-rootfs.tar
dotnet run --file samples/UbuntuDemo.cs -- .artifacts ./ubuntu-base-24.04.5-base-arm64.tar.gz
dotnet run --file samples/OpenSuseDemo.cs -- .artifacts ./opensuse-arm64-rootfs.tar
dotnet run --file samples/AzureLinuxDemo.cs -- .artifacts ./azurelinux-4-arm64-rootfs.tar
dotnet run --file samples/ArchDemo.cs -- .artifacts ./arch-arm64-rootfs.tar
dotnet run --file samples/KaliDemo.cs -- .artifacts ./kali-arm64-rootfs.tar
dotnet run --file samples/GentooDemo.cs -- .artifacts ./gentoo-arm64-rootfs.tar
dotnet run --file samples/OracleLinuxDemo.cs -- .artifacts ./oracle-linux-9-arm64-rootfs.tar
dotnet run --file samples/CentOSStreamDemo.cs -- .artifacts ./centos-stream-9-arm64-rootfs.tar
dotnet run --file samples/AlmaLinuxDemo.cs -- .artifacts ./almalinux-9-arm64-rootfs.tar
dotnet run --file samples/RockyLinuxDemo.cs -- .artifacts ./rocky-linux-9-arm64-rootfs.tar
```

## MewUI desktop distro launcher

Run the file-based launcher from the repository root with the .NET 10 SDK. It uses Direct2D on Windows, MewVG on Linux with X11 or XWayland, and MewVG on macOS. [MewUI file-based example](https://github.com/aprillz/MewUI/blob/v0.22.1/samples/FBASample/fba_calculator.cs)

```sh
dotnet run --file samples/DistroLauncher.cs -c Release -- .artifacts
```

The start dialog lists BusyBox and the catalog distributions with embedded PNG icons. It uses the Tux icon for entries that lack a matching icon. Choose an image and select **Open terminal**, or use **Browse rootfs** to pick an existing ARM64 image. The launcher checks the downloaded image's SHA-256 and reuses a matching local copy. If the kernel bundle is missing, the launcher prepares it using Node.js 24 or later on PATH. Linux uses `bsdtar` to prepare the Arch Linux ARM catalog image and `.tar.xz` archives such as Gentoo. Windows and macOS use the system libarchive `tar`. [Kernel preparation](#manual-bundle-builds-through-the-sdk), [Rootfs catalog](../samples/rootfs.json), [Simple Icons](https://github.com/simple-icons/simple-icons/tree/0f54c2ddbf50ec971b8ae81da3188617a0aead10)

The terminal window streams the boot log and then connects to the guest's interactive login shell on a pseudoterminal. Type at the prompt, use the arrow keys for shell editing and history, and press Ctrl+C to interrupt a foreground command. Resizing the window updates the guest terminal size. Use the mouse wheel for scrollback and the toolbar to copy or paste text. Enter `exit` or use **End session**, then select **New session** to open the chooser again. The launcher reuses the compiled kernel and starts a fresh guest each time. [Launcher source](../samples/DistroLauncher.cs), [VtNetCore](https://github.com/darrenstarr/VtNetCore)

Select **Enable network** in the start dialog to give the new guest outbound IPv4 and DNS through kwnet. Network access is off on first launch and uses Node.js 24 or later on the host's PATH. Try `wget -qO- https://www.example.com/` in Alpine or `wget -qO- http://www.example.com/` in the bundled BusyBox guest. [Guest networking](#guest-network-access-through-kwnet)

## Guest network access through kwnet

Start the shell with `dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --network`. In an SDK app, pass `enableNetwork: true` to `BootAsync`. Both commands enable the guest's IPv4 interface and DNS through the upstream unkernel network stack, which uses host TCP and UDP sockets. Network mode requires Node.js 24 or later on PATH. The guest's outbound connections use the host process's network access. [unkernel network backend](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/4.network.md)

Run the following command inside BusyBox to print the HTML title returned by Example Domain.

```sh
wget -qO- -T 15 http://www.example.com/ | grep -o '<title>[^<]*</title>'
```

The SDK sample runs the same HTTP request and checks the title. From the repository root, use `dotnet run --file samples/NetworkDemo.cs -c Release`. [Network sample](../samples/NetworkDemo.cs)

## TCP port forwarding to a guest server

Start the shell with `dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --forward 8080:8000`. The host listens on IPv4 loopback at `127.0.0.1:8080` and relays connections to the guest's `127.0.0.1:8000` through vsock. Repeat `--forward` for more ports and use host port `0` to let the OS assign a free port. The host logs each bound port and closes its listeners when Linux exits. Forwarding works with or without outbound networking. [unkernel vsock CONNECT](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/8.vsock.md)

Run this HTTP server inside BusyBox, then run `curl http://127.0.0.1:8080/` from a separate host terminal.

```sh
busybox nc -lk -s 127.0.0.1 -p 8000 -e /bin/sh -c \
  'while IFS= read -r line && [ "$line" != "$(printf "\r")" ]; do :; done; printf "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nhello\n"'
```

An SDK app can call `await using var forward = linux.ForwardTcp(guestPort: 8000)` and read `forward.HostPort`. The listener handles concurrent connections and preserves TCP half-closes. Disposing the handle or stopping the Linux session closes its listeners and relays. [SDK API](../src/LeanSteady.Sdk/LeanSteadySession.cs)

## SSH and SFTP with an OpenSSH public key

Pass an OpenSSH `.pub` file to `--ssh` to start a guest and forward host `127.0.0.1:2222` to guest SSH. Use the matching private key with the host's SSH and SFTP clients. The host prints the path to a `known_hosts` file for the server key generated for this session. Use that file for strict host verification. [OpenSSH server configuration](https://man.openbsd.org/sshd_config)

```sh
# Start the guest from the repository root.
dotnet run --project src/LeanSteady.Cli -c Release -- --ssh ~/.ssh/id_ed25519.pub --port 2222

# In a separate host terminal, set known_hosts to the path printed by the host.
ssh -p 2222 -i ~/.ssh/id_ed25519 -o StrictHostKeyChecking=yes -o "UserKnownHostsFile=$known_hosts" root@127.0.0.1
sftp -P 2222 -i ~/.ssh/id_ed25519 -o StrictHostKeyChecking=yes -o "UserKnownHostsFile=$known_hosts" root@127.0.0.1
```

The guest grants access to its root account through the supplied public key. SSH and SFTP use vsock forwarding to guest loopback. The first use downloads and verifies Alpine aarch64 OpenSSH and its runtime libraries on the host. Later sessions reuse the verified files in the artifact directory's `ssh-packages/` cache. Add `--network` after `--port` if the guest also needs outbound network access. [Alpine OpenSSH server](https://pkgs.alpinelinux.org/package/v3.24/main/aarch64/openssh-server)

An SDK app can pass the public key text to `await using var ssh = await linux.StartSshAsync(publicKey, hostPort: 2222)` after boot. `ssh.KnownHostsEntry` carries the new server identity, and `ssh.HostPort` reports the port selected when `hostPort` is zero. Disposing `ssh` closes the forward and stops the guest listener. [SDK API](../src/LeanSteady.Sdk/LeanSteadySession.cs)

## Host directory mounts and read-only access

Repeat `--mount` once per existing host directory. In the following example BusyBox can read from `/work/input` and write to `/work/output`. Each `--at` and `--read-only` applies to the mount it follows.

```powershell
dotnet run -c Release --project src/LeanSteady.Cli -- --interactive --mount ./samples --at /work/input --read-only --mount ./out --at /work/output
```

`--at` defaults to `/mnt/host`. Use a distinct absolute Linux path for each mount. Quote a host or guest path that contains spaces. For nested guest paths, the host mounts the parent first. The mount helper creates any missing mount-point directories in the filesystem that contains the target. In BusyBox, `ls /work/input` lists the input directory, and `printf 'hello\n' > /work/output/guest.txt` writes directly to the host's `out` directory.

The guest mount and the host file server both enforce `--read-only`. The .NET process serves the directories over 9P2000.L using unkernel's in-process vsock transport and the process account's file permissions. The PoC supports reading, writing, creating and removing regular files, as well as listing, creating and removing directories. Path lookup skips symbolic links and Windows reparse points. The bundled mount helper caches guest lookups of host names and attributes for up to one second. [unkernel host mounts](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/7.mounts.md)

## Linux task switching in the .NET process

The upstream JavaScript host suspends and resumes Wasm call stacks through JSPI. The bundle builder instruments the release module with Binaryen Asyncify. When Linux calls `unkernel.wasm_switch_to`, the C# host saves the outgoing call stack to a separate Wasm memory. It enters a new task through `ret_from_fork` or rewinds a suspended task to resume it. BusyBox uses 128 MiB of guest RAM and Debian uses 512 MiB. Both use another 32 MiB for Asyncify stacks. Wasmtime's WASI Preview 1 implementation handles clocks and console I/O and reads the initramfs from a read-only preopened directory. The interactive shell uses `/dev/hvc0` as its controlling terminal. [unkernel host ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/js/core/kernel.ts), [Binaryen Asyncify implementation](https://github.com/WebAssembly/binaryen/blob/version_132/src/passes/Asyncify.cpp)
