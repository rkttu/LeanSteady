# LeanSteady

[English](README.md) | [릴리스](https://github.com/rkttu/LeanSteady/releases) | [자주 묻는 질문](FAQ.ko.md)

LeanSteady는 unkernel WebAssembly 커널과 Wasmtime을 사용해 .NET 프로세스 안에서 AArch64 Linux 게스트를 실행합니다. `leansteady` CLI로 Linux 셸에 접속하거나 `LeanSteady.Sdk`로 .NET 애플리케이션에서 게스트 세션을 제어할 수 있습니다.

**개발 진행 중.** API와 CLI 옵션 등 세부 사양은 예고 없이 바뀔 수 있습니다.

<p align="center">
  <img src="docs/images/distro-launcher.png" alt="Ubuntu 터미널 위에 띄운 LeanSteady의 ARM64 배포판 선택 창" width="1000" />
  <br />
  <a href="docs/usage.ko.md#mewui-데스크톱-배포판-런처">MewUI 데스크톱 런처 샘플 실행 방법</a>
</p>

## 주요 기능

- 커널 로그를 실시간으로 표시하는 대화형 BusyBox 셸
- Debian, Alpine, Fedora, Ubuntu 등 지원하는 ARM64 rootfs 부팅
- Docker Hub 공개 ARM64 이미지 가져오기와 로컬 조회, 루프백 TCP 포워딩을 통한 실행
- 호스트 디렉터리의 읽기 전용 및 쓰기 가능 마운트
- 게스트 외부 네트워크 접속, TCP 포트 포워딩, OpenSSH 공개 키를 사용하는 SSH와 SFTP
- .NET SDK를 통한 게스트 명령 실행, 파일 전송과 스트림 입출력
- .NET 도구 설치와 로컬 MCP 클라이언트에서의 Linux 게스트 제어

## 빠른 시작

### 릴리스 아카이브 사용

CLI 파일이 있는 릴리스에서 `leansteady-win-x64.tar.gz` 또는 `leansteady-linux-x64.tar.gz`와 `leansteady-kernel.zip`을 내려받습니다. CLI 압축을 풀고 Wasmtime 라이브러리를 실행 파일과 같은 디렉터리에 둡니다. 실행 파일 옆에 `.artifacts/` 디렉터리를 만들어 커널 ZIP의 압축을 풉니다. [릴리스 다운로드](https://github.com/rkttu/LeanSteady/releases)

실행 파일이 있는 디렉터리에서 Linux는 `./leansteady --interactive .artifacts`, Windows PowerShell은 `./leansteady.exe --interactive .artifacts`로 시작할 수 있습니다. BusyBox 프롬프트에서 `uname -m`으로 게스트 아키텍처를 확인하고 `exit`로 게스트를 종료합니다.

### 소스 코드에서 빌드

.NET 10 SDK와 PATH에서 실행할 수 있는 Node.js 24 이상을 준비합니다. 다음 명령으로 저장소를 내려받아 커널 번들을 준비하고 BusyBox 셸을 실행합니다. [.NET 10 다운로드](https://dotnet.microsoft.com/download/dotnet/10.0), [Node.js 다운로드](https://nodejs.org/en/download)

```sh
git clone https://github.com/rkttu/LeanSteady.git
cd LeanSteady
dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts
dotnet run --project src/LeanSteady.Cli -c Release -- --interactive .artifacts
```

## CLI 사용

`leansteady --interactive`는 마지막 인수로 커널 번들을 준비한 디렉터리를 받습니다. `--interactive` 뒤에 `--debian`을 쓰면 지정된 버전의 Debian 이미지를 내려받아 부팅합니다. `--interactive --rootfs <경로> .artifacts`로 호환되는 로컬 ARM64 아카이브나 디스크 이미지를 부팅할 수 있습니다. 옵션 목록은 `leansteady --help`에서 확인할 수 있습니다. [rootfs 형식](docs/usage.ko.md#rootfs-아카이브-부팅), [호스트 디렉터리 마운트](docs/usage.ko.md#호스트-디렉터리별-마운트-경로와-읽기-전용-설정), [게스트 네트워크](docs/usage.ko.md#busybox-셸의-외부-네트워크-접속)

`leansteady pull alpine`로 Docker Hub 이미지를 가져오고 `leansteady images`로 로컬 목록을 조회합니다. `leansteady run alpine uname -m`은 첫 실행에 사전 준비 커널을 내려받아 검증하고 kwemu 인터프리터로 게스트 명령을 실행합니다. [이미지 명령과 서비스 실행 예제](docs/usage.ko.md#docker-hub-이미지와-루프백-서비스)

## .NET 도구와 로컬 MCP 서버

소스에서 `LeanSteady.Cli` 패키지를 만들고 `dotnet tool install`로 설치할 수 있습니다. 로컬 MCP 클라이언트에 `leansteady --mcp <커널-디렉터리>`를 등록하면 Linux 게스트를 부팅하고 명령을 실행하거나 게스트 파일을 읽고 쓸 수 있습니다. Native AOT CLI도 같은 명령으로 MCP 서버를 시작합니다. [설치 및 MCP 클라이언트 설정](docs/mcp.md)

## SDK 사용

.NET 10 애플리케이션에서 `src/LeanSteady.Sdk/LeanSteady.Sdk.csproj`를 참조합니다. `.artifacts/`에 부팅 파일을 준비하면 아래 코드로 번들 게스트를 부팅해 아키텍처를 출력할 수 있습니다.

```csharp
using LeanSteady.Sdk;

await using var kernel = await LeanSteadyKernel.CompileAsync(".artifacts");
await using var linux = await kernel.BootAsync();
return await linux.RunAsync("/bin/uname", ["-m"],
    standardOutput: Console.OpenStandardOutput());
```

`BootRootfsAsync`로 가져온 배포판을 부팅하거나 `LeanSteadyBundle.BuildAsync`로 .NET 애플리케이션에서 부팅 파일을 준비할 수 있습니다. [SDK 사용 가이드](docs/usage.ko.md#net-애플리케이션에서-linux-세션-사용), [실행 가능한 예제](samples/)

`LeanSteady.Sdk.Oci`로 Docker Hub의 고정 Linux ARM64 이미지를 받아 게스트 루트 파일시스템 tar로 병합할 수 있습니다. 샘플은 루프백 포워딩을 통해 Redis, Nginx, PostgreSQL을 검증합니다. [OCI 이미지 샘플과 C# 예제](samples/OciImages/Runner/README.ko.md)

Redis와 Aspire 예제는 Windows에서 ARM64 Linux 게스트를 부팅하고 Redis 서버의 실행과 종료를 관리합니다. [Redis와 Aspire 예제](samples/RedisAspire/)

`LeanSteady.Aspire`는 미리 준비한 자산으로 Aspire AppHost에서 임시 Redis 및 PostgreSQL 게스트를 실행합니다. 이 실행 경로는 Node.js와 npm을 사용하지 않습니다. [패키지 설치와 실행 예제](docs/aspire.ko.md)

고정 커널에서 kwemu JIT를 사용하려면 CLI에 `--jit`를 전달하거나 SDK에서 `KwemuExecutionMode.Jit`를 선택합니다. 기본 모드에서는 게스트 명령을 해석기로 실행합니다. JIT의 효과는 작업과 컴파일된 게스트 코드의 재사용 빈도에 따라 달라집니다. [JIT 사용법과 한도](docs/usage.ko.md#선택-기능인-kwemu-jit-가속), [ASLR과 프로세스 간 재사용](https://github.com/rkttu/LeanSteady/issues/3)

## 문서

- [사용 가이드](docs/usage.ko.md)에서 커널 준비, rootfs 이미지, 네트워크와 SDK 사용법을 확인할 수 있습니다.
- [데스크톱 배포판 런처](docs/usage.ko.md#mewui-데스크톱-배포판-런처)의 MewUI 창에서 Linux 이미지를 부팅할 수 있습니다.
- [자주 묻는 질문](FAQ.ko.md)은 WSL 및 범용 VM과의 차이를 설명합니다.
- [릴리스 구성](docs/releases.md)에는 릴리스 파일, 대응 소스와 Native AOT 의존성 정보를 정리했습니다.
- [로드맵](docs/roadmap.md)에는 향후 작업 범위와 검증 기준을 영어로 기록했습니다.
- [검증 기록](docs/verification.md)에는 테스트 실행 방법과 결과를 영어로 기록했습니다.

## 기여

`dotnet build src/LeanSteady.slnx -c Release`로 솔루션을 빌드하고, [검증 절차](docs/verification.md#reproducing-verification-from-a-fresh-checkout)로 변경 사항을 확인할 수 있습니다. [이슈 등록](https://github.com/rkttu/LeanSteady/issues)

## 라이선스

CLI에는 AGPL-3.0-only를 적용하고 SDK에는 LGPL-3.0-only를 적용합니다. 커널과 게스트 패키지, 포함한 외부 구성 요소는 각각의 업스트림 라이선스를 따릅니다. [라이선스 안내](LICENSE.md)
