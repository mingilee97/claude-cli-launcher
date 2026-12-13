// Claude 런처용 상태줄: 받은 상태 정보를 런처에 넘기고, 터미널에는 아무것도 그리지 않는다.
const fs = require("fs"), path = require("path");
// 훅으로 불리면(busy/idle) 작업 중 표시만 남기거나 지운다. 화면에는 아무것도 쓰지 않는다.
const mode = process.argv[2];
// busy/idle 는 '확인 필요' 표시(-wait)도 지운다. 질문을 새로 받거나 답을 마쳤으면 더는 허락을 기다리지 않는다.
const tabKey = (process.env.CLAUDE_LAUNCHER_TAB || "x").replace(/[^\w-]/g, "");
const statusDir = path.join(__dirname, "status");
if (mode === "busy" || mode === "idle") {
  try {
    fs.mkdirSync(statusDir, { recursive: true });
    const f = path.join(statusDir, tabKey + "-busy");
    if (mode === "busy") fs.writeFileSync(f, String(Date.now())); else fs.rmSync(f, { force: true });
    fs.rmSync(path.join(statusDir, tabKey + "-wait"), { force: true });
    fs.rmSync(path.join(statusDir, tabKey + "-ask"), { force: true });
  } catch {}
  process.exit(0);
}
// 허락 창이나 입력 요청이 뜨는 순간(PermissionRequest, Elicitation 훅)에 임시 표시(-ask)를 남긴다.
// 허락 알림(아래 wait)은 창이 뜨고 6초쯤 뒤에야 오므로, 그 사이에 런처가 이 탭에 글자를 넣지 않게 한다.
// 아무것도 출력하지 않고 0으로 끝나므로 허락 결정에는 끼어들지 않는다.
if (mode === "ask") {
  try { fs.mkdirSync(statusDir, { recursive: true }); fs.writeFileSync(path.join(statusDir, tabKey + "-ask"), String(Date.now())); } catch {}
  process.exit(0);
}
// 알림 훅(wait): Claude가 도구 사용 허락이나 질문 답을 기다릴 때만 '확인 필요' 표시를 남긴다.
// 60초 넘게 입력이 없다는 알림(idle_prompt)은 그냥 '끝남'이므로 표시하지 않는다.
if (mode === "wait") {
  let buf = "";
  process.stdin.setEncoding("utf8");
  process.stdin.on("data", (c) => (buf += c));
  process.stdin.on("end", () => {
    try {
      const d = JSON.parse(buf || "{}");
      const type = d.notification_type || "";
      const ask = type ? /permission|elicitation/.test(type) : /permission|approv|허락|권한/i.test(d.message || "");
      if (ask) { fs.mkdirSync(statusDir, { recursive: true }); fs.writeFileSync(path.join(statusDir, tabKey + "-wait"), String(Date.now())); }
    } catch {}
    process.exit(0);
  });
  setTimeout(() => process.exit(0), 3000);
  return;
}
let raw = "";
process.stdin.setEncoding("utf8");
process.stdin.on("data", (c) => (raw += c));
process.stdin.on("end", () => {
  try {
    const d = JSON.parse(raw);
    d._at = Date.now();
    const dir = path.join(__dirname, "status");
    fs.mkdirSync(dir, { recursive: true });
    const key = (process.env.CLAUDE_LAUNCHER_TAB || "x").replace(/[^\w-]/g, "");
    const file = path.join(dir, key + ".json");
    fs.writeFileSync(file + ".tmp", JSON.stringify(d));
    fs.renameSync(file + ".tmp", file);
    // 원래 상태줄과 같은 한도 기억 파일을 함께 고친다.
    // 다른 계정(.claude-accounts\이름)은 mods 가 기본 계정 폴더로 연결돼 있어 mods 안에 쓰면 기본 계정 한도를 덮어쓴다.
    // 그래서 다른 계정은 계정 폴더 바로 아래 statusline-ratelimits.json 에 쓴다(런처가 읽는 곳, 원래 상태줄이 쓰는 곳과 같다).
    // 응답에 한쪽 창(5시간·주간)만 오면 다른 쪽은 지난 값을 남긴다.
    const rl = d.rate_limits;
    if (rl && (rl.five_hour || rl.seven_day)) {
      const home = process.env.USERPROFILE || process.env.HOME || "";
      const claudeHome = process.env.CLAUDE_CONFIG_DIR || path.join(home, ".claude");
      // 끝 구분자를 떼고 하나만 붙여 비교한다(D:\ 같은 드라이브 루트도 맞게).
      const normDir = (p) => path.resolve(p).toLowerCase().replace(/[\\/]+$/, "") + path.sep;
      const accRoot = normDir(process.env.CLAUDE_ACCOUNTS_DIR || path.join(home, ".claude-accounts"));
      const cfg = normDir(claudeHome);
      const isAcc = cfg !== accRoot && cfg.startsWith(accRoot);
      const rlDir = isAcc ? claudeHome : path.join(claudeHome, "mods", "statusline");
      const rlFile = path.join(rlDir, "statusline-ratelimits.json");
      let prev = {};
      try { prev = JSON.parse(fs.readFileSync(rlFile, "utf8")) || {}; } catch {}
      // 값이 있는 창만 덮어쓴다(null 로 온 창이 지난 값을 지우지 않게).
      const merged = Object.assign({}, prev, { _at: d._at });
      if (rl.five_hour) merged.five_hour = rl.five_hour;
      if (rl.seven_day) merged.seven_day = rl.seven_day;
      fs.mkdirSync(rlDir, { recursive: true });
      const tmp = rlFile + ".tmp" + process.pid;
      try { fs.writeFileSync(tmp, JSON.stringify(merged)); fs.renameSync(tmp, rlFile); }
      finally { try { fs.rmSync(tmp, { force: true }); } catch {} }
    }
  } catch {}
  process.stdout.write("");
});
