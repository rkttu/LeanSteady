# LeanSteady.Aspire NuGet 검증과 게시 절차

[English](aspire-nuget.md)

`LeanSteady Aspire NuGet` 워크플로는 `LeanSteady.Aspire`의 `0.1.0-alpha.4`을 빌드하고 검증합니다. 기본 실행은 검증을 마친 뒤 Release nupkg와 테스트 보고서를 GitHub Actions에 보관합니다. 테스트 AppHost는 [alpha.3 자산 프리릴리스](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets)에서 준비된 커널과 서비스 ZIP을 가져옵니다.

## 검증 실행과 릴리스 트리거

워크플로는 관련 경로가 바뀌는 `main` 푸시와 `main` 대상 PR을 검증합니다. 수동 실행에서 `publish` 입력의 기본값은 `false`입니다. GitHub는 기본 브랜치에 워크플로 파일이 있으면 수동 실행 메뉴를 표시합니다. 게시 작업은 `rkttu/LeanSteady`의 `main`에서 운영자가 `publish: true`를 선택했을 때만 시작 조건을 충족합니다. [워크플로 파일](../.github/workflows/aspire-nuget.yml), [GitHub 수동 실행 규칙](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch).

커널 번들 워크플로는 CLI와 커널 릴리스에 사용합니다. 조건에 맞는 버전 태그를 푸시하면 검증한 파일을 GitHub 릴리스에 추가할 수 있습니다. 새 워크플로는 `v*-aspire-assets` 태그를 실행 대상에서 제외합니다. 수동 실행은 커널 번들 검증에서 마칩니다. [이전 alpha.3 자산 태그 실행](https://github.com/rkttu/LeanSteady/actions/runs/52690904476)은 당시의 `v*` 규칙을 사용했습니다. GitHub는 해당 태그에서 이전 워크플로 파일을 읽고 과거 작업을 다시 실행할 때도 당시 커밋을 사용합니다. 커널 검증을 수동으로 실행할 때는 변경을 반영한 브랜치를 선택합니다. [커널 번들 워크플로](../.github/workflows/kernel-bundle.yml), [GitHub 재실행 동작](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/re-run-workflows-and-jobs).

## 패키지 해시와 플랫폼별 검증 결과

패키징 작업은 실행 시도마다 .NET SDK 10.0.405로 `LeanSteady.Aspire.0.1.0-alpha.4.nupkg`를 한 번 빌드합니다. 사전 검사는 메타데이터, README, 라이선스와 고지, 의존성, 파일 목록, 다섯 RID의 구성 파일을 확인합니다. NuGet.org 공개 인덱스에서 등록 여부를 조회하고 패키지 ID와 버전의 상태를 기록합니다. 이 인덱스에는 목록에 표시하지 않는 버전도 포함합니다. 게시할 때는 인덱스에 이전 버전 `0.1.0-alpha.3`이 있고 새 버전이 없는지 확인합니다. 기본 검증은 이미 게시한 버전에도 실행할 수 있습니다. 사전 검사에서는 GitHub 릴리스에 있는 게스트 ZIP과 대응 소스 아카이브의 메타데이터도 확인합니다. [NuGet 패키지 콘텐츠 API](https://learn.microsoft.com/en-us/nuget/api/package-base-address-resource), [게스트 자산 검증 기준](../src/LeanSteady.Aspire.Runner/prepared-assets.json).

세 소비자 작업은 같은 패키지를 내려받습니다. 작업마다 새 NuGet 패키지 디렉터리에 복원하고 체크아웃 밖에 독립 AppHost를 빌드합니다. SHA-256을 비교하고 AppHost의 `PATH`에서 Node.js와 npm을 찾을 수 없는지 확인합니다. 빈 캐시와 공개 ZIP으로 두 게스트를 실행한 뒤 정상 인증과 잘못된 자격 증명 거부, Redis와 PostgreSQL 데이터 왕복, 정상 종료, 캐시 재사용을 검사합니다. 실행 검증은 `win-x64`, `linux-x64`, `osx-arm64`에서 수행합니다. 패키지 검사는 `linux-arm64`와 `osx-x64`도 포함합니다. [소비자 검증 예제](../samples/LeanSteadyAspire/).

실행의 **Artifacts**에서 `leansteady-aspire-nupkg-<attempt>`를 열면 nupkg, `SHA256SUMS`, `preflight.json`을 확인할 수 있습니다. `leansteady-aspire-consumer-<RID>-<attempt>`에는 플랫폼별 `verification.json`이 들어 있습니다. 같은 실행 시도의 보고서와 해시를 함께 비교합니다. 모든 작업을 다시 실행하면 해당 시도의 패키지와 보고서가 각각 생성됩니다. [GitHub Actions 산출물 내려받기](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/download-workflow-artifacts).

저장소 루트에서 소비자 검증을 반복할 수 있습니다. 내려받은 아티팩트를 푼 경로와 패키징 작업에 표시된 SHA-256을 스크립트에 전달하면 독립 소비자 프로젝트를 만들고 NuGet.org에서 의존성을 복원합니다. [소비자 검증 스크립트](../samples/LeanSteadyAspire/Verify.ps1).

```powershell
$feed = (Resolve-Path './leansteady-aspire-nupkg-1').Path
$expectedSha256 = 'SHA256_FROM_THE_PACK_JOB_SUMMARY'
pwsh -NoProfile -File ./samples/LeanSteadyAspire/Verify.ps1 -Feed $feed -ExpectedPackageSha256 $expectedSha256
```

## GitHub 게시 환경의 보호 규칙

`rkttu/LeanSteady`의 **Settings**에서 **Environments**를 열고 `nuget.org` 환경을 만듭니다. **Required reviewers**를 켜고 게시 검토자를 지정합니다. **Allow administrators to bypass configured protection rules**의 선택을 해제합니다. **Selected branches and tags**를 선택한 뒤 `main`에 해당하는 **Branch** 규칙 하나를 추가하고 보호 규칙을 저장합니다. 다른 관리자가 배포를 검토할 수 있다면 **Prevent self-review**를 켜서 실행 요청자의 승인을 제한할 수 있습니다. GitHub는 지정한 검토자 중 한 명의 승인을 받으면 게시 작업을 시작합니다. [GitHub 배포 환경 관리](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments#creating-an-environment).

환경 변수 `NUGET_USER`에는 Trusted Publishing 정책을 만드는 계정의 NuGet.org 프로필 이름을 지정합니다. GitHub 사용자 이름이나 로그인 이메일과 다를 수 있으므로 NuGet.org 프로필에 표시하는 이름을 사용합니다. GitHub는 게시 작업에 OIDC 토큰을 발급합니다. NuGet.org는 업로드 직전에 이 토큰을 받아 유효 기간이 한 시간인 API 키를 발급합니다. [Trusted Publishing 설정](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#github-actions-setup), [NuGet Login 액션](https://github.com/NuGet/login).

## 첫 버전 게시용 NuGet.org 정책

게시 계정으로 NuGet.org에 로그인하고 프로필 메뉴에서 **Trusted Publishing**을 엽니다. `LeanSteady.Aspire`를 소유할 주체를 선택합니다. NuGet Gallery에서는 게시 계정이나 그 계정이 속한 조직이 이미 패키지를 하나 이상 소유한 경우에 정책을 만들 수 있습니다. 해당 조건을 충족하면 새 패키지 게시 권한을 사용해 `LeanSteady.Aspire`의 첫 버전을 올릴 수 있습니다. 첫 업로드 일정을 잡기 전에 Gallery에서 소유자 자격을 확인할 수 있습니다. [NuGet Gallery 정책 양식](https://github.com/NuGet/NuGetGallery/blob/e7340a6efd1b81e20fbd6d1406575009b6685d80/src/NuGetGallery/Views/Users/TrustedPublishing.cshtml), [NuGet 정책 소유권](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#policy-ownership).

| 정책 항목 | 설정값 |
| --- | --- |
| 게시자 유형 | GitHub Actions |
| 저장소 소유자 | `rkttu` |
| 저장소 | `LeanSteady` |
| 워크플로 파일 | `aspire-nuget.yml` |
| 환경 | `nuget.org` |
| 첫 버전 게시 범위 | Push new packages and package versions |
| Glob Patterns and Packages | `LeanSteady.Aspire` |

워크플로 파일에는 표에 적은 파일명을 입력합니다. 첫 버전을 지정한 소유자 아래에서 공개한 뒤에는 해당 패키지의 새 버전 게시 권한만 부여할 수 있습니다. NuGet.org에서 임시 활성화 상태를 표시하면 실행을 요청하기 전에 7일의 유효 기간을 확인합니다. 그 기간에 게시가 성공하면 NuGet.org는 정책을 GitHub 저장소 ID 및 소유자 ID와 연결합니다. [NuGet 정책 범위](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#select-scopes), [정책의 임시 활성화](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing#policies-pending-full-activation).

## 게시 승인과 후보 파일 대조

1. `main`에서 `publish`를 끈 상태로 `LeanSteady Aspire NuGet`을 실행하고 사전 검사와 세 소비자 작업의 결과를 확인합니다.
2. 게시를 결정한 경우 `main`에서 `publish`를 켜고 같은 워크플로를 실행합니다. `nuget.org` 배포 승인 요청이 나타나면 해당 실행의 커밋, nupkg의 SHA-256, 세 플랫폼의 성공 보고서를 검토합니다.
3. **Review deployments**에서 `nuget.org`를 선택합니다. 게시하려는 후보와 일치하면 **Approve and deploy**를 선택합니다. 게시 작업은 승인 기록을 확인합니다. 이어서 같은 nupkg와 NuGet.org의 버전 중복 여부를 검사한 뒤 Trusted Publishing으로 해당 파일을 업로드합니다. [GitHub 배포 승인 절차](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/review-deployments).

NuGet.org 검증이 끝나면 패키지 페이지에서 버전과 소유자를 확인하고 공개 피드에서 같은 버전을 복원할 수 있습니다. NuGet.org는 업로드한 패키지에 저장소 서명을 추가합니다. Actions에 보관한 SHA-256으로 제출한 파일을 식별할 수 있습니다. [패키지 페이지](https://www.nuget.org/packages/LeanSteady.Aspire/), [NuGet 패키지 게시 및 검증](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package), [NuGet 저장소 서명](https://learn.microsoft.com/en-us/nuget/reference/signed-packages-reference).

## 검증 범위와 게시 조건

여기까지 정리하면 기본 실행은 패키지 검사, 공개 게스트 자산 확인, 세 플랫폼의 AppHost 실행을 검증합니다. NuGet.org 토큰 교환과 업로드는 게시를 선택한 실행에서 수행합니다. 게시 작업은 GitHub 환경 승인과 NuGet.org의 Trusted Publishing 정책을 사용합니다. 게스트 원본 소스와 고지는 [alpha.3 자산 프리릴리스](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets)에서 확인할 수 있습니다. [게스트 설치와 캐시 동작](aspire.ko.md).
