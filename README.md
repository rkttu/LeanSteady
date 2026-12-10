# LeanSteady

[한국어](README.ko.md) | [FAQ](FAQ.md)

Boot Linux distributions in WebAssembly from the `leansteady` CLI or `LeanSteady.Sdk`. LeanSteady uses .NET 10, Wasmtime 50.0.1 and unkernel `v0.3.0-261202-b033dc7`. It boots the bundled AArch64 BusyBox environment and imports ARM64 root filesystems from Debian, Alpine, Fedora, Ubuntu, openSUSE, Azure Linux 4.0, Arch Linux ARM, Kali, Gentoo, Oracle Linux, CentOS Stream, AlmaLinux, and Rocky Linux. [unkernel release](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7), [Wasmtime NuGet package](https://www.nuget.org/packages/Wasmtime/50.0.1)

**Active development.** APIs, CLI options and implementation details may change without notice.

Build both projects with `dotnet build src/LeanSteady.slnx`. The solution contains the `LeanSteady.Cli` and `LeanSteady.Sdk` projects. Run `dotnet run --project src/LeanSteady.Cli -- --help` from the checkout or use the built `leansteady` executable (`leansteady.exe` on Windows).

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

## Verified kernel bundles in GitHub Releases

The `LeanSteady kernel bundle` workflow runs on `v*` tags and supports manual runs from the Actions tab. It builds `leansteady-kernel.zip` and the matching `leansteady-kernel-sources.tar.gz`, each with a SHA-256 file. Windows x64 and Linux x64 verify and boot the ZIP. The Linux job also verifies the source archive against the ZIP, the pinned source digests and the LeanSteady commit. [Workflow](.github/workflows/kernel-bundle.yml), [Source lock](.github/kernel-sources.json)

The source archive contains the Linux base tree, unkernel patches and build scripts, BusyBox and its Alpine build inputs, the guest tools and driver inputs, and the matched LeanSteady source. Its `SOURCE-MANIFEST.json` records the binary ZIP's digest and the source inputs. Once verification passes, the tag run attaches all four files to the same release and creates a draft if needed. Manual branch runs retain them as workflow artifacts. [Source packaging](.github/scripts/kernel_sources.py), [Upstream notices](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/THIRD-PARTY.md), [GitHub release management](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)

On December 8, 2026, GitHub Actions built the kernel bundle on Ubuntu x64 and passed CLI and SDK verification on Ubuntu x64 and Windows x64. The tag run attached the ZIP, the source archive and both SHA-256 files to a verification release draft. All four files were downloaded from the draft and matched GitHub's asset digests. The source verifier also confirmed that the downloaded source archive corresponds to the downloaded kernel ZIP. The run used the pinned upstream Wasm release. [Successful Actions run](https://github.com/rkttu/LeanSteady/actions/runs/48069261375), [Verification release draft](https://github.com/rkttu/LeanSteady/releases/tag/untagged-bcc3e793cc5cf3c6a9a7)

## Manual bundle builds through the SDK

With Node.js 24 or later on PATH, a .NET application can use the workflow's build API to prepare the boot files and optionally create a release ZIP and checksum. The following call writes the prepared files to `.artifacts` and the distribution files to `.artifacts/release/`. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

```csharp
using LeanSteady.Sdk;

await LeanSteadyBundle.BuildAsync(".artifacts",
    archivePath: ".artifacts/release/leansteady-kernel.zip",
    report: Console.WriteLine);
```

From the repository root, `dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts .artifacts/release/leansteady-kernel.zip` invokes the same API. The ZIP path is optional. `--prepare` checks the official `unkernel-up.wasm` SHA-256 and the Binaryen 132.0.0 package SHA-512 before producing the boot files. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

## Reproducing verification from a fresh checkout

The full check uses the .NET 10 SDK and Node.js 24 or later. Windows uses npm to restore the locked `node-pty` test dependency. Linux and WSL use `script` from util-linux and `stty` from GNU Coreutils. Run the host from the repository root. [node-pty](https://github.com/microsoft/node-pty), [util-linux `script`](https://man7.org/linux/man-pages/man1/script.1.html)

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --verify
```

`--verify` prepares the kernel, checks unattended boot and drives a BusyBox terminal with four mounts. It calls `LeanSteadyDiagnostics.VerifyAsync` to check guest file transfers, live duplex pipes, TCP forwarding, cancellation and repeat boots. The command returns a nonzero exit code on failure and writes `boot.log`, `mounts.log` and `sdk.log` under the artifact directory's `verification/` subdirectory. Use `--verify --skip-prepare <artifact-directory>` on an extracted bundle, or `--test <artifact-directory>` for the boot check alone. The built host carries the terminal test resources and can run these commands from outside the checkout. [Host verification](src/LeanSteady.Cli/Verification/HostVerification.cs)

With prepared artifacts, run the SDK diagnostics sample from the repository root with `dotnet run --file samples/SdkDemo.cs -c Release`. On Unix, the shebang also supports `./samples/SdkDemo.cs`. Its first argument optionally selects the artifact directory. [SDK sample](samples/SdkDemo.cs), [.NET file-based apps](https://learn.microsoft.com/en-us/dotnet/core/sdk/file-based-apps)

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

`BootRootfsAsync` boots from a root filesystem image or archive, waits for the guest command service and returns a `LeanSteadySession`. It replaces `BootDebianAsync`. Omitting `imagePath` selects the cached upstream Debian image used by the CLI's `--debian` option. [SDK boot API](src/LeanSteady.Sdk/LeanSteadyKernel.cs)

```csharp
await using var kernel = await LeanSteadyKernel.CompileAsync(".artifacts");
await using var linux = await kernel.BootRootfsAsync();
await linux.ReadFileAsync("/etc/os-release", Console.OpenStandardOutput());
```

Root filesystem sessions support `RunAsync`, `ReadFileAsync`, `WriteFileAsync` and `ForwardTcp`. Disk-backed sessions use 512 MiB of guest memory. The host opens the base image read-only and keeps root filesystem changes in memory for the session. `StartSshAsync` provisions the bundled BusyBox guest. For an SSH server you run in an imported guest, use `ForwardTcp`. [SDK session API](src/LeanSteady.Sdk/LeanSteadySession.cs)

## Booting from a rootfs archive

The CLI and SDK accept supported ARM64 root filesystems as `.tar`, `.tar.gz` or `.tgz` archives. Debian's gzip tar `.wsl` files also work. The archive root contains paths such as `etc`, `usr` and `bin/sh`. With the kernel bundle prepared, pass the archive path to the CLI. [Alpine ARM64 minirootfs](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/aarch64/), [Debian WSL distribution files](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json#L160-L172), [Fedora Minimal container image](https://quay.io/repository/fedora/fedora-minimal)

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --rootfs ./alpine-minirootfs-3.24.4-aarch64.tar.gz
```

From the SDK, pass the same path to `BootRootfsAsync(imagePath: "./alpine-minirootfs-3.24.4-aarch64.tar.gz")`. In Alpine, `apk --print-arch` reports `aarch64`. Linux extracts the tar into memory and restores numeric ownership, mode bits, modification times, symbolic links and hard links. Compressed inputs use a temporary tar file on the host. Both guest filesystem changes and the temporary tar are discarded when the session ends. Use a disk-backed EROFS or ext4 image for large root filesystems. [SDK boot API](src/LeanSteady.Sdk/LeanSteadyKernel.cs), [FAQ on root filesystem imports](FAQ.md#root-filesystem-imports-and-session-lifetime)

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
xz -dc stage3-arm64-openrc-20261206T234605Z.tar.xz > gentoo-arm64-rootfs.tar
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

The samples share a catalog of ARM64 root filesystems checked on December 9, 2026. Each entry specifies the download URL, local file name and SHA-256 checksum. Run a sample with `--download` to fetch or reuse the verified file under `<artifact-directory>/rootfs/<distribution>/` and print its path. Kali and Oracle Linux use anonymous Docker Hub tokens for their pinned registry layers. The samples read the catalog with `Utf8JsonReader`, and builds and publishes copy it alongside the app. [Root filesystem catalog](samples/rootfs.json), [Docker registry authentication](https://docs.docker.com/reference/api/registry/auth/)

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

## Guest network access through kwnet

Start the shell with `dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --network`. In an SDK app, pass `enableNetwork: true` to `BootAsync`. Both commands enable the guest's IPv4 interface and DNS through the upstream unkernel network stack, which uses host TCP and UDP sockets. Network mode requires Node.js 24 or later on PATH. The guest's outbound connections use the host process's network access. [unkernel network backend](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/4.network.md)

Run the following command inside BusyBox to print the HTML title returned by Example Domain.

```sh
wget -qO- -T 15 http://www.example.com/ | grep -o '<title>[^<]*</title>'
```

The SDK sample runs the same HTTP request and checks the title. From the repository root, use `dotnet run --file samples/NetworkDemo.cs -c Release`. The sample and interactive shell both fetched `<title>Example Domain</title>` on Windows x64 and WSL Ubuntu x64. [Network sample](samples/NetworkDemo.cs)

## TCP port forwarding to a guest server

Start the shell with `dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --forward 8080:8000`. The host listens on IPv4 loopback at `127.0.0.1:8080` and relays connections to the guest's `127.0.0.1:8000` through vsock. Repeat `--forward` for more ports and use host port `0` to let the OS assign a free port. The host logs each bound port and closes its listeners when Linux exits. Forwarding works with or without outbound networking. [unkernel vsock CONNECT](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/8.vsock.md)

Run this HTTP server inside BusyBox, then run `curl http://127.0.0.1:8080/` from a separate host terminal.

```sh
busybox nc -lk -s 127.0.0.1 -p 8000 -e /bin/sh -c \
  'while IFS= read -r line && [ "$line" != "$(printf "\r")" ]; do :; done; printf "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nhello\n"'
```

An SDK app can call `await using var forward = linux.ForwardTcp(guestPort: 8000)` and read `forward.HostPort`. The listener handles concurrent connections and preserves TCP half-closes. Disposing the handle or stopping the Linux session closes its listeners and relays. [SDK API](src/LeanSteady.Sdk/LeanSteadySession.cs)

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

An SDK app can pass the public key text to `await using var ssh = await linux.StartSshAsync(publicKey, hostPort: 2222)` after boot. `ssh.KnownHostsEntry` carries the new server identity, and `ssh.HostPort` reports the port selected when `hostPort` is zero. Disposing `ssh` closes the forward and stops the guest listener. [SDK API](src/LeanSteady.Sdk/LeanSteadySession.cs)

## Host directory mounts and read-only access

Repeat `--mount` once per existing host directory. In the following example BusyBox can read from `/work/input` and write to `/work/output`. Each `--at` and `--read-only` applies to the mount it follows.

```powershell
dotnet run -c Release --project src/LeanSteady.Cli -- --interactive --mount ./samples --at /work/input --read-only --mount ./out --at /work/output
```

`--at` defaults to `/mnt/host`. Use a distinct absolute Linux path for each mount. Quote a host or guest path that contains spaces. For nested guest paths, the host mounts the parent first. The mount helper creates any missing mount-point directories in the filesystem that contains the target. In BusyBox, `ls /work/input` lists the input directory, and `printf 'hello\n' > /work/output/guest.txt` writes directly to the host's `out` directory.

The guest mount and the host file server both enforce `--read-only`. The .NET process serves the directories over 9P2000.L using unkernel's in-process vsock transport and the process account's file permissions. The PoC supports reading, writing, creating and removing regular files, as well as listing, creating and removing directories. Path lookup skips symbolic links and Windows reparse points. The bundled mount helper caches guest lookups of host names and attributes for up to one second. [unkernel host mounts](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/7.mounts.md)

## Linux task switching in the .NET process

The upstream JavaScript host suspends and resumes Wasm call stacks through JSPI. The bundle builder instruments the release module with Binaryen Asyncify. When Linux calls `unkernel.wasm_switch_to`, the C# host saves the outgoing call stack to a separate Wasm memory. It enters a new task through `ret_from_fork` or rewinds a suspended task to resume it. BusyBox uses 128 MiB of guest RAM and Debian uses 512 MiB. Both use another 32 MiB for Asyncify stacks. Wasmtime's WASI Preview 1 implementation handles clocks and console I/O and reads the initramfs from a read-only preopened directory. The interactive shell uses `/dev/hvc0` as its controlling terminal. [unkernel host ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/js/core/kernel.ts), [Binaryen Asyncify implementation](https://github.com/WebAssembly/binaryen/blob/version_132/src/passes/Asyncify.cpp)

## Boot verification and scope

The smoke test checks that Linux mounts `/proc`, BusyBox reports `Linux 7.3.4+` and `aarch64`, a background `sleep` process completes, and the guest powers off with exit code 0. It checks the host's task-switch and stack-resume counts as well. The PoC uses a single virtual CPU and the AArch64 interpreter in the bundled BusyBox environment. [unkernel base initramfs](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/base/initramfs/init)

The smoke test passed on Windows x64. The same host DLL also ran the workload and powered off with exit code 0 on Ubuntu x64 under WSL. Both terminals accepted guest commands, forwarded `Ctrl+C` to the guest and restored the host terminal mode after shutdown.

The mounted-directory checks passed on Windows x64 and Ubuntu x64 under WSL. They covered files created from either side during the session and a 1.25 MiB file round trip.

`leansteady --verify` passed on Windows x64 and WSL Ubuntu x64. The SDK diagnostics checked a binary guest file round trip of more than 1 MiB, live duplex pipes with separate stderr, exit code 7, command cancellation and a second boot from the compiled kernel. A NuGet consumer published for `win-x64`, `win-arm64`, `linux-x64` and `linux-arm64` with the matching native Wasmtime library. Runtime verification covered both x64 environments. [Wasmtime NuGet package](https://www.nuget.org/packages/Wasmtime/50.0.1)

The LeanSteady Release build and CLI verification passed on Windows x64 and WSL Ubuntu x64. On Windows, the CLI produced `leansteady-kernel.zip` and its SHA-256 file, and a separate .NET app restored the local `LeanSteady.Sdk` package and booted a Debian `.wsl` archive. On WSL, the file-based samples booted Debian from a `.tar` and fetched an external HTTP response. [Debian SDK sample](samples/DebianDemo.cs), [Network SDK sample](samples/NetworkDemo.cs)

On Windows x64 and WSL Ubuntu x64, read-only and writable mounts ran in the same session. The host rejected changes to a read-only export even when the guest opened a second mount with write access enabled. The WSL test also checked four concurrent mounts, nested paths, parallel transfers and isolated unmounting.

The SDK fetches pinned upstream binaries and the host places prepared files in `.artifacts/` by default. The upstream project publishes license and third-party notices for those binaries. [unkernel license and notices](https://github.com/pithings/unkernel/tree/v0.3.0-261202-b033dc7#-license)

## Root filesystem boot and session verification

The Debian 13.7 EROFS image booted in the Host login shell and the SDK on Windows x64 and WSL Ubuntu x64. `/etc/os-release` reported `ID=debian`, `dpkg --print-architecture` printed `arm64`, and the SDK round-tripped command input and output. On both hosts, the read-only mount rejected writes and the writable mount delivered a guest-created file. A guest HTTP server responded through the vsock port forward, and the guest shut down with exit code 0. [Debian SDK sample](samples/DebianDemo.cs)

On Windows, the Host reused the verified EROFS image without another download. The SDK read and wrote a file in the Debian root filesystem, checked that a fresh session dropped the changes, and booted BusyBox with the same compiled kernel. Under WSL, Debian also booted from a local `kwroot` ext4 image and `curl` fetched the Example Domain HTML title. Release builds and `leansteady --verify --skip-prepare` passed on both hosts. [Rootfs boot API](src/LeanSteady.Sdk/LeanSteadyKernel.cs)

The Host and SDK booted the official Debian ARM64 `.wsl` archive on Windows x64 and a Debian container's ARM64 `.tar` on WSL Ubuntu x64. Both hosts passed the login shell, command I/O, host mounts and TCP forwarding checks. The tar check confirmed that the import preserved numeric ownership, file and directory mode bits, modification time, symbolic links and hard links, and that a new boot discarded files written by the guest. Under WSL, `wget` fetched the Example Domain HTML title from a tar-booted guest. [Debian WSL distribution files](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json#L160-L172)

Alpine 3.24.4 ARM64 booted from a minirootfs archive and the matching unkernel EROFS image on Windows x64 and WSL Ubuntu x64. The SDK round-tripped binary command input and files. The CLI verified login, read-only and writable host mounts, and HTTP over a forwarded port. [Alpine ARM64 minirootfs](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/aarch64/), [unkernel release](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7)

The Fedora Minimal 44 ARM64 root filesystem booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. The SDK sample read `/etc/os-release`, reported `aarch64` through RPM and round-tripped command input. The interactive CLI checked read-only and writable host mounts and received a guest HTTP response over a forwarded TCP port. [Fedora Minimal container image](https://quay.io/repository/fedora/fedora-minimal), [Fedora sample](samples/FedoraDemo.cs)

Ubuntu Base 24.04.5 LTS and 26.04.1 LTS ARM64 both booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. The SDK sample checked the distribution and architecture and round-tripped command input. The CLI verified read-only and writable host mounts and received a guest HTTP response over a forwarded TCP port. [Ubuntu Base 24.04 LTS](https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/), [Ubuntu Base 26.04 LTS](https://cdimage.ubuntu.com/ubuntu-base/releases/26.04/release/), [Ubuntu sample](samples/UbuntuDemo.cs)

The five ARM64 inputs below booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. Each file-based sample reported `aarch64` and round-tripped command input. The CLI verified read-only and writable host mounts, HTTP over a forwarded TCP port and clean shutdown. BusyBox regression checks passed on both hosts.

| Distribution | Root filesystem tested |
| --- | --- |
| openSUSE Tumbleweed | Container snapshot `20261203` [openSUSE registry](https://registry.opensuse.org/) |
| Azure Linux 4.0 | `azurelinux/core:4` [Microsoft image documentation](https://learn.microsoft.com/en-us/azure/azure-linux/container-images-overview) |
| Arch Linux ARM | Userspace from the generic AArch64 archive dated August 5, 2026 [Arch Linux ARM downloads](https://archlinuxarm.org/platforms/armv8/generic) |
| Kali Linux Rolling | Container with `VERSION_ID=2026.4` [Kali images](https://www.kali.org/docs/containers/official-kalilinux-docker-images/) |
| Gentoo | OpenRC Stage 3 `20261206T234605Z` [Gentoo builds](https://distfiles-cdn.gentoo.org/releases/arm64/autobuilds/20261206T234605Z/) |

## RHEL-family ARM64 rootfs boot verification

The four ARM64 root filesystems below booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. Windows used gzip-compressed tar archives. WSL used plain tar archives. Each sample read `/etc/os-release`, reported `aarch64` from `uname` and RPM, and round-tripped command input. The interactive CLI checked read-only and writable host mounts, HTTP over a forwarded TCP port, and exit code `0`. BusyBox regression checks passed on both hosts. [ARM64 image references](#rhel-family-arm64-container-exports)

| Distribution identified in the guest | `/etc/os-release` `ID` | SDK sample |
| --- | --- | --- |
| Oracle Linux Server 9.9 | `ol` | [OracleLinuxDemo.cs](samples/OracleLinuxDemo.cs) |
| CentOS Stream 9 | `centos` | [CentOSStreamDemo.cs](samples/CentOSStreamDemo.cs) |
| AlmaLinux 9.9 | `almalinux` | [AlmaLinuxDemo.cs](samples/AlmaLinuxDemo.cs) |
| Rocky Linux 9.9 | `rocky` | [RockyLinuxDemo.cs](samples/RockyLinuxDemo.cs) |

## Root filesystem catalog verification

All 13 catalog files matched their SHA-256 checksums. The download checks fetched 11 files and reused verified local copies of the Arch Linux ARM and Gentoo archives. All 13 samples booted on Windows x64, reported `aarch64` and passed command pipe round trips. Arch Linux ARM and Gentoo used their prepared tar archives for boot. An intentional checksum mismatch rejected the download and removed the partial file. [Root filesystem catalog](samples/rootfs.json)

The Alpine sample also booted on WSL Ubuntu x64. Its Windows x64 Native AOT build read the catalog, downloaded the image, booted it and passed the pipe round trip. Wasmtime emitted AOT and trimming analysis warnings `IL3053` and `IL2104` during publish. [Alpine SDK sample](samples/AlpineDemo.cs)

GitHub Actions verifies every catalog entry on Ubuntu and Windows. The workflow runs for relevant pull requests and pushes to `main` and supports manual runs. Each runner prepares the pinned kernel bundle, downloads and checks each archive, then checks the guest architecture and command output during boot. [Root filesystem verification workflow](.github/workflows/rootfs.yml)

The hosted validation run passed on Ubuntu 24.04 and Windows Server 2025. Both runners downloaded all 13 catalog root filesystems, verified their SHA-256 checksums, booted each guest, and confirmed `aarch64` and a command pipe round trip. [GitHub Actions validation run](https://github.com/rkttu/LeanSteady/actions/runs/48329384275)

## Native AOT CLI builds

The Native AOT workflow publishes the CLI for `win-x64` and `linux-x64`. It runs the published CLI's `--verify` command to prepare the kernel bundle and check BusyBox boot, host mounts, SDK command I/O, and TCP forwarding. It also publishes and runs the Alpine SDK sample to check rootfs download, ARM64 boot, and a command pipe round trip. Each successful job uploads a CLI archive containing the executable, the native Wasmtime library, and license notices. [Native AOT workflow](.github/workflows/native-aot.yml)

The workflow pins the .NET SDK and uses separate `packages.aot.<rid>.lock.json` files for the AOT dependency graphs. When the pinned SDK or dependencies change, regenerate each lock on its matching x64 host with that SDK and `dotnet restore src/LeanSteady.Cli/LeanSteady.Cli.csproj -p:RuntimeIdentifier=<rid> -p:PublishAot=true --force-evaluate`.

Locked restore, publishing, and runtime checks passed locally on Windows x64 and WSL Ubuntu x64 with .NET SDK 10.0.405. Both CLI archives contained the executable, the native Wasmtime library, and license notices.

The GitHub Actions run on `main` passed on Windows Server 2025 (`win-x64`) and Ubuntu 24.04 (`linux-x64`). Both jobs published and verified the Native AOT CLI, booted ARM64 Alpine with the Native AOT SDK sample, and uploaded the `leansteady-win-x64` and `leansteady-linux-x64` CLI artifacts, respectively. [GitHub Actions results and artifacts](https://github.com/rkttu/LeanSteady/actions/runs/48476600082)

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

## Licensing the CLI, SDK and kernel bundle

The CLI is licensed under AGPL-3.0-only. The SDK follows the standard LGPL-3.0-only terms, including the combined-work rules in section 4. The Asyncify memory adapter and the vendored unkernel networking code use MIT with their respective notices. [License scope and texts](LICENSE.md)

The kernel ZIP includes the upstream license notices and the MIT-licensed memory adapter source. When publishing the kernel ZIP, make the complete corresponding source for its GPL-covered binaries available from the same release. [Kernel bundle licensing](LICENSE.md#kernel-and-guest-images)
