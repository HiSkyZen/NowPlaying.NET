<div align="center">
  <img src="src/wwwroot/assets/app-icon.png" alt="NowPlaying.NET 로고" width="128" height="128">
  <h1>NowPlaying.NET</h1>
  <p><strong>Windows용 App*eMusic 스타일 웹 기반 Now Playing 디스플레이</strong></p>
  <p>
    GSMTC를 통해 Windows의 현재 미디어 세션을 읽고, 내부망의 브라우저에 전체 화면 플레이어로 표시합니다.
  </p>

  <p>
    <a href="https://github.com/HiSkyZen/NowPlaying.NET/releases/latest"><img alt="최신 릴리스" src="https://img.shields.io/github/v/release/HiSkyZen/NowPlaying.NET?display_name=tag&sort=semver"></a>
    <img alt=".NET 8" src="https://img.shields.io/badge/.NET-8.0-512BD4">
    <img alt="Windows" src="https://img.shields.io/badge/platform-Windows-0078D4">
    <a href="LICENSE"><img alt="MIT 라이선스" src="https://img.shields.io/github/license/HiSkyZen/NowPlaying.NET"></a>
  </p>

  <p><a href="README.md">English</a> · <strong>한국어</strong></p>
</div>

![NowPlaying.NET 플레이어 화면](docs/screenshot.png)

