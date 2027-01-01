# LeanSteady의 Docker 공식 ARM64 이미지 실행 안내

[English run guide](README.md) | [한국어 검증 결과](RESULTS.ko.md)

이 샘플은 Windows x64의 LeanSteady에서 Docker Hub 공식 `library/redis:alpine`, `library/nginx:alpine`, `library/postgres:alpine`을 실행합니다. 공식 unkernel과 기본 kwemu 인터프리터를 사용합니다. Python 3.11 이상, .NET 10 SDK 또는 .NET 10 런타임과 함께 설치한 호환 상위 SDK, 커널 준비를 위한 Node.js 24 이상, 수 GiB의 디스크 공간을 사용합니다. 처음 준비할 때 NuGet, GitHub, npm, Docker Hub에 연결합니다. Docker, Podman, WSL은 필요하지 않습니다.

## 커널 준비와 원본 설정 검증

LeanSteady 저장소 또는 소스 ZIP을 푼 디렉터리의 루트에서 다음 PowerShell 명령을 실행합니다. 고정한 이미지에서는 Redis의 SIGTERM 종료가 지연되고 PostgreSQL이 게스트 루프백에서 잘못된 암호도 받아들일 수 있어 기준 검증 명령이 종료 코드 `1`을 반환합니다.

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts/oci-poc/kernel
python -B -m unittest discover -s samples/OciImages -v
python -B samples/OciImages/run.py prepare all
python -B samples/OciImages/run.py verify all --offline
```

샘플은 실행마다 게스트 파일시스템을 새로 구성합니다. PostgreSQL 암호는 메모리에서 생성하고 표준 입력 파이프로 전달합니다. 각 서비스는 호스트 `127.0.0.1`에서 운영체제가 고른 임시 포트를 사용합니다. `--offline`은 레지스트리 접근을 로컬 캐시로 한정합니다. .NET 빌드는 의존성이 없으면 설정한 패키지 소스에 연결할 수 있습니다.

## Redis 종료와 PostgreSQL 인증 조정

Redis 종료 명령과 PostgreSQL TCP 암호 인증을 적용하려면 다음과 같이 실행합니다. 서비스 하나만 검증할 경우 `all` 자리에 `redis`, `nginx`, `postgres` 중 하나를 적습니다.

```powershell
python -B samples/OciImages/run.py verify all --offline --redis-shutdown-command --postgres-scram
```

`--redis-shutdown-command`는 Redis 검증 후 `SHUTDOWN NOSAVE NOW`를 보냅니다. `--postgres-scram`은 `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256`을 추가합니다. PostgreSQL 프로브는 올바른 암호로 SQL을 실행하고 잘못된 암호가 SQLSTATE `28P01`을 반환하는지 확인합니다. 이어서 두 세션에서 쓰기 결과, 커밋 가시성, 롤백을 검증합니다. Redis 프로브는 임시 키를 사용하고 Nginx 프로브는 HTTP 200과 기본 페이지를 확인합니다.

## 결과 파일과 이미지 핀

기본 작업 디렉터리 `.artifacts/oci-poc`에 `prepare.json`, `verify.json`, `verify-adjusted.json`과 게스트 로그를 남깁니다. 결과 JSON에는 시작 및 종료 시간, 호스트 프로세스 메모리, 실행 바이너리 SHA-256, 포트 정리 결과를 기록합니다. `--work <directory>`로 캐시와 병합 tar, 로그의 위치를 바꾸고 `--kernel <directory>`로 준비한 커널을 사용할 수 있습니다. 실행을 병행할 때는 작업 디렉터리를 각각 지정합니다.

`pins.json`은 Docker Hub 이미지 인덱스와 Linux ARM64/v8 매니페스트를 고정합니다. 캐시를 재사용할 때는 각 객체의 크기와 SHA-256을 다시 검증합니다. 병합기는 비압축 레이어의 diff ID도 확인합니다. 최신 태그를 별도로 평가할 때는 다음처럼 새 핀 경로를 지정합니다. 샘플은 기존 `pins.json`을 사용합니다.

```powershell
python -B samples/OciImages/registry.py all --cache .artifacts/oci-poc/registry `
    --lock .artifacts/oci-poc/new-pins.json --resolve
```

## 게스트 격리와 지원 범위

호스트는 검증한 blob을 저장하고 Linux 경로와 숫자 UID 및 GID를 담은 tar를 만듭니다. LeanSteady는 tar를 게스트 안에서만 풉니다. 멤버 경로로 호스트 파일을 선택하거나 아카이브의 상위 심볼릭 링크를 따라가도록 허용하지 않습니다. 게스트 쓰기는 메모리 오버레이에 남습니다. 샘플은 vsock으로 게스트 명령을 실행하고 지정한 IPv4 루프백 포트만 포워딩합니다. 게스트 외부 네트워크와 호스트 디렉터리 공유는 꺼져 있습니다. 같은 호스트의 다른 프로세스는 검증 중 임시 리스너에 접속할 수 있습니다.

샘플은 공식 이미지 세 개에 범위를 한정합니다. OCI 영속 볼륨, 헬스체크, capability 정책, 사용자 네임스페이스, 자원 cgroup, 운영용 샌드박스는 지원 범위에서 제외합니다. 병합기는 장치 파일, FIFO, 희소 파일, 인식 가능한 확장 속성과 ACL을 거부합니다. 이미지에 `User`가 있으면 해당 이미지의 `gosu` 또는 `su-exec`을 사용합니다. 이번에 고정한 세 이미지는 `User`를 지정하지 않습니다.
