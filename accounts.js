#!/usr/bin/env node
// 클로드 계정 여러 개를 같은 세팅으로 쓰게 한다.
// 계정마다 설정 폴더(CLAUDE_CONFIG_DIR)를 %USERPROFILE%\.claude-accounts\<이름> 에 따로 두고
//  - 로그인(.credentials.json, .claude.json의 계정 정보), 입력 기록, 캐시는 계정마다 따로,
//  - 세션·메모리(projects), 스킬, 모드, 훅, 도구, 플러그인 같은 폴더는 기본 ~/.claude 로 연결(junction)해 함께 쓰고,
//  - settings.json, CLAUDE.md, keybindings.json 은 양쪽 중 새로 고친 쪽을 다른 쪽에 복사한다.
// 쓰는 법:
//   node accounts.js add <이름>      계정 폴더 만들기 (그다음 run 으로 열어 /login)
//   node accounts.js list            계정 목록과 로그인한 이메일
//   node accounts.js sync [이름]     세팅 맞추기 (이름이 없으면 모든 계정)
//   node accounts.js run <이름> [claude 인자...]   세팅을 맞추고 그 계정으로 claude 실행
//   node accounts.js dir <이름>      계정 설정 폴더 경로
//   node accounts.js remove <이름>   계정 폴더 지우기 (연결만 끊고, 함께 쓰는 원본은 지우지 않는다)
"use strict";
const fs = require("fs");
const path = require("path");
const os = require("os");
const cp = require("child_process");

const HOME = os.homedir();
const MAIN = path.resolve(process.env.CLAUDE_MAIN_CONFIG_DIR || path.join(HOME, ".claude"));
const MAIN_JSON = process.env.CLAUDE_MAIN_CONFIG_DIR ? path.join(MAIN, ".claude.json") : path.join(HOME, ".claude.json");
const ROOT = path.resolve(process.env.CLAUDE_ACCOUNTS_DIR || path.join(HOME, ".claude-accounts"));

// 함께 쓰는 폴더. 기본 폴더에 없으면 만들어 두고 연결한다.
const SHARED_DIRS = ["projects", "skills", "mods", "mods-data", "hooks", "tools", "guides", "plugins", "handoff",
  "file-history", "todos", "plans", "agents", "commands", "output-styles", "reference", "dev-mods", "spares"];
// 양쪽을 맞추는 파일(새로 고친 쪽이 이긴다).
const SYNC_FILES = ["settings.json", "CLAUDE.md", "keybindings.json"];
// 계정 폴더의 .claude.json 에 기본 계정에서 가져올 값(로그인·계정 정보는 가져오지 않는다).
const SEED_KEYS = ["mcpServers", "projects", "githubRepoPaths", "hasCompletedOnboarding", "lastOnboardingVersion",
  "opusProMigrationComplete", "sonnet1m45MigrationComplete", "migrationVersion", "codeModeCaveatsAcceptedV1",
  "codeModeAutoModeCaveatAcceptedV1", "hasSeenAutoModeEntryWarning", "hasSeenAutoModeOutsideReadPrompt",
  "hasResetAutoModeOptInForDefaultOffer", "hasSeenAutoDefaultNotice", "autoModeEnvSetup", "pluginPanes",
  "gitForWindowsLauncher", "officialMarketplaceAutoInstallAttempted", "officialMarketplaceAutoInstalled", "theme"];

const die = (m) => { console.error(m); process.exit(1); };
const okName = (n) => typeof n === "string" && /^[A-Za-z0-9가-힣_-]{1,32}$/.test(n);
const accDir = (n) => { if (!okName(n)) die("계정 이름은 영문·숫자·한글·-·_ 로 32자까지: " + n); return path.join(ROOT, n); };
const readJson = (f) => { try { return JSON.parse(fs.readFileSync(f, "utf8")); } catch { return null; } };
// 파일이 있는데 읽지 못하면(claude가 쓰는 중이거나 깨짐) 빈 값으로 보고 덮어쓰면 로그인 정보가 날아간다. 그럴 때는 BAD 를 돌려주고 쓰지 않는다.
const BAD = Symbol("bad");
// 없을 때(ENOENT)만 null. 잠김·권한 오류·깨진 JSON·배열은 모두 BAD(쓰지 않음). existsSync 는 잠김도 '없음'으로 보므로 쓰지 않는다.
const readJsonKeep = (f) => {
  let t;
  try { t = fs.readFileSync(f, "utf8"); } catch (e) { return e && e.code === "ENOENT" ? null : BAD; }
  try { const v = JSON.parse(t); return v && typeof v === "object" && !Array.isArray(v) ? v : BAD; } catch { return BAD; }
};
const writeJson = (f, o) => {
  const t = f + ".tmp" + process.pid;
  try { fs.writeFileSync(t, JSON.stringify(o, null, 2)); fs.renameSync(t, f); }
  finally { try { fs.rmSync(t, { force: true }); } catch {} }
};
const same = (a, b) => path.resolve(a).toLowerCase() === path.resolve(b).toLowerCase();

