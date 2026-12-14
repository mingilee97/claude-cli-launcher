// 런처 탭끼리 주고받는 편지(세션 간 대화). 클로드든 제미나이든 셸 명령으로 쓴다.
// 탭 목록은 런처가 status/tabs-<pid>.json 에 남기고, 편지는 mail/<받는 탭 키>/ 에 쌓인다.
// 받는 탭이 쉬고 있을 때 런처가 그 탭에 편지를 넣어 준다.
const fs = require("fs"), path = require("path");
const BASE = __dirname, STATUS = path.join(BASE, "status"), MAIL = path.join(BASE, "mail");
const HOP_MAX = 10;
const me = (process.env.CLAUDE_LAUNCHER_TAB || "").replace(/[^\w-]/g, "");
const out = (s) => process.stdout.write(s + "\n");
const sleep = (ms) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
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
      // 런처가 바꿔 쓰는 순간에 읽으면 깨진 글을 볼 수 있어 한 번 더 읽는다.
      for (let k = 0; k < 2; k++) { try { const d = JSON.parse(fs.readFileSync(p, "utf8")); res = res.concat((d.tabs || []).map((t) => Object.assign(t, { pid }))); break; } catch { sleep(100); } }
    }
  } catch {}
  return res;
}
// 인계로 탭이 바뀌면 런처가 새 탭의 prevKeys 에 옛 탭 키를 적는다. 옛 키로 온 답·편지도 새 탭이 받는다(20단계 ⑩, 오늘 mail/13496-5 일).
const owns = (t, key) => t.key === key || (Array.isArray(t.prevKeys) && t.prevKeys.includes(key));
function liveTab(key) { return tabs().find((t) => !t.exited && owns(t, key)); }
function find(to) {
  // #번호는 이 탭과 같은 런처 안에서 찾는다. 다른 런처의 탭은 키(예: 1234-2)로 적는다.
  const all = tabs().filter((t) => !t.exited && (owns(t, String(to)) || t.key.split("-")[0] === me.split("-")[0]));
  const q = String(to || "").replace(/^#/, "");
  let hit = all.filter((t) => owns(t, q) || String(t.id) === q);
  // 인계 전 옛 탭 번호로 보내도 이어받은 새 탭이 받는다(12-14 실제 런처 시험: send 5 → "받는 탭을 찾지 못했습니다").
  if (!hit.length) hit = all.filter((t) => (t.prevKeys || []).some((k) => String(k).split("-")[0] === me.split("-")[0] && String(k).split("-").pop() === q));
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
  // 옛 탭 편지함에 .forward(새 탭 키)가 있으면 따라간다(런처가 인계 때 남긴다).
  for (let i = 0; i < 10; i++) { let nx = null; try { nx = fs.readFileSync(path.join(MAIL, toKey, ".forward"), "utf8").trim(); } catch {} if (!nx || !/^[\w-]{1,64}$/.test(nx) || nx === toKey) break; toKey = nx; msg.to = nx; }
  const d = path.join(MAIL, toKey); fs.mkdirSync(d, { recursive: true });
  const f = path.join(d, msg.id + ".json");
  fs.writeFileSync(f + ".tmp", JSON.stringify(msg)); fs.renameSync(f + ".tmp", f);
}
function findMsg(id) {
  // 인계 전 옛 탭이 받은 편지도 찾는다(새 탭의 prevKeys).
  const keys = [me].concat(((tabs().find((t) => t.key === me) || {}).prevKeys) || []);
  for (const k of keys) for (const sub of ["", "done"]) {
    const f = path.join(MAIL, String(k).replace(/[^\w-]/g, ""), sub, id + ".json");
    if (fs.existsSync(f)) return JSON.parse(fs.readFileSync(f, "utf8"));
  }
  return null;
}
function self() { return tabs().find((t) => t.key === me) || { key: me, id: "?", name: "알 수 없는 탭", kind: "?" }; }

// 런처가 아는 기능(caps). lmsg.js 는 바로 바뀌지만 런처 프로그램은 다시 켜야 바뀐다.
function caps() {
  const pid = me.split("-")[0];
  try { return JSON.parse(fs.readFileSync(path.join(STATUS, "tabs-" + pid + ".json"), "utf8")).caps || []; } catch { return []; }
}
function needCap(c) { if (!caps().includes(c)) fail("이 기능(" + c + ")은 런처를 다시 켠 뒤에 쓸 수 있습니다. 사용자에게 런처를 다시 켜 달라고 알리세요."); }
function opt(args, name, def) { const i = args.indexOf("--" + name); if (i < 0) return def; const v = args[i + 1]; args.splice(i, 2); return v; }
function flag(args, name) { const i = args.indexOf("--" + name); if (i < 0) return false; args.splice(i, 1); return true; }
// 보낸 편지(id)에 온 답을 이 명령이 직접 받아 출력한다. 기다리는 동안 mail/<나>/.hold 를 갱신해 런처가 그 답을 입력 칸에 넣지 않게 한다.
// 셸 도구 한도(클로드 Bash 최대 10분)보다 짧게 기다린다. 시간이 지나면 .hold 를 지우고, 답은 나중에 런처가 평소처럼 넣어 준다.
function waitReply(id, secs) {
  const dir = path.join(MAIL, me), hold = path.join(dir, ".hold." + id);
  fs.mkdirSync(dir, { recursive: true });
  const end = Date.now() + secs * 1000; let last = 0;
  try {
    while (Date.now() < end) {
      if (Date.now() - last > 2000) { fs.writeFileSync(hold, id); last = Date.now(); }
      for (const f of fs.readdirSync(dir)) {
        if (!f.endsWith(".json")) continue;
        let m; try { m = JSON.parse(fs.readFileSync(path.join(dir, f), "utf8")); } catch { continue; }
        if (m.replyTo !== id) continue;
        const done = path.join(dir, "done"); fs.mkdirSync(done, { recursive: true });
        fs.copyFileSync(path.join(dir, f), path.join(done, f)); fs.unlinkSync(path.join(dir, f));
        out("[답 " + m.id + " · #" + m.fromId + " " + m.fromName + " (" + (m.fromKind === "gemini" ? "제미나이" : "클로드") + ") · " + Math.round((m.at - (findSent(id) || m.at)) / 1000) + "초]");
        out(m.text);
        out("(더 물을 것이 있으면 " + CMD + " ask --reply " + m.id + " \"내용\" 으로 이어 묻습니다)");
        return true;
      }
      sleep(500);
    }
  } finally { try { fs.unlinkSync(hold); } catch {} }
  out("아직 답이 없습니다(" + secs + "초). 차례를 끝내면 답이 오는 대로 런처가 이 탭에 넣어 줍니다. 더 기다리려면: " + CMD + " wait " + id);
  return false;
}
function findSent(id) {
  try { for (const k of fs.readdirSync(MAIL)) for (const sub of ["", "done"]) { const f = path.join(MAIL, k, sub, id + ".json"); if (fs.existsSync(f)) return JSON.parse(fs.readFileSync(f, "utf8")).at; } } catch {}
  return null;
}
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
  if (send.quiet) return msg;
  out("보냈습니다: " + msg.id + " → #" + target.id + " " + target.name + (target.busy ? " (지금 작업 중이라 끝나면 전달됩니다)" : ""));
  out("답이 오면 런처가 이 탭에 넣어 줍니다. 기다리려면 차례를 끝내세요. (그 자리에서 답을 받으려면 send 대신 ask)");
  return msg;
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
  const target = liveTab(m.from);
  if (!target) fail("보낸 탭(" + m.fromName + ")이 닫혀서 답할 수 없습니다.");
  send(target, readText(args.slice(1)), m.thread, (m.hop || 1) + 1, m.id);
} else if (cmd === "read") {
  const m = findMsg(args[0] || "");
  if (!m) fail("그 편지를 찾지 못했습니다: " + args[0]);
  out("[" + m.id + " · 보낸 탭 #" + m.fromId + " " + m.fromName + "]\n" + m.text);
} else if (cmd === "check") {
  const rows = [], seen = new Set();
  // 인계 전 옛 탭 편지함도 본다(새 탭의 prevKeys). 같은 편지는 한 번만.
  const keys = [me].concat(((tabs().find((t) => t.key === me) || {}).prevKeys) || []);
  for (const k of keys) for (const sub of ["", "done"]) {
    const d = path.join(MAIL, String(k).replace(/[^\w-]/g, ""), sub);
    try { for (const f of fs.readdirSync(d)) if (f.endsWith(".json") && !seen.has(f)) { seen.add(f); const m = JSON.parse(fs.readFileSync(path.join(d, f), "utf8")); m._wait = !sub && k === me; rows.push(m); } } catch {}
  }
  rows.sort((a, b) => b.at - a.at);
  if (!rows.length) out("받은 편지가 없습니다.");
  for (const m of rows.slice(0, 10))
    out(m.id + "  " + new Date(m.at).toLocaleTimeString("ko-KR") + "  #" + m.fromId + " " + m.fromName + (m._wait ? "  (전달 대기)" : "") + "\n  " + m.text.slice(0, 200).replace(/\s+/g, " "));
} else if (cmd === "ask") {
  // 보내고 그 자리에서 답을 기다린다: ask <탭> "질문" [--timeout 초]  또는  ask --reply <받은 편지id> "이어 묻기"
  needCap("ask");
  const a = args.slice(); const secs = Math.min(Number(opt(a, "timeout", 540)) || 540, 3000); const rep = opt(a, "reply", null);
  let msg; send.quiet = true;
  if (rep) {
    const m = findMsg(rep); if (!m) fail("그 편지를 찾지 못했습니다: " + rep);
    const target = liveTab(m.from); if (!target) fail("보낸 탭이 닫혔습니다.");
    msg = send(target, readText(a), m.thread, (m.hop || 1) + 1, m.id);
  } else msg = send(find(a[0]), readText(a.slice(1)), null, 1, null);
  out("보냈습니다: " + msg.id + " → " + msg.toName + ". 답을 기다립니다(최대 " + secs + "초)…");
  waitReply(msg.id, secs);
} else if (cmd === "wait") {
  needCap("ask");
  const a = args.slice(); const secs = Math.min(Number(opt(a, "timeout", 540)) || 540, 3000);
  if (!/^[\w-]{1,64}$/.test(a[0] || "")) fail("쓰는 법: wait <보낸 편지id>");
  waitReply(a[0], secs);
} else if (cmd === "open") {
  // 런처에 새 제미나이 탭을 연다: open gemini ["맡길 일"] [--model gemini-4-carbon] [--effort high] [--title 이름] [--wait [--timeout 초]]
  needCap("open");
  if (!me) fail("이 명령은 Claude 런처 탭 안에서만 쓸 수 있습니다.");
  const a = args.slice(); if ((a.shift() || "").toLowerCase() !== "gemini") fail("지금은 open gemini 만 됩니다.");
  const model = opt(a, "model", null), effort = opt(a, "effort", null), title = opt(a, "title", null);
  const secs = Math.min(Number(opt(a, "timeout", 540)) || 540, 3000); const wait = flag(a, "wait");
  const task = a.length ? readText(a) : "";
  const od = path.join(MAIL, "_open"); fs.mkdirSync(od, { recursive: true });
  const rid = newId(), rf = path.join(od, rid + ".res.json");
  fs.writeFileSync(path.join(od, rid + ".req.json.tmp"), JSON.stringify({ from: me, task, model, effort, title, at: Date.now() }));
  fs.renameSync(path.join(od, rid + ".req.json.tmp"), path.join(od, rid + ".req.json"));
  const end = Date.now() + 20000;
  while (Date.now() < end && !fs.existsSync(rf)) sleep(300);
  if (!fs.existsSync(rf)) { try { fs.unlinkSync(path.join(od, rid + ".req.json")); } catch {} fail("런처가 20초 안에 답하지 않았습니다. 런처가 켜져 있는지 확인하세요."); }
  let r; try { r = JSON.parse(fs.readFileSync(rf, "utf8")); } catch { sleep(300); r = JSON.parse(fs.readFileSync(rf, "utf8")); } try { fs.unlinkSync(rf); } catch {}
  if (!r.ok) fail("열지 못했습니다: " + r.msg);
  out("제미나이 탭 #" + r.id + " (" + r.name + ")을 열었습니다." + (r.mail ? " 맡긴 일 편지: " + r.mail : " 맡긴 일 없음: " + CMD + " ask " + r.id + " \"내용\" 으로 맡기세요."));
  if (r.mail && wait) { out("답을 기다립니다(최대 " + secs + "초)…"); waitReply(r.mail, secs); }
  else if (r.mail) out("답은 차례를 끝내면 들어옵니다. 그 자리에서 기다리려면: " + CMD + " wait " + r.mail);
} else if (cmd === "intro") {
  if (!me) process.exit(0);
  out("[런처 세션 대화] 이 탭은 Claude 런처의 다른 탭(클로드·제미나이)과 편지를 주고받을 수 있다. 먼저 보내는 것은 사용자가 시켰거나 다른 세션의 도움이 필요할 때만 한다. 다른 탭에서 '[세션 메시지 …]' 편지가 오면 사용자에게 묻지 말고 바로 reply로 답한다.");
  out("목록: " + CMD + " list   보내기: " + CMD + " send <탭번호> \"내용\"   답하기: " + CMD + " reply <편지id> \"내용\"   받은 편지: " + CMD + " check");
  out("보낸 뒤에는 차례를 끝내면 답이 '[세션 메시지 …]' 로 들어온다. 한 대화에 최대 " + HOP_MAX + "번 오간다.");
  if (caps().includes("open")) {
    out("그 자리에서 답 받기: " + CMD + " ask <탭번호> \"질문\" (셸 도구 timeout 600000으로 실행, 답이 명령 출력으로 나온다)");
    out("협업 원칙: 다른 탭에 맡기는 일은 이 탭 작업의 일부다. 이 탭이 총괄로서 범위를 정해 나눠 맡기고(플랜에 '2.1 [진행] 제미나이 #N: …'처럼 적는다), 받은 결과를 합쳐 사용자에게 한 번만 보고한다. 맡은 쪽은 보고서를 띄우지 않는다. 한 플랜으로 협업한다: 맡긴 탭은 플랜 파일을 따로 만들지 않고, 그 일의 진행은 이 탭 플랜의 그 단계 줄 하나로 본다(맡은 쪽이 고쳐도 그 줄의 상태·요약만).");
    out("제미나이 탭 열어 일 맡기기: " + CMD + " open gemini \"맡길 일\" --wait [--model gemini-4-carbon] [--effort high] (사용자가 제미나이에게 맡기라고 하거나 제미나이가 더 잘하는 일일 때. 한 번에 4개까지)");
  }
} else {
  out("쓰는 법: " + CMD + " list | send <탭번호> \"내용\" | ask <탭번호> \"질문\" (답을 그 자리에서 받음) | open gemini \"맡길 일\" [--wait] | wait <편지id> | reply <편지id> \"내용\" | read <편지id> | check");
}