> [!TIP]
> **iOS 9 기기에서 사용하려면** 별도 저장소의 [NowPlaying.iOS](https://github.com/HiSkyZen/NowPlaying.iOS) 네이티브 클라이언트를 사용하십시오. NowPlaying.NET에 직접 연결하므로 iPad 3과 같은 구형 기기에서도 iOS 9 Safari에 의존하지 않고 네이티브 플레이어를 사용할 수 있습니다.

## 개요

NowPlaying.NET은 .NET 8과 ASP.NET Core로 작성된 경량 Windows 트레이 애플리케이션입니다. Windows **Global System Media Transport Controls(GSMTC)**에서 현재 재생 세션을 읽고, Kestrel을 통해 임베디드 웹 플레이어와 REST/WebSocket API를 제공합니다.

미디어를 재생하는 Windows PC에서 프로그램을 실행한 뒤 같은 PC 또는 동일 내부망의 다른 기기에서 접속하면 됩니다. 최신 기기에서는 임베디드 웹 플레이어를 바로 사용할 수 있으며, iOS 9 기기에서는 별도 네이티브 클라이언트인 [NowPlaying.iOS](https://github.com/HiSkyZen/NowPlaying.iOS)를 사용할 수 있습니다.

## 주요 기능

- 제목, 아티스트, 앨범, 재생 앱, 재생 상태, 타임라인 및 앨범 아트 표시
- 재생, 일시정지, 이전 곡, 다음 곡 기능
- WebSocket 실시간 상태 전송과 REST 폴링 보완
- 로컬 기반 시계를 이용한 안정적인 재생 진행률 계산
- 앨범 아트 기반 블러 배경과 전체 화면 플레이어 레이아웃
- 긴 제목과 아티스트·앨범 텍스트를 위한 왕복형 마키
- 3초 동안 입력이 없으면 숨겨지는 전체 화면 버튼
- 플레이어 명을 정규화하여 사용자 친화적 이름으로 표시
- 플레이어 열기, 시작 시 실행, 정보, 로그 및 종료 기능을 제공하는 Windows 트레이 앱
- Debug 빌드 전용 실시간 로그 창
- 웹 UI와 아이콘 등 정적 자원을 `NowPlaying.NET.dll`에 임베딩
- 별도 [NowPlaying.iOS](https://github.com/HiSkyZen/NowPlaying.iOS) 저장소를 통한 iOS 9 네이티브 클라이언트 지원

## 요구 사항

### 호스트 PC

- Windows 10 버전 1809 이상 또는 Windows 11
- x64 Windows 환경
- 다음 릴리스 패키지 중 하나

| 패키지 | 런타임 요구 사항 | 용도 |
|---|---|---|
| `win-x64` | **.NET 8 ASP.NET Core Runtime 설치 필요** | 기본 배포본. 다운로드 용량이 더 작음 |
| `win-x64-self-contained` | 별도 런타임 불필요 | 런타임 통합본. .NET 설치 없이 실행 가능 |

### 개발 환경

- .NET 8 SDK 또는 .NET 8 서비스 릴리스 계열의 상위 SDK
- PowerShell
- Visual Studio 사용 시 Visual Studio 2022 17.8 이상과 **ASP.NET 및 웹 개발** 워크로드

## 설치 및 실행

1. [Releases](https://github.com/HiSkyZen/NowPlaying.NET/releases/latest)에서 적절한 패키지를 내려받습니다.
2. 압축을 해제합니다.
3. `NowPlaying.NET.exe`를 실행합니다.
4. 트레이 아이콘을 두 번 클릭하거나 우클릭 메뉴에서 **플레이어 열기**를 선택합니다.

기본 로컬 주소는 다음과 같습니다.

```text
http://localhost:9864/
```

동일 내부망의 다른 기기에서는 호스트 PC의 사설 IP 주소를 사용합니다.

```text
http://192.168.x.x:9864/
```

Windows Defender 방화벽에서 TCP 포트 `9864`의 인바운드 허용이 필요할 수 있습니다. 규칙의 프로필은 **개인 네트워크**로 제한하고, 가능하면 필요한 로컬 서브넷만 허용하십시오.

> [!WARNING]
> NowPlaying.NET의 로컬 제어 API에는 별도 인증이 없습니다. 포트 `9864`를 인터넷에 직접 노출하거나 공유기에서 공인망으로 포트 포워딩하지 마십시오.

## iOS 9 네이티브 클라이언트

[NowPlaying.iOS](https://github.com/HiSkyZen/NowPlaying.iOS)는 iPad 3을 주 대상으로 제작된 Objective-C/UIKit 기반의 별도 iOS 9 네이티브 클라이언트입니다. NowPlaying.NET이 제공하는 `/api/v1` 엔드포인트에 직접 연결하여 플레이어를 네이티브 UI로 표시하므로, 구형 iOS 9 Safari의 기능 제약에 의존하지 않습니다.

기본 사용 절차는 다음과 같습니다.

1. Windows 호스트 PC에서 NowPlaying.NET을 실행합니다.
2. iOS 기기에서 `http://PC-IP:9864/api/v1/health`에 접근할 수 있는지 확인합니다.
3. 별도 저장소에서 NowPlaying.iOS를 빌드하여 기기에 설치합니다.
4. 앱에서 NowPlaying.NET 서버 주소를 `http://192.168.x.x:9864` 형식으로 설정합니다.

NowPlaying.iOS는 NowPlaying.NET과 별개의 저장소에서 독립적으로 관리·배포되며, NowPlaying.NET 릴리스 압축 파일에는 포함되지 않습니다. 빌드 도구, 지원 환경 및 기기별 세부 사항은 [NowPlaying.iOS 저장소](https://github.com/HiSkyZen/NowPlaying.iOS)를 참조하십시오.

## 개발 실행

저장소를 복제합니다.

```powershell
git clone https://github.com/HiSkyZen/NowPlaying.NET.git
cd NowPlaying.NET
```

가상 미디어 데이터로 실행합니다.

```powershell
.\scripts\run-demo.ps1
```

실제 Windows 미디어 세션을 사용하여 실행합니다.

```powershell
.\scripts\run-live.ps1
```

Debug 빌드는 콘솔과 실시간 로그 창을 사용합니다. Release 빌드는 Windows GUI 서브시스템으로 실행되며 콘솔 창 없이 트레이 애플리케이션으로 동작합니다.

## 배포 빌드

### 기본 framework-dependent 패키지

```powershell
.\scripts\publish-win-x64.ps1
```

출력 경로:

```text
publish\win-x64
```

### self-contained 패키지

```powershell
.\scripts\publish-win-x64-self-contained.ps1
```

self-contained 패키지는 .NET 및 ASP.NET Core 런타임을 포함하므로 배포 용량이 크게 증가합니다.

`Microsoft.Windows.SDK.NET.dll`과 `WinRT.Runtime.dll`은 GSMTC Windows Runtime 연동에 필요합니다. framework-dependent 배포에서도 두 파일을 제거하면 안 됩니다.

Release 배포에는 다음 설정이 적용됩니다.

- `wwwroot`의 HTML, CSS, JavaScript, 아이콘 및 Web Manifest를 어셈블리 리소스로 임베딩
- publish 결과에 물리적인 `wwwroot` 디렉터리가 생성되면 빌드 실패 처리
- 콘솔 창이 없는 `WinExe` 출력
- PDB 및 디버그 심볼 비활성화
- ReadyToRun 비활성화
- ASP.NET Core 및 WinRT 메타데이터 호환성을 위해 트리밍 비활성화
- self-contained 배포는 기본적으로 비활성화

## 트레이 메뉴

| 메뉴 | 기능 |
|---|---|
| **플레이어 열기** | 기본 브라우저에서 로컬 플레이어 열기 |
| **로그** | Debug 빌드에서 실시간 로그 창 열기 |
| **정보** | 버전과 서버 주소 표시 |
| **시작 시 실행** | 현재 Windows 사용자 계정의 시작 프로그램 등록 또는 해제 |
| **종료** | 웹 서버를 중지하고 트레이 애플리케이션을 정상 종료 |

## API

브라우저 및 기존 네이티브 클라이언트와의 호환성을 위해 기존 API 경로와 응답 모델을 유지합니다.

| 메서드 | 경로 | 설명 |
|---|---|---|
| `GET` | `/api/state` | 현재 플레이어 상태 |
| `GET` | `/api/artwork` | 현재 앨범 아트 |
| `POST` | `/api/control/play` | 재생 시작 |
| `POST` | `/api/control/pause` | 일시정지 |
| `POST` | `/api/control/toggle` | 재생·일시정지 전환 |
| `POST` | `/api/control/previous` | 이전 항목 |
| `POST` | `/api/control/next` | 다음 항목 |
| `GET` | `/api/v1` | API v1 정보 |
| `GET` | `/api/v1/health` | 상태 확인 |
| `GET` | `/api/v1/state` | API v1 플레이어 상태 |
| `GET` | `/api/v1/artwork` | API v1 앨범 아트 |
| `POST` | `/api/v1/control/{command}` | API v1 재생 명령 |
| `WS` | `/ws` | 실시간 상태 스트림 |

## 동작 구조

```mermaid
flowchart LR
    A[Windows 미디어 애플리케이션] --> B[GSMTC]
    B --> C[NowPlaying.NET]
    C --> D[REST API]
    C --> E[WebSocket]
    C --> F[임베디드 웹 UI]
    D --> G[웹 브라우저]
    E --> G
    F --> G
    D --> H[NowPlaying.iOS 네이티브 클라이언트]
```

미디어 메타데이터와 앨범 아트는 미디어 속성 또는 활성 세션이 변경될 때만 다시 읽습니다. 1초 주기 갱신에서는 재생 상태와 타임라인만 갱신하므로 동일한 대형 앨범 아트 버퍼가 반복 할당되는 문제를 줄입니다.

## 프로젝트 구조

```text
src/
  Program.cs                          웹 서버 및 트레이 호스트 진입점
  Assets/NowPlaying.ico               실행 파일 및 트레이 아이콘
  Models/                              API 모델
  Services/                            GSMTC, 상태 저장 및 WebSocket 브로드캐스트
  Tray/                                트레이 UI, 자동 시작 및 디버그 로그
  Web/EmbeddedWebRootFileProvider.cs  임베디드 웹 리소스 제공자
  wwwroot/                             빌드 시 임베딩되는 편집용 웹 소스
scripts/                               개발 실행 및 배포 스크립트
docs/                                  README 이미지
```

## 보안 모델

NowPlaying.NET은 신뢰할 수 있는 내부망에서 사용하는 것을 전제로 합니다. 다음 방어가 적용되어 있습니다.

- 어셈블리 manifest resource에서 읽기 전용 웹 자원 제공
- Release 배포본에서 교체 가능한 물리적 `wwwroot` 디렉터리 제거
- 지원하는 임베디드 자원에 대한 명시적 MIME 매핑
- CSP, `nosniff`, frame 차단, referrer 및 permissions-policy 헤더
- `/api`와 `/ws`에 대한 브라우저 `Origin` 불일치 요청 차단
- `Origin` 헤더를 보내지 않는 기존 네이티브 클라이언트 호환 유지
- 읽기, 제어 요청 및 WebSocket 연결에 각각 IP별 요청 제한 적용
- WebSocket 최대 동시 연결 수 제한 및 클라이언트 발신 메시지 거부
- JPEG, PNG, GIF, BMP 및 WebP 앨범 아트의 파일 시그니처 검증
- 알 수 없는 `/api/*` 및 `/ws/*` 경로를 SPA로 넘기지 않고 `404` 반환

이 방어는 인증이나 네트워크 격리를 대체하지 않습니다. 서비스를 신뢰할 수 있는 내부망에만 두십시오.

## 라이선스

NowPlaying.NET은 [MIT License](LICENSE)에 따라 배포됩니다.