function isLink(p) { try { return fs.lstatSync(p).isSymbolicLink(); } catch { return false; } }
function linkTarget(p) { try { return fs.readlinkSync(p); } catch { return null; } }
// 연결(junction)만 지운다. 안을 따라 들어가 원본을 지우지 않도록 rmdir 를 쓴다.
function unlinkJunction(p) { if (isLink(p)) fs.rmdirSync(p); }

function ensureJunctions(dir) {
  const out = [];
  for (const n of SHARED_DIRS) {
    const src = path.join(MAIN, n), dst = path.join(dir, n);
    if (!fs.existsSync(src)) fs.mkdirSync(src, { recursive: true });
    if (isLink(dst)) {
      const t = linkTarget(dst);
      if (t && same(t, src)) continue;
      unlinkJunction(dst);
    } else if (fs.existsSync(dst)) {
      // 계정 폴더에 진짜 폴더가 생겨 있으면(연결 전에 claude가 만든 것) 옆으로 비켜 두고 연결한다.
      const moved = dst + ".local-" + Date.now();
      fs.renameSync(dst, moved);
      out.push("비켜 둠: " + moved);
    }
    fs.symlinkSync(src, dst, "junction");
  }
  return out;
}

// 계정마다 달라야 하는 설정. 계정 폴더에서는 기본 폴더의 CLAUDE.md(~/.claude/CLAUDE.md)가 상위 폴더 지침으로 한 번 더 읽혀
// 같은 지침이 두 번 들어간다. 그래서 계정 쪽 settings.json 에만 그 파일을 빼는 claudeMdExcludes 를 둔다.
// 이 값이 기본 쪽으로 복사되면 기본 계정은 전역 지침을 아예 못 읽는다(2026-12-13 실제로 일어남). 맞출 때 기본에서는 늘 지운다.
const MAIN_MD_GLOB = "**/" + path.basename(HOME) + "/.claude/CLAUDE.md";
function localSettings(text, isMain) {
  let j; try { j = JSON.parse(text); } catch { return null; }
  const ex = Array.isArray(j.claudeMdExcludes) ? j.claudeMdExcludes.filter(x => x !== MAIN_MD_GLOB) : [];
  if (!isMain) ex.push(MAIN_MD_GLOB);
  if (ex.length) j.claudeMdExcludes = ex; else delete j.claudeMdExcludes;
  return JSON.stringify(j, null, 2) + "\n";
}
function syncSettings(dir) {
  const a = path.join(MAIN, "settings.json"), b = path.join(dir, "settings.json");
  const ta = fs.existsSync(a) ? fs.readFileSync(a, "utf8") : null, tb = fs.existsSync(b) ? fs.readFileSync(b, "utf8") : null;
  if (ta === null && tb === null) return [];
  // 계정용 값을 뺀 본문끼리 비교해 새로 고친 쪽을 고르고, 양쪽에 각자 맞는 값을 넣어 쓴다.
  const na = ta === null ? null : localSettings(ta, true), nb = tb === null ? null : localSettings(tb, true);
  if ((ta !== null && na === null) || (tb !== null && nb === null)) return ["settings.json 을 읽지 못해 이번에는 맞추지 않음"];
  let src = na;
  if (na === null) src = nb;
  else if (nb !== null && na !== nb) src = fs.statSync(b).mtimeMs > fs.statSync(a).mtimeMs ? nb : na;
  const out = [];
  const put = (f, text, why) => { const cur = fs.existsSync(f) ? fs.readFileSync(f, "utf8") : null; if (cur === text) return; const t = f + ".tmp" + process.pid; fs.writeFileSync(t, text); fs.renameSync(t, f); out.push(why); };
  put(a, localSettings(src, true), "settings.json 기본 쪽 맞춤");
  put(b, localSettings(src, false), "settings.json 계정 쪽 맞춤");
  return out;
}

