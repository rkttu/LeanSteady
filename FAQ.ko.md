# LeanSteady 자주 묻는 질문

[English](FAQ.md) | [README](README.ko.md)

## WSL과 LeanSteady의 Linux 실행 방식

WSL은 Windows에 Linux 배포판을 통합합니다. WSL 2는 Windows가 관리하는 경량 VM에서 Linux 커널을 실행합니다. WSL 1은 시스템 호출 변환 계층을 사용합니다. LeanSteady는 번들에 포함된 unkernel Linux 커널을 Wasmtime으로 .NET 프로세스 안에서 실행합니다. CLI로 게스트 셸에 접속하거나 SDK로 세션을 관리하고 명령, 파일과 스트림을 다룰 수 있습니다. [Microsoft의 WSL 아키텍처 비교](https://learn.microsoft.com/ko-kr/windows/wsl/compare-versions), [LeanSteady SDK 예제](README.ko.md#net-애플리케이션에서-linux-세션-사용)

## 범용 VM의 가상 하드웨어와 부팅

범용 VM은 CPU, 메모리, 디스크와 네트워크 장치 등 가상 하드웨어를 제공합니다. 게스트 OS는 VM 설정에 따라 펌웨어를 거치거나 커널을 직접 로드해 부팅합니다. LeanSteady는 번들에 포함된 Linux 커널을 직접 실행하고 지원하는 게스트 장치를 호스트 프로세스에 연결합니다. 사용자가 지정한 루트 파일 시스템은 Linux 유저랜드를 제공하며 게스트 아키텍처는 AArch64를 사용합니다. [QEMU 시스템 에뮬레이션](https://www.qemu.org/docs/master/system/introduction.html), [LeanSteady 부팅 파일](README.ko.md#호스트-아키텍처별-커널-사전-컴파일)

## 루트 파일 시스템 가져오기와 세션 수명

WSL의 `--import` 명령은 이름을 지정해 배포판을 설치합니다. LeanSteady는 Debian, Alpine, Fedora, Ubuntu의 호환되는 ARM64 아카이브로 현재 세션을 부팅할 수 있습니다. Debian의 gzip 압축 `.wsl` 파일, Alpine의 minirootfs tar, Fedora Minimal에서 내보낸 파일 시스템, Ubuntu Base 아카이브를 사용할 수 있습니다. 호환되는 EROFS와 ext4 루트 파일 시스템 이미지도 지원합니다. LeanSteady는 입력을 읽기 전용으로 열고 게스트의 루트 파일 시스템 변경 사항을 메모리에 보관합니다. 쓰기를 허용한 호스트 마운트에 기록한 파일은 호스트에 남습니다. [WSL 가져오기 문서](https://learn.microsoft.com/ko-kr/windows/wsl/use-custom-distro), [LeanSteady rootfs 아카이브 부팅](README.ko.md#rootfs-아카이브-부팅), [호스트 디렉터리 마운트](README.ko.md#호스트-디렉터리별-마운트-경로와-읽기-전용-설정)
