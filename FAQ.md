# LeanSteady FAQ

[한국어](FAQ.ko.md) | [README](README.md)

## WSL and LeanSteady

WSL integrates Linux distributions with Windows. WSL 2 runs the Linux kernel in a lightweight VM managed by Windows. WSL 1 uses a system call translation layer. LeanSteady runs its bundled unkernel Linux kernel as WebAssembly inside a .NET process through Wasmtime. The CLI starts an interactive guest, and the SDK lets an application manage guest sessions, run commands and exchange files and streams. [Microsoft's WSL architecture comparison](https://learn.microsoft.com/en-us/windows/wsl/compare-versions), [LeanSteady SDK example](README.md#linux-sessions-from-a-net-application)

## Full-system virtual machines

A full-system VM exposes virtual hardware such as CPUs, memory, disks and network devices. Its guest OS can boot through firmware or load a kernel directly, depending on the VM configuration. LeanSteady starts its bundled Linux kernel directly and connects the guest devices it supports to the host process. The root filesystem you supply contains the Linux userspace, and the guest architecture is AArch64. [QEMU system emulation](https://www.qemu.org/docs/master/system/introduction.html), [LeanSteady boot files](README.md#portable-boot-files-and-host-native-compilation)

## Root filesystem imports and session lifetime

WSL's `--import` command installs a named distribution. LeanSteady can boot a compatible Debian, Alpine, Fedora, or Ubuntu ARM64 archive for the current session. Examples include a gzip-compressed Debian `.wsl` archive, an Alpine minirootfs tarball, an exported Fedora Minimal filesystem, and an Ubuntu Base archive. It also supports compatible EROFS and ext4 root filesystem images. LeanSteady opens the input read-only and keeps changes to the guest's root filesystem in memory. Writes to a writable host directory mount persist on the host. [WSL import documentation](https://learn.microsoft.com/en-us/windows/wsl/use-custom-distro), [LeanSteady rootfs archive boot](README.md#booting-from-a-rootfs-archive), [Host directory mounts](README.md#host-directory-mounts-and-read-only-access)