function syncFiles(dir) {
  const out = [...syncSettings(dir)];
  for (const n of SYNC_FILES) {
    if (n === "settings.json") continue;
    const a = path.join(MAIN, n), b = path.join(dir, n);
    const sa = fs.existsSync(a) ? fs.statSync(a) : null, sb = fs.existsSync(b) ? fs.statSync(b) : null;
    if (!sa && !sb) continue;
    let from, to;
    if (sa && !sb) { from = a; to = b; }
    else if (!sa && sb) { from = b; to = a; }
    else {
      if (fs.readFileSync(a).equals(fs.readFileSync(b))) continue;
      [from, to] = sb.mtimeMs > sa.mtimeMs ? [b, a] : [a, b];
    }
    const t = to + ".tmp" + process.pid;
    fs.copyFileSync(from, t); fs.renameSync(t, to);
    const st = fs.statSync(from); fs.utimesSync(to, st.atime, st.mtime);
    out.push(n + (to === a ? " ← 계정에서 기본으로" : " → 기본에서 계정으로"));
  }
  return out;
}

function syncJson(dir) {
  const gm = readJsonKeep(MAIN_JSON);
  if (gm === BAD) return ["기본 계정 .claude.json 을 읽지 못해 이번에는 맞추지 않음"];
  const main = gm || {};
  const f = path.join(dir, ".claude.json");
  let gotM = 0; try { gotM = fs.statSync(f).mtimeMs; } catch {}
  const got = readJsonKeep(f);
  if (got === BAD) return [".claude.json 을 읽지 못해 이번에는 맞추지 않음"];
  const cur = got || {};
  let changed = got === null;
  for (const k of SEED_KEYS) {
    if (!(k in main)) continue;
    if (k === "mcpServers" || k === "projects" || k === "githubRepoPaths") {
      // 계정에 없는 항목만 기본 계정에서 더한다. 이미 있는 항목은 건드리지 않는다.
      // 예전에는 같은 이름을 기본 계정 값으로 통째로 바꿔, 이 계정에서 승인한 프로젝트 신뢰·MCP 허용이 탭을 열 때마다 되돌아갔다(감사 2번).
      const add = {}; for (const [n, v] of Object.entries(main[k] || {})) if (!(cur[k] && n in cur[k])) add[n] = v;
      if (Object.keys(add).length) { cur[k] = Object.assign({}, cur[k] || {}, add); changed = true; }
    } else if (!(k in cur)) { cur[k] = main[k]; changed = true; }
  }
  // 읽은 뒤 그 계정의 claude 가 파일을 고쳤으면 덮어쓰지 않고 다음에 맞춘다(쓰는 중 경쟁).
  if (changed && got !== null) { try { if (fs.statSync(f).mtimeMs !== gotM) return [".claude.json 이 방금 바뀌어 이번에는 맞추지 않음"]; } catch {} }
  if (changed) writeJson(f, cur);
  return changed ? [".claude.json(MCP 서버·프로젝트 신뢰) 맞춤"] : [];
}

// MCP 서버 로그인(OAuth)은 .credentials.json 의 mcpOAuth 에 계정 폴더마다 따로 저장된다.
// 그대로 두면 계정마다 Higgsfield·Canva 같은 MCP 인증을 다시 해야 하므로, 양쪽에서 더 새 토큰을 골라 맞춘다.
// 클로드 로그인(claudeAiOauth)은 건드리지 않는다.
function syncMcpOAuth(dir) {
  const fa = path.join(MAIN, ".credentials.json"), fb = path.join(dir, ".credentials.json");
  const a = readJsonKeep(fa), gb = readJsonKeep(fb);
  if (!a || a === BAD || gb === BAD) return [];
  const b = gb || {};
  const ma = a.mcpOAuth || {}, mb = b.mcpOAuth || {};
  const score = (v) => (v && v.accessToken ? 1e15 : 0) + ((v && v.expiresAt) || 0);
  let ca = false, cb = false; const names = [];
  for (const k of new Set([...Object.keys(ma), ...Object.keys(mb)])) {
    const va = ma[k], vb = mb[k];
    if (JSON.stringify(va) === JSON.stringify(vb)) continue;
    if (score(va) >= score(vb)) { if (va && va.accessToken) { mb[k] = va; cb = true; names.push(k.split("|")[0]); } }
    else if (vb && vb.accessToken) { ma[k] = vb; ca = true; names.push(k.split("|")[0]); }
  }
  // 쓰기 직전에 파일을 다시 읽어 mcpOAuth 만 바꿔 넣는다. 읽은 뒤 claude 가 로그인 토큰(claudeAiOauth)을 갱신했어도 되돌리지 않게 한다(감사 3번).
  const put = (file, m) => { const fresh = readJsonKeep(file); if (!fresh || fresh === BAD) return; fresh.mcpOAuth = Object.assign({}, fresh.mcpOAuth || {}, m); writeJson(file, fresh); };
  if (ca) put(fa, ma);
  if (cb) { if (gb === null) { b.mcpOAuth = mb; writeJson(fb, b); } else put(fb, mb); }
  return names.length ? ["MCP 인증 맞춤: " + names.join(", ")] : [];
}

