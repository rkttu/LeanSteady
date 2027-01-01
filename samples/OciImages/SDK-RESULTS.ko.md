# LeanSteady OCI 이미지 SDK 이전 검증

2027년 1월 1일, LeanSteady SDK에 Docker Hub 이미지 가져오기와 레이어 병합 API를 추가했습니다. Windows 11 Pro x64에서 기존 핀으로 Redis 8.12.2, Nginx 1.31.11, PostgreSQL 19.0을 다운로드했습니다. Windows와 WSL2 Ubuntu에서 공식 unkernel `v0.3.0-261202-b033dc7`과 기본 kwemu 인터프리터로 세 서비스의 조정 실행을 검증했습니다. [고정 이미지 핀](pins.json) [공식 unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7)

Windows에서 빈 캐시 다운로드와 오프라인 재사용, 손상된 캐시 복구, Python PoC와 병합한 tar의 동등성을 확인했습니다. Windows 기준 실행은 기존과 같은 Redis 및 PostgreSQL 문제를 재현했습니다. 두 플랫폼의 조정 실행은 실제 요청과 정상 종료를 통과했습니다.

검증 환경과 SDK API부터 살펴보겠습니다. 이어서 레지스트리 준비, 레이어 동등성, 서비스 실행, 회귀 검사와 전달 범위를 다룹니다.

## 공식 커널을 재사용한 실행 환경

Windows에서는 Windows 11 Pro 빌드 26300과 Intel Core i7-1185G7의 x64 호스트에서 .NET SDK 11.0.100으로 `net10.0`을 빌드했습니다. Linux에서는 WSL2의 Ubuntu 26.04 x64와 .NET SDK 10.0.115를 사용했습니다. 두 플랫폼에서 Wasmtime 50.0.1과 같은 커널 입력을 사용했습니다. Windows는 Python PoC에서 준비한 커널 번들을 사용했고, Linux는 커널과 initramfs를 Linux 파일시스템에 복사한 뒤 Wasmtime 캐시를 새로 만들었습니다. [LeanSteady 커널 SDK](../../src/LeanSteady.Sdk/LeanSteadyKernel.cs) [커널 번들 준비 코드](../../src/LeanSteady.Sdk/LeanSteadyBundle.cs)

공식 `unkernel-up.wasm`의 SHA-256은 `99e7672c4a0e9f8682cccc1b8867577b08c77b550d63d4e2866ad32021e8082a`였고 Asyncify 산출물은 `89f1b435263b2e2ba391bbd9c29654ef97a99e40516cabffff93072e2a768c1d`였습니다. 새 커널 번들을 만들 때 기존 준비 명령이 GitHub와 npm 레지스트리에 연결해 Node.js 24 이상으로 Binaryen을 실행합니다. 이미지 SDK와 준비한 커널로 실행하는 샘플은 Python, 호스트 `tar`, Docker, Podman 또는 Node.js를 호출하지 않습니다. [공식 unkernel 릴리스](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261202-b033dc7) [샘플 사용 안내](Runner/README.ko.md)

## Docker Hub 객체 검증과 캐시 복구

