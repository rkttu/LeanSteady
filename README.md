# LeanSteady

[한국어](README.ko.md) | [Releases](https://github.com/rkttu/LeanSteady/releases) | [FAQ](FAQ.md)

LeanSteady runs an AArch64 Linux guest in a .NET process using the unkernel WebAssembly kernel and Wasmtime. Use the `leansteady` CLI to open a Linux shell, or embed `LeanSteady.Sdk` to control Linux sessions from a .NET application.

**Active development.** APIs, CLI options, and implementation details may change without notice.

<p align="center">
  <img src="docs/images/distro-launcher.png" alt="LeanSteady's ARM64 distribution picker over an Ubuntu terminal" width="1000" />
  <br />
  <a href="docs/usage.md#mewui-desktop-distro-launcher">Run the MewUI desktop launcher sample</a>
</p>

## Features

- Interactive BusyBox shell with live kernel output.
- Boot from supported ARM64 root filesystems, including Debian, Alpine, Fedora, and Ubuntu.
- Pull public Docker Hub ARM64 images, list cached images, and run image commands with loopback TCP forwarding.
- Mount host directories with read-only or writable access.
- Connect guests to the network, forward TCP ports, and use SSH or SFTP with an OpenSSH public key.
- Launch guest commands from .NET and exchange files and streams through the SDK.
- Install the CLI as a .NET tool or connect a local MCP client to a Linux guest.

## Quick start

### Release archives

For a release with CLI assets, download `leansteady-win-x64.tar.gz` or `leansteady-linux-x64.tar.gz` and `leansteady-kernel.zip`. Extract the CLI archive and keep its Wasmtime library next to the executable. Extract the kernel ZIP into an `.artifacts/` directory beside the executable. [Download releases](https://github.com/rkttu/LeanSteady/releases)

From the directory that contains the executable, run `./leansteady --interactive .artifacts` on Linux or `./leansteady.exe --interactive .artifacts` in Windows PowerShell. At the BusyBox prompt, try `uname -m` and enter `exit` to shut down the guest.

### Build from source

Install the .NET 10 SDK and put Node.js 24 or later on PATH. These commands build the kernel bundle and open a BusyBox shell from a clean checkout. [Download .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0), [Download Node.js](https://nodejs.org/en/download)

```sh
git clone https://github.com/rkttu/LeanSteady.git
cd LeanSteady
dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive .artifacts
```

## CLI usage

Pass the prepared kernel directory as the final argument to `leansteady --interactive`. Add `--debian` after `--interactive` to download and boot the pinned Debian image, or use `--interactive --rootfs <path> .artifacts` to boot a compatible local ARM64 archive or disk image. Run `leansteady --help` for the option syntax. The usage guide covers [root filesystem formats](docs/usage.md#booting-from-a-rootfs-archive), [directory mounts](docs/usage.md#host-directory-mounts-and-read-only-access), and [networking](docs/usage.md#guest-network-access-through-kwnet).

Use `leansteady pull alpine`, `leansteady images`, and `leansteady run alpine uname -m` to try the Docker Hub image commands. The first run fetches a verified prepared kernel and uses the kwemu interpreter. [Image command syntax and service examples](docs/usage.md#docker-hub-images-and-loopback-services)

## .NET tool and MCP server

Pack `LeanSteady.Cli` from source and install it with `dotnet tool install`. Point a local MCP client at `leansteady --mcp <kernel-directory>` to boot a guest, run Linux commands, and transfer guest files. The same MCP command works with the Native AOT CLI. [Installation and MCP client setup](docs/mcp.md)

## SDK usage

Reference `src/LeanSteady.Sdk/LeanSteady.Sdk.csproj` from a .NET 10 application. With the boot files under `.artifacts/`, the following code boots the bundled guest and prints its architecture.

```csharp
using LeanSteady.Sdk;

await using var kernel = await LeanSteadyKernel.CompileAsync(".artifacts");
await using var linux = await kernel.BootAsync();
return await linux.RunAsync("/bin/uname", ["-m"],
    standardOutput: Console.OpenStandardOutput());
```

Use `BootRootfsAsync` to boot an imported distribution and `LeanSteadyBundle.BuildAsync` to prepare boot files from .NET. [SDK usage guide](docs/usage.md#linux-sessions-from-a-net-application), [Runnable samples](samples/)

Use `LeanSteady.Sdk.Oci` to pull pinned Docker Hub Linux ARM64 images and merge their layers into guest rootfs archives. The sample verifies Redis, Nginx and PostgreSQL through loopback forwards. [OCI image sample and C# example](samples/OciImages/Runner/README.md)

Run an Aspire AppHost with a Redis server in an ARM64 Linux guest on Windows. [Redis and Aspire sample](samples/RedisAspire/)

Add temporary Redis and PostgreSQL guests to an Aspire AppHost with `LeanSteady.Aspire`. The integration uses prepared guest assets and runs without Node.js or npm. [Package installation and example](docs/aspire.md)

Select `--jit` in the CLI or `KwemuExecutionMode.Jit` in the SDK to try kwemu JIT acceleration on the pinned kernel. The interpreter is the default. JIT benefits depend on the workload and how often it reuses compiled guest code. [JIT usage and limits](docs/usage.md#optional-kwemu-jit-acceleration), [ASLR and cross-process reuse](https://github.com/rkttu/LeanSteady/issues/3)

## Documentation

- [Usage guide](docs/usage.md) for kernel preparation, rootfs images, networking, and SDK examples.
- [Desktop distro launcher](docs/usage.md#mewui-desktop-distro-launcher) for booting Linux images from a MewUI window.
- [FAQ](FAQ.md) for architecture and comparisons with WSL and traditional VMs.
- [Release workflow](docs/releases.md) for release assets, corresponding source, and Native AOT dependencies.
- [Roadmap](docs/roadmap.md) for planned work and its acceptance criteria.
- [Verification](docs/verification.md) for test instructions and recorded results.

## Contributing

Build the solution with `dotnet build src/LeanSteady.slnx -c Release` and run the [verification steps](docs/verification.md#reproducing-verification-from-a-fresh-checkout) before submitting changes. [Report an issue](https://github.com/rkttu/LeanSteady/issues)

## License

The CLI uses AGPL-3.0-only. The SDK uses LGPL-3.0-only. The kernel, guest packages, and vendored components retain their respective licenses. [License details](LICENSE.md)
