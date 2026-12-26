# LeanSteady verification

[Project README](../README.md) | [Usage guide](usage.md) | [Release workflow](releases.md)

## Reproducing verification from a fresh checkout

The full check uses the .NET 10 SDK and Node.js 24 or later. Windows uses npm to restore the locked `node-pty` test dependency. Linux and WSL use `script` from util-linux and `stty` from GNU Coreutils. Run the host from the repository root. [node-pty](https://github.com/microsoft/node-pty), [util-linux `script`](https://man7.org/linux/man-pages/man1/script.1.html)

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --verify
```

`--verify` prepares the kernel, checks unattended boot and drives a BusyBox terminal with four mounts. It calls `LeanSteadyDiagnostics.VerifyAsync` to check guest file transfers, live duplex pipes, TCP forwarding, cancellation and repeat boots. The command returns a nonzero exit code on failure and writes `boot.log`, `mounts.log` and `sdk.log` under the artifact directory's `verification/` subdirectory. Use `--verify --skip-prepare <artifact-directory>` on an extracted bundle, or `--test <artifact-directory>` for the boot check alone. The built host carries the terminal test resources and can run these commands from outside the checkout. [Host verification](../src/LeanSteady.Cli/Verification/HostVerification.cs)

Run `leansteady --verify --skip-prepare --jit .artifacts` to run the same checks in JIT mode and add the kwemu regression checks. They cover rejected modules and slots, stub restoration, slot reuse, and preservation of already installed code when cancellation or the cumulative limit prevents another installation. The default SDK overload uses the interpreter in the cross-mode result check. The JIT workload verifies that two successive sessions install generated modules and each can stop while a guest CPU loop is running. The extra checks write `verification/jit.log` and report `LEANSTEADY_JIT_OK` on success. [kwemu JIT checks](../src/LeanSteady.Cli/Verification/KwemuJitVerification.cs)

With prepared artifacts, run the SDK diagnostics sample from the repository root with `dotnet run --file samples/SdkDemo.cs -c Release`. On Unix, the shebang also supports `./samples/SdkDemo.cs`. Its first argument optionally selects the artifact directory. [SDK sample](../samples/SdkDemo.cs), [.NET file-based apps](https://learn.microsoft.com/en-us/dotnet/core/sdk/file-based-apps)

## Kernel bundle release verification

On December 8, 2026, GitHub Actions built the kernel bundle on Ubuntu x64 and passed CLI and SDK verification on Ubuntu x64 and Windows x64. The tag run attached the ZIP, the source archive and both SHA-256 files to a verification release draft. All four files were downloaded from the draft and matched GitHub's asset digests. The source verifier also confirmed that the downloaded source archive corresponds to the downloaded kernel ZIP. The run used the pinned upstream Wasm release. [Successful Actions run](https://github.com/rkttu/LeanSteady/actions/runs/48069261375), [Verification release draft](https://github.com/rkttu/LeanSteady/releases/tag/untagged-bcc3e793cc5cf3c6a9a7)

A local test of the combined release attachment step used a simulated GitHub CLI. It verified draft creation with all six assets, reuse of matching assets, upload of a missing CLI archive, and rejection of a conflicting same-name asset before further uploads. [Release workflow](../.github/workflows/kernel-bundle.yml)

## Boot verification and scope

The smoke test checks that Linux mounts `/proc`, BusyBox reports `Linux 7.3.4+` and `aarch64`, a background `sleep` process completes, and the guest powers off with exit code 0. It checks the host's task-switch and stack-resume counts as well. The test uses a single virtual CPU and defaults to the AArch64 interpreter in the bundled BusyBox environment. [unkernel base initramfs](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/base/initramfs/init)

The smoke test passed on Windows x64. The same host DLL also ran the workload and powered off with exit code 0 on Ubuntu x64 under WSL. Both terminals accepted guest commands, forwarded `Ctrl+C` to the guest and restored the host terminal mode after shutdown.

The mounted-directory checks passed on Windows x64 and Ubuntu x64 under WSL. They covered files created from either side during the session and a 1.25 MiB file round trip.

`leansteady --verify` passed on Windows x64 and WSL Ubuntu x64. The SDK diagnostics checked a binary guest file round trip of more than 1 MiB, live duplex pipes with separate stderr, exit code 7, command cancellation and a second boot from the compiled kernel. A NuGet consumer published for `win-x64`, `win-arm64`, `linux-x64` and `linux-arm64` with the matching native Wasmtime library. Runtime verification covered both x64 environments. [Wasmtime NuGet package](https://www.nuget.org/packages/Wasmtime/50.0.1)

The LeanSteady Release build and CLI verification passed on Windows x64 and WSL Ubuntu x64. On Windows, the CLI produced `leansteady-kernel.zip` and its SHA-256 file, and a separate .NET app restored the local `LeanSteady.Sdk` package and booted a Debian `.wsl` archive. On WSL, the file-based samples booted Debian from a `.tar` and fetched an external HTTP response. [Debian SDK sample](../samples/DebianDemo.cs), [Network SDK sample](../samples/NetworkDemo.cs)

On Windows x64 and WSL Ubuntu x64, read-only and writable mounts ran in the same session. The host rejected changes to a read-only export even when the guest opened a second mount with write access enabled. The WSL test also checked four concurrent mounts, nested paths, parallel transfers and isolated unmounting.

The SDK fetches pinned upstream binaries and the host places prepared files in `.artifacts/` by default. The upstream project publishes license and third-party notices for those binaries. [unkernel license and notices](https://github.com/pithings/unkernel/tree/v0.3.0-261202-b033dc7#-license)

## Root filesystem boot and session verification

The Debian 13.7 EROFS image booted in the Host login shell and the SDK on Windows x64 and WSL Ubuntu x64. `/etc/os-release` reported `ID=debian`, `dpkg --print-architecture` printed `arm64`, and the SDK round-tripped command input and output. On both hosts, the read-only mount rejected writes and the writable mount delivered a guest-created file. A guest HTTP server responded through the vsock port forward, and the guest shut down with exit code 0. [Debian SDK sample](../samples/DebianDemo.cs)

On Windows, the Host reused the verified EROFS image without another download. The SDK read and wrote a file in the Debian root filesystem, checked that a fresh session dropped the changes, and booted BusyBox with the same compiled kernel. Under WSL, Debian also booted from a local `kwroot` ext4 image and `curl` fetched the Example Domain HTML title. Release builds and `leansteady --verify --skip-prepare` passed on both hosts. [Rootfs boot API](../src/LeanSteady.Sdk/LeanSteadyKernel.cs)

The Host and SDK booted the official Debian ARM64 `.wsl` archive on Windows x64 and a Debian container's ARM64 `.tar` on WSL Ubuntu x64. Both hosts passed the login shell, command I/O, host mounts and TCP forwarding checks. The tar check confirmed that the import preserved numeric ownership, file and directory mode bits, modification time, symbolic links and hard links, and that a new boot discarded files written by the guest. Under WSL, `wget` fetched the Example Domain HTML title from a tar-booted guest. [Debian WSL distribution files](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json#L160-L172)

Alpine 3.24.4 ARM64 booted from a minirootfs archive and the matching unkernel EROFS image on Windows x64 and WSL Ubuntu x64. The SDK round-tripped binary command input and files. The CLI verified login, read-only and writable host mounts, and HTTP over a forwarded port. [Alpine ARM64 minirootfs](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/aarch64/), [unkernel release](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7)

The Fedora Minimal 44 ARM64 root filesystem booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. The SDK sample read `/etc/os-release`, reported `aarch64` through RPM and round-tripped command input. The interactive CLI checked read-only and writable host mounts and received a guest HTTP response over a forwarded TCP port. [Fedora Minimal container image](https://quay.io/repository/fedora/fedora-minimal), [Fedora sample](../samples/FedoraDemo.cs)

Ubuntu Base 24.04.5 LTS and 26.04.1 LTS ARM64 both booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. The SDK sample checked the distribution and architecture and round-tripped command input. The CLI verified read-only and writable host mounts and received a guest HTTP response over a forwarded TCP port. [Ubuntu Base 24.04 LTS](https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/), [Ubuntu Base 26.04 LTS](https://cdimage.ubuntu.com/ubuntu-base/releases/26.04/release/), [Ubuntu sample](../samples/UbuntuDemo.cs)

The five ARM64 inputs below booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. Each file-based sample reported `aarch64` and round-tripped command input. The CLI verified read-only and writable host mounts, HTTP over a forwarded TCP port and clean shutdown. BusyBox regression checks passed on both hosts.

| Distribution | Root filesystem tested |
| --- | --- |
| openSUSE Tumbleweed | Container snapshot `20261203` [openSUSE registry](https://registry.opensuse.org/) |
| Azure Linux 4.0 | `azurelinux/core:4` [Microsoft image documentation](https://learn.microsoft.com/en-us/azure/azure-linux/container-images-overview) |
| Arch Linux ARM | Userspace from the generic AArch64 archive dated August 5, 2026 [Arch Linux ARM downloads](https://archlinuxarm.org/platforms/armv8/generic) |
| Kali Linux Rolling | Container with `VERSION_ID=2026.4` [Kali images](https://www.kali.org/docs/containers/official-kalilinux-docker-images/) |
| Gentoo | OpenRC Stage 3 `20261206T234605Z` [Gentoo builds](https://distfiles-cdn.gentoo.org/releases/arm64/autobuilds/20261206T234605Z/) |

## RHEL-family ARM64 rootfs boot verification

The four ARM64 root filesystems below booted through the SDK and CLI on Windows x64 and WSL Ubuntu x64. Windows used gzip-compressed tar archives. WSL used plain tar archives. Each sample read `/etc/os-release`, reported `aarch64` from `uname` and RPM, and round-tripped command input. The interactive CLI checked read-only and writable host mounts, HTTP over a forwarded TCP port, and exit code `0`. BusyBox regression checks passed on both hosts. [ARM64 image references](usage.md#rhel-family-arm64-container-exports)

| Distribution identified in the guest | `/etc/os-release` `ID` | SDK sample |
| --- | --- | --- |
| Oracle Linux Server 9.9 | `ol` | [OracleLinuxDemo.cs](../samples/OracleLinuxDemo.cs) |
| CentOS Stream 9 | `centos` | [CentOSStreamDemo.cs](../samples/CentOSStreamDemo.cs) |
| AlmaLinux 9.9 | `almalinux` | [AlmaLinuxDemo.cs](../samples/AlmaLinuxDemo.cs) |
| Rocky Linux 9.9 | `rocky` | [RockyLinuxDemo.cs](../samples/RockyLinuxDemo.cs) |

## Guest network verification

The sample and interactive shell both fetched `<title>Example Domain</title>` on Windows x64 and WSL Ubuntu x64. [Network SDK sample](../samples/NetworkDemo.cs)

## Root filesystem catalog verification

The catalog was checked on December 9, 2026. All 13 catalog files matched their SHA-256 checksums. The download checks fetched 11 files and reused verified local copies of the Arch Linux ARM and Gentoo archives. All 13 samples booted on Windows x64, reported `aarch64` and passed command pipe round trips. Arch Linux ARM and Gentoo used their prepared tar archives for boot. An intentional checksum mismatch rejected the download and removed the partial file. [Root filesystem catalog](../samples/rootfs.json)

The Alpine sample also booted on WSL Ubuntu x64. Its Windows x64 Native AOT build read the catalog, downloaded the image, booted it and passed the pipe round trip. Wasmtime emitted AOT and trimming analysis warnings `IL3053` and `IL2104` during publish. [Alpine SDK sample](../samples/AlpineDemo.cs)

GitHub Actions verifies every catalog entry on Ubuntu and Windows. The workflow runs for relevant pull requests and pushes to `main` and supports manual runs. Each runner prepares the pinned kernel bundle, downloads and checks each archive, then checks the guest architecture and command output during boot. [Root filesystem verification workflow](../.github/workflows/rootfs.yml)

The hosted validation run passed on Ubuntu 24.04 and Windows Server 2025. Both runners downloaded all 13 catalog root filesystems, verified their SHA-256 checksums, booted each guest, and confirmed `aarch64` and a command pipe round trip. [GitHub Actions validation run](https://github.com/rkttu/LeanSteady/actions/runs/48329384275)

## Native AOT CLI verification

Locked restore, publishing, and runtime checks passed locally on Windows x64 and WSL Ubuntu x64 with .NET SDK 10.0.405. Both CLI archives contained the executable, the native Wasmtime library, and license notices.

The GitHub Actions run on `main` passed on Windows Server 2025 (`win-x64`) and Ubuntu 24.04 (`linux-x64`). Both jobs published and verified the Native AOT CLI, booted ARM64 Alpine with the Native AOT SDK sample, and uploaded the `leansteady-win-x64` and `leansteady-linux-x64` CLI artifacts, respectively. [GitHub Actions results and artifacts](https://github.com/rkttu/LeanSteady/actions/runs/48476600082)

## .NET tool and local MCP verification

Local tests passed against the installed `LeanSteady.Cli` .NET tool and the published Native AOT CLI on Windows x64 and WSL Ubuntu x64. The verifier negotiated MCP over stdio, booted a guest, checked stdout, stderr and the command exit code, round-tripped a binary file, and checked output limits, shutdown, reboot and disconnect. The installed tool on WSL also booted an Alpine ARM64 rootfs archive. [MCP verifier](../.github/scripts/verify_mcp.py)

To repeat the check with an installed launcher or a published CLI, pass its path and a prepared kernel directory to the verifier.

```sh
python3 .github/scripts/verify_mcp.py /path/to/leansteady /path/to/kernel-directory
```

On Windows use `python` and the `.exe` path. Pass `--rootfs <archive>` and `--expect-os <id>` to check the distribution ID in `/etc/os-release`. The [Native AOT workflow](../.github/workflows/native-aot.yml) runs the verifier on both x64 platforms and with the .NET tool on Linux.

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
