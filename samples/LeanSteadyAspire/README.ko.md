# 로컬 Aspire AppHost의 Redis 및 PostgreSQL 예제

[English](README.md)

예제는 .NET 10과 Aspire 13.6.5를 사용하며 `LeanSteady.Aspire`의 `0.1.0-alpha.4`을 참조합니다. AppHost는 인증을 사용하는 Redis 및 PostgreSQL 게스트와 루프백 전용 ASP.NET Core 앱을 시작합니다. Windows x64, glibc 기반 Linux x64 및 ARM64, macOS Apple Silicon 및 Intel에서 동일한 로컬 NuGet 패키지를 복원합니다. 실행기는 .NET으로 준비된 커널과 각 서비스 자산을 검증하고 설치합니다. [AppHost 프로젝트](AppHost/AppHost.csproj), [패키지 안내](../../docs/aspire.ko.md)

## 독립 소비자 실행과 자동 검증

소비자 ZIP을 푼 디렉터리에서 PowerShell 7.4 이상을 엽니다. `$feed`에 패키지가 있는 디렉터리의 절대 경로를 지정합니다. ZIP에 들어 있는 피드를 사용하려면 `(Resolve-Path ./feed).Path`를 지정합니다. Linux와 macOS에서는 `lsof`로 리스너를 확인합니다. 검증 스크립트는 저장소 밖의 새 디렉터리에서 NuGet 패키지를 복원하고 SHA-256을 로컬 피드 원본과 비교합니다.

```powershell
pwsh -NoProfile -File ./samples/LeanSteadyAspire/Verify.ps1 -Feed $feed
```

검증 스크립트는 소비자 `PATH`에서 Node.js와 npm을 포함하는 디렉터리를 제거합니다. 기본 검증에서는 빈 캐시로 두 게스트를 동시에 실행하고 같은 캐시로 재시작합니다. 실행기 아키텍처와 `WaitFor` 순서, 인증 성공과 잘못된 자격 증명 거부, Redis SET/GET과 PostgreSQL CRUD 및 트랜잭션을 검사합니다. 새 AppHost에서 이전 데이터가 사라지고 자격 증명이 바뀌는지 확인합니다. 이후 캐시 손상 복구를 시험하고 서비스별 빈 캐시에서 각 게스트를 실행합니다. 각 실행에서 게스트의 종료 응답과 프로세스 및 포트 회수를 검사합니다. Unix의 재시작 검증에는 `SIGTERM`을 사용합니다. 작업 디렉터리의 `verification.json`에 NuGet 복원, 빌드, AppHost 준비 시간을 별도로 기록합니다. [검증 스크립트](Verify.ps1)

번들의 `assets` 디렉터리를 사용하려면 `-AssetDirectory ./assets`를 지정합니다. `-Mode both`는 두 서비스가 캐시를 공유하는 시나리오만 실행합니다. `-Mode redis`와 `-Mode postgres`는 서비스 하나를 실행합니다. `-ExpectedPackageSha256`에는 패키지의 예상 해시를 지정합니다. `-WorkDirectory`를 지정하면 독립 소비자와 검증 보고서를 해당 경로에 저장합니다. `-CacheDirectory`로 지정한 캐시는 검증 스크립트가 의도적으로 손상시키는 대상에서 제외합니다. [영문 실행 예제](README.md)
