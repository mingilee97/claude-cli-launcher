# Claude Launcher

[한국어](README.md) · **English**

A Windows app that groups your [Claude Code](https://claude.com/claude-code) sessions by project and reopens any of them in a built-in terminal tab with one click.

> Unofficial. Not made or endorsed by Anthropic. Windows only. The UI is in Korean.

![Teaser: folder tree, session tabs grouped by folder, agent team view](docs/teaser.gif)

<sub>Projects and sessions shown are fake demo data. [Full-quality video (MP4)](docs/teaser.mp4)</sub>

![Session list](docs/screenshot-list.png)

Once you've used Claude Code for a while you end up with dozens of sessions, and finding "that one conversation" again means scrolling through `claude --resume`. This launcher lists sessions per project folder, with search, so you can pick one and continue right away.

![Built-in terminal](docs/screenshot-terminal.png)

<sub>The plan and the agents below it in the right panel are filled by the korean-hud mod, which the installer sets up for you (see Notes).</sub>

## Features

- Projects and sessions under one root folder (default: `Desktop\Claude`), with search by title or first prompt
- Resume a session or start a new one, in a built-in terminal tab (xterm.js + WebView2) or Windows Terminal
- Pick the model and reasoning effort before opening
- Plan and agents in one right-hand panel: scroll below the plan to see the agent team (model by color, effort from blue for low to magenta for max)
- 5-hour / 7-day usage limits, context usage and cost in the bottom bar
- Auto-compact threshold setting
- Handoff: summarize the current session and continue in a fresh one (saved in `handoff\`)

## Requirements

| | |
|---|---|
| Windows 10/11, 64-bit | .NET Framework 4.8 ships with Windows |
| Claude Code (`claude`) | `irm https://claude.ai/install.ps1 \| iex` |
| Node.js | `winget install OpenJS.NodeJS.LTS` (status line and limits) |
| WebView2 Runtime | Built into Windows 11. Otherwise `winget install Microsoft.EdgeWebView2Runtime` |
| Windows Terminal (optional) | For "open in external window" |

## Install

**Option 1: download and run.** Get `ClaudeLauncher-*-win-x64.zip` from [Releases](https://github.com/mingilee97/claude-cli-launcher/releases/latest), unzip it anywhere and run `ClaudeLauncher.exe`.

**Option 2: one line in PowerShell.**

```powershell
irm https://raw.githubusercontent.com/mingilee97/claude-cli-launcher/main/install.ps1 | iex
```

Downloads to `%LOCALAPPDATA%\ClaudeLauncher`, builds, and adds Desktop and Start menu shortcuts.

**Option 3: from source.**

```powershell
git clone https://github.com/mingilee97/claude-cli-launcher.git
cd claude-cli-launcher
.\setup.cmd
```

No Visual Studio or .NET SDK needed: `build.ps1` uses the `csc.exe` that comes with Windows and fetches the WebView2 SDK from NuGet.

## Configuration

- **Root folder**: `root` in `launcher-config.json` → env var `CLAUDE_LAUNCHER_ROOT` → `Desktop\Claude`.

  ```json
  { "root": "D:\\work\\Claude" }
  ```

- **Claude config folder**: `CLAUDE_CONFIG_DIR` if set, else `%USERPROFILE%\.claude`.
- `launcher-settings.json` is regenerated on every start for the current install path.

## Multiple Claude accounts

Pick an account from the account chip in the bottom bar, and new tabs open signed in to that account. Settings, sessions and memory are shared between accounts.

- Each account uses `%USERPROFILE%\.claude-accounts\<name>` as its `CLAUDE_CONFIG_DIR`. The login, input history and usage limits stay separate per account.
- Folders such as `projects` (sessions and memory), `skills`, `mods`, `hooks` and `plugins` are junctions to the main `~/.claude`.
- `settings.json`, `CLAUDE.md` and `keybindings.json` are synced each time a tab opens, with the newer copy winning.
- "Add account" in the chip, or picking an account that is not signed in, opens a login tab that signs in through the browser. New tabs switch to that account only once the login finishes; if you decline or close that tab (Ctrl+C works too), the account stays as it was. From the command line, use `node accounts.js add|list|sync|run|remove <name>`.

## Notes

- Runs with normal privileges by default. Build with `.\build.ps1 -Admin` (or `install.ps1 -Admin`) if you need sessions to run elevated.
- Runtime data (`status\`, `cache\`, `handoff\`, `plans\`, `webdata*\`) is created next to the exe and is git-ignored.
- The plan and agents in the right panel are fed by a Claude Code mod (korean-hud). `install.ps1` downloads it to `~/.claude/mods` (or updates it if it is already there), and the launcher attaches it to the sessions it opens. Your `settings.json` is left untouched.
  - The mod repo (`mingilee97/claude-code-mods`) is private. If you cannot access it, the installer prints a warning and only the plan and agents stay empty; everything else works.
  - The Releases zip does not include the mod. To get it, clone this repo and run `setup.cmd`.
- Inside launcher sessions, commands that kill agy (Gemini) by name, such as `taskkill /IM agy.exe`, are blocked, because that also kills every open Gemini tab. Killing by PID still works.

## License

MIT. Bundled third-party files: [xterm.js](https://github.com/xtermjs/xterm.js) (MIT, `web/xterm-LICENSE.txt`), [D2Coding](https://github.com/naver/d2codingfont) font (SIL OFL 1.1, `web/D2Coding-OFL.txt`). The WebView2 SDK is downloaded from NuGet at build time.
