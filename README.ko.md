# LeanSteady

[English](README.md) | [자주 묻는 질문](FAQ.ko.md)

`leansteady` CLI와 `LeanSteady.Sdk`로 Linux 배포판을 WebAssembly에서 부팅할 수 있습니다. LeanSteady는 .NET 10, Wasmtime 50.0.1, unkernel `v0.3.0-261202-b033dc7`을 사용합니다. 번들에 포함된 AArch64 BusyBox 환경과 Debian, Alpine, Fedora, Ubuntu, openSUSE, Azure Linux 4.0, Arch Linux ARM, Kali, Gentoo, Oracle Linux, CentOS Stream, AlmaLinux, Rocky Linux의 ARM64 rootfs를 부팅할 수 있습니다. [unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7), [Wasmtime NuGet 패키지](https://www.nuget.org/packages/Wasmtime/50.0.1)

**개발 진행 중.** API와 CLI 옵션 등 세부 사양은 사전 예고 없이 바뀔 수 있습니다.

`dotnet build src/LeanSteady.slnx`로 `LeanSteady.Cli`와 `LeanSteady.Sdk`를 빌드할 수 있습니다. 저장소에서는 `dotnet run --project src/LeanSteady.Cli -- --help`로 사용법을 확인합니다. 빌드한 CLI는 `leansteady` 실행 파일로 사용할 수 있습니다. Windows에서는 `leansteady.exe`를 실행합니다.

## .NET 애플리케이션에서 Linux 세션 사용

`leansteady --prepare .artifacts` 또는 `LeanSteadyBundle.BuildAsync`로 부팅 파일을 준비한 뒤 .NET 10 프로젝트에서 `src/LeanSteady.Sdk/LeanSteady.Sdk.csproj`를 참조합니다. `dotnet pack src/LeanSteady.Sdk -c Release`로 로컬 NuGet 패키지를 만들 수 있습니다. 다음 예제는 커널을 컴파일하고 Linux를 부팅한 뒤 게스트 파일을 만들어 명령의 표준 입력으로 보냅니다. [unkernel 프로그램과 파이프 API](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/2.programs.md)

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

`BootAsync`는 게스트가 명령을 실행할 수 있을 때 완료합니다. 시작 제한 시간과 실시간 부팅 로그를 받을 콘솔 스트림을 지정할 수 있습니다. `RunAsync`는 프로그램과 인수 목록을 받아 표준 입력, 표준 출력, 표준 오류를 각각 바이너리 스트림으로 전달하고 Linux 종료 코드를 반환합니다. 셸 문법을 사용하려면 실행할 프로그램으로 셸을 지정합니다. 호출자가 스트림을 관리합니다. 파일 API는 게스트의 절대 경로를 사용하며 세션은 한 번에 명령 하나를 실행합니다. 부팅할 때마다 initramfs에서 새 파일 시스템을 구성합니다. [unkernel kwtty 프로토콜](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/src/kwtty.c)

## 호스트 아키텍처별 커널 사전 컴파일

준비한 `unkernel-asyncify.wasm`과 `boot/initrd`를 함께 배포할 수 있습니다. x64와 ARM64 호스트에서 같은 파일과 API를 사용하고 Wasmtime은 호스트 운영체제와 아키텍처에 맞는 네이티브 라이브러리를 로드합니다. 게스트 사용자 공간은 AArch64를 사용합니다. `CompileAsync`는 첫 부팅 전에 호출할 수 있으며 별도 프로세스에서 디스크 캐시를 채우는 데도 사용할 수 있습니다. 캐시의 네이티브 코드는 호스트 운영체제, CPU, Wasmtime 설정이 호환되는 환경에서 재사용합니다. 한 프로세스에서는 컴파일한 커널로 세션 하나를 실행하고 해당 세션을 정리한 뒤 다시 부팅할 수 있습니다. [Wasmtime 사전 컴파일](https://docs.wasmtime.dev/examples-pre-compiling-wasm.html), [Wasmtime NuGet 패키지](https://www.nuget.org/packages/Wasmtime/50.0.1)

## GitHub 릴리스에 검증한 커널 번들 첨부

`LeanSteady kernel bundle` 워크플로는 `v*` 태그를 푸시하거나 Actions 탭에서 수동으로 실행할 수 있습니다. 워크플로는 바이너리 `leansteady-kernel.zip`과 대응 소스 `leansteady-kernel-sources.tar.gz`를 만들고 각각의 SHA-256 파일을 생성합니다. Windows x64와 Linux x64에서 바이너리 ZIP의 체크섬과 CLI 및 SDK 부팅을 검증합니다. Linux 작업은 소스 아카이브가 바이너리 ZIP, 고정한 소스 체크섬, LeanSteady 커밋과 일치하는지도 확인합니다. [워크플로](.github/workflows/kernel-bundle.yml), [소스 버전과 체크섬](.github/kernel-sources.json)

소스 아카이브에는 Linux 원본 트리, unkernel 패치와 빌드 스크립트, BusyBox와 Alpine 빌드 입력, 게스트 도구와 드라이버 입력, 바이너리를 만든 LeanSteady 소스가 들어갑니다. `SOURCE-MANIFEST.json`에서 바이너리 ZIP의 SHA-256과 각 소스의 출처를 확인할 수 있습니다. 검증을 통과한 태그 실행은 파일 네 개를 같은 릴리스에 첨부합니다. 릴리스가 없으면 초안을 만들고, 브랜치에서 수동 실행하면 워크플로 산출물에 파일을 보관합니다. [소스 패키징](.github/scripts/kernel_sources.py), [unkernel 라이선스 고지](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/THIRD-PARTY.md), [GitHub 릴리스 관리](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)

2026년 12월 8일 GitHub Actions에서 빌드를 마쳤고 Ubuntu x64와 Windows x64에서 CLI와 SDK 검증을 통과했습니다. 태그 실행은 커널 ZIP과 대응 소스 아카이브, 각 SHA-256 파일을 검증용 릴리스 초안에 첨부했습니다. 초안에서 네 파일을 다시 내려받아 GitHub의 체크섬과 일치하는지 확인했습니다. 내려받은 소스 아카이브가 해당 커널 ZIP에 대응하는지도 확인했습니다. 이 실행에는 버전을 고정한 업스트림 Wasm 릴리스를 사용했습니다. [Actions 실행 결과](https://github.com/rkttu/LeanSteady/actions/runs/48069261375), [검증용 릴리스 초안](https://github.com/rkttu/LeanSteady/releases/tag/untagged-bcc3e793cc5cf3c6a9a7)

## SDK API로 커널 번들 수동 빌드

Node.js 24 이상을 PATH에서 실행할 수 있으면 .NET 애플리케이션에서 부팅 파일을 준비하고 필요에 따라 ZIP과 체크섬도 만들 수 있습니다. 다음 코드는 부팅 파일을 `.artifacts`에 저장하고 배포 파일을 `.artifacts/release/`에 저장합니다. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

```csharp
using LeanSteady.Sdk;

await LeanSteadyBundle.BuildAsync(".artifacts",
    archivePath: ".artifacts/release/leansteady-kernel.zip",
    report: Console.WriteLine);
```

저장소 루트에서 `dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts .artifacts/release/leansteady-kernel.zip`을 실행하면 같은 API를 호출합니다. ZIP 경로를 생략하면 부팅 파일을 준비합니다. `--prepare`는 공식 `unkernel-up.wasm`의 SHA-256과 Binaryen 132.0.0 패키지의 SHA-512를 확인한 뒤 파일을 생성합니다. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

## 새 작업 폴더에서 검증 재현

전체 검증은 .NET 10 SDK와 Node.js 24 이상을 사용합니다. Windows에서는 npm으로 잠금 파일에 지정한 `node-pty`를 복원합니다. Linux와 WSL에서는 util-linux의 `script`와 GNU Coreutils의 `stty`를 사용합니다. 저장소 루트에서 다음 명령으로 검증을 시작할 수 있습니다. [node-pty](https://github.com/microsoft/node-pty), [util-linux `script`](https://man7.org/linux/man-pages/man1/script.1.html)

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --verify
```

`--verify`는 커널을 준비하고 CLI 자동 부팅과 BusyBox 셸의 마운트 네 개를 검증합니다. 이어서 `LeanSteadyDiagnostics.VerifyAsync`로 게스트 파일 전송, 양방향 명령 파이프, TCP 포트 포워딩, 취소와 재부팅을 확인합니다. 검증에 실패하면 0이 아닌 종료 코드를 반환합니다. 산출물 디렉터리의 `verification/` 아래 `boot.log`, `mounts.log`, `sdk.log`를 기록합니다. 기존 번들을 검증할 때는 `--verify --skip-prepare <산출물 디렉터리>`, 부팅만 검증할 때는 `--test <산출물 디렉터리>`를 사용합니다. 빌드한 호스트에는 터미널 검증 리소스가 포함되므로 저장소 밖에서도 실행할 수 있습니다. [호스트 검증 구현](src/LeanSteady.Cli/Verification/HostVerification.cs)

산출물을 준비한 뒤 저장소 루트에서 `dotnet run --file samples/SdkDemo.cs -c Release`로 SDK 진단 예제를 실행할 수 있습니다. Unix에서는 shebang으로 `./samples/SdkDemo.cs`를 직접 실행할 수도 있습니다. 첫 번째 인수로 산출물 디렉터리를 지정할 수 있습니다. [SDK 예제](samples/SdkDemo.cs), [.NET File-based App 문서](https://learn.microsoft.com/en-us/dotnet/core/sdk/file-based-apps)

## 호스트 터미널에서 BusyBox 셸 접속

터미널에서 다음 명령을 실행하면 BusyBox 셸에 접속합니다. Unix 호스트에서는 `stty`로 터미널 설정을 바꾸고 종료 시 복원합니다.

```powershell
dotnet run -c Release --project src/LeanSteady.Cli -- --interactive
```

`~ #` 프롬프트에서 `uname -m`이나 `ls /`처럼 게스트에서 실행할 명령을 입력할 수 있습니다. `Ctrl+C`로 게스트의 포그라운드 명령을 중단합니다. `exit`를 입력하거나 빈 프롬프트에서 `Ctrl+D`를 누르면 게스트가 전원을 내리고 호스트 터미널로 돌아옵니다. 대화형 모드는 게스트가 종료될 때까지 실행합니다.

호스트가 부팅 환경 준비, 커널 로드, 장치 초기화 상태를 각 단계에서 출력합니다. 커널 로드가 길어지면 3초 간격으로 경과 시간을 표시합니다. `[host] Starting Linux.` 다음에는 게스트가 WASI를 통해 커널 메시지를 콘솔에 직접 보냅니다. `--test`도 부팅 출력을 받는 대로 표시합니다.

Wasmtime은 산출물 디렉터리의 `wasmtime-cache/`에 컴파일 결과를 저장합니다. 기본 경로는 `.artifacts/wasmtime-cache/`입니다. 호환되는 캐시 항목이 있으면 다음 실행에서 재사용합니다. `Kernel loaded in` 메시지로 커널 로드 시간을 확인할 수 있습니다. 캐시를 사용할 수 없거나 게스트의 쓰기 가능한 마운트와 경로가 겹치면 새로 컴파일해 부팅합니다. [Wasmtime 캐시 설정](https://docs.wasmtime.dev/cli-cache.html)

## Host 터미널에서 Debian 부팅

기존 커널 번들을 준비한 뒤 `--debian`을 지정하면 Debian 로그인 셸을 엽니다.

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --debian
```

Host는 커널과 같은 unkernel 릴리스의 Debian 13.7 ARM64 이미지를 내려받고 SHA-256을 확인합니다. 다음 부팅부터는 산출물 디렉터리의 `distros/<unkernel 릴리스>/debian.erofs`를 재사용합니다. `--interactive --rootfs <경로>`로 같은 릴리스의 `alpine.erofs`를 비롯한 로컬 이미지를 지정할 수 있습니다. 기존 `--interactive --debian --image <경로>` 구문도 지원합니다. 디스크 이미지는 Debian 또는 Alpine ARM64 rootfs와 unkernel 부팅 구성을 포함하며 `kwroot` 볼륨 레이블을 갖춘 EROFS 또는 ext4 형식을 사용합니다. [unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7), [unkernel 디스크 문서](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/6.disks.md)

Debian 셸에서 `cat /etc/os-release`와 `dpkg --print-architecture`를 실행할 수 있습니다. Debian 디스크 이미지로 부팅하면 `exit` 후 로그인 셸을 다시 시작합니다. `sudo /usr/local/sbin/poweroff`로 게스트를 종료합니다. `--debian`이나 `--rootfs <경로>` 뒤에 `--network`, `--forward`, `--mount`를 함께 지정할 수 있습니다. 호스트 디렉터리 마운트는 `Rootfs host mounts are ready.` 로그를 출력한 뒤 사용할 수 있습니다.

## SDK에서 루트 파일 시스템 부팅

`BootRootfsAsync`는 ARM64 루트 파일 시스템 이미지나 아카이브로 부팅합니다. 게스트 명령 서비스가 응답하면 `LeanSteadySession`을 반환합니다. 기존 `BootDebianAsync` 호출은 `BootRootfsAsync`로 바꿀 수 있습니다. `imagePath`를 생략하면 CLI의 `--debian` 옵션과 같은 기본 이미지 캐시를 사용합니다. [SDK 부팅 API](src/LeanSteady.Sdk/LeanSteadyKernel.cs)

```csharp
await using var kernel = await LeanSteadyKernel.CompileAsync(".artifacts");
await using var linux = await kernel.BootRootfsAsync();
await linux.ReadFileAsync("/etc/os-release", Console.OpenStandardOutput());
```

루트 파일 시스템에서 부팅한 세션은 `RunAsync`, `ReadFileAsync`, `WriteFileAsync`, `ForwardTcp`를 지원합니다. 디스크 이미지로 부팅한 게스트에는 512 MiB를 할당합니다. Host는 원본 이미지를 읽기 전용으로 열고 게스트 루트 파일 시스템의 변경 사항을 세션 동안 메모리에 보관합니다. `StartSshAsync`는 번들 BusyBox에 SSH 서버를 구성합니다. 가져온 게스트에서 따로 실행한 SSH 서버에 접속할 때는 `ForwardTcp`를 사용합니다. [SDK 세션 API](src/LeanSteady.Sdk/LeanSteadySession.cs)

## Rootfs 아카이브 부팅

CLI와 SDK는 지원하는 ARM64 rootfs를 `.tar`, `.tar.gz`, `.tgz`로 불러옵니다. gzip tar 형식의 Debian `.wsl`도 지원합니다. `/etc`, `/usr`, `/bin/sh`에 해당하는 경로가 아카이브 루트에서 시작하는 파일을 사용합니다. 커널 번들을 준비한 뒤 CLI에 아카이브 경로를 지정합니다. [Alpine ARM64 minirootfs](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/aarch64/), [Debian WSL 배포 파일](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json#L160-L172), [Fedora Minimal 컨테이너 이미지](https://quay.io/repository/fedora/fedora-minimal)

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --rootfs ./alpine-minirootfs-3.24.4-aarch64.tar.gz
```

SDK에서는 `BootRootfsAsync(imagePath: "./alpine-minirootfs-3.24.4-aarch64.tar.gz")`로 같은 경로를 전달합니다. Alpine에서 `apk --print-arch`를 실행하면 `aarch64`를 확인할 수 있습니다. 게스트는 tar를 메모리에 풀고 UID와 GID, 권한, 수정 시각, 심볼릭 링크, 하드링크를 복원합니다. 압축 입력은 호스트의 임시 tar 파일을 거칩니다. 게스트가 쓴 파일과 임시 tar는 세션을 종료하면 정리합니다. 큰 rootfs를 사용할 때는 디스크에서 읽는 EROFS 또는 ext4 이미지를 사용할 수 있습니다. [SDK 부팅 API](src/LeanSteady.Sdk/LeanSteadyKernel.cs), [루트 파일 시스템 FAQ](FAQ.ko.md#루트-파일-시스템-가져오기와-세션-수명)

tar에서 부팅할 때는 unkernel이 로그인 셸과 SDK 명령 서비스를 시작합니다. Host 콘솔에서 `exit`를 입력하면 게스트를 종료합니다. 기존 `--network`, `--forward`, `--mount` 옵션을 함께 사용할 수 있습니다.

업스트림 `alpine.erofs`의 로그인 셸은 일반 사용자로 시작합니다. 이 이미지의 게스트는 `/usr/local/sbin/poweroff`로 종료합니다. 호스트 디렉터리를 마운트한 뒤에도 게스트 파일 권한이 적용됩니다. 게스트의 root 권한으로 쓰는 명령은 업스트림 이미지에서 `sudo -n`으로 실행할 수 있습니다. [unkernel Alpine 부팅 구성](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/distro/alpine/rootfs/etc/inittab)

Ubuntu는 `ubuntu-base-24.04.5-base-arm64.tar.gz`와 같은 ARM64 Ubuntu Base 아카이브로 부팅할 수 있습니다. CLI의 `--interactive --rootfs` 또는 SDK의 `imagePath`에 내려받은 파일을 그대로 전달합니다. 게스트에서 `dpkg --print-architecture`를 실행하면 `arm64`를 확인할 수 있습니다. [Ubuntu Base 24.04 LTS 다운로드](https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/)

## Fedora ARM64 루트 파일 시스템 내보내기

Podman을 사용할 수 있는 POSIX 셸에서 다음 명령을 실행하면 Fedora Minimal 44의 파일 시스템을 tar로 내보낼 수 있습니다. 생성한 `./fedora-44-aarch64-rootfs.tar` 경로를 `--interactive --rootfs`나 `BootRootfsAsync(imagePath: ...)`에 전달합니다. [Fedora Minimal 컨테이너 이미지](https://quay.io/repository/fedora/fedora-minimal), [Podman 내보내기](https://docs.podman.io/en/latest/markdown/podman-export.1.html)

```sh
container=$(podman create --platform linux/arm64 quay.io/fedora/fedora-minimal:44 /bin/sh)
podman export --output ./fedora-44-aarch64-rootfs.tar "$container"
podman rm "$container"
```

## openSUSE, Azure Linux, Arch, Kali, Gentoo의 ARM64 rootfs 준비

아래에서 준비한 아카이브를 CLI의 `--interactive --rootfs <경로>`나 SDK의 `BootRootfsAsync`에 전달합니다. 컨테이너 이미지는 Fedora 내보내기 절차에서 이미지 참조와 출력 파일 이름을 바꿔 사용할 수 있습니다.

| 배포판 | ARM64 배포원 | 예제 아카이브 이름 |
| --- | --- | --- |
| openSUSE Tumbleweed | `registry.opensuse.org/opensuse/tumbleweed:latest` [openSUSE 레지스트리](https://registry.opensuse.org/) | `opensuse-arm64-rootfs.tar` |
| Azure Linux 4.0 | `mcr.microsoft.com/azurelinux/core:4` [Microsoft 이미지 문서](https://learn.microsoft.com/en-us/azure/azure-linux/container-images-overview) | `azurelinux-4-arm64-rootfs.tar` |
| Kali Linux | `docker.io/kalilinux/kali-rolling:latest` [Kali 이미지](https://www.kali.org/docs/containers/official-kalilinux-docker-images/) | `kali-arm64-rootfs.tar` |
| Arch Linux ARM | 범용 AArch64 아카이브 [Arch Linux ARM 다운로드](https://archlinuxarm.org/platforms/armv8/generic) | `arch-arm64-rootfs.tar` |
| Gentoo | ARM64 OpenRC Stage 3 [Gentoo 배포 파일](https://distfiles-cdn.gentoo.org/releases/arm64/autobuilds/current-stage3-arm64-openrc/) | `gentoo-arm64-rootfs.tar` |

범용 Arch Linux ARM 아카이브에는 보드용 커널과 펌웨어가 들어 있습니다. 두 디렉터리를 제외한 유저랜드를 GNU 형식 tar로 복사하면 메모리 가져오기 한도에 맞출 수 있습니다. 이 복사본은 파일 소유권과 권한 비트를 보존하며 PAX 확장 속성은 제외합니다. `bsdtar`를 사용하거나 Windows의 `tar.exe`에 같은 옵션을 지정합니다. Gentoo Stage 3는 `.tar.xz` 압축을 풀어 tar로 준비합니다.

```sh
bsdtar --format=gnutar -cf arch-arm64-rootfs.tar --exclude './boot' --exclude './usr/lib/firmware' "@ArchLinuxARM-aarch64-latest.tar.gz"
xz -dc stage3-arm64-openrc-20261206T234605Z.tar.xz > gentoo-arm64-rootfs.tar
```

## RHEL 계열 ARM64 컨테이너 내보내기

아래 이미지 참조와 출력 파일 이름으로 Fedora와 같은 내보내기 절차를 실행합니다. 생성한 tar를 CLI의 `--interactive --rootfs <경로>` 또는 SDK의 `BootRootfsAsync(imagePath: ...)`에 전달합니다. [Fedora 내보내기 절차](#fedora-arm64-루트-파일-시스템-내보내기)

| 배포판 | ARM64 이미지 참조 | 예제 아카이브 이름 |
| --- | --- | --- |
| Oracle Linux | `docker.io/library/oraclelinux:9-slim` [Oracle 이미지 문서](https://docs.oracle.com/en/operating-systems/oracle-linux/docker/docker-WorkingWithContainersandImages.html) | `oracle-linux-9-arm64-rootfs.tar` |
| CentOS Stream | `quay.io/centos/centos:stream9` [CentOS 레지스트리](https://quay.io/repository/centos/centos) | `centos-stream-9-arm64-rootfs.tar` |
| AlmaLinux | `quay.io/almalinuxorg/9-minimal:latest` [AlmaLinux 이미지 문서](https://wiki.almalinux.org/containers/docker-images) | `almalinux-9-arm64-rootfs.tar` |
| Rocky Linux | `quay.io/rockylinux/rockylinux:9-minimal` [Rocky Linux 레지스트리](https://quay.io/repository/rockylinux/rockylinux) | `rocky-linux-9-arm64-rootfs.tar` |

## 예제용 루트 파일 시스템 다운로드

예제에서 공통으로 읽는 설정 파일에 2026년 12월 9일 기준 ARM64 rootfs 다운로드 URL, 저장할 파일 이름, SHA-256 체크섬을 모았습니다. 예제에 `--download`를 지정하면 `<아티팩트 디렉터리>/rootfs/<배포판>/`에 파일을 내려받거나 체크섬이 일치하는 파일을 재사용한 뒤 경로를 출력합니다. Kali와 Oracle Linux는 익명 Docker Hub 토큰으로 지정한 레지스트리 레이어를 받습니다. 예제는 `Utf8JsonReader`로 설정을 읽고, 빌드와 게시 과정에서 설정 파일을 실행 파일 옆에 복사합니다. [루트 파일 시스템 설정](samples/rootfs.json), [Docker 레지스트리 인증](https://docs.docker.com/reference/api/registry/auth/)

Alpine을 내려받은 뒤 같은 예제에 파일 경로를 전달하면 부팅할 수 있습니다.

```sh
dotnet run --file samples/AlpineDemo.cs -- .artifacts --download
dotnet run --file samples/AlpineDemo.cs -- .artifacts .artifacts/rootfs/alpine/alpine-minirootfs-3.25.0-aarch64.tar.gz
```

Arch Linux ARM 미러는 같은 URL에서 최신 아카이브를 제공합니다. 미러가 새 파일을 배포하면 해당 아카이브를 확인한 뒤 설정 파일의 체크섬을 갱신합니다. Arch Linux ARM과 Gentoo는 다음 문서에 나온 절차로 아카이브를 준비한 뒤 예제에 전달합니다. [Arch Linux ARM과 Gentoo 준비 절차](#opensuse-azure-linux-arch-kali-gentoo의-arm64-rootfs-준비)

## 루트 파일 시스템 실행 예제

저장소 루트에서 다음 파일 기반 앱을 실행하면 `/etc/os-release`를 읽고 게스트 아키텍처를 출력하며 명령 입출력을 확인할 수 있습니다. Debian 예제는 이미지 경로를 생략하면 기본 이미지를 사용합니다. Unix에서는 shebang으로 각 `.cs` 파일을 직접 실행할 수 있습니다.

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

## BusyBox 셸의 외부 네트워크 접속

`dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --network`로 셸을 시작하면 게스트에서 외부 네트워크에 접속할 수 있습니다. SDK에서는 `BootAsync(enableNetwork: true)`를 호출합니다. 두 방식 모두 업스트림 unkernel 네트워크 스택을 통해 게스트 IPv4와 DNS를 호스트의 TCP 및 UDP 소켓에 연결합니다. 네트워크 모드에는 PATH에서 실행할 수 있는 Node.js 24 이상이 필요합니다. 게스트의 외부 접속은 호스트 프로세스가 접근할 수 있는 네트워크를 사용합니다. [unkernel 네트워크 백엔드](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/4.network.md)

BusyBox에서 다음 명령을 실행하면 Example Domain이 반환한 HTML 제목을 출력합니다.

```sh
wget -qO- -T 15 http://www.example.com/ | grep -o '<title>[^<]*</title>'
```

저장소 루트에서 `dotnet run --file samples/NetworkDemo.cs -c Release`로 같은 HTTP 요청을 SDK에서 실행할 수 있습니다. Windows x64와 WSL Ubuntu x64에서 SDK 예제와 대화형 셸 모두 `<title>Example Domain</title>`을 받았습니다. [네트워크 예제](samples/NetworkDemo.cs)

## 호스트에서 게스트 서버로 TCP 포트 포워딩

`dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --forward 8080:8000`으로 셸을 시작합니다. 호스트는 IPv4 루프백 `127.0.0.1:8080`에서 연결을 받고 vsock으로 게스트의 `127.0.0.1:8000`에 전달합니다. `--forward`를 반복해 여러 포트를 지정할 수 있습니다. 호스트 포트에 `0`을 지정하면 운영체제가 빈 포트를 할당하고 호스트가 로그에 출력합니다. 외부 네트워크 모드를 끈 상태에서도 포트 포워딩을 사용할 수 있습니다. [unkernel vsock CONNECT](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/8.vsock.md)

다음 명령으로 BusyBox에서 HTTP 서버를 시작한 뒤 다른 호스트 터미널에서 `curl http://127.0.0.1:8080/`을 실행하면 `hello`를 받습니다.

```sh
busybox nc -lk -s 127.0.0.1 -p 8000 -e /bin/sh -c \
  'while IFS= read -r line && [ "$line" != "$(printf "\r")" ]; do :; done; printf "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nhello\n"'
```

SDK에서는 `await using var forward = linux.ForwardTcp(guestPort: 8000)`으로 포트를 열고 `forward.HostPort`에서 할당된 번호를 읽을 수 있습니다. 포워더는 여러 연결을 동시에 처리합니다. 한쪽이 송신을 종료한 뒤에도 반대 방향의 데이터는 계속 전달합니다. 포워더나 Linux 세션을 정리하면 수신 포트와 활성 연결도 닫습니다. [SDK API](src/LeanSteady.Sdk/LeanSteadySession.cs)

## 공개 키를 사용하는 SSH와 SFTP 접속

`--ssh`에 OpenSSH 공개 키 파일 `.pub`을 지정하면 호스트가 게스트를 부팅하고 `127.0.0.1:2222`를 게스트 SSH 서버에 연결합니다. 일치하는 개인 키는 호스트의 SSH 및 SFTP 클라이언트에서 사용합니다. 호스트는 세션의 서버 키를 기록한 `known_hosts` 파일 경로를 출력합니다. 이 파일로 접속할 서버의 신원을 검증할 수 있습니다. [OpenSSH 서버 설정](https://man.openbsd.org/sshd_config)

```sh
# 저장소 루트에서 게스트를 시작합니다.
dotnet run --project src/LeanSteady.Cli -c Release -- --ssh ~/.ssh/id_ed25519.pub --port 2222

# 다른 호스트 터미널에서 known_hosts 변수에 출력된 경로를 지정합니다.
ssh -p 2222 -i ~/.ssh/id_ed25519 -o StrictHostKeyChecking=yes -o "UserKnownHostsFile=$known_hosts" root@127.0.0.1
sftp -P 2222 -i ~/.ssh/id_ed25519 -o StrictHostKeyChecking=yes -o "UserKnownHostsFile=$known_hosts" root@127.0.0.1
```

게스트의 `root` 계정은 등록한 공개 키로 인증합니다. SSH와 SFTP는 같은 vsock 포워딩을 사용합니다. 첫 실행에서 호스트가 Alpine aarch64용 OpenSSH와 런타임 라이브러리를 내려받고 체크섬을 검증합니다. 다음 세션은 산출물 디렉터리의 `ssh-packages/`에 저장한 파일을 재사용합니다. 게스트에서도 외부 네트워크에 접속하려면 `--port` 뒤에 `--network`를 추가할 수 있습니다. [Alpine OpenSSH 서버 패키지](https://pkgs.alpinelinux.org/package/v3.24/main/aarch64/openssh-server)

SDK에서는 부팅 후 `await using var ssh = await linux.StartSshAsync(publicKey, hostPort: 2222)`로 서버를 시작할 수 있습니다. `ssh.KnownHostsEntry`로 서버 신원을 검증합니다. 호스트 포트에 `0`을 지정하면 `ssh.HostPort`에서 할당된 번호를 확인할 수 있습니다. `ssh`를 정리하면 포워딩과 게스트 SSH 수신 포트가 닫힙니다. [SDK API](src/LeanSteady.Sdk/LeanSteadySession.cs)

## 호스트 디렉터리별 마운트 경로와 읽기 전용 설정

공유할 호스트 디렉터리마다 `--mount`를 한 번씩 지정합니다. 다음 명령은 BusyBox에서 `/work/input`의 파일을 읽고 `/work/output`에 파일을 쓸 수 있도록 두 디렉터리를 마운트합니다. `--at`과 `--read-only`는 바로 앞의 `--mount`에 적용합니다.

```powershell
dotnet run -c Release --project src/LeanSteady.Cli -- --interactive --mount ./samples --at /work/input --read-only --mount ./out --at /work/output
```

`--at`을 생략하면 `/mnt/host`에 마운트합니다. 게스트 경로는 서로 다른 Linux 절대 경로로 지정합니다. 공백이 있는 호스트 또는 게스트 경로는 따옴표로 감쌉니다. 게스트 경로가 중첩되면 상위 경로부터 마운트합니다. 마운트 지점이 없으면 해당 경로를 포함하는 파일 시스템에 디렉터리를 생성합니다. BusyBox에서 `ls /work/input`으로 입력 폴더를 확인할 수 있습니다. `printf 'hello\n' > /work/output/guest.txt`를 실행하면 호스트의 `out`에 `guest.txt`를 바로 씁니다.

게스트의 마운트와 호스트 파일 서버가 모두 `--read-only`를 적용합니다. .NET 프로세스는 자기 계정의 파일 권한을 사용해 unkernel의 vsock과 9P2000.L로 디렉터리를 공유합니다. 일반 파일의 읽기, 쓰기, 생성, 삭제와 디렉터리의 조회, 생성, 삭제를 지원합니다. 경로를 조회할 때 심볼릭 링크와 Windows 재분석 지점을 건너뜁니다. 번들 마운트 도구는 게스트에서 조회한 파일 이름과 속성을 최대 1초 동안 캐시합니다. [unkernel 호스트 마운트](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/7.mounts.md)

## .NET 프로세스 안에서의 Linux 태스크 전환

업스트림 JavaScript 호스트는 JSPI로 Wasm 호출 스택을 중단하고 재개합니다. SDK는 번들을 빌드할 때 릴리스 모듈에 Binaryen Asyncify를 적용합니다. Linux가 `unkernel.wasm_switch_to`를 호출하면 C# 호스트가 전환 전 태스크의 호출 스택을 별도 Wasm 메모리에 저장합니다. 새 태스크는 `ret_from_fork`로 시작하고 중단한 태스크는 저장한 스택을 복원해 재개합니다. BusyBox의 게스트 RAM은 128 MiB이며 Debian의 게스트 RAM은 512 MiB입니다. 두 모드 모두 호출 스택에 32 MiB를 따로 할당합니다. Wasmtime의 WASI Preview 1 구현은 시계와 콘솔 입출력을 처리하고 읽기 전용 디렉터리에서 initramfs를 읽습니다. 대화형 셸은 `/dev/hvc0`을 제어 터미널로 사용합니다. [unkernel 호스트 ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/js/core/kernel.ts), [Binaryen Asyncify 구현](https://github.com/WebAssembly/binaryen/blob/version_132/src/passes/Asyncify.cpp)

## 부팅 검증 범위

스모크 테스트는 `/proc` 마운트, `Linux 7.3.4+` 및 `aarch64` 출력, 백그라운드 `sleep` 종료, 게스트 전원 종료와 종료 코드 0을 확인합니다. 태스크 전환과 스택 재개가 실제로 일어났는지도 호스트 카운터로 확인합니다. PoC는 단일 가상 CPU와 AArch64 인터프리터를 사용해 번들 BusyBox 환경을 실행합니다. [unkernel 기본 initramfs](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/base/initramfs/init)

Windows x64에서 스모크 테스트를 통과했습니다. 같은 호스트 DLL을 WSL의 Ubuntu x64에서도 실행해 게스트 명령 수행과 종료 코드 0을 확인했습니다. 두 터미널에서 명령 입력과 게스트의 `Ctrl+C` 처리, 종료 후 호스트 터미널 설정 복원도 확인했습니다.

Windows x64와 WSL Ubuntu x64에서 공유 디렉터리를 검증했습니다. 게스트가 실행 중일 때 양쪽에서 각각 만든 파일을 반대편에서 읽었고, 게스트에서 1.25 MiB 파일을 쓰고 다시 읽어 내용을 비교했습니다.

Windows x64와 WSL Ubuntu x64에서 `leansteady --verify` 검증을 통과했습니다. SDK 진단에서는 1 MiB가 넘는 바이너리 파일의 읽기와 쓰기, 실시간 양방향 명령 파이프, 표준 오류 분리, 종료 코드 7, 명령 취소와 재부팅을 확인했습니다. NuGet 패키지를 참조한 앱을 `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64` 대상으로 게시하고 각 대상에 맞는 Wasmtime 네이티브 라이브러리를 확인했습니다. 부팅과 명령 실행은 두 x64 환경에서 검증했습니다. [Wasmtime NuGet 패키지](https://www.nuget.org/packages/Wasmtime/50.0.1)

LeanSteady 이름으로 Windows x64와 WSL Ubuntu x64에서 Release 빌드와 CLI 검증을 통과했습니다. Windows에서 `leansteady-kernel.zip`과 SHA-256 파일을 생성해 검증했고, 별도 .NET 앱에서 로컬 `LeanSteady.Sdk` 패키지를 복원해 Debian `.wsl` 아카이브를 부팅했습니다. WSL에서 파일 기반 SDK 예제로 Debian `.tar` 부팅과 외부 HTTP 요청을 각각 확인했습니다. [Debian SDK 예제](samples/DebianDemo.cs), [네트워크 SDK 예제](samples/NetworkDemo.cs)

두 환경에서 읽기 전용과 쓰기 가능한 마운트를 한 세션에서 실행했습니다. 게스트가 읽기 전용 공유를 쓰기 가능한 모드로 다시 열어도 호스트 파일 서버가 변경을 거부했습니다. WSL에서는 마운트 네 개를 연결해 중첩 경로와 병렬 파일 전송을 확인하고, 일부 마운트를 해제한 뒤 나머지 마운트에서 파일을 읽고 썼습니다.

SDK는 지정한 버전의 업스트림 바이너리를 내려받습니다. 호스트의 기본 산출물 경로는 `.artifacts/`입니다. 업스트림 저장소에서 바이너리의 라이선스와 외부 구성 요소 고지를 확인할 수 있습니다. [unkernel 라이선스와 고지](https://github.com/pithings/unkernel/tree/v0.3.0-261202-b033dc7#-license)

## 루트 파일 시스템 부팅과 세션 검증 결과

Windows x64와 WSL Ubuntu x64에서 Debian 13.7 EROFS 이미지로 Host 로그인 셸과 SDK 세션을 부팅했습니다. `/etc/os-release`의 `ID=debian`, `dpkg --print-architecture`의 `arm64` 출력, SDK 명령의 표준 입력과 출력 왕복을 확인했습니다. 두 환경에서 Host의 읽기 전용 마운트는 쓰기를 거부했고 쓰기 가능한 마운트는 게스트가 쓴 파일을 호스트에 전달했습니다. vsock으로 포워딩한 HTTP 서버가 응답했고 게스트는 종료 코드 0을 반환했습니다. [Debian SDK 예제](samples/DebianDemo.cs)

Windows에서는 검증한 EROFS 캐시를 다시 내려받지 않고 재사용했습니다. SDK로 게스트 루트 파일을 읽고 쓴 다음 두 번째 부팅에서 이전 세션의 변경 사항이 사라진 것을 확인했습니다. 같은 커널에서 BusyBox도 다시 부팅했습니다. WSL에서는 로컬 `kwroot` ext4 이미지로도 부팅했고 `curl`로 Example Domain의 HTML 제목을 받았습니다. 두 환경의 Release 빌드와 `leansteady --verify --skip-prepare` 검증이 통과했습니다. [Rootfs 부팅 API](src/LeanSteady.Sdk/LeanSteadyKernel.cs)

Windows x64에서는 Debian 공식 ARM64 `.wsl` 파일을, WSL Ubuntu x64에서는 Debian 컨테이너의 ARM64 `.tar` 파일을 Host와 SDK에서 부팅했습니다. 두 환경에서 로그인 셸, 명령 입출력, 호스트 마운트와 TCP 포트 포워딩을 확인했습니다. tar 검증에서는 숫자 UID와 GID, 파일과 디렉터리 권한, 수정 시각, 심볼릭 링크와 하드링크가 유지되고 게스트가 쓴 파일은 다음 부팅에서 사라지는 것을 확인했습니다. WSL의 tar 세션에서 `wget`으로 Example Domain의 HTML 제목도 받았습니다. [Debian WSL 배포 파일](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json#L160-L172)

Windows x64와 WSL Ubuntu x64에서 Alpine 3.24.4 ARM64 minirootfs 아카이브와 같은 unkernel 릴리스의 Alpine EROFS 이미지로 부팅했습니다. SDK로 바이너리 명령 입출력과 파일 왕복을 확인했습니다. CLI에서는 로그인 셸, 읽기 전용 및 쓰기 가능한 호스트 마운트, 포워딩한 포트의 HTTP 응답을 확인했습니다. [Alpine ARM64 minirootfs](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/aarch64/), [unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7)

Windows x64와 WSL Ubuntu x64에서 SDK와 CLI로 Fedora Minimal 44 ARM64 루트 파일 시스템을 부팅했습니다. SDK 예제는 `/etc/os-release`를 읽고 RPM에서 `aarch64`를 확인했으며 명령 입력과 출력을 왕복했습니다. 대화형 CLI에서는 읽기 전용 및 쓰기 가능한 호스트 마운트와 포워딩한 TCP 포트의 HTTP 응답을 확인했습니다. [Fedora Minimal 컨테이너 이미지](https://quay.io/repository/fedora/fedora-minimal), [Fedora 예제](samples/FedoraDemo.cs)

Windows x64와 WSL Ubuntu x64에서 SDK와 CLI로 Ubuntu Base 24.04.5 LTS와 26.04.1 LTS의 ARM64 루트 파일 시스템을 각각 부팅했습니다. SDK 예제에서는 배포판, 아키텍처와 명령 입출력을 확인했습니다. CLI에서는 읽기 전용 마운트와 쓰기 가능한 마운트를 확인했고 포워딩한 TCP 포트에서 게스트의 HTTP 응답을 받았습니다. [Ubuntu Base 24.04 LTS](https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/), [Ubuntu Base 26.04 LTS](https://cdimage.ubuntu.com/ubuntu-base/releases/26.04/release/), [Ubuntu 예제](samples/UbuntuDemo.cs)

Windows x64와 WSL Ubuntu x64에서 아래 ARM64 루트 파일 시스템을 모두 SDK와 CLI로 부팅했습니다. 각 파일 기반 예제에서 `aarch64`와 명령 입출력을 확인했습니다. CLI에서는 읽기 전용 및 쓰기 가능한 마운트, 포워딩한 TCP 포트의 HTTP 응답, 정상 종료를 확인했습니다. 두 환경에서 BusyBox 회귀 검증도 통과했습니다.

| 배포판 | 검증한 루트 파일 시스템 |
| --- | --- |
| openSUSE Tumbleweed | 컨테이너 스냅샷 `20261203` [openSUSE 레지스트리](https://registry.opensuse.org/) |
| Azure Linux 4.0 | `azurelinux/core:4` [Microsoft 이미지 문서](https://learn.microsoft.com/en-us/azure/azure-linux/container-images-overview) |
| Arch Linux ARM | 2026년 8월 5일자 범용 AArch64 아카이브의 유저랜드 [Arch Linux ARM 다운로드](https://archlinuxarm.org/platforms/armv8/generic) |
| Kali Linux Rolling | `VERSION_ID=2026.4` 컨테이너 [Kali 이미지](https://www.kali.org/docs/containers/official-kalilinux-docker-images/) |
| Gentoo | OpenRC Stage 3 `20261206T234605Z` [Gentoo 배포 파일](https://distfiles-cdn.gentoo.org/releases/arm64/autobuilds/20261206T234605Z/) |

## RHEL 계열 ARM64 rootfs 부팅 검증

Windows x64와 WSL Ubuntu x64에서 아래 네 ARM64 루트 파일 시스템을 SDK와 CLI로 부팅했습니다. Windows에서는 gzip으로 압축한 tar를 사용했고 WSL에서는 압축하지 않은 tar를 사용했습니다. 각 샘플은 `/etc/os-release`를 읽고 `uname`과 RPM에서 `aarch64`를 확인했으며 명령 입출력을 왕복했습니다. 대화형 CLI에서는 읽기 전용 및 쓰기 가능한 호스트 마운트, 포워딩한 TCP 포트의 HTTP 응답, 종료 코드 `0`을 확인했습니다. 두 환경에서 BusyBox 회귀 검증도 통과했습니다. [ARM64 이미지 참조](#rhel-계열-arm64-컨테이너-내보내기)

| 게스트에서 확인한 배포판 | `/etc/os-release`의 `ID` | SDK 예제 |
| --- | --- | --- |
| Oracle Linux Server 9.9 | `ol` | [OracleLinuxDemo.cs](samples/OracleLinuxDemo.cs) |
| CentOS Stream 9 | `centos` | [CentOSStreamDemo.cs](samples/CentOSStreamDemo.cs) |
| AlmaLinux 9.9 | `almalinux` | [AlmaLinuxDemo.cs](samples/AlmaLinuxDemo.cs) |
| Rocky Linux 9.9 | `rocky` | [RockyLinuxDemo.cs](samples/RockyLinuxDemo.cs) |

## 예제용 루트 파일 시스템 다운로드 및 부팅 검증

설정 파일에 등록한 파일 13종의 SHA-256 체크섬을 확인했습니다. 11종은 배포원에서 내려받았고 Arch Linux ARM과 Gentoo는 체크섬이 일치하는 로컬 사본을 재사용했습니다. Windows x64에서 13종을 모두 부팅해 `aarch64` 출력과 명령 입출력 왕복을 확인했습니다. Arch Linux ARM과 Gentoo는 준비 절차를 거친 tar로 부팅했습니다. 체크섬에 일치하지 않는 다운로드를 거부하고 임시 파일을 삭제하는 동작도 확인했습니다. [루트 파일 시스템 설정](samples/rootfs.json)

Alpine 예제는 WSL Ubuntu x64에서도 부팅했습니다. Windows x64 Native AOT 게시본에서 설정 읽기, 다운로드, 부팅, 명령 입출력 왕복을 확인했습니다. 게시 과정에서 Wasmtime은 AOT 및 트리밍 분석 경고 `IL3053`과 `IL2104`를 출력했습니다. [Alpine SDK 예제](samples/AlpineDemo.cs)

관련 파일을 변경하는 PR이나 `main` 푸시가 들어오면 GitHub Actions가 Ubuntu와 Windows에서 카탈로그의 rootfs를 모두 검증합니다. 워크플로를 수동으로 실행할 수도 있습니다. 각 러너는 지정한 버전의 커널 번들을 준비하고 아카이브 다운로드와 체크섬, 게스트 아키텍처와 명령 출력을 확인합니다. [루트 파일 시스템 검증 워크플로](.github/workflows/rootfs.yml)

GitHub Actions에서 Ubuntu 24.04와 Windows Server 2025 러너 모두 검증을 통과했습니다. 두 러너는 각각 rootfs 13종을 내려받아 SHA-256을 대조하고, 게스트를 부팅해 `aarch64` 출력과 명령 입출력 왕복을 확인했습니다. [GitHub Actions 검증 실행](https://github.com/rkttu/LeanSteady/actions/runs/48329384275)

## Native AOT CLI 빌드

Native AOT 워크플로는 `win-x64`와 `linux-x64`용 CLI를 게시합니다. 게시한 실행 파일의 `--verify` 명령으로 커널 번들을 준비하고 BusyBox 부팅, 호스트 마운트, SDK 명령 입출력과 TCP 포워딩을 확인합니다. Alpine SDK 예제도 Native AOT로 게시해 rootfs 다운로드, ARM64 부팅과 명령 입출력 왕복을 검증합니다. 검증을 통과한 작업은 CLI 실행 파일, Wasmtime 네이티브 라이브러리, 라이선스 안내를 담은 아카이브를 업로드합니다. [Native AOT 워크플로](.github/workflows/native-aot.yml)

워크플로는 .NET SDK 버전을 고정하고 AOT 의존성을 RID별 `packages.aot.<rid>.lock.json` 파일로 관리합니다. SDK 버전이나 의존성이 바뀌면 각 RID에 해당하는 x64 호스트에서 지정한 SDK로 `dotnet restore src/LeanSteady.Cli/LeanSteady.Cli.csproj -p:RuntimeIdentifier=<rid> -p:PublishAot=true --force-evaluate`를 실행해 잠금 파일을 갱신할 수 있습니다.

로컬 Windows x64와 WSL Ubuntu x64에서 .NET SDK 10.0.405로 잠금 모드 복원, 게시, 실행 검증을 모두 통과했습니다. 두 CLI 아카이브에는 실행 파일, Wasmtime 네이티브 라이브러리, 라이선스 안내가 들어 있음을 확인했습니다.

`main`의 GitHub Actions 실행에서 Windows Server 2025(`win-x64`)와 Ubuntu 24.04(`linux-x64`)가 모두 검증을 통과했습니다. 각 작업은 Native AOT CLI를 게시하고 실행 검증을 수행했으며, Native AOT SDK 예제로 ARM64 Alpine을 부팅했습니다. 같은 실행에서 `leansteady-win-x64`와 `leansteady-linux-x64` CLI 아티팩트를 받을 수 있습니다. [GitHub Actions 결과와 아티팩트](https://github.com/rkttu/LeanSteady/actions/runs/48476600082)

## 디스크 캐시 재사용 측정

두 환경에서 같은 Release 호스트 DLL과 Wasm 커널, initramfs를 사용했습니다. 환경마다 빈 캐시로 시작해 같은 산출물 디렉터리에서 자동 부팅을 별도 `dotnet` 프로세스로 세 번 실행했습니다. 커널 로드 시간은 호스트의 `Kernel loaded in` 로그에서 읽었고, Linux 첫 로그까지의 시간은 프로세스를 시작할 때부터 측정했습니다.

| 환경 | 실행 | 커널 로드 시간 | Linux 첫 로그까지 |
| --- | --- | ---: | ---: |
| Windows x64 | 첫 실행 | 11.621초 | 11.742초 |
| Windows x64 | 두 번째 | 0.167초 | 0.277초 |
| Windows x64 | 세 번째 | 0.163초 | 0.269초 |
| WSL Ubuntu x64 | 첫 실행 | 10.561초 | 10.819초 |
| WSL Ubuntu x64 | 두 번째 | 0.173초 | 0.328초 |
| WSL Ubuntu x64 | 세 번째 | 0.159초 | 0.311초 |

두 환경에서 첫 실행이 캐시 파일을 생성했고 여섯 실행 모두 게스트 종료 코드 0을 반환했습니다. WSL에서 다중 마운트 검증을 통과했습니다. Windows에서는 캐시 경로와 게스트의 쓰기 가능한 마운트가 겹치는 경우 캐시를 건너뛰고 부팅 및 마운트를 완료했습니다.

## CLI와 SDK 및 커널 번들의 라이선스

CLI에는 `AGPL-3.0-only`를 적용합니다. SDK에는 제4조의 결합 저작물 조건을 포함한 표준 `LGPL-3.0-only`를 적용합니다. Asyncify 메모리 어댑터와 가져온 unkernel 네트워크 코드는 각각의 저작권 고지와 함께 MIT 라이선스를 따릅니다. [적용 범위와 라이선스 전문](LICENSE.md)

커널 ZIP에는 업스트림 라이선스 고지와 MIT로 배포하는 메모리 어댑터 소스를 포함합니다. 커널 ZIP을 공개할 때는 GPL 적용 바이너리의 완전한 대응 소스를 같은 릴리스에서 제공합니다. [커널 번들 라이선스](LICENSE.md#kernel-and-guest-images)
