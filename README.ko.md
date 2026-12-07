# .NET Wasmtime 기반 unkernel SDK와 CLI

[English](README.md)

2026년 12월 7일 GitHub에서 확인한 최신 안정 릴리스 `v0.3.0-261202-b033dc7`을 사용합니다. `Unkernel.Sdk`와 `Unkernel.Host` CLI는 .NET 10과 Wasmtime 50.0.1을 사용해 Linux를 부팅하고 번들 initramfs의 AArch64 BusyBox에서 명령을 실행합니다. [unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7), [Wasmtime NuGet 패키지](https://www.nuget.org/packages/Wasmtime/50.0.1)

## .NET 애플리케이션에서 Linux 세션 사용

`pwsh -NoProfile -File scripts/Prepare.ps1`로 산출물을 준비한 뒤 .NET 10 프로젝트에서 `sdk/Unkernel.Sdk/Unkernel.Sdk.csproj`를 참조합니다. `dotnet pack sdk/Unkernel.Sdk -c Release`로 로컬 NuGet 패키지를 만들 수 있습니다. 다음 예제는 커널을 컴파일하고 Linux를 부팅한 뒤 게스트 파일을 만들어 명령의 표준 입력으로 보냅니다. [unkernel 프로그램과 파이프 API](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/2.programs.md)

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

`BootAsync`는 게스트가 명령을 실행할 수 있을 때 완료합니다. 시작 제한 시간과 실시간 부팅 로그를 받을 콘솔 스트림을 지정할 수 있습니다. `RunAsync`는 프로그램과 인수 목록을 받아 표준 입력, 표준 출력, 표준 오류를 각각 바이너리 스트림으로 전달하고 Linux 종료 코드를 반환합니다. 셸 문법을 사용하려면 실행할 프로그램으로 셸을 지정합니다. 호출자가 스트림을 관리합니다. 파일 API는 게스트의 절대 경로를 사용하며 세션은 한 번에 명령 하나를 실행합니다. 부팅할 때마다 initramfs에서 새 파일 시스템을 구성합니다. [unkernel kwtty 프로토콜](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/src/kwtty.c)

## 호스트 아키텍처별 커널 사전 컴파일

준비한 `unkernel-asyncify.wasm`과 `boot/initrd`를 함께 배포할 수 있습니다. x64와 ARM64 호스트에서 같은 파일과 API를 사용하고 Wasmtime은 호스트 운영체제와 아키텍처에 맞는 네이티브 라이브러리를 로드합니다. 게스트 사용자 공간은 AArch64를 사용합니다. `CompileAsync`는 첫 부팅 전에 호출할 수 있으며 별도 프로세스에서 디스크 캐시를 채우는 데도 사용할 수 있습니다. 캐시의 네이티브 코드는 호스트 운영체제, CPU, Wasmtime 설정이 호환되는 환경에서 재사용합니다. 한 프로세스에서는 컴파일한 커널로 세션 하나를 실행하고 해당 세션을 정리한 뒤 다시 부팅할 수 있습니다. [Wasmtime 사전 컴파일](https://docs.wasmtime.dev/examples-pre-compiling-wasm.html), [Wasmtime NuGet 패키지](https://www.nuget.org/packages/Wasmtime/50.0.1)

## GitHub 릴리스에 검증한 커널 번들 첨부

`Kernel bundle` 워크플로는 `v*` 태그를 푸시하거나 Actions 탭에서 수동으로 실행할 수 있습니다. 워크플로는 `unkernel-kernel.zip`을 한 번 빌드합니다. Windows x64와 Linux x64가 같은 ZIP의 SHA-256을 확인하고 압축을 푼 파일로 CLI와 SDK를 검증합니다. 두 환경에서 검증을 통과한 태그 실행은 ZIP과 체크섬을 해당 릴리스에 첨부합니다. 릴리스가 없으면 초안을 만듭니다. 브랜치에서 수동으로 실행한 결과는 워크플로 산출물에서 확인할 수 있습니다. ZIP에는 업스트림 라이선스 고지와 소스 리비전을 넣었습니다. 초안을 공개하기 전에 커널과 initramfs 구성 요소의 라이선스 조건과 소스 제공 방법을 확인할 수 있습니다. [워크플로](.github/workflows/kernel-bundle.yml), [GitHub 릴리스 관리](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository), [unkernel 라이선스 고지](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/THIRD-PARTY.md)

로컬 Windows x64와 WSL Ubuntu x64에서 같은 ZIP의 SHA-256을 확인하고 압축을 푼 파일로 `Verify.ps1 -SkipPrepare` 검증을 통과했습니다. 별도 .NET 앱에서 로컬 NuGet 패키지를 참조해 `UnkernelBundle.BuildAsync`로 ZIP과 체크섬을 생성했습니다. 워크플로는 `actionlint`를 통과했습니다. GitHub CLI를 모의한 로컬 테스트에서는 릴리스 초안 생성, 같은 파일로 재실행, 일부 첨부만 끝난 상태에서 재시도, 내용이 다른 기존 파일의 보존을 확인했습니다. 로컬 저장소에 GitHub 원격이 없어 실제 Actions 실행과 릴리스 첨부는 확인하지 못했습니다. [검증 스크립트](scripts/Verify.ps1)

## SDK API로 커널 번들 수동 빌드

Node.js 24 이상을 PATH에서 실행할 수 있으면 .NET 애플리케이션에서 부팅 파일을 준비하고 필요에 따라 ZIP과 체크섬도 만들 수 있습니다. 다음 코드는 부팅 파일을 `.artifacts`에 저장하고 배포 파일을 `.artifacts/release/`에 저장합니다. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

```csharp
using Unkernel.Sdk;

await UnkernelBundle.BuildAsync(".artifacts",
    archivePath: ".artifacts/release/unkernel-kernel.zip",
    report: Console.WriteLine);
```

PowerShell에서 `pwsh -NoProfile -File scripts/Prepare.ps1 -BundlePath .artifacts/release/unkernel-kernel.zip`을 실행하면 같은 API를 호출합니다. `-BundlePath`를 생략하면 부팅 파일을 준비합니다. 기존 ZIP을 풀고 `pwsh -NoProfile -File scripts/Verify.ps1 -SkipPrepare -OutputDirectory <압축을 푼 경로>`를 실행하면 해당 파일로 검증할 수 있습니다. [준비 스크립트](scripts/Prepare.ps1), [검증 스크립트](scripts/Verify.ps1)

## 새 작업 폴더에서 검증 재현

검증 환경에는 .NET 10 SDK와 PowerShell 7.2 이상, npm을 포함한 Node.js 24 이상을 사용합니다. Linux와 WSL에서는 util-linux의 `script`와 GNU Coreutils의 `stty`도 사용합니다. 저장소 루트에서 다음 명령으로 검증을 시작합니다. [unkernel SDK 요구 사항](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/0.index.md), [util-linux `script`](https://man7.org/linux/man-pages/man1/script.1.html)

```powershell
pwsh -NoProfile -File scripts/Verify.ps1
```

`Verify.ps1`은 커널을 준비하고 잠금 파일에 명시한 NuGet 패키지를 복원한 뒤 CLI와 SDK 예제를 빌드합니다. 자동 부팅과 BusyBox 셸의 마운트 네 개를 검증합니다. 이어서 SDK의 게스트 파일 전송, 명령 파이프, 취소와 재부팅을 확인합니다. 검증에 실패하면 0이 아닌 종료 코드를 반환합니다. `.artifacts/verification/` 아래 `boot.log`, `mounts.log`, `sdk.log`에 검증 로그를 기록합니다. Windows에서는 터미널 검증에 쓸 `node-pty`를 npm 잠금 파일에 따라 이 디렉터리에 설치합니다. `-OutputDirectory`로 전체 산출물 경로를 지정할 수 있습니다. 산출물을 준비한 상태에서 `dotnet run -c Release --project samples/SdkDemo`로 SDK 예제만 실행할 수 있습니다. [node-pty](https://github.com/microsoft/node-pty)

`Prepare.ps1`이 호출하는 SDK는 공식 `unkernel-up.wasm`의 SHA-256과 Binaryen 132.0.0 패키지의 SHA-512를 검증합니다. 이어서 initramfs를 추출하고 기본 경로 `.artifacts/unkernel-asyncify.wasm`에 변환한 커널을 저장합니다. 준비 후 `scripts/Test.ps1`을 실행하면 자동 부팅을 확인할 수 있습니다. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132), [Wasmtime .NET 호스트](https://github.com/bytecodealliance/wasmtime-dotnet/tree/v50.0.1)

## 호스트 터미널에서 BusyBox 셸 접속

터미널에서 다음 명령을 실행하면 BusyBox 셸에 접속합니다. Unix 호스트에서는 `stty`로 터미널 설정을 바꾸고 종료 시 복원합니다.

```powershell
dotnet run -c Release -- --interactive
```

`~ #` 프롬프트에서 `uname -m`이나 `ls /`처럼 게스트에서 실행할 명령을 입력할 수 있습니다. `Ctrl+C`로 게스트의 포그라운드 명령을 중단합니다. `exit`를 입력하거나 빈 프롬프트에서 `Ctrl+D`를 누르면 게스트가 전원을 내리고 호스트 터미널로 돌아옵니다. 대화형 모드는 게스트가 종료될 때까지 실행합니다.

호스트가 부팅 환경 준비, 커널 로드, 장치 초기화 상태를 각 단계에서 출력합니다. 커널 로드가 길어지면 3초 간격으로 경과 시간을 표시합니다. `[host] Starting Linux.` 다음에는 게스트가 WASI를 통해 커널 메시지를 콘솔에 직접 보냅니다. `Test.ps1`도 부팅 출력을 받는 대로 표시합니다.

Wasmtime은 산출물 디렉터리의 `wasmtime-cache/`에 컴파일 결과를 저장합니다. 기본 경로는 `.artifacts/wasmtime-cache/`입니다. 호환되는 캐시 항목이 있으면 다음 실행에서 재사용합니다. `Kernel loaded in` 메시지로 커널 로드 시간을 확인할 수 있습니다. 캐시를 사용할 수 없거나 게스트의 쓰기 가능한 마운트와 경로가 겹치면 새로 컴파일해 부팅합니다. [Wasmtime 캐시 설정](https://docs.wasmtime.dev/cli-cache.html)

## 호스트 디렉터리별 마운트 경로와 읽기 전용 설정

공유할 호스트 디렉터리마다 `--mount`를 한 번씩 지정합니다. 다음 명령은 BusyBox에서 `/work/input`의 파일을 읽고 `/work/output`에 파일을 쓸 수 있도록 두 디렉터리를 마운트합니다. `--at`과 `--read-only`는 바로 앞의 `--mount`에 적용합니다.

```powershell
dotnet run -c Release -- --interactive --mount ./samples --at /work/input --read-only --mount ./out --at /work/output
```

`--at`을 생략하면 `/mnt/host`에 마운트합니다. 게스트 경로는 서로 다른 Linux 절대 경로로 지정합니다. 공백이 있는 호스트 또는 게스트 경로는 따옴표로 감쌉니다. 게스트 경로가 중첩되면 상위 경로부터 마운트합니다. 마운트 지점이 없으면 해당 경로를 포함하는 파일 시스템에 디렉터리를 생성합니다. BusyBox에서 `ls /work/input`으로 입력 폴더를 확인할 수 있습니다. `printf 'hello\n' > /work/output/guest.txt`를 실행하면 호스트의 `out`에 `guest.txt`를 바로 씁니다.

게스트의 마운트와 호스트 파일 서버가 모두 `--read-only`를 적용합니다. .NET 프로세스는 자기 계정의 파일 권한을 사용해 unkernel의 vsock과 9P2000.L로 디렉터리를 공유합니다. 일반 파일의 읽기, 쓰기, 생성, 삭제와 디렉터리의 조회, 생성, 삭제를 지원합니다. 경로를 조회할 때 심볼릭 링크와 Windows 재분석 지점을 건너뜁니다. 번들 마운트 도구는 게스트에서 조회한 파일 이름과 속성을 최대 1초 동안 캐시합니다. [unkernel 호스트 마운트](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/7.mounts.md)

## .NET 프로세스 안에서의 Linux 태스크 전환

upstream JavaScript 호스트는 JSPI로 Wasm 호출 스택을 중단하고 재개합니다. 준비 스크립트는 릴리스 모듈에 Binaryen Asyncify를 적용합니다. Linux가 `unkernel.wasm_switch_to`를 호출하면 C# 호스트가 전환 전 태스크의 호출 스택을 별도 Wasm 메모리에 저장합니다. 새 태스크는 `ret_from_fork`로 시작하고 중단한 태스크는 저장한 스택을 복원해 재개합니다. 게스트 RAM은 128 MiB이며 호출 스택에는 32 MiB를 따로 할당합니다. Wasmtime의 WASI Preview 1 구현은 시계와 콘솔 입출력을 처리하고 읽기 전용 디렉터리에서 initramfs를 읽습니다. 대화형 셸은 `/dev/hvc0`을 제어 터미널로 사용합니다. [unkernel 호스트 ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/js/core/kernel.ts), [Binaryen Asyncify 구현](https://github.com/WebAssembly/binaryen/blob/version_132/src/passes/Asyncify.cpp)

## 부팅 검증 범위

스모크 테스트는 `/proc` 마운트, `Linux 7.3.4+` 및 `aarch64` 출력, 백그라운드 `sleep` 종료, 게스트 전원 종료와 종료 코드 0을 확인합니다. 태스크 전환과 스택 재개가 실제로 일어났는지도 호스트 카운터로 확인합니다. PoC는 단일 가상 CPU와 AArch64 인터프리터를 사용해 번들 BusyBox 환경을 실행합니다. [unkernel 기본 initramfs](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/guest/base/initramfs/init)

Windows x64에서 스모크 테스트를 통과했습니다. 같은 호스트 DLL을 WSL의 Ubuntu x64에서도 실행해 게스트 명령 수행과 종료 코드 0을 확인했습니다. 두 터미널에서 명령 입력과 게스트의 `Ctrl+C` 처리, 종료 후 호스트 터미널 설정 복원도 확인했습니다.

Windows x64와 WSL Ubuntu x64에서 공유 디렉터리를 검증했습니다. 게스트가 실행 중일 때 양쪽에서 각각 만든 파일을 반대편에서 읽었고, 게스트에서 1.25 MiB 파일을 쓰고 다시 읽어 내용을 비교했습니다.

Windows x64와 WSL Ubuntu x64에서 `Unkernel.Host.csproj`와 동일한 Wasm 및 initramfs를 사용해 `Verify.ps1` 검증을 통과했습니다. SDK 예제에서는 1 MiB가 넘는 바이너리 파일의 읽기와 쓰기, 실시간 양방향 명령 파이프, 표준 오류 분리, 종료 코드 7, 명령 취소와 재부팅을 확인했습니다. NuGet 패키지를 참조한 앱을 `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64` 대상으로 게시하고 각 대상에 맞는 Wasmtime 네이티브 라이브러리를 확인했습니다. 부팅과 명령 실행은 두 x64 환경에서 검증했습니다. [Wasmtime NuGet 패키지](https://www.nuget.org/packages/Wasmtime/50.0.1)

두 환경에서 읽기 전용과 쓰기 가능한 마운트를 한 세션에서 실행했습니다. 게스트가 읽기 전용 공유를 쓰기 가능한 모드로 다시 열어도 호스트 파일 서버가 변경을 거부했습니다. WSL에서는 마운트 네 개를 연결해 중첩 경로와 병렬 파일 전송을 확인하고, 일부 마운트를 해제한 뒤 나머지 마운트에서 파일을 읽고 썼습니다.

저장소에는 호스트 코드와 준비 스크립트를 둡니다. 스크립트가 upstream 바이너리를 내려받고 `.artifacts/`에 실행 파일을 생성합니다. upstream 저장소에서 바이너리의 라이선스와 외부 구성 요소 고지를 확인할 수 있습니다. [unkernel 라이선스와 고지](https://github.com/pithings/unkernel/tree/v0.3.0-261202-b033dc7#-license)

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