`OciRegistryClient`는 Docker Hub에서 저장소별 읽기 토큰을 받아 사용합니다. 리디렉션은 HTTPS에서만 따르며 전달 요청에 원래의 `Authorization` 헤더를 싣지 않습니다. SDK는 태그를 해석할 때 인덱스의 응답 digest를 검증하고 `linux/arm64`의 `v8` 또는 variant 미지정 매니페스트가 하나인지 확인합니다. 고정 핀으로 가져올 때는 인덱스와 매니페스트를 digest로 요청합니다. config와 레이어는 descriptor의 크기와 SHA-256을 스트리밍으로 대조합니다. [Docker Registry 인증](https://docs.docker.com/reference/api/registry/auth/) [OCI 이미지 인덱스](https://github.com/opencontainers/image-spec/blob/main/image-index.md) [레지스트리 SDK](../../src/LeanSteady.Sdk/Oci/OciRegistryClient.cs)

Windows에서 빈 디렉터리로 첫 다운로드를 실행했고 이어서 같은 캐시에서 오프라인 준비를 실행했습니다. 두 실행은 같은 핀을 사용했고 각각 새 tar를 만들었습니다. 다음은 한 번씩 측정한 경과 시간입니다. [핀 파일](pins.json) [OCI descriptor](https://github.com/opencontainers/image-spec/blob/main/descriptor.md)

| 이미지 | 최초 다운로드 수 및 본문 바이트 | 최초 레지스트리 / 병합 | 오프라인 적중 수 | 오프라인 레지스트리 / 병합 |
| --- | ---: | ---: | ---: | ---: |
| Redis | 10건, 45,273,502바이트 | 7.287초 / 0.882초 | 10건 | 0.102초 / 0.985초 |
| Nginx | 11건, 29,042,940바이트 | 5.379초 / 0.579초 | 11건 | 0.051초 / 0.579초 |
| PostgreSQL | 11건, 121,784,366바이트 | 13.443초 / 1.798초 | 11건 | 0.540초 / 2.341초 |

오프라인 재실행은 세 이미지 모두 다운로드 0건을 기록했습니다. 별도 Nginx 캐시 복사본에서 압축 레이어의 첫 바이트를 바꾼 뒤 오프라인 준비가 종료 코드 `1`을 반환했습니다. 온라인 준비는 나머지 10개 객체를 캐시에서 사용하고 해당 레이어 404바이트를 다시 받았습니다. 복구한 파일의 SHA-256은 원래 digest와 일치했고 캐시에 `.part` 파일이 남지 않았습니다. [레지스트리 SDK](../../src/LeanSteady.Sdk/Oci/OciRegistryClient.cs) [레지스트리 회귀 검사](Tests/RegistryTests.cs)

## Python PoC와 동일한 tar 파일 및 Linux 메타데이터

`OciLayerMerger`는 압축 레이어 descriptor와 비압축 `diff_ids`를 검증한 뒤 레이어를 순서대로 적용합니다. Whiteout과 opaque 표식은 하위 레이어 항목을 가리고 같은 레이어의 신규 항목은 보존합니다. 병합기는 원래 하드 링크의 파일 동일성과 심볼릭 링크 대상을 유지합니다. 보관 경로를 검사하며 파일 내용은 임시 파일과 결과 tar에만 기록합니다. 모든 검증이 끝난 뒤 결과 tar를 교체합니다. [OCI 레이어 명세](https://github.com/opencontainers/image-spec/blob/main/layer.md) [병합 SDK](../../src/LeanSteady.Sdk/Oci/OciLayerMerger.cs)

Windows에서 C# 비교 도구로 기준 tar와 SDK tar의 멤버 경로, 종류, 일반 파일 SHA-256, 숫자 UID와 GID, 모드, 수정 시각, 링크 대상을 비교했습니다. 세 쌍 모두 멤버 단위 값이 일치했고 전체 tar의 SHA-256도 일치했습니다. Linux에서 같은 고정 레이어로 생성한 tar도 세 건 모두 Windows의 Python 기준 tar와 바이트가 일치했습니다. [tar 비교 코드](Tests/TarParity.cs) [Python 병합기](layers.py)

| 이미지 | tar 멤버 수 | tar 바이트 | 기준과 SDK의 공통 SHA-256 |
| --- | ---: | ---: | --- |
| Redis | 1,183 | 128,686,080 | `72bd6eb2a509927217ff508a00ac0f52c92a4e7e6d78813d8fec4d501dd91cbc` |
| Nginx | 2,126 | 63,662,080 | `e1648bc8dc56f8ba9d41264b86cc0fa9ad28f814d38d377f14ebb7e398261b9d` |
| PostgreSQL | 4,068 | 314,941,440 | `c0547c0d8c2776b467a9addbc5d7d0634aa3d7526dfb816541ed10d5a1475f64` |

## 원본 Entrypoint와 서비스별 조정 결과

샘플은 각 이미지의 Entrypoint와 Cmd를 순서대로 전달하고 Env, WorkingDir, User, StopSignal을 사용합니다. 세 이미지의 User 필드는 비어 있었습니다. PostgreSQL에 전달한 임시 암호는 프로그램 인수와 증거 파일에 기록하지 않고 표준 입력으로 보냈습니다. 게스트에서 실행 파일의 SHA-256을 얻고 병합 tar 안의 ELF64 AArch64 파일과 세 건 모두 일치하는지 확인했습니다. [OCI 이미지 실행 설정](https://github.com/opencontainers/image-spec/blob/main/config.md) [게스트 실행 코드](Host/Program.cs) [실행 파일 대조 코드](Runner/ServiceProbes.cs)

Windows 기준 실행에서 Redis는 `PING`, `SET`, `GET`, `DEL`에 응답한 뒤 SIGTERM 종료 제한 25초를 넘겼습니다. Nginx는 HTTP 200과 896바이트 기본 페이지를 반환했고 SIGQUIT로 종료했습니다. PostgreSQL은 SQL 실행과 트랜잭션 검사를 통과하고 SIGINT로 종료했습니다. 이때 게스트 IPv4 루프백의 `trust` 규칙이 잘못된 암호도 받아들여 검증 전체는 실패를 반환했습니다. 세 호스트 포트는 실행 후 닫혔습니다. [Python 기준 결과](RESULTS.ko.md) [PostgreSQL HBA](https://www.postgresql.org/docs/19/auth-pg-hba-conf.html)

조정 실행에서는 Redis를 `SHUTDOWN NOSAVE NOW`로 종료하고 PostgreSQL 초기화에 `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256`을 전달했습니다. PostgreSQL은 올바른 암호로 로그인, 쓰기, 커밋 및 롤백을 처리했습니다. 별도 세션의 미커밋 데이터 비가시성과 커밋 후 가시성을 확인했고 잘못된 암호에는 `28P01`을 반환했습니다. 두 플랫폼에서 세 서비스 모두 게스트와 호스트 종료 코드 `0`, 게스트 세션 정리, 포워딩 포트 닫힘을 확인했습니다. [Redis SHUTDOWN](https://redis.io/docs/latest/commands/shutdown/) [PostgreSQL initdb](https://www.postgresql.org/docs/19/app-initdb.html)

| 이미지 | Windows 시작 / 종료 | Windows 최대 작업 집합 | WSL2 Ubuntu 시작 / 종료 |
| --- | ---: | ---: | ---: |
| Redis | 13.999초 / 0.147초 | 382.2 MiB | 11.791초 / 0.093초 |
| Nginx | 2.227초 / 0.150초 | 284.8 MiB | 2.452초 / 0.068초 |
| PostgreSQL | 41.789초 / 0.586초 | 834.7 MiB | 45.534초 / 0.589초 |

시작 시간은 호스트 실행부터 첫 프로토콜 응답까지이며 커널 로드와 바이너리 출처 검사, PostgreSQL 클러스터 초기화를 포함합니다. 표의 Ubuntu 수치는 Wasmtime 캐시를 재사용한 재실행에서 얻었습니다. Ubuntu 첫 실행의 Redis는 Wasmtime 컴파일에 약 26.47초를 사용했고 첫 응답까지 36.190초가 걸렸습니다. 두 플랫폼의 검증 일부는 같은 물리 호스트에서 시간이 겹쳤습니다. [커널 캐시 코드](../../src/LeanSteady.Sdk/KernelCache.cs) [실행 및 계측 코드](Runner/ServiceVerifier.cs)

## .NET 회귀 검사와 소스 ZIP

기존 Python 테스트 25개를 Windows에서 재실행해 모두 통과했습니다. C# 회귀 검사는 그 검증 항목을 옮기고 HTTPS 리디렉션, 동시 캐시 접근, 취소 시 정리, gzip 멤버 경계, tar 검증, 프로토콜 응답 크기 제한을 추가했습니다. Windows와 WSL2 Ubuntu에서 .NET 검사 39개를 모두 통과했고 경고와 오류 없이 Release 솔루션을 빌드했습니다. 다음 명령으로 빌드와 회귀 검사를 실행할 수 있습니다. [C# 회귀 검사 진입점](Tests/Program.cs) [핀 파일](pins.json)

```sh
dotnet build src/LeanSteady.slnx -c Release -p:RestoreLockedMode=true
dotnet run --project samples/OciImages/Tests -c Release
```

기존 Python 코드와 검증 기록은 `samples/OciImages`에 보존했습니다. 새 실행 결과는 `.artifacts/oci-sdk`의 `prepare.json`, `prepare-offline.json`, `verify.json`, `verify-adjusted.json`과 `evidence`에 있습니다. 소스 ZIP은 기존 코드와 SDK, 샘플, 회귀 검사, 한국어 및 영어 실행 안내를 포함합니다. ZIP을 풀어 Release 솔루션과 문서의 C# 예제를 빌드하고 .NET 회귀 검사 39개를 다시 실행했습니다. 레지스트리 blob, 루트 파일시스템, 커널 번들, 이미지 파일, 실행 로그, 빌드 출력, 비밀값은 ZIP에서 제외했습니다. [영어 실행 안내](Runner/README.md) [한국어 실행 안내](Runner/README.ko.md)

## 지원하는 OCI 형식과 검증 범위

SDK는 Docker Hub 공개 이미지의 `linux/arm64` 핀과 OCI tar, OCI 및 Docker gzip 레이어를 지원합니다. JSON은 8 MiB, 압축 레이어는 각각 1 GiB, 비압축 레이어는 합계 2 GiB까지 처리합니다. 입력 레이어 항목과 병합 결과 경로는 각각 최대 200,000개까지 허용합니다. 장치 노드, FIFO, 희소 파일, 인식한 확장 속성과 ACL은 명시적으로 거부합니다. 호출자는 자신이 관리하는 캐시 및 출력 경로를 지정합니다. [SDK 형식 검사](../../src/LeanSteady.Sdk/Oci/OciFormats.cs) [OCI 레이어 명세](https://github.com/opencontainers/image-spec/blob/main/layer.md)

현행 API는 배포자 서명 확인, 다른 레지스트리 로그인, zstd, 영속 볼륨 또는 OCI 런타임 정책을 지원하지 않습니다. 검증한 세 핀에는 초기 User 재지정이 없어 이미지 안의 `gosu`와 `su-exec` 분기는 실서비스로 확인하지 않았습니다. Linux 검증 환경은 WSL2이며 독립 Linux 호스트, ARM64 호스트와 macOS의 동작은 확인되지 않았습니다. [OCI Linux 런타임 설정](https://github.com/opencontainers/runtime-spec/blob/main/config-linux.md) [게스트 실행 코드](Host/Program.cs)

## 기존 핀으로 재현할 수 있는 검증

여기까지 정리하면 새 SDK로 기존 세 이미지의 레지스트리 객체와 최종 tar를 재현할 수 있습니다. 커널 번들을 준비한 뒤에는 .NET 샘플 한 곳에서 이미지 준비, 서비스 요청, 인증, 정상 종료까지 실행할 수 있습니다. [샘플 실행 안내](Runner/README.ko.md)

기존 핀을 검증할 때는 이미지 digest와 tar 해시를 기준으로 삼을 수 있습니다. 조정 플래그는 이번 검증의 Redis 종료와 PostgreSQL TCP 인증에 적용합니다. 영속 데이터나 새로운 플랫폼을 평가할 때는 해당 환경에서 별도로 확인할 수 있습니다. [고정 이미지 핀](pins.json) [Python 기준 결과](RESULTS.ko.md)
