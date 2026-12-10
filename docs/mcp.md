# LeanSteady .NET tool and local MCP server

## Installation from source

With the .NET 10 SDK, pack the CLI and install the resulting `LeanSteady.Cli` package from the local directory. Run these commands from the repository root. [.NET tool packaging](https://learn.microsoft.com/en-us/dotnet/core/tools/global-tools-how-to-create)

```sh
dotnet pack src/LeanSteady.Cli -c Release -o .artifacts/tool-pack
dotnet tool install LeanSteady.Cli --version 0.1.0 --source .artifacts/tool-pack --tool-path .artifacts/tools
.artifacts/tools/leansteady --help
```

On Windows, the launcher is `.artifacts/tools/leansteady.exe`. To install into the .NET global tools directory instead, use `--global` in place of `--tool-path .artifacts/tools`. For a repository-local installation, create a manifest with `dotnet new tool-manifest` and install with `--local` in place of `--tool-path .artifacts/tools`. Run the installed tool with `dotnet tool run leansteady` from the manifest's directory.

## Kernel preparation and client setup

Prepare a kernel directory with the installed CLI using `leansteady --prepare <kernel-directory>`, or extract `leansteady-kernel.zip` into that directory. The CLI uses `.artifacts` relative to its working directory if you omit the path. [Kernel preparation](usage.md#manual-bundle-builds-through-the-sdk)

The MCP client launches the server as a local process and communicates over standard input and output. Set the command to the absolute path of the installed tool launcher or Native AOT executable and pass the absolute path to the prepared kernel directory. This example uses the `mcpServers` format. [MCP stdio transport](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports#stdio)

```json
{
  "mcpServers": {
    "leansteady": {
      "command": "/absolute/path/to/.artifacts/tools/leansteady",
      "args": ["--mcp", "/absolute/path/to/kernel-directory"]
    }
  }
}
```

The bundled BusyBox guest is the default. To boot a compatible local ARM64 archive or disk image, use `"args": ["--mcp", "--rootfs", "/absolute/path/to/rootfs.tar.gz", "/absolute/path/to/kernel-directory"]`. Boot logs go to standard error. The server starts with no guest running and ends the guest session when the client disconnects. [Supported root filesystems](usage.md#booting-from-a-rootfs-archive)

## Guest tools

Each server process manages one guest. Guest tools address the Linux filesystem. The guest starts with host mounts and external networking disabled, and filesystem changes last for the session.

| Tool | Arguments and result |
| --- | --- |
| `guest_boot` | Waits for the guest command service. Calling it again reuses the running guest. |
| `guest_run` | Takes an absolute guest `executable` path, optional `arguments` array, `workingDirectory`, and UTF-8 `stdin`. Returns `exitCode`, `stdout`, `stderr`, and truncation flags. Use `/bin/sh` with `-c` to run shell syntax. |
| `guest_read_file` | Takes an absolute guest `path` and optional `encoding` (`utf8` or `base64`). Returns `content` in that encoding. |
| `guest_write_file` | Takes an absolute guest `path`, `content`, and optional `encoding` (`utf8` or `base64`). Creates or replaces the guest file and returns the number of bytes written. |
| `guest_shutdown` | Stops the guest and releases the session. `guest_boot` can then start a fresh session using the compiled kernel. |

For a first command, call `guest_boot`, then call `guest_run` with `{"executable":"/bin/uname","arguments":["-m"]}`. The guest reports `aarch64`. The first `guest_boot` can take longer while Wasmtime compiles and caches the kernel.

The command and file tools allow 30 seconds per operation once it starts. Command input and file transfers accept up to 64 KiB. Commands capture up to 64 KiB each from stdout and stderr, and report when they discard extra bytes. Use `base64` for binary files. A nonzero command exit returns the exit code and captured streams with the MCP error flag set.
