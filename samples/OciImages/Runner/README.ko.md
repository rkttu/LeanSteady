# LeanSteady SDK로 실행하는 Docker 공식 이미지

샘플은 Docker Hub의 Redis, Nginx, PostgreSQL 공식 `linux/arm64` Alpine 이미지를 고정 digest로 받아 Linux 루트 파일시스템 tar로 병합합니다. 이어서 LeanSteady로 세 이미지를 부팅하고 실제 서비스에 요청을 보냅니다. 이미지 처리 API는 .NET 표준 라이브러리를 사용합니다. 게스트 실행에는 Wasmtime, PostgreSQL 검사에는 Npgsql을 사용합니다. [기존 Python PoC 결과](../RESULTS.ko.md) [English guide](README.md)

## 최초 다운로드와 오프라인 재사용

저장소 루트에서 .NET 10 SDK 이상으로 다음 명령을 실행할 수 있습니다. 첫 다운로드는 Docker Hub에 연결합니다. 첫 빌드에서 NuGet에 연결할 수 있습니다. 이미지 처리에는 Python, 호스트 `tar`, Docker, Podman이 필요하지 않습니다. `--work DIRECTORY`를 지정하면 다른 캐시와 출력 경로를 사용할 수 있습니다. 같은 작업을 동시에 실행할 때는 실행마다 작업 디렉터리를 지정합니다. [Docker Hub 인증](https://docs.docker.com/reference/api/registry/auth/)

```sh
dotnet build samples/OciImages/Runner -c Release -p:RestoreLockedMode=true
dotnet run --project samples/OciImages/Runner -c Release --no-build -- prepare all
dotnet run --project samples/OciImages/Runner -c Release --no-build -- prepare all --offline
```

`pins.json`은 이미지 인덱스와 ARM64 매니페스트를 고정합니다. SDK는 캐시를 재사용할 때도 descriptor 크기와 SHA-256을 검사합니다. 오프라인 모드에서 누락되거나 손상된 객체를 발견하면 실패를 반환합니다. 온라인 모드에서는 해당 객체를 다시 받을 수 있습니다. 병합기는 레이어 descriptor와 비압축 `diff_ids`를 검사한 뒤 tar를 교체합니다. 기본 작업 디렉터리는 `.artifacts/oci-sdk`이며 `prepare.json`과 `prepare-offline.json`에서 두 실행의 수치를 볼 수 있습니다. [핀 파일](../pins.json) [OCI 이미지 config](https://github.com/opencontainers/image-spec/blob/main/config.md)

## 공식 커널 준비와 서비스 검증

첫 명령은 공식 unkernel을 받아 LeanSteady 부팅 번들을 만듭니다. 이 단계는 Node.js 24 이상으로 Binaryen을 실행하며 GitHub와 npm 레지스트리에 연결합니다. 이미 준비한 번들이 있으면 첫 명령을 생략하고 검증 명령에 `--kernel DIRECTORY`를 전달할 수 있습니다. 번들을 준비한 뒤에는 이미지 준비와 서비스 검증에서 Node.js를 실행하지 않습니다. [LeanSteady 커널 준비 코드](../../../src/LeanSteady.Sdk/LeanSteadyBundle.cs)

```sh
dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts/oci-sdk/kernel
dotnet run --project samples/OciImages/Runner -c Release --no-build -- verify all --offline
dotnet run --project samples/OciImages/Runner -c Release --no-build -- verify all --offline --redis-shutdown-command --postgres-scram
```

기준 실행은 원본 Entrypoint와 Cmd, 환경 변수를 적용하고 PostgreSQL에 임시 암호를 전달합니다. Redis가 종료 제한을 초과하거나 PostgreSQL이 잘못된 암호를 받아들이면 종료 코드 `1`을 반환합니다. 조정 실행에서는 Redis 종료에 `SHUTDOWN NOSAVE NOW`를 사용하고, PostgreSQL 초기화에 `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256`을 추가합니다. 샘플은 Redis 키 읽기와 쓰기, Nginx 기본 페이지, PostgreSQL 암호와 트랜잭션, 실행 바이너리의 출처, 정상 종료와 포트 정리를 검사합니다. 포워딩에는 임시 IPv4 루프백 포트를 사용합니다. `all` 대신 `redis`, `nginx`, `postgres`를 지정할 수 있습니다. [실측 결과](../SDK-RESULTS.ko.md)

## C#의 이미지 다운로드와 병합

.NET 10 프로젝트에서 `src/LeanSteady.Sdk/LeanSteady.Sdk.csproj`를 참조하면 이미지 API를 호출할 수 있습니다. 다음 코드는 Redis 핀으로 이미지를 받아 병합하고 게스트 실행에 전달할 원본 인수 배열을 읽습니다. [SDK 이미지 모델](../../../src/LeanSteady.Sdk/Oci/OciImage.cs) [게스트 실행 코드](../Host/Program.cs)

```csharp
using LeanSteady.Sdk.Oci;

var pins = await OciImagePin.LoadAsync("samples/OciImages/pins.json");
using var registry = new OciRegistryClient(".artifacts/oci-sdk/registry");
OciImage image = await registry.PullAsync(pins["redis"]);
await OciLayerMerger.MergeAsync(image.Layers, ".artifacts/oci-sdk/redis-rootfs.tar");
string[] arguments = [.. image.RuntimeConfig.Entrypoint, .. image.RuntimeConfig.Cmd];
Console.WriteLine(string.Join(' ', arguments));
```

`PullAsync`에 `offline: true`를 지정하면 캐시의 객체만 사용합니다. `PullAsync`와 `MergeAsync`는 취소 토큰을 받습니다. 현재 태그를 별도로 평가할 때는 샘플의 `resolve --pins FILE`에 새 출력 경로를 지정할 수 있습니다. Digest 고정은 받은 바이트를 대조하는 데 사용합니다. 배포자 서명 검증은 지원 범위 밖에 있습니다. [OCI descriptor](https://github.com/opencontainers/image-spec/blob/main/descriptor.md)

## 레이어 형식과 게스트 실행 범위

SDK는 OCI tar와 gzip 레이어, Docker schema 2 gzip 레이어를 처리합니다. 장치 파일, FIFO, 희소 파일, 인식한 확장 속성과 ACL은 명시적으로 거부합니다. 병합기는 Linux 소유권, 권한, 링크를 tar에 기록하고 게스트는 메모리 오버레이에서 파일을 수정합니다. 샘플은 정해진 루프백 포트 포워딩과 일회성 데이터를 사용합니다. 영속 볼륨, OCI 런타임 정책, 신뢰하지 않는 워크로드의 운영 격리 검증은 다루지 않습니다. [OCI 레이어 명세](https://github.com/opencontainers/image-spec/blob/main/layer.md)
