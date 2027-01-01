# LeanSteady의 Docker 공식 ARM64 이미지 직접 실행 검증

2027년 1월 1일, Windows 11 Pro x64에서 Docker Hub 공식 Alpine 이미지로 Redis 8.12.2, Nginx 1.31.11, PostgreSQL 19.0을 실행했습니다. LeanSteady는 공식 unkernel `v0.3.0-261202-b033dc7`과 기본 kwemu 인터프리터로 세 이미지의 AArch64 바이너리를 실행했습니다. 기준 실행에서 Nginx는 기동, HTTP 응답, 종료를 모두 통과했습니다. Redis는 기능 검증을 통과한 뒤 SIGTERM 종료 제한을 넘겼고, PostgreSQL은 SQL을 실행했으나 게스트 루프백에서 잘못된 암호도 받아들였습니다. [unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7)

태그별 매니페스트와 실행 파일을 고정하고, 최초 준비와 오프라인 캐시 재사용 시간을 측정했습니다. 원본 이미지 설정으로 먼저 검증한 뒤 Redis 종료 명령과 PostgreSQL TCP 인증 설정을 각각 조정했습니다. 조정 실행에서 세 서비스의 기능, 호스트 프로세스 종료, 루프백 포트 정리를 모두 확인했습니다.

검증 환경과 이미지 출처부터 정리하겠습니다. 이어서 레이어 병합, 기준 및 조정 실행, 시간과 메모리, 실행 환경이 지원하는 범위를 다룹니다.

## 공식 커널과 고정한 이미지 출처