function sync(name) {
  const dir = accDir(name);
  if (!fs.existsSync(dir)) die("없는 계정: " + name + " (먼저 add)");
  return [...ensureJunctions(dir), ...syncFiles(dir), ...syncJson(dir), ...syncMcpOAuth(dir)];
}

function accounts() {
  try { return fs.readdirSync(ROOT, { withFileTypes: true }).filter((e) => e.isDirectory() && okName(e.name)).map((e) => e.name); }
  catch { return []; }
}

function email(dir) { const j = readJson(path.join(dir, ".claude.json")); return (j && j.oauthAccount && j.oauthAccount.emailAddress) || null; }

const [cmd, name, ...rest] = process.argv.slice(2);
switch (cmd) {
  case "add": {
    const dir = accDir(name);
    fs.mkdirSync(dir, { recursive: true });
    const log = sync(name);
    console.log("계정 폴더: " + dir);
    log.forEach((l) => console.log("  " + l));
    console.log("로그인: node \"" + __filename + "\" run " + name + "  → 열린 claude 에서 /login");
    break;
  }
  case "sync": {
    for (const n of name ? [name] : accounts()) {
      const log = sync(n);
      console.log(n + ": " + (log.length ? log.join(", ") : "맞음"));
    }
    break;
  }
  case "list": {
    const m = readJson(MAIN_JSON) || {};
    console.log("기본\t" + ((m.oauthAccount && m.oauthAccount.emailAddress) || "-") + "\t" + MAIN);
    for (const n of accounts()) console.log(n + "\t" + (email(path.join(ROOT, n)) || "로그인 안 함") + "\t" + path.join(ROOT, n));
    break;
  }
  case "json": {
    const main = readJson(MAIN_JSON) || {};
    console.log(JSON.stringify({ main: { dir: MAIN, email: main.oauthAccount && main.oauthAccount.emailAddress || null },
      accounts: accounts().map((n) => ({ name: n, dir: path.join(ROOT, n), email: email(path.join(ROOT, n)) })) }));
    break;
  }
  case "dir": { const d = accDir(name); if (!fs.existsSync(d)) die("없는 계정: " + name); console.log(d); break; }
  case "run": {
    const dir = accDir(name);
    if (!fs.existsSync(dir)) die("없는 계정: " + name + " (먼저 add)");
    sync(name);
    const r = cp.spawnSync("claude", rest, { stdio: "inherit", shell: true, env: Object.assign({}, process.env, { CLAUDE_CONFIG_DIR: dir }) });
    process.exit(r.status == null ? 1 : r.status);
  }
  case "remove": {
    const dir = accDir(name);
    if (!fs.existsSync(dir)) die("없는 계정: " + name);
    // 연결부터 끊는다. 그 뒤에 남은 것은 이 계정만의 파일이다.
    for (const e of fs.readdirSync(dir)) { const p = path.join(dir, e); if (isLink(p)) unlinkJunction(p); }
    for (const e of fs.readdirSync(dir)) if (isLink(path.join(dir, e))) die("연결이 남아 있어 멈춤: " + e);
    fs.rmSync(dir, { recursive: true, force: true });
    console.log("지움: " + dir);
    break;
  }
  default:
    console.log("node accounts.js add|list|sync|run|dir|remove <이름>");
}
