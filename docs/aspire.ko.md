# Aspire AppHost의 임시 Redis 및 PostgreSQL 게스트

`LeanSteady.Aspire`는 로컬 개발과 통합 테스트를 위해 Redis 8.8.1과 PostgreSQL 18.7을 각각 Alpine 3.25 ARM64 게스트에서 실행합니다. 이 프리릴리스는 .NET 10 SDK 및 런타임과 Aspire 13.6.5를 사용합니다. 패키지 하나에 Windows x64, glibc 기반 Linux x64 및 ARM64, macOS Apple Silicon 및 Intel용 실행기와 Wasmtime 50.0.1 네이티브 라이브러리를 담습니다. Aspire는 AppHost 프로세스의 아키텍처에 맞는 실행기를 시작합니다. 다섯 호스트에서 모두 ARM64 게스트를 실행합니다. [Aspire 실행 파일 리소스](https://learn.microsoft.com/dotnet/aspire/fundamentals/orchestrate-resources)

## NuGet.org에서 설치

AppHost 프로젝트에서 `dotnet add package LeanSteady.Aspire --version 0.1.0-alpha.4`를 실행합니다. 패키지에 포함한 실행기는 OCI 레지스트리 토큰 갱신과 패딩이 있는 gzip 레이어 처리를 개선한 SDK를 사용합니다. Aspire 리소스 API는 기존과 같이 미리 준비한 Redis와 PostgreSQL 게스트를 실행합니다.

## 로컬 NuGet 피드에서 설치

alpha.4 소스에서 다음 명령을 실행하면 `.artifacts/nuget`에 `LeanSteady.Aspire.0.1.0-alpha.4.nupkg`를 생성합니다.

```powershell
dotnet pack src/LeanSteady.Aspire/LeanSteady.Aspire.csproj -c Release -o .artifacts/nuget
```

AppHost에서 사용하는 기존 NuGet 소스에 패키지가 있는 디렉터리를 추가합니다. 예를 들어 `dotnet nuget add source "/path/to/local feed" --name LeanSteadyLocal`에서 경로를 해당 디렉터리로 바꿔 실행합니다. AppHost 프로젝트에 `<PackageReference Include="LeanSteady.Aspire" Version="0.1.0-alpha.4" />`를 추가하고 복원하면 패키지가 빌드 및 게시 디렉터리의 `leansteady-runner/<rid>/`에 실행기를 복사합니다. 대응하는 실행기가 없는 환경에서는 두 리소스 API 모두 감지한 OS와 프로세스 아키텍처를 오류에 표시합니다. [NuGet 패키지 소스 설정](https://learn.microsoft.com/nuget/reference/nuget-config-file#package-source-sections)

## 리소스 참조와 프로토콜 헬스 체크

`WithReference`로 의존 앱에 연결 문자열을 전달하고 `WaitFor`로 서비스의 헬스 체크가 통과할 때까지 기다립니다. 아래 이름을 사용하면 의존 앱에서 `GetConnectionString("redis")`와 `GetConnectionString("postgres")`로 값을 읽을 수 있습니다.

```csharp
var builder = DistributedApplication.CreateBuilder(args);
var redis = builder.AddLeanSteadyRedis("redis");
var postgres = builder.AddLeanSteadyPostgres("postgres");

builder.AddProject<Projects.Web>("web")
    .WithReference(redis).WaitFor(redis)
    .WithReference(postgres).WaitFor(postgres);

await builder.Build().RunAsync();
```

Aspire가 리소스마다 동적 포트를 할당합니다. LeanSteady는 `127.0.0.1`에서 해당 포트를 열고 게스트로 TCP 연결을 전달합니다. Redis는 인증 후 `PING`의 `PONG` 응답을 받으면 준비가 끝납니다. PostgreSQL은 인증한 세션에서 `SELECT 1`이 성공하면 준비가 끝납니다. 두 리소스는 각각 사용할 수 있습니다. 통합 예제는 의존 ASP.NET Core 앱의 HTTP 엔드포인트를 통해 두 데이터베이스를 함께 검증합니다. [실행 예제와 검증 스크립트](https://github.com/rkttu/LeanSteady/tree/main/samples/LeanSteadyAspire)

## 준비한 게스트 자산과 오프라인 캐시 복구

alpha.4는 alpha.3에서 준비한 ZIP 세 개를 그대로 사용합니다. 커널 ZIP에는 공식 단일 CPU unkernel 릴리스에서 준비한 이식 가능한 Wasm과 initramfs를 담습니다. Redis와 PostgreSQL ZIP에는 Alpine ARM64 루트 파일시스템을 각각 담습니다. PostgreSQL ZIP은 자격 증명이 없는 클러스터 템플릿도 제공합니다. 실행기는 커널 ZIP과 사용하는 서비스의 ZIP만 가져옵니다. ZIP과 추출 파일의 크기와 SHA-256을 고정값과 비교한 뒤 설치합니다. 게스트는 기본 인터프리터와 Linux ASLR을 사용합니다. 패키지 설치, 빈 캐시에서의 첫 실행, 손상 복구에 Node.js와 npm이 필요하지 않습니다. 첫 실행에는 호스트에서 Wasmtime으로 Wasm을 컴파일하는 시간이 포함됩니다. [공식 unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261211-8c60aa6), [검증 기준 파일](https://github.com/rkttu/LeanSteady/blob/main/src/LeanSteady.Aspire.Runner/prepared-assets.json)

기본 다운로드 주소는 전용 GitHub 프리릴리스입니다. `LEANSTEADY_ASPIRE_ASSET_DIRECTORY`에 같은 ZIP들을 담은 디렉터리를 지정하면 실행기가 로컬 파일을 사용합니다. 추출 파일이 손상되면 먼저 캐시에 보관한 ZIP을 검증하고 복구에 사용합니다. 캐시의 ZIP도 없거나 손상된 경우에는 지정한 원본 경로에서 다시 가져옵니다. AppHost는 상대 경로를 자체 디렉터리 기준으로 해석합니다. 오프라인에서 AppHost를 빌드하려면 NuGet 의존 패키지도 미리 복원해 두거나 로컬 피드에 가져올 수 있습니다. [alpha.3 자산 다운로드 위치](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets)

기본 캐시 경로는 Windows의 `%LOCALAPPDATA%\LeanSteady\Aspire\v2`, Linux의 `$XDG_CACHE_HOME/LeanSteady/Aspire/v2`, macOS의 `$HOME/Library/Caches/LeanSteady/Aspire/v2`입니다. Linux에서 `XDG_CACHE_HOME`이 절대 경로가 아니면 `$HOME/.cache/LeanSteady/Aspire/v2`를 사용합니다. `LEANSTEADY_ASPIRE_CACHE`로 쓰기 가능한 다른 경로를 지정할 수 있습니다. 같은 캐시를 쓰는 실행기는 아카이브별 설치와 최초 Wasmtime 컴파일에 잠금을 사용합니다. 각 세션은 별도의 게스트를 시작하고 세션 안에 데이터를 기록합니다. Wasmtime은 캐시에 네이티브 코드를 저장하므로 신뢰할 수 있는 계정만 캐시에 쓰기 권한을 갖도록 구성할 수 있습니다. [XDG 기본 디렉터리 명세](https://specifications.freedesktop.org/basedir-spec/latest/)

## 배포 자산 빌드

nupkg를 빌드할 때는 소스에 포함한 자산별 고정 해시와 .NET 10 SDK를 사용합니다. 게스트 ZIP을 다시 만드는 빌드에서는 Node.js 24 이상으로 고정 버전의 Binaryen 도구를 실행합니다. 빌드 도구는 공식 Wasm과 Alpine 입력의 SHA-256을 확인하고 Asyncify Wasm을 준비합니다. 이어서 빌드 게스트에 고정 버전의 서명된 APK를 설치하고 서비스별 루트 파일시스템을 내보냅니다. PostgreSQL 템플릿은 로컬 peer 인증을 허용하고 원격 인증을 거부하는 설정으로 초기화합니다. PostgreSQL은 initdb 실행마다 클러스터 식별자와 제어 파일의 상태를 생성합니다. 패키지는 배포에 사용하는 스냅샷의 해시를 고정합니다. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132), [PostgreSQL initdb](https://www.postgresql.org/docs/18/app-initdb.html)

## 게스트 종료와 데이터 수명

기본 게스트 메모리는 Redis 256 MiB, PostgreSQL 384 MiB입니다. Redis는 영속 저장을 끕니다. PostgreSQL은 빈 템플릿을 게스트 RAM으로 복사하고 기존 WAL과 동기화 설정을 유지합니다. 복제본은 템플릿의 PostgreSQL 시스템 식별자를 공유합니다. 지원 플랫폼에서 Ctrl+C로 AppHost를 종료할 수 있으며 Unix에서는 `SIGTERM`도 사용할 수 있습니다. 정상 종료에서 AppHost는 Aspire가 리소스 정리를 마치기 전에 실행기에 게스트 세션과 루프백 리스너 해제를 요청합니다. 새 게스트는 빈 상태로 시작합니다. 디스크 캐시에는 준비 자산을 보관합니다. [PostgreSQL WAL 설정](https://www.postgresql.org/docs/18/runtime-config-wal.html)

AppHost는 실행할 때마다 자격 증명을 생성해 프로세스 환경에서 전달합니다. PostgreSQL은 루프백 연결에서 TLS 없이 SCRAM으로 인증합니다. 로컬에서 충분한 권한을 가진 프로세스는 실행 중인 프로세스의 환경을 읽을 수 있습니다. 이 리소스는 로컬 개발과 종료 후 데이터를 폐기하는 통합 테스트를 지원합니다. [PostgreSQL 암호 인증](https://www.postgresql.org/docs/18/auth-password.html)

CI 산출물 이름과 게시 운영자 설정은 [NuGet 검증 및 게시 절차](https://github.com/rkttu/LeanSteady/blob/main/docs/aspire-nuget.ko.md)에서 확인할 수 있습니다.
