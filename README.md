# NowPlaying.NET

Windows의 GSMTC(Global System Media Transport Controls) 현재 세션을 읽어 브라우저에서 전체 화면 플레이어로 표시하는 .NET 8 트레이 애플리케이션입니다.

## 주요 기능

- 현재 곡 제목, 아티스트, 앨범, 재생 상태, 타임라인 및 앨범 아트 표시
- WebSocket 실시간 상태 전송과 REST 폴링 보완
- 재생/일시정지, 이전/다음 곡 및 재생 위치 이동
- 로컬 단조 시계 기반의 안정적인 재생 바
- 긴 제목과 `아티스트 — 앨범`에 동기화된 Bouncing Marquee
- 전체화면 버튼과 3초 유휴 자동 숨김
- `Microsoft.ZuneMusic`을 `미디어 플레이어`로 표시
- Windows 트레이 아이콘 및 시작 시 실행 설정
- 디버그 빌드 전용 실시간 로그 창
- 제공된 NowPlaying 아이콘을 실행 파일, 트레이 및 웹 파비콘에 공통 적용
- 웹 UI 전체를 `NowPlaying.NET.dll`에 임베딩하여 배포본에 물리적 `wwwroot`를 생성하지 않음

## 요구 사항

- Windows 10 1809 이상 또는 Windows 11
- .NET 8 SDK 8.0 이상 — 개발 및 빌드
- framework-dependent 배포본 실행 시 .NET 8 ASP.NET Core Runtime
- Visual Studio 2022 17.8 이상 사용 시 `ASP.NET 및 웹 개발` 워크로드

## 개발 실행

### 데모 모드

```powershell
.\scripts\run-demo.ps1
```

### 실제 Windows 미디어 세션

```powershell
.\scripts\run-live.ps1
```

실행하면 콘솔 서버가 아니라 트레이 애플리케이션으로 동작합니다. 트레이 아이콘을 두 번 클릭하거나 우클릭 메뉴에서 `플레이어 열기`를 선택합니다.

기본 주소:

```text
http://localhost:9864/
```

동일 내부망의 다른 기기에서는 PC의 내부 IP를 사용합니다.

```text
http://192.168.11.x:9864/
```

Windows Defender 방화벽에서 TCP 9864 인바운드를 **개인 네트워크에 한해** 허용해야 할 수 있습니다. 이 서버를 인터넷에 직접 포트포워딩하는 구성은 권장하지 않습니다.

## 트레이 메뉴

- `플레이어 열기`: 기본 브라우저에서 로컬 플레이어 열기
- `로그`: 디버그 빌드에서만 표시되는 실시간 로그 창
- `정보`: 버전과 서버 주소 표시
- `시작 시 실행`: 현재 사용자 계정의 시작 프로그램 등록/해제
- `종료`: 웹 서버와 트레이 애플리케이션 정상 종료

## 릴리스 빌드

### 권장: framework-dependent

```powershell
.\scripts\publish-win-x64.ps1
```

결과:

```text
publish\win-x64
```

이 방식은 .NET 런타임 전체를 앱 폴더에 복제하지 않아 배포 크기를 크게 줄입니다. 대상 PC에는 .NET 8 ASP.NET Core Runtime을 한 번 설치해야 합니다.

### 선택: self-contained

```powershell
.\scripts\publish-win-x64-self-contained.ps1
```

대상 PC에 런타임 설치가 필요 없지만 .NET 및 ASP.NET Core 런타임을 포함하므로 배포 크기가 크게 증가합니다.

`Microsoft.Windows.SDK.NET.dll`과 `WinRT.Runtime.dll`은 GSMTC의 Windows Runtime API를 호출하기 위해 필요한 구성요소입니다. 일반적인 framework-dependent 배포에서도 이 두 파일은 유지해야 합니다.

Release 구성은 다음을 적용합니다.

- `wwwroot`의 HTML/CSS/JS/아이콘을 `NowPlaying.NET.dll`의 manifest resource로 임베딩
- publish 결과에 물리적인 `wwwroot` 디렉터리가 생성되면 배포 스크립트가 실패 처리
- GUI 서브시스템(`WinExe`)으로 실행하여 콘솔 창 제거
- PDB 및 디버그 심볼 제외
- ReadyToRun 비활성화
- self-contained 기본 비활성화
- 트리밍 비활성화: ASP.NET Core 및 WinRT 메타데이터 호환성 보존

## 주요 API

기존 API 경로와 응답 모델은 유지됩니다.

- `GET /api/state`
- `GET /api/artwork`
- `POST /api/control/play|pause|toggle|previous|next`
- `POST /api/seek` with `{ "positionMs": 90000 }`
- `GET /api/v1`
- `GET /api/v1/health`
- `GET /api/v1/state`
- `GET /api/v1/artwork`
- `POST /api/v1/control/{command}`
- `POST /api/v1/seek`
- `WS /ws`

## 프로젝트 구조

```text
src/
  Program.cs                       웹 서버 및 트레이 호스트 진입점
  Tray/                            트레이 UI, 자동 시작, 디버그 로그
  Services/                        GSMTC, 상태 저장 및 WebSocket 브로드캐스트
  Models/                          API 모델
  wwwroot/                         편집용 웹 소스(빌드 시 DLL 리소스로 임베딩)
  Web/EmbeddedWebRootFileProvider.cs  임베디드 웹 리소스 제공자
  Assets/NowPlaying.ico            실행 파일 및 트레이 아이콘
scripts/                           실행 및 배포 스크립트
```

## 보안 및 자원 관리

API 경로와 정상 응답 형식은 유지하면서 다음 방어가 적용됩니다.

- 웹 UI는 실행 시 `NowPlaying.NET.dll`의 읽기 전용 manifest resource에서만 제공
- 배포 폴더에는 수정·교체 가능한 물리적 `wwwroot`가 존재하지 않음
- 임베디드 제공자는 HTML, CSS, JavaScript, Web Manifest, PNG, ICO 및 내장 SVG만 MIME 매핑
- CSP, `nosniff`, frame 차단, referrer 및 권한 제한 헤더
- `/api`와 `/ws`에 대한 명백한 cross-site 브라우저 요청 및 불일치 `Origin` 차단
- `Origin`이 없는 기존 네이티브 HTTP 클라이언트는 그대로 허용
- 읽기·제어·WebSocket 연결에 각각 여유 있는 IP별 요청 제한 적용
- 알 수 없는 `/api/*` 및 `/ws/*` 경로는 SPA 대신 404 반환
- WebSocket 최대 동시 연결 수 제한 및 클라이언트 발신 메시지 거부
- 외부 앨범아트는 시그니처가 확인된 JPEG, PNG, GIF, BMP, WebP만 제공

미디어 메타데이터와 앨범아트는 `MediaPropertiesChanged` 또는 세션 변경 시에만 다시 읽습니다. 1초 주기 갱신에서는 재생 상태와 타임라인만 확인하므로 동일한 대형 앨범아트 배열이 반복적으로 Large Object Heap에 할당되는 문제를 줄입니다. 데스크톱 트레이 애플리케이션의 메모리 우선 특성에 맞춰 Workstation GC와 동시 GC를 사용합니다.

이 방어는 기존 네이티브 클라이언트 호환성을 위해 무인증 API 자체를 제거하지 않습니다. 따라서 신뢰할 수 없는 네트워크나 인터넷에 직접 노출하지 말고, Windows 방화벽에서 개인 네트워크와 필요한 서브넷만 허용하는 구성이 권장됩니다.