별도 `copepod` 작업 트리의 HEAD는 원격 `main`과 같은 `0bf72fca4d24428759bd9bcd47b5e836c27530b0`였습니다. 호스트에는 Windows 11 Pro 빌드 26300과 Intel Core i7-1185G7, 약 31.8 GiB RAM을 사용했습니다. .NET SDK 11.0.100으로 `net10.0` 호스트를 빌드했습니다. Wasmtime 50.0.1, Python 3.15.3, Node.js 26.13.1을 사용했습니다. LeanSteady의 기존 준비 명령은 공식 `unkernel-up.wasm`의 SHA-256을 확인하고 Binaryen 132.0.0으로 Asyncify 번들을 생성합니다. 공식 입력의 SHA-256은 `99e7672c4a0e9f8682cccc1b8867577b08c77b550d63d4e2866ad32021e8082a`입니다. 검증에 사용한 Asyncify 산출물의 SHA-256은 `89f1b435263b2e2ba391bbd9c29654ef97a99e40516cabffff93072e2a768c1d`입니다. [LeanSteady 기준 소스](https://github.com/rkttu/LeanSteady/tree/0bf72fca4d24428759bd9bcd47b5e836c27530b0) [unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7)

레지스트리 클라이언트는 각 태그의 인덱스에서 `linux/arm64`의 `v8` 또는 variant가 비어 있는 매니페스트 하나를 선택했습니다. 아래 digest는 모두 SHA-256입니다. [Docker Registry API](https://docs.docker.com/reference/api/registry/latest/) [OCI 이미지 인덱스](https://github.com/opencontainers/image-spec/blob/main/image-index.md) [핀 파일](pins.json)

| Docker Hub 태그 | 인덱스 digest | Linux ARM64 매니페스트 digest |
| --- | --- | --- |
| `library/redis:alpine` | `7c001f908c1ff6b7cb87fabf75dce17abea4de0f4a4a1e26d94a43a7c2a4ddb2` | `7477cffdefe5e4f27fc5ed5856e1a67c0e8748c31b0913c91d5012184c7acbb6` |
| `library/nginx:alpine` | `25a0ee122bb000ec1286aa01f6dd34c8e01fb1a2c730e723398c513093cdc2c8` | `a8fb18930226142341addf4d27fec1a9960d21391d1240e3ece1a2b694624ec8` |
| `library/postgres:alpine` | `6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8` | `0a6a3fe9e27c605e85f49b658b856f706475584e952a82c9bed449220966b537` |

## 크기와 해시 검증을 통과한 레이어 병합

고정한 인덱스와 매니페스트, config, 레이어는 descriptor의 크기와 SHA-256을 확인한 뒤 digest 기반 캐시에 저장합니다. 캐시를 읽을 때도 같은 검증을 수행합니다. 병합기는 비압축 tar의 SHA-256을 config의 `rootfs.diff_ids`와 대조합니다. 모든 멤버는 Linux 경로를 가진 tar 레코드로 처리합니다. 병합 결과는 임시 파일을 완성한 뒤 교체합니다. [OCI descriptor](https://github.com/opencontainers/image-spec/blob/main/descriptor.md) [OCI 이미지 config](https://github.com/opencontainers/image-spec/blob/main/config.md)

병합기는 whiteout으로 하위 레이어의 지정 경로를 지우고 opaque 표식으로 해당 디렉터리의 하위 레이어 자식만 지웁니다. 같은 레이어의 신규 항목은 남깁니다. 숫자 UID 및 GID와 권한 비트를 기록하고 하드 링크의 파일 동일성과 심볼릭 링크 대상을 보존합니다. 심볼릭 링크 대상은 호스트 경로로 해석하지 않습니다. 경로 이탈, 링크 상위 경로 통과, 잘못된 하드 링크, 크기 및 해시 불일치를 거부합니다. 레지스트리, 레이어, 프로브, 실행 설정을 다룬 단위 테스트 25개를 Windows에서 통과했습니다. [OCI 레이어 명세](https://github.com/opencontainers/image-spec/blob/main/layer.md) [병합기](layers.py)

## 원본 설정의 기준 실행과 조정 결과

원본 Entrypoint와 Cmd를 배열 순서대로 전달하고 이미지 Env와 WorkingDir을 적용했습니다. 세 이미지에서 `User`가 비어 있어 초기 프로세스가 게스트 UID 및 GID `0`으로 시작했습니다. 이후 이미지 스크립트와 서비스가 자체 권한 전환을 수행합니다. 기준 실행에서 PostgreSQL에만 임시 `POSTGRES_PASSWORD`를 전달했습니다. [OCI 실행 설정](https://github.com/opencontainers/image-spec/blob/main/config.md) [게스트 실행 코드](Host/Program.cs)

| 이미지 | 원본 Entrypoint와 Cmd, 작업 디렉터리 | 기준 실행 | 조정 실행 |
| --- | --- | --- | --- |
| Redis | `docker-entrypoint.sh` + `redis-server`, `/data` | `PING` → `PONG`, `SET`과 `GET` 및 키 삭제 통과. SIGTERM을 받았으나 25초 안에 종료하지 못해 게스트 세션을 정리했습니다. | `SHUTDOWN NOSAVE NOW`로 종료한 뒤 게스트와 호스트가 코드 `0`을 반환했습니다. |
| Nginx | `/docker-entrypoint.sh` + `nginx -g 'daemon off;'`, `/` | `GET /`가 HTTP 200과 896바이트 기본 페이지를 반환했습니다. `SIGQUIT`로 정상 종료했습니다. | 같은 원본 설정으로 재검증을 통과했습니다. |
| PostgreSQL | `docker-entrypoint.sh` + `postgres`, `/` | 쓰기, 가시성, 커밋, 롤백은 통과했습니다. IPv4 루프백 HBA 규칙이 `trust`를 사용해 잘못된 암호도 받아들였습니다. `SIGINT`로 정상 종료했습니다. | 초기화 시 TCP를 `scram-sha-256`으로 지정했습니다. 올바른 암호로 SQL을 실행했고 잘못된 암호는 `28P01`을 반환했습니다. 두 세션의 트랜잭션 검사와 종료도 통과했습니다. |

Redis 로그에는 SIGTERM 핸들러가 종료를 예약한 상태까지 남았습니다. 종료가 지연된 내부 원인은 이번 검증에서 확인하지 못했습니다. 우회 범위는 검증 후 종료 명령에 한정했습니다. PostgreSQL은 `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256` 한 항목을 추가했습니다. 게스트 루프백 HBA가 SCRAM으로 바뀌었음을 SQL과 틀린 암호 검증으로 확인했습니다. 이 설정은 TCP 연결에 적용합니다. 게스트의 로컬 Unix 소켓에는 이미지의 기존 규칙이 적용됩니다. 세 서비스 모두 같은 공식 레이어와 서비스 바이너리를 사용했습니다. [Redis SHUTDOWN](https://redis.io/docs/latest/commands/shutdown/) [PostgreSQL 19 initdb](https://www.postgresql.org/docs/19/app-initdb.html) [PostgreSQL 19 HBA](https://www.postgresql.org/docs/19/auth-pg-hba-conf.html)

## 게스트에서 실행한 서비스 바이너리

게스트에서 실제 경로와 `--version` 또는 `-v` 출력, SHA-256을 수집했습니다. 이어서 병합한 tar에서 같은 경로의 바이트를 읽어 ELF64와 AArch64 헤더를 확인했습니다. 세 파일 모두 게스트와 tar의 SHA-256이 일치했습니다. [Redis 공식 이미지](https://hub.docker.com/_/redis) [Nginx 공식 이미지](https://hub.docker.com/_/nginx) [PostgreSQL 공식 이미지](https://hub.docker.com/_/postgres)

| 게스트 바이너리 | 확인한 버전 | SHA-256 |
| --- | --- | --- |
| `/usr/local/bin/redis-server` | Redis 8.12.2 | `0e937572d9116f1206eb51450ca21f3e6eda8fe54fdc3fca2e910486a05268d7` |
| `/usr/sbin/nginx` | Nginx 1.31.11 | `ddd6e376a069ae87751221db323627b62f4c919ba55f31e3a6cd83ed768bfe8c` |
| `/usr/local/bin/postgres` | PostgreSQL 19.0 | `e444c0ae3d23be512104b147fa02aedf8accfb916a79c37e05e34db101558ffb` |

## 최초 준비와 캐시 재검증 시간

새 디렉터리에서 커널 번들을 만드는 데 34.782초가 걸렸습니다. Nginx로 같은 번들을 두 번 부팅했습니다. 첫 실행에서 Wasmtime 커널 로드에 약 11.76초, 호스트 실행 시작부터 HTTP 응답까지 13.105초가 걸렸습니다. 같은 디스크 캐시를 재사용한 실행에서는 각각 약 0.16초와 1.518초가 걸렸습니다. 이 별도 측정에서 호스트 프로세스 최대 작업 집합은 첫 실행 약 1,592.7 MiB, 재사용 실행 약 285.1 MiB였습니다. [LeanSteady 커널 번들 준비 코드](../../src/LeanSteady.Sdk/LeanSteadyBundle.cs) [Wasmtime 캐시 설정 코드](../../src/LeanSteady.Sdk/KernelCache.cs)

이미지 최초 준비는 빈 캐시에서 고정 digest로 다운로드하는 데 걸린 시간입니다. 오프라인 재사용은 전체 blob을 다시 해시하는 시간입니다. 병합 tar는 두 경우 모두 새로 생성했습니다. 레지스트리 객체 수에는 인덱스, 매니페스트, config, 레이어가 들어갑니다. [레지스트리 구현](registry.py)

| 이미지 | 최초 레지스트리 준비 | 오프라인 재사용 | 최초 / 재사용 tar 병합 | 병합 tar 바이트 |
| --- | ---: | ---: | ---: | ---: |
| Redis | 11.545초, 10건 다운로드 | 0.061초, 10건 적중 | 0.666 / 0.671초 | 128,686,080 |
| Nginx | 20.222초, 11건 다운로드 | 0.044초, 11건 적중 | 0.359 / 0.491초 | 63,662,080 |
| PostgreSQL | 17.837초, 11건 다운로드 | 0.103초, 11건 적중 | 1.508 / 1.310초 | 314,941,440 |

## 서비스 시작, 메모리 및 포트 정리

시작 시간은 호스트 프로세스 실행부터 첫 프로토콜 응답까지 측정했습니다. 커널 로드, 게스트 부팅, 게스트 바이너리 해시 계산을 포함합니다. PostgreSQL은 매번 새 클러스터를 초기화했습니다. 작업 집합은 Windows가 기록한 호스트 프로세스 최고치입니다. Private bytes는 계측 이벤트에서 관찰한 최고치이며 게스트 RAM 설정과 다른 값입니다. 아래 수치는 캐시를 재사용한 단일 조정 실행의 관찰값입니다. [계측 및 실행 코드](run.py) [LeanSteady 포트 포워딩 코드](../../src/LeanSteady.Sdk/LeanSteadyTcpForward.cs)

| 이미지 | 시작 시간 | 게스트 RAM | 호스트 최대 작업 집합 | 호스트 private bytes | 종료 시간 | 조정 실행 포트 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Redis | 6.958초 | 512 MiB | 411.3 MiB | 650.0 MiB | 0.081초 | `6363` |
| Nginx | 1.561초 | 384 MiB | 283.9 MiB | 522.0 MiB | 0.068초 | `6369` |
| PostgreSQL | 28.499초 | 1,024 MiB | 863.0 MiB | 1,167.6 MiB | 0.290초 | `3641` |

조정 실행 세 건에서 서비스 종료 코드 `0`, 게스트 세션 정리 이벤트, 호스트 종료 코드 `0`을 확인했습니다. 기준 실행의 Redis 시간 초과에서도 호스트가 종료하고 포워딩 포트를 닫았습니다. 종료 후 사용했던 포트로 다시 연결해 리스너가 정리됐음을 확인하고 Windows TCP 리스너 목록과도 대조했습니다. PostgreSQL과 Redis의 IPv6 리스너 경고는 IPv4 루프백 검증에 영향을 주지 않았습니다. PostgreSQL은 locale 실행 파일 관련 경고 후에도 초기화와 SQL 검증을 통과했습니다. [루프백 정리 검사](run.py)

## OCI 동작과 격리 범위

LeanSteady는 병합 tar를 게스트에서 읽고 게스트 메모리 오버레이에 쓰기를 보관합니다. 포워딩은 지정한 게스트 루프백 포트를 호스트 `127.0.0.1`에 연결합니다. 이 실행에서 호스트 파일 마운트와 게스트 외부 네트워크 연결은 사용하지 않았습니다. LeanSteady의 부팅 오버레이와 `/dev`, `/proc`, `/sys`, `/run`, `/tmp` 마운트는 실제 게스트 환경에 포함합니다. 공식 이미지가 선언한 PostgreSQL 볼륨은 호스트 영속 볼륨으로 매핑하지 않습니다. [LeanSteady rootfs 부팅 코드](../../src/LeanSteady.Sdk/RootfsArchive.cs) [OCI 런타임 설정](https://github.com/opencontainers/runtime-spec/blob/main/config.md)

샘플은 OCI 런타임의 볼륨, 사용자 네임스페이스, 프로세스 capability 정책, cgroup, 헬스체크, 재시작 정책을 구현하지 않습니다. 레이어의 장치 파일, FIFO, 희소 파일, 인식 가능한 확장 속성과 ACL도 지원 범위에서 제외합니다. `User`가 비어 있지 않은 이미지에는 이미지 안의 `gosu` 또는 `su-exec`이 필요하며 공식 이미지 세 건에서 그 분기를 실서비스로 검증하지는 않았습니다. 같은 호스트의 다른 프로세스는 검증 도중 임시 리스너에 연결할 수 있습니다. 커널과 Wasmtime, LeanSteady의 격리 경계를 독립 보안 감사로 검증하지는 않았습니다. [OCI Linux 런타임 설정](https://github.com/opencontainers/runtime-spec/blob/main/config-linux.md) [LeanSteady SDK 세션](../../src/LeanSteady.Sdk/LeanSteadySession.cs)

## 직접 실행의 성과와 재현 범위

여기까지 정리하면 Windows x64의 LeanSteady는 세 공식 ARM64 이미지의 원본 레이어와 Entrypoint로 서비스를 시작했습니다. Nginx는 기준 설정으로 전체 검증을 통과했습니다. Redis의 기동과 기능 검증은 기준 설정으로 통과했으며 종료에만 프로토콜 명령을 사용했습니다. PostgreSQL은 원본 초기화 절차에 TCP 인증 인수를 추가한 후 암호 검증과 트랜잭션 검증을 모두 통과했습니다.

같은 이미지를 다시 평가할 때는 고정 digest와 두 실행 결과를 비교할 수 있습니다. 데이터를 계속 보존하거나 외부에 서비스를 노출하는 운영 조건은 이번 검증 범위 밖에 있습니다. [한국어 실행 안내](README.ko.md) [핀 파일](pins.json)
