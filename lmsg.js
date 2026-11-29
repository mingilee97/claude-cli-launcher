// 런처 탭끼리 주고받는 편지(세션 간 대화). 클로드든 제미나이든 셸 명령으로 쓴다.
// 탭 목록은 런처가 status/tabs-<pid>.json 에 남기고, 편지는 mail/<받는 탭 키>/ 에 쌓인다.
// 받는 탭이 쉬고 있을 때 런처가 그 탭에 편지를 넣어 준다.
const fs = require("fs"), path = require("path");
const BASE = __dirname, STATUS = path.join(BASE, "status"), MAIL = path.join(BASE, "mail");
const HOP_MAX = 10;
const me = (process.env.CLAUDE_LAUNCHER_TAB || "").replace(/[^\w-]/g, "");
const out = (s) => process.stdout.write(s + "\n");
const fail = (s) => { process.stdout.write(s + "\n"); process.exit(1); };
const CMD = 'node "' + path.join(BASE, "lmsg.js").replace(/\\/g, "/") + '"';

function tabs() {
  let res = [];
  try {
    for (const f of fs.readdirSync(STATUS)) {
      if (!/^tabs-\d+\.json$/.test(f)) continue;
      const p = path.join(STATUS, f);
      const pid = Number(f.match(/\d+/)[0]);
      let alive = true; try { process.kill(pid, 0); } catch (e) { alive = e.code === "EPERM"; }
      if (!alive || Date.now() - fs.statSync(p).mtimeMs > 120000) continue; // 꺼진 런처의 목록은 버린다
      try { const d = JSON.parse(fs.readFileSync(p, "utf8")); res = res.concat((d.tabs || []).map((t) => Object.assign(t, { pid }))); } catch {}
    }
  } catch {}
  return res;
}
function find(to) {
  // #번호는 이 탭과 같은 런처 안에서 찾는다. 다른 런처의 탭은 키(예: 1234-2)로 적는다.
  const all = tabs().filter((t) => !t.exited && (t.key === String(to) || t.key.split("-")[0] === me.split("-")[0]));
  const q = String(to || "").replace(/^#/, "");
  let hit = all.filter((t) => t.key === q || String(t.id) === q);
  if (!hit.length) hit = all.filter((t) => (t.name || "").toLowerCase().includes(q.toLowerCase()));
  if (hit.length > 1) fail("받는 탭이 여럿입니다. 탭 번호로 정확히 적어 주세요: " + hit.map((t) => "#" + t.id + " " + t.name).join(", "));
  if (!hit.length) fail("받는 탭을 찾지 못했습니다: " + to + "  (목록: " + CMD + " list)");
  return hit[0];
}
function readText(args) {
  const t = args.join(" ").trim();
  if (t && t !== "-") return t;
  try { return fs.readFileSync(0, "utf8").trim(); } catch { return ""; }
}
function newId() { return "m" + Date.now().toString(36) + Math.random().toString(36).slice(2, 5); }
function write(toKey, msg) {
  const d = path.join(MAIL, toKey); fs.mkdirSync(d, { recursive: true });
  const f = path.join(d, msg.id + ".json");
  fs.writeFileSync(f + ".tmp", JSON.stringify(msg)); fs.renameSync(f + ".tmp", f);
}
function findMsg(id) {
  for (const sub of ["", "done"]) {
    const f = path.join(MAIL, me, sub, id + ".json");
    if (fs.existsSync(f)) return JSON.parse(fs.readFileSync(f, "utf8"));
  }
  return null;
}
function self() { return tabs().find((t) => t.key === me) || { key: me, id: "?", name: "알 수 없는 탭", kind: "?" }; }
function send(target, text, thread, hop, replyTo) {
  if (!me) fail("이 명령은 Claude 런처 탭 안에서만 쓸 수 있습니다.");
  if (!text) fail("보낼 내용이 없습니다.");
  if (target.key === me) fail("자기 탭에는 보낼 수 없습니다.");
  if (hop > HOP_MAX) fail("이 대화는 이미 " + HOP_MAX + "번 오갔습니다. 더 주고받지 말고, 지금까지 내용을 사용자에게 보고하세요.");
  const s = self();
  const msg = { id: newId(), from: me, fromId: s.id, fromName: s.name, fromKind: s.kind, to: target.key, toName: target.name,
    text, thread: thread || null, hop, replyTo: replyTo || null, at: Date.now() };
  if (!msg.thread) msg.thread = msg.id;
  write(target.key, msg);
  out("보냈습니다: " + msg.id + " → #" + target.id + " " + target.name + (target.busy ? " (지금 작업 중이라 끝나면 전달됩니다)" : ""));
  out("답이 오면 런처가 이 탭에 넣어 줍니다. 기다리려면 차례를 끝내세요.");
}

const [cmd, ...args] = process.argv.slice(2);
if (cmd === "list") {
  const all = tabs(), mine = me.split("-")[0];
  if (!all.length) out("열린 런처 탭이 없습니다.");
  for (const t of all)
    out((t.key.split("-")[0] === mine ? "#" + t.id : "(다른 런처 " + t.key + ")") + "  " + (t.kind === "gemini" ? "제미나이" : "클로드") + "  " + (t.exited ? "끝남" : t.busy ? "작업 중" : "쉼") +
      "  " + t.name + "  [" + (t.project || "최상위") + (t.worktree ? " / 작업본 " + t.worktree : "") + "]" + (t.key === me ? "  ← 이 탭" : ""));
} else if (cmd === "send") {
  const target = find(args[0]);
  send(target, readText(args.slice(1)), null, 1, null);
} else if (cmd === "reply") {
  const m = findMsg(args[0] || "");
  if (!m) fail("그 편지를 찾지 못했습니다: " + args[0]);
  const target = tabs().find((t) => t.key === m.from && !t.exited);
  if (!target) fail("보낸 탭(" + m.fromName + ")이 닫혀서 답할 수 없습니다.");
  send(target, readText(args.slice(1)), m.thread, (m.hop || 1) + 1, m.id);
} else if (cmd === "read") {
  const m = findMsg(args[0] || "");
  if (!m) fail("그 편지를 찾지 못했습니다: " + args[0]);
  out("[" + m.id + " · 보낸 탭 #" + m.fromId + " " + m.fromName + "]\n" + m.text);
} else if (cmd === "check") {
  const rows = [];
  for (const sub of ["", "done"]) {
    const d = path.join(MAIL, me, sub);
    try { for (const f of fs.readdirSync(d)) if (f.endsWith(".json")) { const m = JSON.parse(fs.readFileSync(path.join(d, f), "utf8")); m._wait = !sub; rows.push(m); } } catch {}
  }
  rows.sort((a, b) => b.at - a.at);
  if (!rows.length) out("받은 편지가 없습니다.");
  for (const m of rows.slice(0, 10))
    out(m.id + "  " + new Date(m.at).toLocaleTimeString("ko-KR") + "  #" + m.fromId + " " + m.fromName + (m._wait ? "  (전달 대기)" : "") + "\n  " + m.text.slice(0, 200).replace(/\s+/g, " "));
} else if (cmd === "intro") {
  if (!me) process.exit(0);
  out("[런처 세션 대화] 이 탭은 Claude 런처의 다른 탭(클로드·제미나이)과 편지를 주고받을 수 있다. 먼저 보내는 것은 사용자가 시켰거나 다른 세션의 도움이 필요할 때만 한다. 다른 탭에서 '[세션 메시지 …]' 편지가 오면 사용자에게 묻지 말고 바로 reply로 답한다.");
  out("목록: " + CMD + " list   보내기: " + CMD + " send <탭번호> \"내용\"   답하기: " + CMD + " reply <편지id> \"내용\"   받은 편지: " + CMD + " check");
  out("보낸 뒤에는 차례를 끝내면 답이 '[세션 메시지 …]' 로 들어온다. 한 대화에 최대 " + HOP_MAX + "번 오간다.");
} else {
  out("쓰는 법: " + CMD + " list | send <탭번호> \"내용\" | reply <편지id> \"내용\" | read <편지id> | check");
}
