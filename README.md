# Claude 런처

**한국어** · [English](README.en.md)

Windows에서 [Claude Code](https://claude.com/claude-code) 세션을 프로젝트별로 모아 보고, 고른 세션을 창 안의 터미널 탭에서 바로 여는 프로그램입니다.

> Anthropic이 만든 공식 프로그램이 아닙니다. 개인이 만든 보조 도구입니다. Windows 전용입니다.

![티저: 폴더 트리, 폴더별 세션 탭, 에이전트 팀 구성](docs/teaser.gif)

<sub>화면의 프로젝트·세션은 시연용 가짜 자료입니다. [고화질 영상(MP4)](docs/teaser.mp4)</sub>

![세션 목록](docs/screenshot-list.png)

Claude Code를 오래 쓰면 세션이 수십 개로 늘어나서 "그때 그 대화"를 다시 찾기 어렵습니다. `claude --resume` 목록을 뒤지는 대신, 프로젝트별로 정리된 목록에서 골라 바로 이어 갈 수 있습니다.

![내장 터미널](docs/screenshot-terminal.png)

<sub>오른쪽 칸의 플랜과 그 아래 에이전트는 korean-hud 모드가 채웁니다. 설치 스크립트가 함께 설치합니다(아래 '알아 둘 점').</sub>

## 할 수 있는 일

- 프로젝트 폴더(기본: `바탕화면\Claude`) 아래 프로젝트와 Claude Code 세션 목록 보기, 검색
- 세션 이어서 열기, 새 세션 시작(창 안 터미널 탭 또는 Windows Terminal)
- 열린 세션 탭을 폴더별로 묶어 보기(윗줄 폴더, 아랫줄 그 폴더의 세션)
- 플랜과 에이전트를 한 칸에서 보기: 플랜 아래로 스크롤하면 에이전트 팀 구성이 이어집니다(모델은 색, 추론 수준은 낮음 파랑 → 최대 자홍으로 구분)
- 모델·추론 수준 골라서 열기
- 5시간·7일 사용 한도 표시, 자동 압축 시점 설정
- 인계: 지금 세션을 정리해 새 세션에서 이어 가기(`handoff\` 폴더에 기록)
- 제미나이(agy) 세션을 탭으로 열기. 제미나이 버튼을 오른쪽 클릭하면 새 탭의 모델, 추론 수준, 허락 방식을 고릅니다
- 세션 간 편지: 런처 안의 탭(클로드, 제미나이)끼리 묻고 답하기
- 탭 상태 표시: 작업 중, 끝남, 확인 필요(허락 창이 떠 있음)

## 필요한 것

| 항목 | 설치 |
|---|---|
| Windows 10/11 (64비트) | .NET Framework 4.8은 기본으로 들어 있음 |
| Claude Code (`claude`) | `irm https://claude.ai/install.ps1 \| iex` |
| Node.js | `winget install OpenJS.NodeJS.LTS` (상태줄·한도 표시용) |
| WebView2 런타임 | Windows 11에는 기본 포함. 없으면 `winget install Microsoft.EdgeWebView2Runtime` |
| Windows Terminal (선택) | 바깥 창에서 열 때 씀 |

## 설치

### 방법 1: 내려받아 바로 실행

[Releases](https://github.com/mingilee97/claude-cli-launcher/releases/latest)에서 `ClaudeLauncher-*-win-x64.zip`을 받아 압축을 풀고 `ClaudeLauncher.exe`를 실행합니다.

### 방법 2: 한 줄 설치

PowerShell에서:

```powershell
irm https://raw.githubusercontent.com/mingilee97/claude-cli-launcher/main/install.ps1 | iex
```

`%LOCALAPPDATA%\ClaudeLauncher`에 받아서 빌드하고, 바탕화면과 시작 메뉴에 바로가기를 만듭니다.

### 방법 3: 저장소를 받아서

```powershell
git clone https://github.com/mingilee97/claude-cli-launcher.git
cd claude-cli-launcher
.\setup.cmd        # 또는 powershell -ExecutionPolicy Bypass -File install.ps1
```

설치 스크립트가 하는 일:

1. 필요한 프로그램이 있는지 확인하고, 없으면 설치 명령을 알려 줍니다.
2. `build.ps1`로 빌드합니다. Windows에 들어 있는 `csc.exe`를 쓰므로 Visual Studio나 .NET SDK가 필요 없습니다. WebView2 SDK DLL은 NuGet에서 받아 옵니다.
3. 프로젝트 폴더를 묻고 `launcher-config.json`에 적습니다.
4. 바로가기를 만듭니다.

## 설정

- **프로젝트 폴더**: `launcher-config.json`의 `root`. 정하는 순서는 `launcher-config.json` → 환경 변수 `CLAUDE_LAUNCHER_ROOT` → `바탕화면\Claude`입니다.

  ```json
  { "root": "D:\\work\\Claude" }
  ```

- **Claude 설정 폴더**: 환경 변수 `CLAUDE_CONFIG_DIR`가 있으면 그곳, 없으면 `%USERPROFILE%\.claude`.
- `launcher-settings.json`은 런처가 켤 때마다 자기 폴더 경로에 맞춰 새로 씁니다. 손으로 고치지 않아도 됩니다.

## 그래픽 수준

- `launcher-config.json`의 `"graphics"`로 정합니다. `"lite"`(가볍게), `"full"`(전부), `"auto"`(기본)입니다.
- `auto`는 그래픽 메모리가 2GB 이하이거나 WPF 렌더링 등급이 낮으면 가볍게 그립니다.
- 가볍게 그리면 번짐·그림자 효과를 빼고, 애니메이션을 초당 20장(울트라코드 테두리는 10장)으로 줄이고, 바탕을 불투명하게 합니다.

## 클로드 계정 여러 개

아래 줄의 계정 칩에서 클로드 계정을 고르면, 새로 여는 탭이 그 계정으로 열립니다. 세팅, 세션, 메모리는 계정끼리 함께 씁니다.

- 계정마다 설정 폴더 `%USERPROFILE%\.claude-accounts\<이름>`을 `CLAUDE_CONFIG_DIR`로 씁니다. 로그인 정보, 입력 기록, 한도 표시는 계정마다 따로입니다.
- `projects`(세션·메모리), `skills`, `mods`, `hooks`, `plugins` 같은 폴더는 기본 `~/.claude`로 연결(junction)합니다.
- `settings.json`, `CLAUDE.md`, `keybindings.json`은 탭을 열 때마다 새로 고친 쪽을 다른 쪽에 복사합니다.
- 계정 칩에서 '계정 추가'를 누르거나 로그인 안 된 계정을 고르면 로그인 탭이 열리고, 브라우저에서 로그인합니다. 새 탭 계정은 로그인을 마친 뒤에 바뀌고, 거절하거나 그 탭을 닫으면(Ctrl+C도 됩니다) 원래 계정 그대로입니다. 명령 줄로는 `node accounts.js add|list|sync|run|remove <이름>`을 씁니다.

## 세션 간 편지와 허락 창

런처 안의 세션은 `node lmsg.js list|send|reply|check` 로 다른 탭에 편지를 보냅니다. 런처는 받는 탭이 쉬고 있을 때 그 탭의 입력 칸에 편지 글과 Enter를 넣습니다.

편지를 넣지 않고 기다리는 때:

- 받는 탭이 작업 중일 때
- 받는 탭에 **허락 창**이 떠 있을 때. Enter가 허락 창의 기본 선택('예')으로 들어가기 때문입니다
- 사용자가 그 탭에 10초 안에 무언가 입력했을 때
- 새 제미나이 탭의 첫 차례(런처 안내문)가 끝나기 전

허락 창이 떠 있는 동안에는 모델·추론 수준 칩, Ultracode, 인계 버튼도 글자를 넣지 않고 "이 탭이 허락을 기다리고 있습니다"라고 알립니다. 글자를 넣은 직후에 허락 창이 뜨면 Enter를 창이 닫힐 때까지 미룹니다(10분이 지나도 떠 있으면 보내지 않고 알립니다).

런처는 자기가 여는 클로드 세션에만 `PermissionRequest`, `Elicitation`, `Notification` 훅을 붙여 허락 창을 압니다(`launcher-settings.json`. 사용자의 `settings.json`은 고치지 않습니다). Claude Code 2.1.330에서 재 보니 표시는 허락 창이 그려지고 약 0.08초 뒤에 생깁니다. 그 짧은 틈에 들어간 입력은 막지 못합니다. 이 훅 이름을 모르는 예전 Claude Code에서는 확인하지 못했습니다. 그때는 약 6초 뒤에 오는 알림 훅만 동작합니다.

### 제미나이 탭의 허락 방식

| 고른 값 | agy 실행 | 동작 |
|---|---|---|
| 자동 허용(기본) | `--dangerously-skip-permissions` | 모든 명령을 묻지 않고 실행합니다. 다른 탭이 보낸 편지 한 통으로도 명령이 돕니다 |
| 위험한 것만 묻기 | 인자 없음(agy 기본 모드) | 안전하다고 본 명령과 파일 수정은 바로 하고, 작업 폴더 밖 파일 덮어쓰기 같은 것만 묻습니다. 무엇을 묻는지는 agy가 정합니다 |

- 명령마다 묻게 하는 실행 인자는 agy에 없습니다(`--mode` 는 accept-edits, auto, plan 만 받습니다. agy 1.5.27 기준).
- agy의 허락 창은 런처가 알 수 없습니다. 그래서 '위험한 것만 묻기'로 연 탭에는 차례가 끝날 때까지 편지를 넣지 않습니다. Esc로 차례를 끊었으면 30초쯤 뒤부터 받습니다.
- 모델과 추론 수준은 `agy models` 목록에서 그 계열에 있는 수준만 고를 수 있습니다. 목록은 하루에 한 번 새로 받습니다. 이어 여는 대화에는 붙이지 않습니다.

## 알아 둘 점

- 기본은 **일반 권한**으로 실행됩니다. 런처 안 세션에 관리자 권한이 필요하면 `.\install.ps1 -Admin` 또는 `.\build.ps1 -Admin`으로 빌드하세요(켤 때마다 UAC 창이 뜹니다).
- 런처 폴더 안에 실행 자료(`status\`, `cache\`, `handoff\`, `plans\`, `webdata-admin\`)가 생깁니다. 저장소에는 올라가지 않습니다.
- 오른쪽 칸의 플랜과 에이전트는 Claude Code 모드(korean-hud)가 보내는 정보로 채워집니다. `install.ps1`이 이 모드를 `~/.claude/mods`에 받아 두고(이미 있으면 업데이트), 런처가 자기 안에서 여는 세션에 자동으로 붙입니다. `settings.json`은 고치지 않습니다.
  - 모드 저장소(`mingilee97/claude-code-mods`)는 비공개입니다. 받을 권한이 없으면 설치 끝에 경고가 나오고, 플랜과 에이전트 부분만 비어 있습니다. 나머지 기능은 그대로 됩니다.
  - Releases의 zip만 받아 쓰면 모드가 없습니다. 모드까지 쓰려면 저장소를 받아 `setup.cmd`를 실행하세요.
- 런처 안 세션에서는 `taskkill /IM agy.exe`처럼 이름으로 agy(제미나이)를 끄는 명령을 막습니다. 이름으로 끄면 열려 있는 제미나이 탭까지 모두 꺼지기 때문입니다. PID로 끄는 것은 됩니다.
- 제미나이 탭을 열면 런처가 agy 전역 훅 파일(`~/.gemini/config/hooks.json`)에 `claude-launcher` 항목을 넣습니다. 탭 상태(모델, 작업 중)를 받기 위한 것이고, 다른 훅은 그대로 둡니다.

## 다시 빌드

```powershell
.\build.ps1          # ClaudeLauncher.exe
.\build.ps1 -Admin   # 관리자 권한으로 실행되는 판
.\build.ps1 -Test    # 시험용 test.exe도 함께
```

## 폴더 구성

| 경로 | 내용 |
|---|---|
| `build/Program.cs` | 프로그램 전체(C#, WPF) |
| `build/main.xaml`, `build/res.xaml` | 화면 |
| `build/app.manifest`, `build/app-admin.manifest` | 실행 권한(일반/관리자)·DPI 설정 |
| `web/` | 내장 터미널(xterm.js)과 D2Coding 글꼴 |
| `status-tee.js` | Claude Code 상태줄 정보와 훅 소식(작업 중, 허락 창)을 런처로 넘기는 스크립트 |
| `lmsg.js` | 세션 간 편지 명령 |
| `gemini-hook.js` | agy 훅: 제미나이 탭의 상태를 런처로 넘김 |
| `agy-guard.js` | 이름으로 agy를 끄는 명령을 막는 훅 |
| `assets/app.ico` | 아이콘 |

## 라이선스

MIT. 함께 들어 있는 제3자 자료:

- [xterm.js](https://github.com/xtermjs/xterm.js): MIT (`web/xterm-LICENSE.txt`)
- [D2Coding](https://github.com/naver/d2codingfont) 글꼴: SIL OFL 1.1 (`web/D2Coding-OFL.txt`)
- WebView2 SDK: 빌드할 때 NuGet에서 받으며, 저장소에는 들어 있지 않습니다.
