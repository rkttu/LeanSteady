# LeanSteady 사용 가이드

[프로젝트 README](../README.ko.md) | [English](usage.md) | [자주 묻는 질문](../FAQ.ko.md)

소스 코드를 사용하는 예제는 저장소 루트에서 실행합니다. [빠른 시작](../README.ko.md#빠른-시작)에서 릴리스 바이너리를 받아 BusyBox를 부팅할 수 있습니다.

## Docker Hub 이미지와 루프백 서비스

CLI 실행 파일이 PATH에 있으면 아래 명령으로 이미지 가져오기, 로컬 목록 조회, 일회성 실행을 시험할 수 있습니다. 소스 체크아웃에서는 `leansteady` 자리에 `dotnet run --project src/LeanSteady.Cli -c Release --`를 씁니다.

```sh
leansteady pull alpine
leansteady images
leansteady run alpine uname -m
```

CLI는 `alpine`을 `docker.io/library/alpine:latest`로 해석합니다. `namespace/image:tag`와 `repository@sha256:<16진수 64자리>`도 지원합니다. digest는 이미지 인덱스 또는 Linux ARM64 매니페스트를 가리킬 수 있습니다. `pull`은 원격 태그를 조회하고 이미지 검증을 마치면 로컬 참조를 갱신합니다. `run`은 검증된 캐시를 우선 사용하며 이미지가 없거나 캐시를 복구할 때 레지스트리에 접속합니다. `images`는 오프라인에서 태그, 설정 ID의 앞 12자리, 압축 레이어와 설정을 합한 바이트 크기, ARM64 매니페스트 digest를 표시합니다. [OCI 디스크립터](https://github.com/opencontainers/image-spec/blob/v1.1.1/descriptor.md)

기본 캐시는 .NET이 반환하는 사용자별 LocalApplicationData 디렉터리의 `LeanSteady/Oci`에 둡니다. `LEANSTEADY_OCI_CACHE`에 절대 경로를 지정하면 캐시를 분리할 수 있습니다. 첫 `run`에서 공식 unkernel 사전 준비 번들을 받아 ZIP과 Wasm, initramfs를 검증합니다. `LEANSTEADY_KERNEL_ASSET_DIRECTORY`에 `leansteady-aspire-alpha.3-kernel.zip`을 둔 디렉터리의 절대 경로를 지정하면 로컬 파일을 사용합니다. 검증을 마친 이미지와 커널이 캐시에 있으면 오프라인에서 실행할 수 있습니다. 이 경로는 kwemu 인터프리터를 사용하며 호스트에 Python, Node.js, Docker를 설치하지 않아도 실행할 수 있습니다. [사전 준비 커널 릴리스와 대응 소스](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets)

### Redis와 Nginx의 루프백 접속

서비스와 클라이언트는 별도 터미널에서 실행합니다. `-p 호스트:게스트`는 호스트의 `127.0.0.1`에서 TCP 연결을 받습니다. 호스트 포트로 `0`을 지정하면 운영체제가 포트를 선택하고 CLI가 표준 오류에 포트 번호를 표시합니다. 같은 호스트의 다른 프로세스도 해당 포트에 접속할 수 있습니다.

```sh
leansteady run -p 16379:6379 redis:alpine
# 별도 터미널
redis-cli -h 127.0.0.1 -p 16379 PING
redis-cli -h 127.0.0.1 -p 16379 SET greeting hello
redis-cli -h 127.0.0.1 -p 16379 GET greeting
redis-cli -h 127.0.0.1 -p 16379 SHUTDOWN NOSAVE NOW
```

이 게스트에서 Redis는 시그널을 받은 뒤 종료를 지연할 수 있습니다. 임시 세션에서 `SHUTDOWN NOSAVE NOW`를 보내면 Redis가 세션 데이터를 폐기하고 직접 종료합니다. Ctrl+C는 CLI 실행을 취소하고 포워딩을 해제합니다. Nginx는 `leansteady run -p 18080:80 nginx:alpine`으로 실행한 뒤 별도 터미널에서 `http://127.0.0.1:18080/`에 접속합니다. [Redis SHUTDOWN](https://redis.io/docs/latest/commands/shutdown/)

### PostgreSQL의 SCRAM 인증

포트 포워딩은 게스트의 루프백에 연결합니다. 이 경로에서도 PostgreSQL이 비밀번호를 요구하도록 `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256`을 지정합니다. Bash에서 화면에 표시하지 않고 임시 비밀번호를 입력한 뒤 변수 이름만 LeanSteady에 전달합니다.

```bash
read -rsp 'Temporary PostgreSQL password: ' POSTGRES_PASSWORD
printf '\n'
export POSTGRES_PASSWORD
leansteady run -p 15432:5432 -e POSTGRES_PASSWORD \
  -e POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256 postgres:alpine
unset POSTGRES_PASSWORD
```

PowerShell 7에서는 `$env:POSTGRES_PASSWORD = Read-Host -MaskInput 'Temporary PostgreSQL password'`로 값을 지정합니다. 같은 실행 명령을 한 줄로 입력한 뒤 `Remove-Item Env:POSTGRES_PASSWORD`로 변수를 지웁니다. 별도 터미널에서 `psql -h 127.0.0.1 -p 15432 -U postgres -W -c 'SELECT 1;'`을 실행하면 비밀번호를 입력할 수 있습니다. 잘못된 비밀번호를 입력하면 PostgreSQL이 연결을 거부합니다. [PostgreSQL initdb 인증 옵션](https://www.postgresql.org/docs/current/app-initdb.html) [Docker 공식 PostgreSQL 이미지](https://hub.docker.com/_/postgres)

### 이미지 실행 설정과 지원 범위

`IMAGE` 뒤의 인수는 이미지의 Cmd를 대체하며 Entrypoint는 유지합니다. CLI는 이미지의 Env, WorkingDir, User를 적용합니다. `-e KEY=VALUE`로 값을 지정하거나 `-e KEY`로 호스트 환경의 값을 가져옵니다. 호스트에 해당 변수가 없으면 이미지의 값을 지웁니다. CLI 자체는 `-e`로 받은 값을 출력하지 않으며 게스트 명령의 표준 출력과 오류 스트림, 종료 코드를 전달합니다.

이미지 명령은 LeanSteady에서 부팅할 수 있는 공개 Docker Hub `linux/arm64` 이미지와 지원되는 tar 또는 gzip 레이어를 처리합니다. `run`은 임시 게스트 저장소를 사용하며 `-p`와 `-e`를 받습니다. Docker 런타임 정책, 볼륨, 특권 모드, UDP, tty, 백그라운드 실행은 지원 범위 밖에 있습니다. [레이어 형식과 게스트 범위](../samples/OciImages/Runner/README.ko.md)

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

## 선택 기능인 kwemu JIT 가속

CLI에서 JIT를 선택할 때는 다른 부팅 옵션 뒤와 커널 디렉터리 앞에 `--jit`를 넣습니다. `--ssh`, `--mcp`, `--test`, `--verify`에서도 같은 위치에 지정할 수 있습니다.

```sh
leansteady --interactive --jit .artifacts
```

### SDK 실행 모드

SDK는 커널을 컴파일할 때 실행 모드를 선택합니다. 이후 해당 커널에서 시작하는 BusyBox와 rootfs 세션에 그 모드를 적용합니다. 기존 `CompileAsync(".artifacts")` 호출과 `--jit`를 생략한 CLI 명령은 해석기를 사용합니다. [SDK 실행 모드](../src/LeanSteady.Sdk/LeanSteadyKernel.cs)

```csharp
await using var kernel = await LeanSteadyKernel.CompileAsync(KwemuExecutionMode.Jit, ".artifacts", Console.Error.WriteLine);
await using var linux = await kernel.BootAsync();
```

### 커널 호환성과 세션 한도

호스트는 고정 unkernel 릴리스에서 만든 단일 CPU Asyncify 커널을 검증하고 JIT를 활성화합니다. 다른 커널 빌드에서는 해석기로 부팅합니다. Wasmtime은 생성 모듈을 검증하고 비공유 게스트 메모리를 연결합니다. 디스크 캐시를 사용할 수 있는 환경에서는 기존과 같이 커널 컴파일 결과를 저장합니다. 생성 모듈은 메모리에 보관하며 Wasmtime은 세션의 Store를 닫을 때 인스턴스를 해제합니다. [고정 번들 빌드](../src/LeanSteady.Sdk/LeanSteadyBundle.cs), [kwemu JIT ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/src/emu/jitcore.zig), [Wasmtime Store 수명](https://docs.wasmtime.dev/api/wasmtime/struct.Store.html)

세션당 컴파일 시도는 256회, Wasm 입력은 합계 2 MiB와 모듈당 32 KiB까지 허용합니다. 한도 검사를 통과한 요청은 모듈 검증이나 컴파일에서 실패해도 시도 횟수와 입력 바이트 누적량에 포함합니다. 컴파일 콜백의 누적 작업 시간이 5초에 이르면 새 요청을 거절합니다. 진행 중인 네이티브 컴파일은 한도에 도달하거나 취소를 요청한 뒤에 완료할 수 있습니다. 호스트가 컴파일에 실패하거나 새 요청을 거절하면 kwemu는 해당 블록을 해석기로 실행합니다. 이미 설치한 코드는 kwemu가 무효화할 때까지 사용할 수 있습니다. 한도에 도달한 뒤에도 kwemu는 자주 실행하는 블록을 번역해 요청할 수 있으며 호스트는 해당 요청을 즉시 거절합니다. [JIT 어댑터와 한도](../src/LeanSteady.Sdk/KwemuJit.cs), [업스트림 컴파일 및 대체 경로](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/src/emu/jitcore.zig#L1858)

### 작업별 성능과 재사용 범위

호스트는 첫 설치에 성공한 뒤 업스트림 ABI를 통해 새로 디코딩하는 블록의 컴파일 임계값을 두 배로 높입니다. 실행 횟수가 적은 블록은 해석기에서 더 오래 실행하므로 세션 컴파일 한도를 일찍 소비할 가능성이 줄어듭니다. [JIT 어댑터](../src/LeanSteady.Sdk/KwemuJit.cs), [업스트림 임계값 규약](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/src/emu/jitcore.zig#L329)

실행 중인 `LeanSteadySession`이나 MCP 게스트를 그대로 사용하면 다시 부팅하는 비용을 줄일 수 있습니다. 새 게스트 파일 시스템이 필요하면 세션을 종료하고 같은 `LeanSteadyKernel`로 다시 부팅할 수 있습니다. MCP 서버는 `guest_shutdown` 뒤 `guest_boot`를 호출하면 컴파일한 커널을 재사용합니다. 새 세션은 새 Store를 만들고 JIT 사용량을 처음부터 집계합니다. [SDK 커널과 세션 수명](../src/LeanSteady.Sdk/LeanSteadyKernel.cs), [MCP 세션 수명](../src/LeanSteady.Cli/HostMcp.cs)

게스트 ASLR은 계속 적용합니다. 새 게스트 프로세스가 같은 프로그램을 다른 게스트 주소에 배치하면 kwemu가 같은 파일의 명령을 다시 번역할 수 있습니다. 짧은 명령과 반복 실행에서는 컴파일 비용이 실행에서 절약한 시간보다 커질 수 있습니다. 한 게스트 프로세스에서 같은 루프를 오래 실행하면 기존 컴파일 결과를 재사용할 기회가 많습니다. JIT 사용 여부는 실제 작업의 경과 시간과 최대 메모리를 비교해 판단할 수 있습니다. 주소 독립 번역과 게스트 프로세스 간 재사용은 장기 이슈에서 다룹니다. [LeanSteady 이슈 #3](https://github.com/rkttu/LeanSteady/issues/3)

## SDK API로 커널 번들 수동 빌드

Node.js 24 이상을 PATH에서 실행할 수 있으면 .NET 애플리케이션에서 부팅 파일을 준비하고 필요에 따라 ZIP과 체크섬도 만들 수 있습니다. 다음 코드는 부팅 파일을 `.artifacts`에 저장하고 배포 파일을 `.artifacts/release/`에 저장합니다. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

```csharp
using LeanSteady.Sdk;

await LeanSteadyBundle.BuildAsync(".artifacts",
    archivePath: ".artifacts/release/leansteady-kernel.zip",
    report: Console.WriteLine);
```

저장소 루트에서 `dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts .artifacts/release/leansteady-kernel.zip`을 실행하면 같은 API를 호출합니다. ZIP 경로를 생략하면 부팅 파일을 준비합니다. `--prepare`는 공식 `unkernel-up.wasm`의 SHA-256과 Binaryen 132.0.0 패키지의 SHA-512를 확인한 뒤 파일을 생성합니다. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132)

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

`BootRootfsAsync`는 ARM64 루트 파일 시스템 이미지나 아카이브로 부팅합니다. 게스트 명령 서비스가 응답하면 `LeanSteadySession`을 반환합니다. 기존 `BootDebianAsync` 호출은 `BootRootfsAsync`로 바꿀 수 있습니다. `imagePath`를 생략하면 CLI의 `--debian` 옵션과 같은 기본 이미지 캐시를 사용합니다. [SDK 부팅 API](../src/LeanSteady.Sdk/LeanSteadyKernel.cs)

```csharp
await using var kernel = await LeanSteadyKernel.CompileAsync(".artifacts");
await using var linux = await kernel.BootRootfsAsync();
await linux.ReadFileAsync("/etc/os-release", Console.OpenStandardOutput());
```

루트 파일 시스템에서 부팅한 세션은 `RunAsync`, `ReadFileAsync`, `WriteFileAsync`, `ForwardTcp`를 지원합니다. 디스크 이미지로 부팅한 게스트에는 512 MiB를 할당합니다. Host는 원본 이미지를 읽기 전용으로 열고 게스트 루트 파일 시스템의 변경 사항을 세션 동안 메모리에 보관합니다. `StartSshAsync`는 번들 BusyBox에 SSH 서버를 구성합니다. 가져온 게스트에서 따로 실행한 SSH 서버에 접속할 때는 `ForwardTcp`를 사용합니다. [SDK 세션 API](../src/LeanSteady.Sdk/LeanSteadySession.cs)

## Rootfs 아카이브 부팅

CLI와 SDK는 지원하는 ARM64 rootfs를 `.tar`, `.tar.gz`, `.tgz`로 불러옵니다. gzip tar 형식의 Debian `.wsl`도 지원합니다. `/etc`, `/usr`, `/bin/sh`에 해당하는 경로가 아카이브 루트에서 시작하는 파일을 사용합니다. 커널 번들을 준비한 뒤 CLI에 아카이브 경로를 지정합니다. [Alpine ARM64 minirootfs](https://dl-cdn.alpinelinux.org/alpine/v3.24/releases/aarch64/), [Debian WSL 배포 파일](https://github.com/microsoft/WSL/blob/master/distributions/DistributionInfo.json#L160-L172), [Fedora Minimal 컨테이너 이미지](https://quay.io/repository/fedora/fedora-minimal)

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --rootfs ./alpine-minirootfs-3.24.4-aarch64.tar.gz
```

SDK에서는 `BootRootfsAsync(imagePath: "./alpine-minirootfs-3.24.4-aarch64.tar.gz")`로 같은 경로를 전달합니다. Alpine에서 `apk --print-arch`를 실행하면 `aarch64`를 확인할 수 있습니다. 게스트는 tar를 메모리에 풀고 UID와 GID, 권한, 수정 시각, 심볼릭 링크, 하드링크를 복원합니다. 압축 입력은 호스트의 임시 tar 파일을 거칩니다. 게스트가 쓴 파일과 임시 tar는 세션을 종료하면 정리합니다. 큰 rootfs를 사용할 때는 디스크에서 읽는 EROFS 또는 ext4 이미지를 사용할 수 있습니다. [SDK 부팅 API](../src/LeanSteady.Sdk/LeanSteadyKernel.cs), [루트 파일 시스템 FAQ](../FAQ.ko.md#루트-파일-시스템-가져오기와-세션-수명)

아카이브로 부팅할 때 게스트는 루트 파일 시스템의 쓰기 영역에 최대 768 MiB를 배정합니다. 큰 아카이브를 불러오면 게스트 메모리 상한인 2 GiB 안에서 쓰기 영역을 줄입니다. 게스트에서 `df -h /`를 실행하면 패키지 작업에 사용할 수 있는 공간을 확인할 수 있습니다. [아카이브 부팅 공간 계산](../src/LeanSteady.Sdk/RootfsArchive.cs)

`BootRootfsArchiveAsync(archivePath, memoryMiB)`로 아카이브 부팅에 사용할 게스트 RAM을 지정할 수 있습니다. 256~2,048 MiB를 64 MiB 단위로 받습니다. 루트 파일 시스템을 펼친 뒤 런타임에 192 MiB와 쓰기 영역에 16 MiB 이상을 확보하지 못하면 부팅을 거부합니다. 쓰기 영역에는 이 예산 안에서 최대 768 MiB를 배정합니다. 기존 `BootRootfsAsync`는 아카이브에 맞춰 메모리를 자동 계산하고 디스크 이미지도 받습니다. [SDK 부팅 API](../src/LeanSteady.Sdk/LeanSteadyKernel.cs), [아카이브 부팅 공간 계산](../src/LeanSteady.Sdk/RootfsArchive.cs)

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
xz -dc stage3-arm64-openrc-20261227T234611Z.tar.xz > gentoo-arm64-rootfs.tar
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

예제에서 공통으로 읽는 설정 파일에 ARM64 rootfs 다운로드 URL, 저장할 파일 이름, SHA-256 체크섬을 모았습니다. 예제에 `--download`를 지정하면 `<아티팩트 디렉터리>/rootfs/<배포판>/`에 파일을 내려받거나 체크섬이 일치하는 파일을 재사용한 뒤 경로를 출력합니다. Kali와 Oracle Linux는 익명 Docker Hub 토큰으로 지정한 레지스트리 레이어를 받습니다. 예제는 `Utf8JsonReader`로 설정을 읽고, 빌드와 게시 과정에서 설정 파일을 실행 파일 옆에 복사합니다. [루트 파일 시스템 설정](../samples/rootfs.json), [Docker 레지스트리 인증](https://docs.docker.com/reference/api/registry/auth/)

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

## MewUI 데스크톱 배포판 런처

.NET 10 SDK로 저장소 루트에서 다음 파일 기반 앱을 실행합니다. 런처는 Windows에서 Direct2D를 사용하고, Linux의 X11 또는 XWayland와 macOS에서 MewVG를 사용합니다. [MewUI 파일 기반 앱 예제](https://github.com/aprillz/MewUI/blob/v0.22.1/samples/FBASample/fba_calculator.cs)

```sh
dotnet run --file samples/DistroLauncher.cs -c Release -- .artifacts
```

시작 대화상자는 BusyBox와 카탈로그의 배포판을 내장 PNG 아이콘과 함께 표시합니다. 전용 아이콘이 없는 항목에는 Tux를 표시합니다. 이미지를 선택한 뒤 **Open terminal**을 누르거나 **Browse rootfs**로 보유한 ARM64 이미지를 선택할 수 있습니다. 런처는 내려받은 이미지의 SHA-256을 검사하고 체크섬이 일치하는 로컬 파일을 재사용합니다. 커널 번들이 없으면 PATH의 Node.js 24 이상으로 준비합니다. Linux에서는 `bsdtar`로 Arch Linux ARM 카탈로그 이미지와 Gentoo 같은 `.tar.xz` 아카이브를 준비합니다. Windows와 macOS에서는 시스템의 libarchive `tar`를 사용합니다. [커널 번들 준비](#sdk-api로-커널-번들-수동-빌드), [rootfs 카탈로그](../samples/rootfs.json), [Simple Icons](https://github.com/simple-icons/simple-icons/tree/0f54c2ddbf50ec971b8ae81da3188617a0aead10)

터미널 창은 부팅 로그를 실시간으로 표시한 뒤 게스트 PTY에서 실행하는 로그인 셸에 연결합니다. 프롬프트에 명령을 입력하고 방향키로 편집하거나 이전 명령을 불러올 수 있습니다. Ctrl+C는 실행 중인 명령을 중단하고 창 크기를 바꾸면 게스트 터미널의 행과 열도 바뀝니다. 마우스 휠로 이전 출력을 보고 도구 모음에서 텍스트를 복사하거나 붙여넣을 수 있습니다. `exit` 또는 **End session**으로 종료한 뒤 **New session**을 누르면 시작 대화상자가 다시 열립니다. 런처는 컴파일한 커널을 재사용해 새 게스트를 부팅합니다. [런처 소스](../samples/DistroLauncher.cs), [VtNetCore](https://github.com/darrenstarr/VtNetCore)

시작 대화상자에서 **Enable network**를 선택하면 새 게스트가 kwnet을 통해 외부 IPv4와 DNS에 접속할 수 있습니다. 첫 실행에서는 네트워크를 끈 상태로 시작합니다. 네트워크를 켜면 호스트의 PATH에서 Node.js 24 이상을 실행합니다. Alpine에서는 `wget -qO- https://www.example.com/`, 번들 BusyBox에서는 `wget -qO- http://www.example.com/`으로 응답을 확인할 수 있습니다. [게스트 네트워크](#busybox-셸의-외부-네트워크-접속)

## BusyBox 셸의 외부 네트워크 접속

`dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --network`로 셸을 시작하면 게스트에서 외부 네트워크에 접속할 수 있습니다. SDK에서는 `BootAsync(enableNetwork: true)`를 호출합니다. 두 방식 모두 업스트림 unkernel 네트워크 스택을 통해 게스트 IPv4와 DNS를 호스트의 TCP 및 UDP 소켓에 연결합니다. 네트워크 모드에는 PATH에서 실행할 수 있는 Node.js 24 이상이 필요합니다. 게스트의 외부 접속은 호스트 프로세스가 접근할 수 있는 네트워크를 사용합니다. [unkernel 네트워크 백엔드](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/4.network.md)

BusyBox에서 다음 명령을 실행하면 Example Domain이 반환한 HTML 제목을 출력합니다.

```sh
wget -qO- -T 15 http://www.example.com/ | grep -o '<title>[^<]*</title>'
```

저장소 루트에서 `dotnet run --file samples/NetworkDemo.cs -c Release`로 같은 HTTP 요청을 SDK에서 실행할 수 있습니다. [네트워크 예제](../samples/NetworkDemo.cs)

## 호스트에서 게스트 서버로 TCP 포트 포워딩

`dotnet run --project src/LeanSteady.Cli -c Release -- --interactive --forward 8080:8000`으로 셸을 시작합니다. 호스트는 IPv4 루프백 `127.0.0.1:8080`에서 연결을 받고 vsock으로 게스트의 `127.0.0.1:8000`에 전달합니다. `--forward`를 반복해 여러 포트를 지정할 수 있습니다. 호스트 포트에 `0`을 지정하면 운영체제가 빈 포트를 할당하고 호스트가 로그에 출력합니다. 외부 네트워크 모드를 끈 상태에서도 포트 포워딩을 사용할 수 있습니다. [unkernel vsock CONNECT](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/8.vsock.md)

다음 명령으로 BusyBox에서 HTTP 서버를 시작한 뒤 다른 호스트 터미널에서 `curl http://127.0.0.1:8080/`을 실행하면 `hello`를 받습니다.

```sh
busybox nc -lk -s 127.0.0.1 -p 8000 -e /bin/sh -c \
  'while IFS= read -r line && [ "$line" != "$(printf "\r")" ]; do :; done; printf "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nhello\n"'
```

SDK에서는 `await using var forward = linux.ForwardTcp(guestPort: 8000)`으로 포트를 열고 `forward.HostPort`에서 할당된 번호를 읽을 수 있습니다. 포워더는 여러 연결을 동시에 처리합니다. 한쪽이 송신을 종료한 뒤에도 반대 방향의 데이터는 계속 전달합니다. 포워더나 Linux 세션을 정리하면 수신 포트와 활성 연결도 닫습니다. [SDK API](../src/LeanSteady.Sdk/LeanSteadySession.cs)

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

SDK에서는 부팅 후 `await using var ssh = await linux.StartSshAsync(publicKey, hostPort: 2222)`로 서버를 시작할 수 있습니다. `ssh.KnownHostsEntry`로 서버 신원을 검증합니다. 호스트 포트에 `0`을 지정하면 `ssh.HostPort`에서 할당된 번호를 확인할 수 있습니다. `ssh`를 정리하면 포워딩과 게스트 SSH 수신 포트가 닫힙니다. [SDK API](../src/LeanSteady.Sdk/LeanSteadySession.cs)

## 호스트 디렉터리별 마운트 경로와 읽기 전용 설정

공유할 호스트 디렉터리마다 `--mount`를 한 번씩 지정합니다. 다음 명령은 BusyBox에서 `/work/input`의 파일을 읽고 `/work/output`에 파일을 쓸 수 있도록 두 디렉터리를 마운트합니다. `--at`과 `--read-only`는 바로 앞의 `--mount`에 적용합니다.

```powershell
dotnet run -c Release --project src/LeanSteady.Cli -- --interactive --mount ./samples --at /work/input --read-only --mount ./out --at /work/output
```

`--at`을 생략하면 `/mnt/host`에 마운트합니다. 게스트 경로는 서로 다른 Linux 절대 경로로 지정합니다. 공백이 있는 호스트 또는 게스트 경로는 따옴표로 감쌉니다. 게스트 경로가 중첩되면 상위 경로부터 마운트합니다. 마운트 지점이 없으면 해당 경로를 포함하는 파일 시스템에 디렉터리를 생성합니다. BusyBox에서 `ls /work/input`으로 입력 폴더를 확인할 수 있습니다. `printf 'hello\n' > /work/output/guest.txt`를 실행하면 호스트의 `out`에 `guest.txt`를 바로 씁니다.

게스트의 마운트와 호스트 파일 서버가 모두 `--read-only`를 적용합니다. .NET 프로세스는 자기 계정의 파일 권한을 사용해 unkernel의 vsock과 9P2000.L로 디렉터리를 공유합니다. 일반 파일의 읽기, 쓰기, 생성, 삭제와 디렉터리의 조회, 생성, 삭제를 지원합니다. 경로를 조회할 때 심볼릭 링크와 Windows 재분석 지점을 건너뜁니다. 번들 마운트 도구는 게스트에서 조회한 파일 이름과 속성을 최대 1초 동안 캐시합니다. [unkernel 호스트 마운트](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/docs/1.sdk/7.mounts.md)

## .NET 프로세스 안에서의 Linux 태스크 전환

업스트림 JavaScript 호스트는 JSPI로 Wasm 호출 스택을 중단하고 재개합니다. SDK는 번들을 빌드할 때 릴리스 모듈에 Binaryen Asyncify를 적용합니다. Linux가 `unkernel.wasm_switch_to`를 호출하면 C# 호스트가 전환 전 태스크의 호출 스택을 별도 Wasm 메모리에 저장합니다. 새 태스크는 `ret_from_fork`로 시작하고 중단한 태스크는 저장한 스택을 복원해 재개합니다. BusyBox의 게스트 RAM은 128 MiB이며 Debian의 게스트 RAM은 512 MiB입니다. 두 모드 모두 호출 스택에 32 MiB를 따로 할당합니다. Wasmtime의 WASI Preview 1 구현은 시계와 콘솔 입출력을 처리하고 읽기 전용 디렉터리에서 initramfs를 읽습니다. 대화형 셸은 `/dev/hvc0`을 제어 터미널로 사용합니다. [unkernel 호스트 ABI](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/js/core/kernel.ts), [Binaryen Asyncify 구현](https://github.com/WebAssembly/binaryen/blob/version_132/src/passes/Asyncify.cpp)
