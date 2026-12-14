"""Session handoff: fixed intent (Jira) + validated progress, injected by hooks.

Subcommands
  hook-session-start   SessionStart hook (startup|clear|resume|compact)
  hook-context         UserPromptSubmit / Stop hook: warn when context is large
  hook-guard           PreToolUse hook: block edits to .handoff/ outside this script
  start --issue KEY --intent FILE
  save --progress FILE
  jira-done
  set-intent --intent FILE        (the guard hook asks the user first)
  end                             (the guard hook asks the user first)
  status
"""
import argparse
import glob
import datetime as dt
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys

HANDOFF_DIR = ".handoff"
CONTEXT_WARN_AT = 450_000
CONTEXT_WARN_STEP = 50_000
STALE_DAYS = 14
MAX_INTENT_CHARS = 6000
MAX_PROGRESS_CHARS = 3500
MAX_INJECT_CHARS = 9500
STATE_DIR = os.path.join(os.environ.get("LOCALAPPDATA") or os.path.expanduser("~"), "claude-handoff")
STATUS_WORDS = {
    "완료": "완료", "done": "완료",
    "진행 중": "진행 중", "진행중": "진행 중", "doing": "진행 중",
    "남음": "남음", "todo": "남음",
}
PROGRESS_SECTIONS = ["## 단계 상태", "## 한 것", "## 남은 것", "## 다음 세션 첫 할 일"]


# ---------- io helpers ----------
def read_stdin_json():
    try:
        raw = sys.stdin.buffer.read().decode("utf-8", "replace")
        return json.loads(raw) if raw.strip() else {}
    except Exception:
        return {}


def emit_json(obj):
    sys.stdout.buffer.write(json.dumps(obj, ensure_ascii=True).encode("ascii"))
    sys.stdout.flush()


def say(text):
    sys.stdout.buffer.write((text + "\n").encode("utf-8"))
    sys.stdout.flush()


def fail(text, code=2):
    sys.stderr.buffer.write((text + "\n").encode("utf-8"))
    sys.stderr.flush()
    sys.exit(code)


def read_text(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


def write_text(path, text):
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    os.replace(tmp, path)


def sha256(text):
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def now_iso():
    return dt.datetime.now().astimezone().strftime("%Y-%m-%d %H:%M")


# ---------- location ----------
def find_root(start=None):
    cur = os.path.abspath(start or os.environ.get("CLAUDE_PROJECT_DIR") or os.getcwd())
    while True:
        if os.path.isfile(os.path.join(cur, HANDOFF_DIR, "meta.json")):
            return cur
        parent = os.path.dirname(cur)
        if parent == cur:
            return None
        cur = parent


def paths(root):
    d = os.path.join(root, HANDOFF_DIR)
    return {
        "dir": d,
        "intent": os.path.join(d, "intent.md"),
        "progress": os.path.join(d, "progress.md"),
        "meta": os.path.join(d, "meta.json"),
    }


def hash_file_for(root):
    key = hashlib.sha256(os.path.normcase(os.path.abspath(root)).encode("utf-8")).hexdigest()[:16]
    return os.path.join(STATE_DIR, "hashes", key + ".sha256")


def load_meta(root):
    return json.loads(read_text(paths(root)["meta"]))


def save_meta(root, meta):
    write_text(paths(root)["meta"], json.dumps(meta, ensure_ascii=False, indent=2))


# ---------- validation ----------
def parse_steps(intent):
    steps = re.findall(r"^\s*[-*]?\s*(S\d+)\s*[:.)]", intent, re.M)
    seen = []
    for s in steps:
        if s not in seen:
            seen.append(s)
    return seen


def validate_intent(text):
    errs = []
    if "## 목표" not in text:
        errs.append("'## 목표' 섹션이 없음")
    if "## 완료 기준" not in text:
        errs.append("'## 완료 기준' 섹션이 없음")
    if "## 단계" not in text:
        errs.append("'## 단계' 섹션이 없음")
    if not parse_steps(text):
        errs.append("단계 목록이 없음 ('- S1: ...' 꼴로 적기)")
    if len(text) > MAX_INTENT_CHARS:
        errs.append(f"너무 김 ({len(text)}자 > {MAX_INTENT_CHARS}자)")
    return errs


def section_body(text, header):
    idx = text.find(header)
    if idx < 0:
        return None
    rest = text[idx + len(header):]
    nxt = re.search(r"^## ", rest, re.M)
    return (rest[: nxt.start()] if nxt else rest).strip()


def validate_progress(text, steps):
    errs = []
    for h in PROGRESS_SECTIONS:
        body = section_body(text, h)
        if body is None:
            errs.append(f"'{h}' 섹션이 없음")
        elif not body:
            errs.append(f"'{h}' 섹션이 비어 있음")
    statuses = {}
    body = section_body(text, "## 단계 상태") or ""
    for line in body.splitlines():
        m = re.match(r"^\s*[-*]?\s*(S\d+)\s*[:.)]\s*(완료|진행\s?중|남음|done|doing|todo)\b", line, re.I)
        if not m:
            continue
        sid, word = m.group(1), m.group(2).lower().replace("진행중", "진행 중")
        if sid in statuses:
            errs.append(f"{sid} 상태가 두 번 적힘")
        statuses[sid] = STATUS_WORDS.get(word, STATUS_WORDS.get(m.group(2), "?"))
    missing = [s for s in steps if s not in statuses]
    extra = [s for s in statuses if s not in steps]
    if missing:
        errs.append("상태가 빠진 단계: " + ", ".join(missing))
    if extra:
        errs.append("플랜에 없는 단계: " + ", ".join(extra))
    if len(text) > MAX_PROGRESS_CHARS:
        errs.append(f"너무 김 ({len(text)}자 > {MAX_PROGRESS_CHARS}자)")
    return errs, statuses


def git_facts(root):
    def run(*args):
        try:
            r = subprocess.run(["git", "-C", root, *args], capture_output=True, timeout=10)
            return r.stdout.decode("utf-8", "replace").strip() if r.returncode == 0 else ""
        except Exception:
            return ""
    head = run("rev-parse", "--short", "HEAD")
    if not head:
        return "git: 저장소 아님"
    branch = run("rev-parse", "--abbrev-ref", "HEAD")
    stat = run("diff", "--stat", "HEAD").splitlines()
    stat_txt = "\n".join(stat[-12:]) if stat else "(커밋 안 된 변경 없음)"
    return f"git: {branch} @ {head}\n{stat_txt}"


# ---------- commands ----------
def cmd_start(a):
    root = os.path.abspath(os.environ.get("CLAUDE_PROJECT_DIR") or os.getcwd())
    p = paths(root)
    if os.path.exists(p["intent"]):
        fail("이미 인계 폴더가 있다. 플랜을 바꾸려면 set-intent, 새로 시작하려면 end 후 start.")
    if not re.match(r"^[A-Z][A-Z0-9_]+-\d+$", a.issue):
        fail(f"Jira 이슈 키 형식이 아님: {a.issue}")
    intent = read_text(a.intent).strip() + "\n"
    errs = validate_intent(intent)
    if errs:
        fail("플랜 형식 오류:\n- " + "\n- ".join(errs))
    steps = parse_steps(intent)
    os.makedirs(p["dir"], exist_ok=True)
    write_text(p["intent"], intent)
    h = sha256(intent)
    hf = hash_file_for(root)
    os.makedirs(os.path.dirname(hf), exist_ok=True)
    write_text(hf, h)
    initial = "\n".join([
        "## 단계 상태", *[f"- {s}: 남음" for s in steps], "",
        "## 한 것", "아직 없음", "", "## 남은 것", "전체 단계", "",
        "## 다음 세션 첫 할 일", "S1부터 시작", "",
    ])
    write_text(p["progress"], initial)
    save_meta(root, {"issue": a.issue, "created": now_iso(), "steps": steps,
                     "intent_sha256": h, "jira_pending": False,
                     "last_save": None, "last_writer_session": None})
    exclude = os.path.join(root, ".git", "info", "exclude")
    if os.path.isdir(os.path.dirname(exclude)):
        cur = read_text(exclude) if os.path.exists(exclude) else ""
        if ".handoff/" not in cur:
            with open(exclude, "a", encoding="utf-8") as f:
                f.write("\n.handoff/\n")
    say(f"OK 인계 폴더 생성: {p['dir']}")
    say(f"이슈: {a.issue} / 단계 {len(steps)}개 / 플랜 sha256: {h}")


def cmd_set_intent(a):
    root = find_root() or fail("인계 폴더가 없다. 먼저 start.")
    p = paths(root)
    intent = read_text(a.intent).strip() + "\n"
    errs = validate_intent(intent)
    if errs:
        fail("플랜 형식 오류:\n- " + "\n- ".join(errs))
    write_text(p["intent"], intent)
    h = sha256(intent)
    write_text(hash_file_for(root), h)
    meta = load_meta(root)
    meta.update(intent_sha256=h, steps=parse_steps(intent), jira_pending=True)
    save_meta(root, meta)
    say(f"OK 플랜 변경 (sha256 {h}). Jira 이슈 본문도 같은 내용으로 고친 뒤 jira-done.")


def cmd_save(a):
    root = find_root() or fail("인계 폴더가 없다. 먼저 /handoff start.")
    p = paths(root)
    meta = load_meta(root)
    intent = read_text(p["intent"])
    if sha256(intent) != meta.get("intent_sha256"):
        fail("플랜 파일이 확정 이후 바뀌었다(해시 불일치). 사용자 확인 전에는 저장하지 않는다.")
    steps = parse_steps(intent)
    text = read_text(a.progress).strip() + "\n"
    errs, statuses = validate_progress(text, steps)
    if errs:
        fail("인계 형식 오류 (고쳐서 다시 실행):\n- " + "\n- ".join(errs))
    done = sum(1 for s in steps if statuses.get(s) == "완료")
    doing = sum(1 for s in steps if statuses.get(s) == "진행 중")
    session = os.environ.get("CLAUDE_CODE_SESSION_ID") or "unknown"
    auto = "\n".join([
        "## 자동 기록",
        f"- 시각: {now_iso()}",
        f"- 진행률: 완료 {done}/{len(steps)}단계, 진행 중 {doing}",
        f"- 세션: {session}",
        "```", git_facts(root), "```", "",
    ])
    full = text + "\n" + auto
    write_text(p["progress"], full)
    meta.update(last_save=now_iso(), last_writer_session=session, jira_pending=True)
    save_meta(root, meta)
    say(f"OK 인계 저장: {p['progress']}")
    say(f"JIRA_ISSUE={meta['issue']}  (아래 내용을 Jira 댓글로 올린 뒤 jira-done 실행)")
    say("-----")
    say(full)


def cmd_jira_done(a):
    root = find_root() or fail("인계 폴더가 없다.")
    meta = load_meta(root)
    meta["jira_pending"] = False
    save_meta(root, meta)
    say("OK Jira 기록 완료 표시")


def cmd_end(a):
    root = find_root() or fail("인계 폴더가 없다.")
    meta = load_meta(root)
    shutil.rmtree(paths(root)["dir"])
    hf = hash_file_for(root)
    if os.path.exists(hf):
        os.remove(hf)
    say(f"OK 인계 종료: {meta.get('issue')} 폴더 삭제")


def cmd_status(a):
    root = find_root()
    if not root:
        say("인계 폴더 없음")
        return
    meta = load_meta(root)
    p = paths(root)
    ok = sha256(read_text(p["intent"])) == meta.get("intent_sha256")
    say(f"이슈 {meta['issue']} / 단계 {len(meta.get('steps', []))}개 / 마지막 인계 {meta.get('last_save') or '없음'}"
        f" / Jira 미기록 {'있음' if meta.get('jira_pending') else '없음'} / 플랜 해시 {'정상' if ok else '불일치'}")


# ---------- hooks ----------

# ---------- snapshot: user instructions verbatim (survives compaction and new sessions) ----------
# HANDOFF_SNAP_DIR: 시험용(실제 스냅숏 폴더를 건드리지 않으려고). 평소에는 비어 있다.
SNAP_DIR = os.environ.get("HANDOFF_SNAP_DIR") or os.path.join(os.path.expanduser("~"), ".claude", "handoff", "snapshots")
REAL_SNAP_DIR = SNAP_DIR
# 작업 히스토리(지적·시도 기록)와 백업은 이름에 '규칙'·'지침'이 있어도 규칙이 아니다(런처 Program.cs IsRuleDoc 과 같음, 제미나이 결과 검토 3).
NOT_RULE_RE = re.compile(r"/작업히스토리/|/backup/|\.bak[^/]*$", re.I)
RULE_RE = re.compile(r"(CLAUDE\.md$|/guides/|/rules/|SKILL\.md$|규칙|지침|요령|/memory/[^/]+\.md$)", re.I)
SKIP_USER = ("<", "This session is being continued", "[런처 인계]", "[세션 메시지", "Caveat:", "[Request interrupted",
             "이전 세션에서 넘겨받은 인계 기록입니다", "The user hasn't heard", "[SYSTEM NOTIFICATION")
# 짧은 맞장구·진행 지시는 의도가 아니다. 복구 글의 자리를 차지하지 않게 '최근 지시' 칸에서 뺀다(원문 파일에는 남는다).
ACK_RE = re.compile(r"^(진행(해|하자|하세요|해줘|해 줘)?|계속(해)?|ㅇㅇ|응|네|예|좋아|오케이|ok|okay|go|yes|그래|알겠어|고고|해|해줘)[.!~ ]*$", re.I)


# 런처가 입력 칸에 넣은 글(인계 지시·인계 기록 안내·편지)이 사용자가 쓰던 /goal 뒤에 붙어 함께 저장된 일이 있다(O-12 4절 ⑥, 20단계 ①).
# /goal 원문은 이 표시가 나오는 곳 앞까지만 사용자 말로 본다. 남는 것이 없으면 None.
GOAL_TAIL_MARKS = ("[런처 인계]", "이전 세션에서 넘겨받은 인계 기록입니다", "[세션 메시지", "<<<HANDOFF", "[압축 뒤 복구]")


def clean_goal(g):
    s = str(g or "")
    cut = min([i for i in (s.find(m) for m in GOAL_TAIL_MARKS) if i >= 0] or [len(s)])
    s = s[:cut].strip()
    return s or None


def meaningful(t):
    s = (t or "").strip()
    return len(s) >= 12 and not ACK_RE.match(s)


def _section(text, header):
    i = text.find(header)
    if i < 0:
        return None
    rest = text[i + len(header):]
    m = re.search(r"^## ", rest, re.M)
    return rest[: m.start()] if m else rest


def _snap_origin(snap_path):
    """이전 세션 스냅숏에서 '처음 의도'를 꺼낸다. 없으면 그 세션의 앞쪽 의미 있는 사용자 말."""
    try:
        txt = read_text(snap_path)
    except Exception:
        return []
    out = []
    sec = _section(txt, "## 처음 의도")
    if sec:
        for line in sec.splitlines():
            m = re.match(r"^- \[([^\]]*)\] (.+)$", line.strip())
            if m:
                out.append((m.group(1), m.group(2)))
        if out:
            return out
    sec = _section(txt, "## 사용자 메시지 원문") or ""
    for blk in re.split(r"\n### ", sec)[1:]:
        ts, _, body = blk.partition("\n")
        body = body.strip()
        if body and not body.startswith(SKIP_USER) and meaningful(body):
            out.append((ts.strip(), body.replace("\n", " / ")))
        if len(out) >= 4:
            break
    return out


def _transcript_by_id(sid):
    root = os.path.join(os.path.expanduser("~"), ".claude", "projects")
    try:
        for d in os.listdir(root):
            p = os.path.join(root, d, sid + ".jsonl")
            if os.path.isfile(p):
                return p
    except Exception:
        pass
    return None


def chain_origin(users, depth=0, refs=None):
    """인계 체인 맨 앞의 사용자 의도. 첫 메시지가 런처 인계 기록을 가리키면 그 기록이 가리키는 이전 스냅숏에서 이어받는다."""
    prev = []
    texts = list(refs or []) + [t for _, t in users[:3]]
    for t in texts:
        for hm in re.findall(r"[A-Za-z]:[\\/][^\s'\"]*?handoff[\\/][^\s'\"]+?\.md", t):
            try:
                ht = read_text(hm)
            except Exception:
                continue
            for sp in re.findall(r"[A-Za-z]:[\\/][^\s`'\"]*?snapshots[\\/][^\s`'\"]+?\.md", ht):
                prev.append(sp)
            m = re.search(r"^- 이전 세션: ([0-9a-f-]{36})", ht, re.M)
            if m:
                prev.append(os.path.join(REAL_SNAP_DIR, m.group(1) + ".md"))
                prev.append("sid:" + m.group(1))
    return _origin_from(prev, depth)


def _origin_from(prev, depth=0):
    """이전 세션 후보(스냅숏 경로 또는 'sid:<세션>')에서 처음 의도를 꺼낸다. 스냅숏이 없으면 대화 기록에서 뽑고 그 세션의 인계 사슬을 한 단계 더 올라간다."""
    for sp in dict.fromkeys(prev):
        if sp.startswith("sid:"):
            # 스냅숏이 없는 옛 세션: 대화 기록에서 직접 앞쪽 사용자 말을 뽑고, 그 세션도 인계로 시작했으면 한 단계 더 올라간다.
            tp = (_transcript_by_id(sp[4:]) or _prior_transcript(sp[4:])) if depth < 3 else None
            if not tp:
                continue
            saved = (getattr(scan_transcript, "cmds", []), getattr(scan_transcript, "goal", None), getattr(scan_transcript, "refs", []),
                     getattr(scan_transcript, "letters", []), getattr(scan_transcript, "sent", []), getattr(scan_transcript, "offer", None))
            try:
                pu, _, _ = scan_transcript(tp)
                prefs, poffer, pgoal = scan_transcript.refs, scan_transcript.offer, scan_transcript.goal
            finally:
                (scan_transcript.cmds, scan_transcript.goal, scan_transcript.refs, scan_transcript.letters, scan_transcript.sent,
                 scan_transcript.offer) = saved
            o = chain_origin(pu, depth + 1, prefs)
            # 그 세션도 손으로 연 세션이고 첫 말이 '이어서' 류였으면, 그 세션이 받은 앞 작업에서 한 단계 더 올라간다(손으로 연 세션이 두 번 이어진 경우).
            if not o and poffer and pu and is_continue(pu[0][1]):
                o = _origin_from(poffer, depth + 1)
            if not o:
                o = [(ts, t.replace("\n", " / ")) for ts, t in pu if meaningful(t)][:4] or ([("/goal", pgoal.replace("\n", " / "))] if pgoal else [])
        else:
            o = _snap_origin(sp)
        if o:
            return o
    return []


def _local_ts(ts):
    try:
        return dt.datetime.fromisoformat(str(ts).replace("Z", "+00:00")).astimezone().strftime("%Y-%m-%d %H:%M")
    except Exception:
        return (ts or "")[:16].replace("T", " ")


def _user_text(o):
    m = o.get("message") or {}
    c = m.get("content")
    if isinstance(c, str):
        return c
    if isinstance(c, list):
        if any(isinstance(x, dict) and x.get("type") == "tool_result" for x in c):
            return None
        return "\n".join(x.get("text", "") for x in c if isinstance(x, dict) and x.get("type") == "text")
    return None


SHELL_MD_RE = re.compile(r"(?<![\w/\\.~$:-])((?:[A-Za-z]:[\\/]|/[a-zA-Z]/|\.{1,2}[\\/])?[^\s\"'`<>|;()$,=:\[\]{}]{1,240}?\.md)(?![\w.-])")


def _shell_rule_paths(cmd, cwd):
    """셸·REPL 명령 글에서 읽은 규칙·지침 파일을 찾는다(cat guides/요령.md, guides/*.md 처럼 파일 도구를 안 거친 읽기).
    12-14 실제 런처 시험: 지침을 셸로 읽은 세션은 '규칙·지침 파일: 없음'으로 적혔다. 실제로 있는 파일만 넣는다."""
    out = []
    if not cmd or "lmsg.js" in cmd:  # 편지 글 속 경로는 읽은 파일이 아니다
        return out
    base = (cwd or "").replace("\\", "/").rstrip("/")
    for m in SHELL_MD_RE.finditer(cmd[:20000]):
        p = m.group(1).replace("\\", "/")
        if re.match(r"^/[a-zA-Z]/", p):
            p = p[1].upper() + ":" + p[2:]
        if not re.match(r"^[A-Za-z]:/", p):
            if not base:
                continue
            p = base + "/" + p
        try:
            cands = sorted(glob.glob(p))[:10] if ("*" in p or "?" in p) else [p]
        except Exception:
            cands = []
        for c in cands:
            c = os.path.normpath(c).replace("\\", "/")
            if RULE_RE.search(c) and not NOT_RULE_RE.search(c) and os.path.isfile(c) and c not in out:
                out.append(c)
        if len(out) >= 20:
            break
    return out


def scan_transcript(path):
    """Return (user_msgs[(time, text)], rule_files[list], skills[list]) from a transcript."""
    users, rules, skills = [], {}, {}
    scan_transcript.cmds, scan_transcript.goal, scan_transcript.refs = [], None, []
    # 받은 편지([세션 메시지 …])와 이 세션이 lmsg 로 보낸 편지. 사용자 말이 아니라 따로 둔다(20단계 ②, O-02 4번).
    scan_transcript.letters, scan_transcript.sent = [], []
    scan_transcript.offer_used = False  # 이 세션이 그 앞 플랜 파일을 도구로 열었는지(이어 갔다는 증거, S-2)
    scan_transcript.offer = None  # 세션 시작 때 받은 '[이어 갈 수 있는 앞 작업]'(손으로 연 새 세션, S1)
    seen_q = {}  # 작업 중 입력(queued_command)으로 모은 말 → 아직 같은 user 줄과 짝짓지 않은 수
    if not path or not os.path.exists(path):
        return users, [], []
    with open(path, "rb") as f:
        for raw in f:
            try:
                line = raw.decode("utf-8", "replace")
            except Exception:
                continue
            if '"goal_status"' in line:
                try:
                    a = json.loads(line).get("attachment") or {}
                    scan_transcript.goal = None if a.get("met") else clean_goal(a.get("condition"))
                except Exception:
                    pass
                continue
            if scan_transcript.offer is None and OFFER_MARK in line and '"hook_additional_context"' in line:
                try:
                    a = json.loads(line).get("attachment") or {}
                    body = "\n".join(a.get("content") or []) if isinstance(a.get("content"), list) else str(a.get("content") or "")
                    om = re.search(r"앞 세션: ([\w-]{6,80})", body)
                    if om:
                        sm = re.search(r"앞 원문 파일: (\S+\.md)", body)
                        scan_transcript.offer = ([sm.group(1)] if sm else []) + ["sid:" + om.group(1)]
                except Exception:
                    pass
                continue
            if '"queued_command"' in line:
                # 작업 중에 들어온 입력(사용자가 친 말·편지)은 user 줄 없이 attachment 로만 남을 수 있다(O-02 2번). queue-operation 줄은 같은 내용이라 보지 않는다.
                try:
                    o = json.loads(line)
                except Exception:
                    o = None
                a = (o or {}).get("attachment") if isinstance(o, dict) else None
                if isinstance(a, dict) and a.get("type") == "queued_command" and not o.get("isSidechain"):
                    p = a.get("prompt")
                    if isinstance(p, list):
                        p = "\n".join(x.get("text", "") for x in p if isinstance(x, dict))
                    t = str(p or "").strip()
                    if t.startswith("[세션 메시지"):
                        last = scan_transcript.letters[-1][1] if scan_transcript.letters else None
                    else:
                        last = users[-1][1] if users else None
                    if t and t != last:  # 바로 앞에 같은 말이 user 줄로 이미 들어왔으면 두 번 넣지 않는다
                        seen_q[t[:300]] = seen_q.get(t[:300], 0) + 1
                        ts = _local_ts(o.get("timestamp"))
                        if t.startswith("[세션 메시지"):
                            scan_transcript.letters.append((ts, t))
                        elif not t.startswith(SKIP_USER):
                            users.append((ts, t))
                continue
            if '"type":"user"' not in line and '"tool_use"' not in line:
                continue
            try:
                o = json.loads(line)
            except Exception:
                continue
            if o.get("isSidechain"):
                continue
            if o.get("type") == "user" and not o.get("isMeta") and not o.get("isCompactSummary"):
                t = _user_text(o)
                if t:
                    t = t.strip()
                    if t.startswith("이전 세션에서 넘겨받은 인계 기록입니다") and len(scan_transcript.refs) < 3:
                        scan_transcript.refs.append(t[:600])
                    # 작업 중 입력으로 이미 모은 말과 같은 user 줄은 한 번만 짝지어 뺀다. 사용자가 같은 말을 다시 한 것은 그대로 남긴다(반복 = 중요).
                    dup = bool(t) and seen_q.get(t[:300], 0) > 0
                    if dup:
                        seen_q[t[:300]] -= 1
                    if t and not dup and t.startswith("[세션 메시지"):
                        scan_transcript.letters.append((_local_ts(o.get("timestamp")), t))
                    elif t and not dup and not t.startswith(SKIP_USER):
                        users.append((_local_ts(o.get("timestamp")), t))
                    cm = re.search(r"<command-name>/?(goal|effort|model|loop|plan|fast|advisor)</command-name>", t or "")
                    if cm:
                        ca = re.search(r"<command-args>([^<]*)</command-args>", t)
                        arg = (ca.group(1).strip() if ca else "")
                        if cm.group(1) == "goal":
                            arg = clean_goal(arg) or ""
                        scan_transcript.cmds.append((_local_ts(o.get("timestamp")), "/" + cm.group(1) + (" " + arg if arg else "")))
                        if cm.group(1) == "goal" and re.match(r"^(clear|off|stop)$", arg, re.I):
                            scan_transcript.goal = None
                    sm = re.search(r"<command-name>/?([^<\r\n]{1,100})</command-name>", t or "")
                    if sm and "<skill-format>true</skill-format>" in (t or ""):
                        skills[sm.group(1).strip()] = "사용자가 /" + sm.group(1).strip() + " 로 부름"
            if o.get("type") == "assistant":
                for c in (o.get("message") or {}).get("content") or []:
                    if not isinstance(c, dict) or c.get("type") != "tool_use":
                        continue
                    inp = c.get("input") or {}
                    if scan_transcript.offer and not scan_transcript.offer_used:
                        _os = scan_transcript.offer[-1][4:]
                        if _os and ("plans/" + _os + ".md") in json.dumps(inp, ensure_ascii=False).replace("\\\\", "/").replace("\\", "/"):
                            scan_transcript.offer_used = True
                    cmd_txt = str(inp.get("command") or inp.get("code") or "") if c.get("name") in ("Bash", "PowerShell", "REPL") else ""
                    if "lmsg.js" in cmd_txt and re.search(r"lmsg\.js[\"']?\s+(send|ask|reply|open)\b", cmd_txt):
                        for mm in re.finditer(r"lmsg\.js[\"']?\s+((?:send|ask|reply|open)\b[^\n]{0,1200})", cmd_txt):
                            scan_transcript.sent.append((_local_ts(o.get("timestamp")), mm.group(1).strip()))
                    if cmd_txt:
                        for _rp in _shell_rule_paths(cmd_txt, o.get("cwd")):
                            rules.setdefault(_rp, "읽음")
                    if c.get("name") == "Skill" and inp.get("skill"):
                        skills[str(inp["skill"]).strip()] = "Skill 도구로 불렀음"
                    fp = str(inp.get("file_path") or "").replace("\\", "/")
                    if fp and RULE_RE.search(fp) and not NOT_RULE_RE.search(str(fp).replace("\\", "/")):
                        rules[fp] = "고침" if c.get("name") in ("Write", "Edit", "MultiEdit") else rules.get(fp, "읽음")
                        km = re.search(r"/skills/([^/]+)/SKILL\.md$", fp, re.I)
                        if km:
                            skills.setdefault(km.group(1), "SKILL.md를 직접 읽음: " + fp)
    return users, list(rules.items()), list(skills.items())


def write_snapshot(transcript, sid, cwd, reason):
    users, rules, skills = scan_transcript(transcript)
    offer_used = getattr(scan_transcript, "offer_used", False)
    if not users and not rules and not skills and not getattr(scan_transcript, "letters", []) and not getattr(scan_transcript, "sent", []):
        return None
    os.makedirs(SNAP_DIR, exist_ok=True)
    sid = re.sub(r"[^A-Za-z0-9_-]", "", str(sid or "unknown"))[:80]
    path = os.path.join(SNAP_DIR, sid + ".md").replace("\\", "/")
    origin = chain_origin(users, 0, getattr(scan_transcript, "refs", []))
    # 옛 스냅숏에 이미 오염된 /goal 원문이 처음 의도로 남아 있으면 꼬리를 잘라 이어받는다(20단계 ①).
    origin = [(ts, (clean_goal(t) or "") if ts == "/goal" or "[런처 인계] 이 세션을 닫고" in t else t) for ts, t in origin]
    origin = [(ts, t) for ts, t in origin if t]
    own = [(ts, t.replace("\n", " / ")) for ts, t in users if meaningful(t)][:4]
    # 인계 버튼 없이 손으로 연 새 세션(S1): 세션 시작 때 '이어 갈 수 있는 앞 작업'을 받았고, 사용자 첫 말이 그 일을 이어 가라는 말이면
    # 앞 세션의 처음 의도를 이어받는다. 새 일을 시킨 세션은 첫 말이 '이어서·계속' 류가 아니므로 이 세션의 말을 그대로 쓴다.
    offer = getattr(scan_transcript, "offer", None)
    # 이어 갔다는 증거: 앞 플랜 파일을 도구로 열었거나(첫 말이 길어도·둘째 말에 이어 가라고 해도 잡힌다), 첫 말이 짧은 '이어서' 류다(S-2).
    if not origin and offer and users and (offer_used or is_continue(users[0][1])):
        origin = _origin_from(offer, 1)
        origin = [(ts, (clean_goal(t) or "") if ts == "/goal" or "[런처 인계] 이 세션을 닫고" in t else t) for ts, t in origin]
        origin = [(ts, t) for ts, t in origin if t]
    seen_o = set(t[:200] for _, t in origin)
    # 이전 세션에서 이어받은 처음 의도가 있으면 이 세션의 말은 '처음 의도'에 섞지 않는다(최근 지시 칸에 나온다).
    if not origin:
        origin = own[:6]
    # 사용자가 /goal 로만 일을 맡겼으면 그 원문이 처음 의도다.
    goal = getattr(scan_transcript, "goal", None)
    if not origin and goal:
        origin = [("/goal", goal.replace("\n", " / "))]
    out = ["# 사용자 지시 원문 스냅숏", "",
           f"- 세션: {sid}", f"- 폴더: {cwd}", f"- 만든 때: {dt.datetime.now():%Y-%m-%d %H:%M} ({reason})",
           "- 모델 요약을 거치지 않은 원문이다. 요약·인계 기록과 어긋나면 이 원문이 우선한다.", "",
           "## 처음 의도 (인계 체인 맨 앞의 사용자 원문부터. 요약이 이와 다르면 이것을 따른다)", ""]
    out += [f"- [{ts}] {t[:3000]}" for ts, t in origin] or ["- 없음"]
    out += ["", "## 규칙·지침 파일 (다시 읽을 것)", ""]
    def _note(p):
        ok, lab = rule_scope(p, cwd, sid)
        if ok:
            return ""
        if lab == OUTSIDE_LABEL:
            return f" ({lab} — 규칙으로 다시 읽지 않는다. 사용자가 따르라고 한 파일이면 참고로 연다)"
        return f" (적용 범위: {lab} — 이 프로젝트·세션에는 해당 없음, 다시 읽지 않는다)"
    out += [f"- `{p}` — {how}" + _note(p) for p, how in rules] or ["- 없음"]
    out += ["", "## 쓴 스킬 (다시 불러올 것)", ""]
    out += [f"- `{n}` — {how}" for n, how in skills] or ["- 없음"]
    out += ["", "## 사용자가 친 세션 명령 (/goal·/effort 등, 새 세션에는 넘어가지 않으니 다시 켤지 확인)", ""]
    out += [f"- [{ts}] `{c[:600]}`" for ts, c in scan_transcript.cmds] or ["- 없음"]
    out += ["", "## 켜져 있는 목표 (/goal)", "", scan_transcript.goal or "없음"]
    # 편지 절은 '사용자 메시지 원문' 앞에 둔다. 런처(Program.cs VerbatimSection)가 '\n### ' 로 원문 블록을 나누므로 여기서는 ### 를 쓰지 않는다.
    letters = getattr(scan_transcript, "letters", [])
    out += ["", f"## 받은 편지 원문 (다른 탭·외부 총괄이 보낸 것, 사용자 말 아님 · {len(letters)}개 중 최근 8개, 오래된 것부터)", ""]
    out += [f"- [{ts}] " + (t[:2500] + " …(잘림)" if len(t) > 2500 else t).replace("\n", " / ") for ts, t in letters[-8:]] or ["- 없음"]
    sent = getattr(scan_transcript, "sent", [])
    out += ["", f"## 보낸 편지 (이 세션이 lmsg 로 보낸 명령, {len(sent)}개 중 최근 8개)", ""]
    out += [f"- [{ts}] " + (t[:1200]).replace("\n", " / ") for ts, t in sent[-8:]] or ["- 없음"]
    out += ["", f"## 사용자 메시지 원문 ({len(users)}개, 오래된 것부터)", ""]
    for ts, t in users:
        out.append(f"### {ts}")
        out.append(t[:2000] + (" …(잘림)" if len(t) > 2000 else ""))
        out.append("")
    # 이전 세션 원문으로 잇기: 첫 메시지가 런처 인계 기록을 가리키면 그 기록에 적힌 이전 원문 파일을 함께 적는다.
    prev = []
    for t in list(getattr(scan_transcript, "refs", [])) + [x for _, x in users[:3]]:
        for hm in re.findall(r"[A-Za-z]:[\\/][^\s'\"]*?handoff[\\/][^\s'\"]+?\.md", t):
            try:
                prev += re.findall(r"snapshots/[^\s`]+?\.md", read_text(hm))
                prev.append(hm.replace("\\", "/"))
            except Exception:
                pass
    if prev:
        out[6:6] = ["- 이전 세션 기록(사용자 지시 원문이 더 있음, 먼저 읽을 것): " + ", ".join(dict.fromkeys(
            p if ":" in p else os.path.join(os.path.expanduser("~"), ".claude", "handoff", p).replace("\\", "/") for p in prev))]
    write_text(path, "\n".join(out))
    return path, users, rules, skills, origin


OUTSIDE_LABEL = "범위 표시 없음(프로젝트·설정 폴더 밖)"
SCOPE_RE = re.compile(r"^\s*(?:[-*>]\s*)?\**적용\s*범위\**\s*[:：]\s*\**\s*(.+)")


def _mangle(p):
    return re.sub(r"[^A-Za-z0-9]", "-", os.path.abspath(p))


def rule_scope(path, cwd=None, sid=None):
    """규칙 파일의 적용 범위를 보고 지금 프로젝트·세션에 들어갈지 정한다. (넣을지, 범위 이름)
    파일 맨 위 15줄 안의 '적용 범위: 전역 | 프로젝트 <폴더 이름>, … | 세션 <세션 id> | 기록' 줄을 따른다.
    표시가 없으면 자리로 정한다: 프로젝트 메모리 폴더·프로젝트 폴더 안 파일은 그 프로젝트, 설정 폴더(~/.claude 등) 안은 전역,
    그 밖(표시 없는 바깥 파일)은 규칙으로 올리지 않는다(OUTSIDE_LABEL, 참고만). cwd 를 모르면 예전대로 전역.
    범위가 다른 규칙은 충돌이 아니라 이 세션에 해당하지 않는 것이다."""
    p = str(path or "")
    try:
        if p and cwd and not os.path.isabs(p):
            p = os.path.join(cwd, p)  # 상대 경로는 훅 프로세스 폴더가 아니라 세션 폴더 기준
        p = os.path.abspath(p) if p else p
    except Exception:
        pass
    p = p.replace("\\", "/")
    bases = project_bases(cwd) if cwd else []
    names = set(os.path.basename(b.rstrip("\\/")).lower() for b in bases)
    try:
        with open(p, encoding="utf-8", errors="replace") as f:
            head = [next(f, "") for _ in range(15)]
    except Exception:
        head = []
    for line in head:
        m = SCOPE_RE.search(line)
        if not m:
            continue
        v = m.group(1).strip().rstrip("*").strip()
        if v.startswith("전역"):
            return True, "전역"
        if v.startswith("기록"):
            return False, "기록(찾아볼 때만)"
        if v.startswith("세션"):
            ok = bool(sid) and str(sid) in v
            return ok, "세션 예외"
        if v.startswith("프로젝트"):
            body = re.split(r"\s\(|\s—", v[len("프로젝트"):], 1)[0]  # 폴더 이름 뒤 ' (설명)'·' — 설명'은 뺀다(폴더 이름 속 괄호는 앞에 빈칸이 없다)
            want = [w.strip().lower() for w in re.split(r"[,、]", body) if w.strip()]
            if not cwd:
                return True, "프로젝트 " + ", ".join(want)
            return any(w in names for w in want), "프로젝트 " + ", ".join(want)
    m = re.search(r"/projects/([^/]+)/memory/", p)
    if m and cwd:
        return any(_mangle(b).lower() == m.group(1).lower() for b in bases), "프로젝트 메모리"
    m = re.match(r"^[A-Za-z]:/Users/[^/]+/Desktop/Claude/([^/]+)/", p, re.I) or re.match(r"^[A-Za-z]:/내 드라이브/AI작업/Claude/([^/]+)/", p, re.I)
    if m and cwd:
        return m.group(1).lower() in names, "프로젝트 " + m.group(1)
    # 표시가 없는 파일: 설정 폴더(~/.claude, 계정 폴더, CLAUDE_CONFIG_DIR) 안이면 전역, 지금 프로젝트 폴더 안이면 그 프로젝트.
    # 그 밖(다른 곳에서 읽기만 한 문서)은 예전에는 '전역'으로 들어갔다(O-07 241줄). 이제 규칙으로 올리지 않는다(20단계 ⑦).
    if not cwd:
        return True, "전역"
    low = p.lower()
    homes = [os.path.join(os.path.expanduser("~"), ".claude"), os.path.join(os.path.expanduser("~"), ".claude-accounts"), os.environ.get("CLAUDE_CONFIG_DIR") or ""]
    if any(hh and (low + "/").startswith(hh.replace("\\", "/").rstrip("/").lower() + "/") for hh in homes):
        return True, "전역"
    for b in bases:
        bb = b.replace("\\", "/").rstrip("/").lower() + "/"
        if low.startswith(bb):
            return True, "프로젝트 " + os.path.basename(b.rstrip("\\/"))
    return False, OUTSIDE_LABEL


def _rank_rules(rules, cwd=None, sid=None):
    """고친 규칙 먼저. 읽기만 한 메모리 낱장·SKILL.md는 복구 글에서 뺀다(원문 파일에는 남는다)."""
    # 다른 프로젝트·다른 세션의 규칙, 기록 파일은 다시 읽게 하지 않는다(유튜브 규칙이 블로그로 새는 길을 막는다).
    rules = [(p, h) for p, h in rules if rule_scope(p, cwd, sid)[0] and not NOT_RULE_RE.search(str(p).replace("\\", "/"))]
    keep = [(p, h) for p, h in rules if h == "고침"]
    keep += [(p, h) for p, h in rules if h != "고침" and not re.search(r"/memory/[^/]+\.md$|SKILL\.md$", p, re.I)]
    return keep[:12]


def _skill_path(n, how, cwd):
    """스킬의 실제 SKILL.md. 프로젝트 폴더로 옮긴 스킬(<프로젝트>/.claude/skills/<이름>)도 찾아 그 범위로 거른다."""
    m = re.search(r"직접 읽음: (.+)$", str(how or ""))
    if m and os.path.isfile(m.group(1).strip()):
        return m.group(1).strip()
    for b in (project_bases(cwd) if cwd else []):
        cur = os.path.abspath(b)
        while True:
            p = os.path.join(cur, ".claude", "skills", n, "SKILL.md")
            if os.path.isfile(p):
                return p
            nb = os.path.dirname(cur)
            if nb == cur:
                break
            cur = nb
    home = os.path.join(os.path.expanduser("~"), ".claude", "skills", n, "SKILL.md")
    if os.path.isfile(home):
        return home
    try:  # 다른 프로젝트 폴더로 옮겨진 스킬이면 그 자리를 돌려줘 범위 밖으로 걸러지게 한다
        for d in sorted(os.listdir(DESK)):
            p = os.path.join(DESK, d, ".claude", "skills", n, "SKILL.md")
            if os.path.isfile(p):
                return p
    except OSError:
        pass
    return home


def restore_text(snap, budget=12000, cwd=None, sid=None):
    path, users, rules, skills, origin = snap
    goal = getattr(scan_transcript, "goal", None)
    head = ["[압축 뒤 복구] 앞 대화가 요약으로 바뀌었다. 요약은 모델이 쓴 것이라 사용자 원문과 다를 수 있다. 아래가 요약보다 우선한다.",
            "1) '처음 의도'가 이 일의 기준이다. 요약·플랜의 '요구:'가 이와 다르면 처음 의도와 그 뒤 사용자 원문을 따른다.",
            "2) 이미 끝냈거나 사용자가 승인한 일은 다시 하지 않는다. 사용자 승인 없이 '완료'로 적힌 것은 승인 대기로 본다(검수 통과는 승인이 아니다).",
            "3) '규칙·지침 파일'을 Read로 다시 읽고, '쓴 스킬'을 다시 불러온다. 같은 지적이 여러 번 나온 것은 가장 중요하다.",
            "4) 새 세션 첫 지시(인계 기록을 읽고 정리해 보여 주기)는 이미 끝낸 일이다. 상태 정리를 다시 늘어놓지 말고, 압축 직후 들어온 가장 최근 사용자 메시지에 그대로 답한다.",
            f"전체 원문 파일: {path}", "", "## 처음 의도 (사용자 원문, 인계 체인 맨 앞부터)"]
    left_o = min(3600, budget // 2 - 500)
    for ts, t in origin:
        s = f"- [{ts}] " + (t[:1500] + " …" if len(t) > 1500 else t)
        if left_o - len(s) < 0:
            break
        head.append(s); left_o -= len(s)
    if not origin:
        head.append("- 없음")
    # 처음 의도가 곧 /goal 원문이면 두 번 넣지 않는다(L2: fafe42fa 18:24 복구 글에 같은 글이 두 번, 1,000자 넘게 겹침).
    gkey = re.sub(r"\s+", " ", (goal or "").replace(" / ", " "))[:200].strip()
    goal_in_origin = bool(gkey) and any(gkey[:120] in re.sub(r"\s+", " ", t.replace(" / ", " ")) for _, t in origin)
    if goal and goal_in_origin:
        head += ["", "## 켜져 있는 목표 (/goal)", "- 위 처음 의도와 같은 글이다. 이것이 완료 기준이다."]
    elif goal:
        head += ["", "## 켜져 있는 목표 (/goal 원문, 이것이 완료 기준이다)", goal[:min(3000, budget // 5)] + (" …" if len(goal) > min(3000, budget // 5) else "")]
    # 지금 플랜: 끝난 일·남은 일을 단계 상태로 넘긴다(M3). 플랜 파일 경로와 안 끝난 단계 줄만, 끝난 단계는 개수만.
    plan_at = len(head)
    rr = _rank_rules(rules, cwd, sid)
    head += ["", "## 규칙·지침 파일 (고친 것 먼저)"] + ([f"- {p} ({how})" for p, how in rr] or ["- 없음"])
    skills = [(n, how) for n, how in skills if rule_scope(_skill_path(n, how, cwd), cwd, sid)[0]]
    head += ["", "## 쓴 스킬"] + ([f"- {n} ({how})" for n, how in skills if "직접 읽음" not in how][:8] or ["- 없음"])
    hist = history_index(cwd, sid)
    if hist:
        head += ["", "## 작업 히스토리 (경로만, 자동으로 읽지 않음)"] + [f"- {p} — {why}" for p, why in hist]
    # 지금 플랜 절(M3)은 최근 사용자 지시 자리(약 1,800자)를 먼저 남기고 남은 만큼만 쓴다. 모자라면 경로와 개수만.
    pf = plan_file(sid)
    if pf:
        try:
            ptxt = read_text(pf)
            room_p = min(1500, budget - len("\n".join(head)) - 1800)
            dig = plan_digest(ptxt, room_p if room_p >= 500 else 520, pf.replace(chr(92), "/"))
            head[plan_at:plan_at] = ["", "## 지금 플랜 (끝난 일은 다시 하지 않고 남은 단계만 이어 간다)", dig]
        except Exception:
            pass
    head += ["", "## 최근 사용자 지시 원문 (가장 최근 것부터, 짧은 '진행해' 류는 뺌)"]
    text = "\n".join(head)
    left = budget - len(text)
    origin_keys = set(t[:200] for _, t in origin)
    recent = [(ts, t) for ts, t in users if meaningful(t) and t.replace("\n", " / ")[:200] not in origin_keys]
    picked = []
    for ts, t in reversed(recent):
        s = f"- [{ts}] " + (t[:900] + " …" if len(t) > 900 else t).replace("\n", " ")
        if left - len(s) < 0:
            if not picked:  # 가장 최근 지시 하나는 줄여서라도 넣는다
                picked.append(s[:max(300, left)] + " …")
            picked.append(f"- (더 오래된 {len(recent) - len(picked)}개는 원문 파일에 있음)")
            break
        picked.append(s); left -= len(s) + 1
    out = text + "\n" + ("\n".join(picked) if picked else "- 없음")
    # 받은 편지는 사용자 지시를 넣고 남은 자리에만 넣는다(맡은 일이 압축으로 사라지지 않게, 사용자 말과는 따로).
    letters = getattr(scan_transcript, "letters", [])
    room = budget - len(out) - 120
    if letters and room > 300:
        lines = ["", "## 최근 받은 편지 (다른 탭·외부 총괄, 사용자 말 아님 · 맡은 일이면 여기서 다시 확인)"]
        each = max(250, room // min(3, len(letters)) - 30)
        for ts, t in reversed(letters[-3:]):
            s = f"- [{ts}] " + (t[:each] + " …" if len(t) > each else t).replace("\n", " ")
            if room - len(s) < 0:
                break
            lines.append(s); room -= len(s) + 1
        if len(lines) > 2:
            out += "\n" + "\n".join(lines)
    return out


INJECT_LIMIT = 9500  # SessionStart 훅 글 한도(넘으면 Claude Code 가 파일로 뺀다)
LEDGER_NAME = "확정기준.md"
LEDGER_MAX = 6000


DRIVE_PREFIX = re.compile(r"^[A-Za-z]:[\\/]내 드라이브[\\/]AI작업[\\/]Claude[\\/]([^\\/]+)", re.I)
DESK = os.path.join(os.path.expanduser("~"), "Desktop", "Claude")
# G: 경로로 열어도 지침 기준이 C:(바탕화면) 쪽인 프로젝트. 사용자 12-14 20:07 'Marin 지침 C: 가 기준'(Marin 만 정함, 다른 프로젝트는 예전대로 '다르다' 안내만).
DRIVE_C_CANON = ("Marin_life",)


def project_bases(cwd):
    """이 폴더의 프로젝트 후보. 작업본(.claude/worktrees)과 구글 드라이브 연결 폴더(G:\\내 드라이브\\AI작업\\Claude\\이름)는 바탕화면 프로젝트로 맞춘다."""
    d = os.path.abspath(cwd)
    cands = [d]
    m = re.search(r"^(.*?)[\\/]\.claude[\\/]worktrees[\\/]", d)
    if m:
        cands.append(m.group(1))
    m = DRIVE_PREFIX.match(d)
    if m:
        cands.append(os.path.join(DESK, m.group(1)))
    # 정션(예: 바탕화면 ile-house-reel → G: 블로그 영상 폴더)은 실제 위치의 프로젝트도 본다. 사용자 16:20 "장부 2 따로나뉘지말고 블로그 폴더랑 통합해".
    try:
        rp = os.path.realpath(d)
    except OSError:
        rp = d
    if os.path.normcase(rp) != os.path.normcase(d):
        cands.append(rp)
        m = DRIVE_PREFIX.match(rp)
        if m:
            cands.append(os.path.join(DESK, m.group(1)))
    return list(dict.fromkeys(cands))


def find_up(cwd, name):
    for base in project_bases(cwd):
        cur = base
        while True:
            p = os.path.join(cur, name)
            if os.path.isfile(p):
                return p
            nb = os.path.dirname(cur)
            if nb == cur:
                break
            cur = nb
    return None


def _trim_ledger(t, limit):
    """길면 앞에서 자르지 않고, 기다리는 결정·지적·지킬 것을 먼저 남긴다."""
    if len(t) <= limit:
        return t
    parts = re.split(r"(?m)^(?=## )", t)
    head, secs = parts[0], parts[1:]
    # 출발점(읽을 것 지도·승인된 판 = 기준작)이 길이 때문에 먼저 잘리지 않게 기다리는 결정 바로 다음에 둔다.
    # '지킬 것'(반복 금지로 굳은 기준)도 승인된 판과 같은 순위로 둔다(D2: 지적 경위는 작업 히스토리, 굳은 기준은 장부 「지킬 것」).
    order = lambda s: 0 if ("기다리는" in s[:40] or "읽을 것" in s[:40]) else 1 if ("승인된 판" in s[:40] or "지킬" in s[:40]) else 2 if ("지적" in s[:40] or "순서" in s[:40]) else 3
    out, left = [head[:600]], limit - min(len(head), 600)
    for s in sorted(secs, key=order):
        if len(s) <= left:
            out.append(s); left -= len(s)
        elif left > 300:
            out.append(s[:left - 40] + "\n...(잘림)\n"); left = 0
    return "".join(out) + "\n...(길어서 줄임. 전체는 파일을 Read로 볼 것)"


def ledger_text(cwd, limit=None):
    """Project 'confirmed baseline' ledger: approved outputs, why they worked, user corrections. Injected every session start."""
    if not cwd:
        return ""
    p = find_up(cwd, LEDGER_NAME)
    if not p:
        return ""
    t = _trim_ledger(read_text(p).strip(), limit or LEDGER_MAX)
    return (f"[확정 기준 장부] {p.replace(chr(92), '/')} — 이 프로젝트의 사용자 승인·확정 기준·기다리는 결정이다. "
            "이 프로젝트 장부에 적힌 대로 따른다. 기다리는 결정이 있으면 그 결정을 짧게 알리고, 그 결정이 있어야 하는 단계만 멈춘다. "
            "결정과 상관없는 남은 단계는 계속한다(사용자 12-14 20:07 '걸린 단계만 멈춤'). 돈이 드는 일·삭제·발행·커밋은 지금처럼 승인 뒤에만 한다.\n\n" + t)


VIDEO_KIND_RE = re.compile(r"^\s*(?:[-*>]\s*)?\**종류\**\s*[:：]\s*영상\s*제작법")


def video_method_files(cwd):
    """이 프로젝트 폴더의 영상 제작법 파일. 맨 위 15줄에 '종류: 영상 제작법'이 있는 프로젝트 폴더 바로 아래 .md와 .claude/skills/*/SKILL.md만 본다(다른 프로젝트 것은 넣지 않는다)."""
    if not cwd:
        return []
    desk = os.path.normcase(os.path.abspath(DESK))
    seen, out = set(), []
    bases = list(project_bases(cwd))
    try:
        rp = os.path.realpath(cwd)
        if os.path.normcase(rp) != os.path.normcase(os.path.abspath(cwd)):
            bases += project_bases(rp)  # 정션(예: ile-house-reel → 블로그 영상 폴더)은 실제 위치의 프로젝트로 본다
    except OSError:
        pass
    for base in bases:
        cur = os.path.abspath(base)
        dirs = []
        while True:
            parent = os.path.dirname(cur)
            if os.path.normcase(parent) == desk:
                dirs.append(cur)  # 바탕화면 Claude 바로 아래 = 프로젝트 맨 위
                break
            if parent == cur:
                dirs = [os.path.abspath(base)]  # 바탕화면 밖이면 열린 폴더만 본다
                break
            dirs.append(cur)
            cur = parent
        for d in dirs:
            cands = []
            try:
                cands += [os.path.join(d, f) for f in sorted(os.listdir(d)) if f.lower().endswith(".md")]
            except OSError:
                pass
            skd = os.path.join(d, ".claude", "skills")
            if os.path.isdir(skd):
                for n in sorted(os.listdir(skd)):
                    p = os.path.join(skd, n, "SKILL.md")
                    if os.path.isfile(p):
                        cands.append(p)
            for p in cands:
                k = os.path.normcase(os.path.abspath(p))
                if k in seen:
                    continue
                seen.add(k)
                try:
                    with open(p, encoding="utf-8", errors="replace") as f:
                        head = [next(f, "") for _ in range(15)]
                except Exception:
                    continue
                if any(VIDEO_KIND_RE.search(x) for x in head):
                    out.append(p.replace(chr(92), "/"))
    return out


def video_method_text(cwd):
    files = video_method_files(cwd)
    if not files:
        return ""
    return ("[이 프로젝트 영상 제작법] 이 프로젝트에서 영상 기획·그림·생성·편집을 할 때는 시작 전에 아래 파일을 반드시 끝까지 Read로 읽고 따른다. "
            "다른 프로젝트의 제작법은 쓰지 않는다. 잘된 결과에 대한 사용자 피드백으로 이 파일들만 고친다"
            "(사용자 12-14 11:44 \"이 영상제작법을 프로젝트마다 별도로 관리해서 영상작업할 땐 이 지침을 필수적으로 읽게 해야지\").\n"
            + "\n".join("- " + p for p in files))


def _is_desk_project(cwd, name):
    """cwd 가 바탕화면 쪽 그 프로젝트 폴더(또는 그 안)이면 Claude Code 가 CLAUDE.md·메모리를 이미 읽는다 → 다시 넣지 않는다."""
    a = os.path.normcase(os.path.abspath(cwd)).rstrip("\\/")
    d = os.path.normcase(os.path.abspath(os.path.join(DESK, name))).rstrip("\\/")
    return a == d or a.startswith(d + os.sep)


def drive_claude_md_text(cwd):
    """구글 드라이브 경로(G:/내 드라이브/AI작업/Claude/<이름>)로 연 세션: 그 G: 프로젝트 폴더에 CLAUDE.md 가 없으면
    Claude Code 가 바탕화면 쪽 CLAUDE.md 를 읽지 못한다(O-07 106·233줄, 블로그). 그때만 바탕화면 쪽 본문을 넣는다.
    G: 쪽에도 CLAUDE.md 가 있으면(Marin_life) Claude Code 가 그 파일을 이미 읽으므로 넣지 않고, 내용이 다르다는 것만 알린다."""
    if not cwd:
        return ""
    m = DRIVE_PREFIX.match(os.path.abspath(cwd)) or DRIVE_PREFIX.match(os.path.realpath(cwd))  # 정션(ile-house-reel)으로 열어도 같다(M-4)
    if not m or _is_desk_project(cwd, m.group(1)):
        return ""
    groot = m.group(0)
    desk_md = os.path.join(DESK, m.group(1), "CLAUDE.md")
    if not os.path.isfile(desk_md):
        return ""
    g_md = os.path.join(groot, "CLAUDE.md")
    try:
        same = os.path.isfile(g_md) and os.path.samefile(g_md, desk_md)
    except OSError:
        same = False
    if same:
        return ""
    if os.path.isfile(g_md):
        try:
            differ = read_text(g_md).strip() != read_text(desk_md).strip()
        except Exception:
            differ = False
        if not differ:
            return ""
        if m.group(1) in DRIVE_C_CANON:
            # 사용자 12-14 20:07 'Marin 지침은 C: 가 기준': G: 파일은 Claude Code 가 이미 넣지만 기준은 C: 쪽이다. C: 본문을 넣는다(G: 파일은 고치지 않는다).
            lines = read_text(desk_md).splitlines()
            body = "\n".join(lines[:200]) + ("\n...(200줄 넘음, 나머지는 파일을 Read로 볼 것)" if len(lines) > 200 else "")
            return (f"[프로젝트 CLAUDE.md] 이 세션은 G: 경로로 열려 {g_md.replace(chr(92), '/')} 가 들어왔지만 이 프로젝트 지침의 기준은 C: 쪽이다(사용자 12-14 20:07 'C: 가 기준'). "
                    f"두 파일이 어긋나면 C: 쪽을 따른다. 아래는 {desk_md.replace(chr(92), '/')} 본문이다.\n\n" + body)
        return (f"[프로젝트 CLAUDE.md] 이 세션은 G: 경로로 열려 {g_md.replace(chr(92), '/')} 가 들어왔다. "
                f"바탕화면 쪽 {desk_md.replace(chr(92), '/')} 은 내용이 다르다(두 파일 중 어느 쪽이 기준인지는 사용자 확인 대기). 필요하면 Read로 본다.")
    lines = read_text(desk_md).splitlines()
    body = "\n".join(lines[:200]) + ("\n...(200줄 넘음, 나머지는 파일을 Read로 볼 것)" if len(lines) > 200 else "")
    return (f"[프로젝트 CLAUDE.md] 이 세션은 G: 경로로 열려 '{m.group(1)}' 프로젝트 CLAUDE.md 가 자동으로 안 들어온다. "
            f"아래는 {desk_md.replace(chr(92), '/')} 본문이다.\n\n" + body)


HISTORY_INDEX = os.path.join("작업히스토리", "목록.md")


PLAN_HIST_RE = re.compile(r"^\s*(?:[-*]\s*)?작업\s*히스토리\s*[:：]\s*(.+?)\s*$", re.M)


def plan_history(sid):
    """런처 플랜 파일(plans/<세션>.md)의 '작업 히스토리: <경로>' 줄이 가리키는 건 파일(guides/작업-히스토리.md 4절). 없으면 None."""
    d = os.environ.get("CLAUDE_LAUNCHER_DIR")
    if not d or not sid:
        return None
    pf = os.path.join(d, "plans", re.sub(r"[^\w-]", "", str(sid)) + ".md")
    try:
        m = PLAN_HIST_RE.search(read_text(pf))
    except Exception:
        return None
    if not m:
        return None
    v = m.group(1).strip()
    q = re.search(r"`([^`]+)`", v)  # 백틱 안이 있으면 그것을 경로로 쓴다(뒤에 '(진행)' 같은 말이 붙어도)
    p = (q.group(1) if q else v).strip().strip("'\"").strip()
    # 경로처럼 보일 때만(폴더 구분자나 .md). 공백·괄호가 든 폴더 이름도 있으니 백틱이 없으면 줄 끝까지 쓴다.
    if not p or not (("/" in p) or ("\\" in p) or p.lower().endswith(".md")):
        return None
    return p.replace(chr(92), "/")


def history_index(cwd, sid=None):
    """이어 하는 작업 건 파일(플랜 '작업 히스토리:' 줄) 또는 이 프로젝트 작업 히스토리 목록 경로. 본문은 넣지 않는다(O-10 1-1, 20단계 ⑧)."""
    # 플랜 줄이 있으면 그 건 파일만, 없으면 목록(guides/작업-히스토리.md 4절, Program.cs FixedTop 과 같음).
    hp = plan_history(sid)
    if hp:
        return [(hp, "이어 하는 작업 건 파일(플랜 '작업 히스토리:' 줄)" + ("" if os.path.isfile(hp) else " — 파일이 아직 없음"))]
    p = find_up(cwd, HISTORY_INDEX) if cwd else None
    if p:
        return [(p.replace(chr(92), "/"), "목록 — 이어 하는 작업의 지적·시도 기록이 필요할 때 여기서 그 건 파일만 찾아 읽는다")]
    return []


# ---------- 플랜 단계 상태 (Program.cs NormState 와 같은 판정, M2) ----------
# 플랜 단계 머리표는 [완료]/[진행]/[대기] 말고도 [검수만 통과], [사용자 확인 대기], [검수만 통과·사용자 미승인], [사용자 승인] 등이 쓰인다.
# '끝냈지만 사용자 승인 전'(승인전)은 다시 하지 않되 승인은 기다리는 단계다. 모르는 머리표는 예전처럼 대기로 본다.
STEP_RE = re.compile(r"^(\s*)(?:[-*]\s*)?(\d+(?:\.\d+)*)\.?\s*(?:\[([^\]\n]{1,40})\]|\((완료|진행|대기|진행 중|끝|승인 전)\))?\s*(.+)$")
NEED_RE = re.compile(r"^\s*(?:[-*]\s*)?(?:요구|사용자 요구|핵심 플랜)\s*[:：]\s*(.+)$")


STATE_WAITOK_RE = re.compile(r"^(검수만|검수\s*통과|사용자\s*확인\s*대기|확인\s*대기|승인\s*전|승인\s*대기|사용자\s*미승인|미승인|사용자\s*승인\s*(필요|대기|전|요청))")
STATE_NOTOK_RE = re.compile(r"미승인|승인\s*(전|대기|필요|요청)|확인\s*대기|검수만|검수\s*통과")


def step_state(tag):
    """머리표 맨 앞 낱말로만 가른다(가운데 낱말로 가르면 '[사용자 승인 필요]'가 완료로, '[제미나이 검수]'가 승인 전으로 잘못 간다)."""
    t = (tag or "").strip()
    if not t:
        return None
    if STATE_WAITOK_RE.match(t) or (re.match(r"^(완료|끝)", t) and STATE_NOTOK_RE.search(t)):
        return "승인전"
    if re.match(r"^(완료|끝)", t) or re.match(r"^사용자\s*승인(?!\s*(필요|대기|전|요청))", t) or t.startswith("승인됨"):
        return "완료"
    if t.startswith("진행"):
        return "진행"
    if re.match(r"^(대기|보류|확인\s*안\s*됨)", t):
        return "대기"
    return None


def plan_parts(text):
    """플랜 글 → (요구 줄과 그 아래 세부 요구 줄 목록, [(상태, 원래 줄)]). Program.cs ParsePlan 과 같은 규칙."""
    need, steps, in_need = [], [], False
    plan_parts.indents = []
    plan_parts.extras = {}  # 단계 번호가 없는 딸린 줄(★·①~⑥·불릿): 단계 순번 → 줄들. 진행 단계 것만 요약에 쓴다(M-1)
    for raw in (text or "").replace("\r", "").split("\n"):
        line = raw.rstrip()
        if not line.strip():
            continue
        if PLAN_HIST_RE.match(line) and plan_history_value(line):
            continue
        if not need and NEED_RE.match(line):
            need.append(line.strip()); in_need = True
            continue
        if in_need and re.match(r"^\s*[-*•]\s+\S", line):
            need.append(line.rstrip())
            continue
        in_need = False
        m = STEP_RE.match(line)
        if not m:
            if steps:
                # 딸린 줄은 자기보다 덜 들여 쓴 가장 가까운 앞 단계에 붙인다(같은 깊이의 하위 단계가 사이에 끼어도 윗단계에 붙게).
                ind = len(line) - len(line.lstrip())
                j = next((k for k in range(len(steps) - 1, -1, -1) if plan_parts.indents[k] < ind), len(steps) - 1)
                plan_parts.extras.setdefault(j, []).append(line.strip())
            continue
        tag = m.group(3) if m.group(3) is not None else m.group(4)
        st = step_state(tag) or "대기"
        steps.append((st, line.strip())); plan_parts.indents.append(len(m.group(1)))
    return need, steps


def plan_digest(text, limit=1400, path=None):
    """압축 복구·세션 시작 글에 넣을 플랜 요약: 요구 → 진행 → 대기 → (승인 전·완료는 개수만). 넘치면 '외 N개'."""
    need, steps = plan_parts(text)
    out, left = [], limit
    if path:
        s = f"- 플랜 파일: {path} — 먼저 Read로 읽고 Edit로 이어 쓴다(Write로 통째로 다시 쓰지 않는다)"
        out.append(s); left -= len(s)
    # 자리가 좁으면(압축 복구 글이 꽉 찬 때) 요구 줄은 빼고 안 끝난 단계부터 넣는다(요구는 플랜 파일·처음 의도에 있다).
    if need and limit >= 700:
        s = "- " + need[0][:300] + (f" (세부 요구 {len(need) - 1}줄은 플랜 파일에)" if len(need) > 1 else "")
        out.append(s); left -= len(s)
    _ex = dict(getattr(plan_parts, "extras", {}))
    _todo_i = [i for i, (st, _) in enumerate(steps) if st == "진행"] + [i for i, (st, _) in enumerate(steps) if st == "대기"]
    todo = [steps[i][1] for i in _todo_i]
    _ex_used = 0  # 딸린 줄은 전체의 30%까지만(남은 단계 줄이 밀려나지 않게)
    shown, keep = 0, (120 if limit >= 900 else 10)
    cut = 180 if limit >= 900 else 110
    if todo:
        out.append("- 안 끝난 단계(진행 → 대기 순):"); left -= 20
        for l in todo:
            s = "  - " + (l[:cut] + " …" if len(l) > cut else l)
            if left - len(s) < keep:
                break
            out.append(s); left -= len(s) + 1; shown += 1
            # 진행 단계에 딸린 줄(다음에 할 일 목록 등)은 자리가 넉넉할 때만 함께 넣는다.
            _i = _todo_i[shown - 1]
            if steps[_i][0] == "진행" and limit >= 900:
                _exl, _exn = _ex.get(_i, []), 0
                for e in _exl[:8]:
                    es = "      " + (e[:160] + " …" if len(e) > 160 else e)
                    if left - len(es) < keep + 200 or _ex_used + len(es) > limit * 0.3:
                        break
                    out.append(es); left -= len(es) + 1; _ex_used += len(es); _exn += 1
                if _exn < len(_exl):
                    # 딸린 줄을 다 못 넣었으면 더 있다고 알린다(12-14 실제 런처 시험: 5개 중 2개만 보이고 나머지가 있는 줄 몰랐다).
                    es = f"      (이 단계에 딸린 줄 {len(_exl) - _exn}개 더 있음 — 플랜 파일에서 이 단계 아래를 끝까지 읽는다)"
                    out.append(es); left -= len(es) + 1
        if shown < len(todo):
            out.append(f"  - …외 {len(todo) - shown}개(플랜 파일에)")
    n_ok = sum(1 for st, _ in steps if st == "승인전")
    n_done = sum(1 for st, _ in steps if st == "완료")
    if n_ok or n_done:
        out.append(f"- 끝난 단계: 완료 {n_done}개, 끝냈지만 사용자 승인 전 {n_ok}개 — 다시 하지 않는다(승인 전 것은 승인만 기다린다)")
    return "\n".join(out)


def plan_history_value(line):
    m = PLAN_HIST_RE.match(line or "")
    if not m:
        return None
    v = m.group(1).strip()
    q = re.search(r"`([^`]+)`", v)
    p = (q.group(1) if q else v).strip().strip("'\"").strip()
    return p if p and (("/" in p) or ("\\" in p) or p.lower().endswith(".md")) else None


def launcher_dir():
    d = os.environ.get("CLAUDE_LAUNCHER_DIR")
    if d and os.path.isdir(d):
        return d
    d = os.path.join(DESK, "claude-cli-launcher")
    return d if os.path.isdir(os.path.join(d, "plans")) else None


def plan_file(sid):
    d = launcher_dir()
    if not d or not sid:
        return None
    p = os.path.join(d, "plans", re.sub(r"[^\w-]", "", str(sid)) + ".md")
    return p if os.path.isfile(p) else None


# ---------- 손으로 연 새 세션에 '이어 갈 수 있는 앞 작업' 알리기 (S1) ----------
OFFER_MARK = "[이어 갈 수 있는 앞 작업]"
# 앞 작업을 이어 가라는 짧은 말만(예: '작업 이어서 진행해.', '하던 거 계속해'). '레이어', '계속 오류가 나는데'처럼 낱말 속·다른 뜻은 잡지 않는다.
CONT_RE = re.compile(r"(?<![가-힣])이어\s*(서|가|진행|하|해)|계속\s*(진행|해|하자|가자|하던)|하던\s*(일|거|것|작업)|남은\s*(일|작업|단계)|마저\s*(해|하|진행)")


def is_continue(t):
    """앞 작업을 이어 가라는 짧은 말인지. '새 페이지 만들고 이어서 테스트해줘'처럼 다른 일 뒤에 붙은 '이어서·계속'은 새 일이다(S-2)."""
    s = (t or "").strip()
    m = CONT_RE.search(s)
    if not m or len(s) > 40 or m.start() > 8:
        return False
    return not re.search(r"[가-힣]고\s*$", s[:m.start()])


def projects_roots():
    """세션 기록 폴더들(기본 계정·CLAUDE_CONFIG_DIR·~/.claude-accounts/*). HANDOFF_PROJECTS_DIR 는 시험용으로 맨 앞에 둔다."""
    home = os.path.expanduser("~")
    roots = [os.environ.get("HANDOFF_PROJECTS_DIR") or ""]
    if os.environ.get("CLAUDE_CONFIG_DIR"):
        roots.append(os.path.join(os.environ["CLAUDE_CONFIG_DIR"], "projects"))
    roots.append(os.path.join(home, ".claude", "projects"))
    try:
        acc = os.path.join(home, ".claude-accounts")
        for n in sorted(os.listdir(acc)):
            roots.append(os.path.join(acc, n, "projects"))
    except OSError:
        pass
    return [r for r in dict.fromkeys(roots) if r and os.path.isdir(r)]


def _prior_transcript(sid):
    for r in projects_roots():
        try:
            for d in os.listdir(r):
                p = os.path.join(r, d, sid + ".jsonl")
                if os.path.isfile(p):
                    return p
        except OSError:
            pass
    return None


def _same_project_keys(cwd):
    """이 폴더와 같은 프로젝트로 볼 세션 기록 폴더 이름들. 바탕화면 쪽으로 열었어도 G: 쪽에서 연 세션을 같은 프로젝트로 본다(반대도)."""
    bases = list(project_bases(cwd))
    for b in list(bases):
        m = re.match(r"^(.*[\\/]Desktop[\\/]Claude)[\\/]([^\\/]+)$", os.path.abspath(b), re.I)
        if m and os.path.normcase(m.group(1)) == os.path.normcase(os.path.abspath(DESK)):
            bases.append(os.path.join("G:\\", "내 드라이브", "AI작업", "Claude", m.group(2)))
    return set(project_key(b).lower() for b in bases)


def _norm_dir(p):
    return os.path.normcase(os.path.abspath(str(p or "").strip()).rstrip("\\/"))


def _transcript_cwd(tp):
    try:
        with open(tp, "rb") as f:
            for i, raw in enumerate(f):
                if i > 60:
                    break
                m = re.search(rb'"cwd":"((?:[^"\\]|\\.)*)"', raw)
                if m:
                    return json.loads(b'"' + m.group(1) + b'"')
    except Exception:
        pass
    return None


def _in_project(p, cwd):
    """p(세션 폴더)가 cwd 와 같은 프로젝트인지: 프로젝트 후보 폴더(바탕화면·G: 쌍둥이·정션 실제 위치) 안이면 같다."""
    q = _norm_dir(p)
    try:
        q2 = _norm_dir(os.path.realpath(str(p or "").strip()))
    except Exception:
        q2 = q
    bases = list(project_bases(cwd))
    for b in list(bases):
        m = re.match(r"^(.*[\\/]Desktop[\\/]Claude)[\\/]([^\\/]+)$", os.path.abspath(b), re.I)
        if m and os.path.normcase(m.group(1)) == os.path.normcase(os.path.abspath(DESK)):
            bases.append(os.path.join("G:\\", "내 드라이브", "AI작업", "Claude", m.group(2)))
    for b in bases:
        nb = _norm_dir(b)
        if q == nb or q.startswith(nb + os.sep) or q2 == nb or q2.startswith(nb + os.sep):
            return True
    return False


def prior_work_text(cwd, sid, limit=2600):
    """인계 버튼 없이 연 새 세션(런처 재시작 뒤 포함): 같은 프로젝트에서 가장 최근에 하던 일의 플랜·처음 의도를 '이어 갈 수 있는 앞 작업'으로 알린다.
    다른 프로젝트 것은 넣지 않고(세션 기록 폴더로 프로젝트를 가린다), 이어 갈지는 사용자 말에 따른다(새 일이면 무시)."""
    ld = launcher_dir()
    if not cwd or not ld:
        return ""
    s8 = str(sid or "")[:8]
    hd = os.path.join(ld, "handoff")
    if s8:
        try:
            if any(f.endswith("-" + s8 + ".md") for f in os.listdir(hd)):
                return ""  # 인계 버튼으로 연 세션: 인계 기록이 따로 들어간다
        except OSError:
            pass
    keys = _same_project_keys(cwd)
    roots = projects_roots()
    pd = os.path.join(ld, "plans")
    try:
        plans = sorted((f for f in os.listdir(pd) if f.endswith(".md") and not f.startswith("gemini-")), key=lambda f: -os.path.getmtime(os.path.join(pd, f)))
    except OSError:
        plans = []
    now = dt.datetime.now().timestamp()
    pick = None
    for f in plans[:200]:
        psid = f[:-3]
        pp = os.path.join(pd, f)
        if psid == sid or now - os.path.getmtime(pp) > STALE_DAYS * 86400:
            continue
        tp = None
        for r in roots:
            for k in keys:
                c = os.path.join(r, k, psid + ".jsonl")
                if os.path.isfile(c):
                    tp = c
                    break
            if tp:
                break
        if tp:
            # 세션 기록 폴더 이름(한글은 '-'로 바뀜)이 다른 프로젝트와 겹칠 수 있다. 기록 속 cwd 로 한 번 더 가린다.
            tc = _transcript_cwd(tp)
            # cwd 를 못 읽은 기록은 다른 프로젝트일 수 있으므로 넣지 않는다(제미나이 코드 검토 S-1).
            if not tc or not _in_project(tc, cwd):
                continue
        if not tp:
            sp = os.path.join(SNAP_DIR, psid + ".md")
            try:
                fm = re.search(r"^- 폴더: (.+)$", read_text(sp), re.M) if os.path.isfile(sp) else None
            except Exception:
                fm = None
            if not (fm and _in_project(fm.group(1).strip(), cwd)):
                continue
        pick = (psid, pp, tp)
        break
    if not pick:
        return ""
    psid, pp, tp = pick
    try:
        ptxt = read_text(pp)
    except Exception:
        return ""
    # 다 끝난 플랜(진행·대기·승인 전 단계가 하나도 없음)은 이어 갈 일이 아니므로 알리지 않는다(새 일이 옛 일로 끌려가지 않게, S-2·S-5).
    _, _psteps = plan_parts(ptxt)
    if _psteps and not any(st in ("진행", "대기", "승인전") for st, _ in _psteps):
        return ""
    snap = os.path.join(SNAP_DIR, psid + ".md")
    origin = _snap_origin(snap) if os.path.isfile(snap) else []
    if not origin and tp:
        origin = _origin_from(["sid:" + psid], 0)
    when = dt.datetime.fromtimestamp(os.path.getmtime(pp)).strftime("%m-%d %H:%M")
    head = [f"{OFFER_MARK} 이 세션은 인계 버튼 없이 열렸다. 같은 프로젝트에서 가장 최근에 하던 일이다(앞 세션: {psid}, 플랜 마지막 수정 {when}).",
            "- 사용자가 '이어서·계속·하던 일·남은 일'처럼 앞 작업을 이어 가라고 하면: 먼저 아래 앞 플랜 파일을 Read로 읽고 처음 의도 원문을 기준으로 삼는다. "
            "이 세션 플랜 파일을 만들 때 '요구:' 줄과 세부 요구는 앞 플랜 것을 그대로 옮기고(지금 메시지로 바꾸지 않는다) 안 끝난 단계를 이어 적는다. 끝난 단계·승인 전 단계는 다시 하지 않는다.",
            "- 사용자가 새 일을 시키면 이 안내는 따르지 않는다.",
            f"- 앞 플랜 파일: {pp.replace(chr(92), '/')}"]
    if os.path.isfile(snap):
        head.append(f"- 앞 원문 파일: {snap.replace(chr(92), '/')}")
    elif tp:
        head.append(f"- 앞 대화 기록: {tp.replace(chr(92), '/')}")
    head.append("- 처음 의도(사용자 원문):")
    o_left = 900
    for ts, t in origin or []:
        s = f"  - [{ts}] " + (t[:500] + " …" if len(t) > 500 else t)
        if o_left - len(s) < 0:
            break
        head.append(s); o_left -= len(s)
    if not origin:
        head.append("  - (원문을 찾지 못함 — 앞 플랜의 '요구:' 줄을 본다)")
    text = "\n".join(head)
    dig = plan_digest(ptxt, max(400, limit - len(text) - 40))
    return (text + "\n- 앞 플랜 요약:\n" + dig)[:limit]


def project_key(path):
    return re.sub(r"[^A-Za-z0-9]", "-", os.path.abspath(path))


def drive_memory_text(cwd):
    """구글 드라이브 경로로 열린 세션은 프로젝트 키가 달라 바탕화면 프로젝트의 메모리를 못 읽는다. 그 색인을 대신 넣는다."""
    m = (DRIVE_PREFIX.match(os.path.abspath(cwd)) or DRIVE_PREFIX.match(os.path.realpath(cwd))) if cwd else None
    if not m or _is_desk_project(cwd, m.group(1)):
        return ""
    desk = os.path.join(DESK, m.group(1))
    mi = os.path.join(os.path.expanduser("~"), ".claude", "projects", project_key(desk), "memory", "MEMORY.md")
    if not os.path.isfile(mi):
        return ""
    lines = read_text(mi).splitlines()[:200]
    return (f"[프로젝트 메모리] 이 세션은 구글 드라이브 경로로 열려 '{m.group(1)}' 프로젝트 메모리가 자동으로 안 들어온다. "
            f"색인은 아래와 같고, 본문은 {os.path.dirname(mi).replace(chr(92), '/')}/ 에서 Read로 읽는다.\n" + "\n".join(lines))


# MEMORY.md 는 세션 시작 때 앞 200줄 또는 25KB까지만 들어간다(O-08 H [공식]). 전역 CLAUDE.md 의 200줄과 맞춘다(O-12 4절 ④, 20단계 ⑨).
LINT_LIMITS = {"CLAUDE.md": 200, LEDGER_NAME: 200, "MEMORY.md": 200}
LINT_BYTES = {"MEMORY.md": 25 * 1024}
# 영상 제작법 파일은 공식 한도가 없다(O-14 D6 "딱 200줄로 맞추지 말고 더 최적화하거나 분할할 수 있으면 그렇게 해"). 넘으면 강제가 아니라 안내만 한다.
VIDEO_SOFT_LINES = 200


def is_video_method(p):
    try:
        with open(p, encoding="utf-8", errors="replace") as f:
            return any(VIDEO_KIND_RE.search(next(f, "")) for _ in range(15))
    except Exception:
        return False


def lint_one(p, n=None):
    """한 파일의 길이 경고 문장 목록. '적용 범위: 기록' 파일은 따지지 않는다."""
    try:
        if rule_scope(p)[1] == "기록(찾아볼 때만)":
            return []
        if n is None:
            n = len(read_text(p).splitlines())
    except Exception:
        return []
    q = p.replace(chr(92), "/")
    base = os.path.basename(p)
    out = []
    if is_video_method(p):
        if n > VIDEO_SOFT_LINES:
            out.append(f"{q} (영상 제작법)이 {n}줄이다. 공식 한도는 없지만 길면 끝까지 읽히기 어렵다. 겹치는 줄을 줄이거나 references/ 로 나눌 수 있으면 나눈다(D6).")
        return out
    lim = LINT_LIMITS.get(base, 200)
    if n > lim:
        out.append(f"{q} 가 {n}줄이다({lim}줄 넘음). 핵심만 남기고 나머지는 하위 지침 파일로 나눈 뒤 경로만 적는다.")
    lb = LINT_BYTES.get(base)
    if lb:
        try:
            size = os.path.getsize(p)
        except OSError:
            size = 0
        if size > lb:
            out.append(f"{q} 가 {size // 1024}KB다({lb // 1024}KB 넘음, 바이트 기준). 넘는 뒷부분은 세션 시작 때 들어가지 않는다. 색인 줄을 줄인다.")
    return out


def lint_rules(cwd):
    """지침 파일이 길어 앞부분만 읽히거나, 메모리 색인에 빠진 파일이 있으면 알린다."""
    warns = []
    home = os.path.expanduser("~")
    cands = [os.path.join(os.environ.get("CLAUDE_CONFIG_DIR") or os.path.join(home, ".claude"), "CLAUDE.md")]
    for n in ("CLAUDE.md", LEDGER_NAME):
        p = find_up(cwd, n) if cwd else None
        if p:
            cands.append(p)
    keys = [project_key(b) for b in project_bases(cwd)] if cwd else []
    for k in keys:
        md = os.path.join(home, ".claude", "projects", k, "memory")
        mi = os.path.join(md, "MEMORY.md")
        if os.path.isfile(mi):
            cands.append(mi)
            idx = read_text(mi)
            orphans = [f for f in os.listdir(md) if f.endswith(".md") and f != "MEMORY.md" and f not in idx]
            if orphans:
                warns.append(f"메모리 색인(MEMORY.md)에 없는 파일 {len(orphans)}개는 읽히지 않는다: {', '.join(orphans[:6])}{' …' if len(orphans) > 6 else ''} — 색인에 한 줄씩 넣거나, 장부·지침으로 옮기고 지운다.")
    try:
        cands += video_method_files(cwd) if cwd else []
    except Exception:
        pass
    seen = set()
    for p in cands:
        k = os.path.normcase(os.path.abspath(p))
        if k in seen:
            continue
        seen.add(k)
        warns += lint_one(p)
    return warns


def hook_precompact():
    data = read_stdin_json()
    write_snapshot(data.get("transcript_path"), data.get("session_id"), data.get("cwd"), "압축 직전 " + str(data.get("trigger") or ""))


def hook_session_start():
    data = read_stdin_json()
    source = data.get("source", "startup")
    snap_txt = ""
    if source == "compact":
        try:
            snap = write_snapshot(data.get("transcript_path"), data.get("session_id"), data.get("cwd"), "압축 직후")
            if snap:
                snap_txt = restore_text(snap, budget=6000, cwd=os.environ.get("CLAUDE_PROJECT_DIR") or data.get("cwd"), sid=data.get("session_id"))
        except Exception as e:
            snap_txt = f"[압축 뒤 복구] 원문 스냅숏을 만들지 못함: {type(e).__name__}"
    pcwd = os.environ.get("CLAUDE_PROJECT_DIR") or data.get("cwd")
    try:
        # 압축 뒤에는 복구 글이 먼저다. 장부는 남은 자리 안에서 기다리는 결정·읽을 것부터 남기도록 줄인다(_trim_ledger).
        led = ledger_text(pcwd, max(1500, INJECT_LIMIT - len(snap_txt) - 700) if snap_txt else None)
    except Exception:
        led = ""
    try:
        dm = drive_memory_text(pcwd)
    except Exception:
        dm = ""
    try:
        # 인계 버튼 없이 연 새 세션(S1): 같은 프로젝트의 가장 최근 플랜·처음 의도를 '이어 갈 수 있는 앞 작업'으로 알린다(경로와 요약만).
        pw = prior_work_text(pcwd, data.get("session_id")) if source == "startup" else ""
    except Exception:
        pw = ""
    try:
        vm = video_method_text(pcwd)
    except Exception:
        vm = ""
    try:
        gmd = drive_claude_md_text(pcwd)
    except Exception:
        gmd = ""
    try:
        lint = lint_rules(pcwd) if source in ("startup", "compact", "clear") else []
    except Exception:
        lint = []
    try:
        # 장부가 들어온 세션은 새 폴더가 아니다(장부는 G:·정션·worktree 로 연 세션에서도 바탕화면 쪽 것을 찾는다).
        nf = new_folder_text(pcwd) if (source in ("startup", "clear") and not led) else ""
    except Exception:
        nf = ""
    try:
        if pcwd and source in ("startup", "compact", "clear"):
            tidy = memory_index_notice(own_memory_index(pcwd))
            if tidy:
                lint = list(lint) + [tidy]
    except Exception:
        pass
    # 훅이 넣는 글이 약 1만 자를 넘으면 Claude Code 가 파일로 빼고 앞부분만 보여 준다(12-14 G: 블로그 세션에서 장부가 안 보인다고 답함, O-15 시험).
    # 그래서 중요한 것부터 두고(압축 뒤면 복구 글 → 장부 → G: CLAUDE.md → 영상 제작법 → 메모리 색인 → 점검), 합이 한도를 넘으면 뒤쪽부터 줄인다.
    # 영상 제작법 경로(vm)는 짧고 꼭 있어야 하므로 G: CLAUDE.md(gmd) 앞에 둔다(제미나이 결과 검토 2).
    order = [led, nf, pw, vm, gmd, dm, ("[지침 점검]\n- " + "\n- ".join(lint)) if lint else ""]
    head_parts = [snap_txt] if snap_txt else []
    # G: CLAUDE.md 본문이 자리에 못 들어가면 경로 한 줄이라도 남긴다. 그 한 줄 자리는 앞 항목들이 쓰지 않게 비워 둔다(제미나이 결과 검토 2 뒤 시험).
    gm = re.match(r"(\[프로젝트 CLAUDE\.md\].*?)아래는 (.+?) 본문이다\.", gmd or "", re.S)
    gmd_short = (gm.group(1) + gm.group(2) + " 를 지금 Read로 읽는다(넣을 자리가 모자라 경로만 둠).") if gm else ""
    # 앞 작업 안내가 들어가 전체가 한도를 넘으면 짧은 판(표시·지시 두 줄·경로)으로 바꿔 뒤쪽(메모리 색인 등)을 덜 줄인다.
    if pw and sum(len(x) + 2 for x in head_parts + order if x) > INJECT_LIMIT:
        pw_short = "\n".join(l for l in pw.splitlines() if l.startswith(OFFER_MARK) or l.startswith("- 사용자가") or l.startswith("- 앞 플랜 파일") or l.startswith("- 앞 원문 파일") or l.startswith("- 앞 대화 기록"))
        _o1 = next((l for l in pw.splitlines() if l.startswith("  - [")), "")
        if _o1:
            pw_short += "\n- 처음 의도(사용자 원문, 첫 줄만):\n" + (_o1[:420] + " …" if len(_o1) > 420 else _o1)
        pw_short += "\n- (자리가 모자라 처음 의도 나머지·남은 단계는 줄였다. 이어 갈 때는 위 두 파일을 먼저 Read로 읽는다)"
        order = [pw_short if x is pw else x for x in order]
        pw = pw_short
    out_parts, left, seen_g = [], INJECT_LIMIT, False
    for x in head_parts + [y for y in order if y]:
        is_g = bool(gmd) and x is gmd
        if is_g:
            seen_g = True
            if gmd_short and len(x) > left:
                x = gmd_short
        room = left - (len(gmd_short) + 2 if gmd_short and not seen_g else 0)
        if room <= 200:
            continue
        if len(x) > room:
            x = x[: room - 120] + "\n...(길어서 줄임. 전체는 위에 적힌 파일을 Read로 볼 것)"
        out_parts.append(x)
        left -= len(x) + 2
    snap_txt = "\n\n".join(out_parts).strip()
    root = find_root(os.environ.get("CLAUDE_PROJECT_DIR") or data.get("cwd"))
    if not root:
        if snap_txt:
            emit_json({"systemMessage": ("압축 뒤 복구: 처음 의도·사용자 원문·장부를 다시 넣음" if source == "compact" else ("이어 갈 수 있는 앞 작업을 알림" + (" · 장부를 넣음" if led else "")) if pw and pw in snap_txt else ("확정 기준 장부를 넣음" if led else "지침 점검: " + str(len(lint)) + "건") if (led or lint) else ("영상 제작법 경로를 넣음" if vm else "G: 경로라 프로젝트 CLAUDE.md 를 넣음" if gmd else "새 프로젝트 폴더 안내를 넣음" if nf else "프로젝트 메모리 색인을 넣음")),
                       "hookSpecificOutput": {"hookEventName": "SessionStart", "additionalContext": snap_txt}})
        return
    p = paths(root)
    try:
        meta = load_meta(root)
        intent = read_text(p["intent"])
        progress = read_text(p["progress"]) if os.path.exists(p["progress"]) else ""
    except Exception as e:
        emit_json({"systemMessage": f"인계 폴더를 읽지 못함: {type(e).__name__}"})
        return
    issue = meta.get("issue", "?")
    lines = []
    expected = read_text(hash_file_for(root)).strip() if os.path.exists(hash_file_for(root)) else meta.get("intent_sha256")
    tampered = sha256(intent) != expected
    pmtime = os.path.getmtime(p["progress"]) if os.path.exists(p["progress"]) else os.path.getmtime(p["intent"])
    age_days = (dt.datetime.now().timestamp() - pmtime) / 86400
    last = dt.datetime.fromtimestamp(pmtime).strftime("%Y-%m-%d %H:%M")
    if age_days > STALE_DAYS:
        msg = (f"인계 폴더({issue})가 {int(age_days)}일째 갱신되지 않음(마지막 {last}). "
               f"끝난 작업이면 /handoff end로 정리할 수 있음.")
        emit_json({"systemMessage": msg,
                   "hookSpecificOutput": {"hookEventName": "SessionStart", "additionalContext": (snap_txt + "\n\n" + msg) if snap_txt else msg}})
        return
    lines.append(f"[인계 정보] 이 프로젝트 작업은 Jira {issue}로 관리된다. 아래 '최초 플랜'은 사용자가 확정한 고정 기준이다.")
    if tampered:
        lines.append("주의: 플랜 파일 해시가 확정 당시와 다르다(확정 이후 내용이 바뀜). 사용자 확인이 필요한 상태다.")
    if meta.get("jira_pending"):
        lines.append("주의: 마지막 인계가 아직 Jira 댓글로 기록되지 않았다(jira_pending).")
    lines += ["", "=== 최초 플랜 (.handoff/intent.md) ===", intent.strip()]
    include_progress = source in ("startup", "clear", "compact")
    if source == "resume":
        since = data.get("seconds_since_last_response")
        if isinstance(since, (int, float)):
            include_progress = pmtime > dt.datetime.now().timestamp() - since
    if include_progress and progress:
        lines += ["", f"=== 최신 인계 (.handoff/progress.md, {last}) ===", progress.strip()]
    else:
        lines += ["", f"최신 인계는 .handoff/progress.md ({last})에 있다."]
    text = "\n".join(lines)
    if len(text) > MAX_INJECT_CHARS:
        text = text[:MAX_INJECT_CHARS] + "\n...(길어서 잘림. 전체는 .handoff/ 파일을 Read로 볼 것)"
    if snap_txt:
        text = snap_txt + "\n\n" + text
    steps = meta.get("steps", [])
    done = len(re.findall(r"^\s*[-*]?\s*S\d+\s*[:.)]\s*(완료|done)\b", progress, re.M | re.I))
    user_msg = f"인계 불러옴: {issue} · 완료 {done}/{len(steps)}단계 · 마지막 인계 {last}"
    if tampered:
        user_msg += " · ⚠ 플랜 파일 변경 감지"
    emit_json({"systemMessage": user_msg,
               "hookSpecificOutput": {"hookEventName": "SessionStart", "additionalContext": text}})


def context_tokens(transcript_path):
    if not transcript_path or not os.path.exists(transcript_path):
        return None
    size = os.path.getsize(transcript_path)
    with open(transcript_path, "rb") as f:
        f.seek(max(0, size - 4_000_000))
        chunk = f.read().decode("utf-8", "replace")
    lines = chunk.splitlines()
    if size > 4_000_000:
        lines = lines[1:]
    for line in reversed(lines):
        if '"compact_boundary"' in line:
            return None
        if '"assistant"' not in line or '"usage"' not in line:
            continue
        try:
            o = json.loads(line)
        except Exception:
            continue
        if o.get("type") != "assistant" or o.get("isSidechain"):
            continue
        m = o.get("message") or {}
        u = m.get("usage") or {}
        if m.get("model") == "<synthetic>" or not u:
            continue
        total = (u.get("input_tokens") or 0) + (u.get("cache_read_input_tokens") or 0) + (u.get("cache_creation_input_tokens") or 0)
        if total:
            return total
    return None


def hook_context():
    data = read_stdin_json()
    event = data.get("hook_event_name") or "UserPromptSubmit"
    if event == "Stop" and data.get("stop_hook_active"):
        return
    ctx = context_tokens(data.get("transcript_path"))
    if not ctx:
        return
    sid = re.sub(r"[^A-Za-z0-9_-]", "", str(data.get("session_id") or "unknown"))[:80]
    state_path = os.path.join(STATE_DIR, "warn", sid + ".json")
    try:
        last = json.loads(read_text(state_path)).get("level", 0)
    except Exception:
        last = 0
    if ctx < CONTEXT_WARN_AT:
        if last:
            try:
                os.remove(state_path)
            except OSError:
                pass
        return
    level = CONTEXT_WARN_AT + ((ctx - CONTEXT_WARN_AT) // CONTEXT_WARN_STEP) * CONTEXT_WARN_STEP
    if level <= last:
        return
    os.makedirs(os.path.dirname(state_path), exist_ok=True)
    write_text(state_path, json.dumps({"level": level}))
    k = round(ctx / 1000)
    snap_note = ""
    try:
        snap = write_snapshot(data.get("transcript_path"), data.get("session_id"), data.get("cwd"), f"인계 기준 {k}k")
        if snap:
            snap_note = f" 사용자 지시 원문 스냅숏을 저장함: {snap[0]}."
    except Exception:
        pass
    in_launcher = bool(os.environ.get("CLAUDE_LAUNCHER_TAB"))
    root = find_root(os.environ.get("CLAUDE_PROJECT_DIR") or data.get("cwd"))
    if root:
        user_msg = f"컨텍스트 약 {k}k 토큰: 인계 기준({CONTEXT_WARN_AT // 1000}k)을 넘음. 남은 일이 많으면 /handoff save 후 /clear 권장"
    else:
        user_msg = f"컨텍스트 약 {k}k 토큰: 인계 기준({CONTEXT_WARN_AT // 1000}k)을 넘음. 인계 폴더가 없음(/handoff start로 만들 수 있음)"
    out = {"systemMessage": user_msg}
    if event == "UserPromptSubmit":
        out["hookSpecificOutput"] = {
            "hookEventName": "UserPromptSubmit",
            "additionalContext": f"현재 컨텍스트는 약 {k}k 토큰으로 인계 기준 {CONTEXT_WARN_AT // 1000}k를 넘었다.{snap_note} "
                                 + ("이 탭은 런처 탭이라, 이번 차례가 끝나면 런처가 자동으로 인계 기록을 받아 새 세션으로 이어 간다. 지금 단계를 마무리하고 차례를 끝낸다."
                                    if in_launcher else "남은 일이 많으면 /handoff save 뒤 새 세션으로 이어 가자고 사용자에게 알린다."),
        }
    emit_json(out)


# ── 메모리·스킬 보호, 새 폴더 안내 (사용자 12-14 23:31 "권고대로 진행해." — 2차 최종 보고 B) ──
# 프로젝트 메모리는 그 프로젝트 세션이 관리한다(전역 지침 2절). 다른 프로젝트 메모리나 이미 있는 스킬 파일을 고치려 하면 사용자에게 승인 창을 띄운다.
# 읽기는 막지 않는다. 셸·REPL 글에서 찾는 것은 '쓰기의 대상'이 그 경로일 때만이고, 실수 방지 수준이다(돌아 쓰는 길을 다 막지는 못한다).
_NM = r"[^/\"'`\n;|&<>]+"
MEM_PATH_RE = re.compile(r"(?:^|(?<=[/\s\"'`=(,]))\.claude(?:-accounts/[^/]+)?/(?:projects/(" + _NM + r")/memory|project-memory/(" + _NM + r")(?:/memory)?)[. ]*(?=/|$|[\s\"'`),;|&])", re.I)
MEM_KEY_RE = re.compile(r"(?<![A-Za-z0-9/-])([A-Za-z]--[A-Za-z0-9-]{6,})/+memory(?![A-Za-z0-9])", re.I)
MEM_ROOT_RE = re.compile(r"\.claude(?:-accounts/[^/]+)?/(?:projects|project-memory)(?![A-Za-z0-9-])", re.I)
SKILL_FILE_RE = re.compile(r"(?:^|/)skills/[^/]+/SKILL\.md$", re.I)
SKILL_TEXT_RE = re.compile(r"[^\s\"'`]*skills/[^/\s\"'`]+/SKILL\.md", re.I)
MEMORY_TIDY_LINES = 30  # 정리 알림 기준(색인 줄 수). 12-14 점검에서 본문 메모리 183개 중 유지 판정 20개, 프로젝트당 최대 11개였다.
GUARD_OK_FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "guard-ok.json")
GUARD_OK_SECONDS = 30 * 60  # 사용자가 한 번 허용한 대상은 같은 세션에서 30분 동안 다시 묻지 않는다.
_NULL_REDIR = re.compile(r"\d?>>?\s*(?:/dev/null|nul(?![A-Za-z])|\$null)|\d?>&\d", re.I)
_SEG_SPLIT = re.compile(r"&&|\|\||[;|\n]")
_VERB_ANY = {"rm", "del", "erase", "rmdir", "rd", "ri", "remove-item", "tee", "tee-object", "set-content", "add-content", "out-file",
             "clear-content", "sc", "ac", "ni", "new-item", "touch", "truncate", "rename-item", "ren", "mv", "move", "move-item", "unlink"}
_VERB_LAST = {"cp", "copy", "copy-item", "rsync", "xcopy", "robocopy"}
_FUNC_RE = re.compile(r"(?<![A-Za-z0-9_])(?:tools\.)?(write|edit|multiedit|writeFile(?:Sync)?|appendFile(?:Sync)?|unlink(?:Sync)?|rm(?:Sync)?|rmdir(?:Sync)?|rename(?:Sync)?"
                      r"|copyFile(?:Sync)?|write_text|write_bytes|WriteAllText|WriteAllLines|AppendAllText)\s*\(", re.I)
_ASSIGN_RE = re.compile(r"(?:(?:const|let|var)\s+|^[ \t]*\$?)([A-Za-z_][\w]*)\s*=\s*([^\n;]*)", re.M)
MEM_REASON = ("다른 프로젝트({name})의 메모리를 고치려 합니다. 프로젝트 메모리는 원래 그 프로젝트 세션이 관리합니다(전역 지침). "
              "[사용자] 이 세션에 직접 맡긴 예외 작업일 때만 허용해 주세요. "
              "[모델] 미리 목록을 보여 승인받지 않았거나 거부되면 고치지 말고, 고칠 목록을 사용자에게 보여 주거나 해당 프로젝트 탭에 넘긴다.")
SKILL_REASON = ("이미 있는 스킬 파일(SKILL.md)을 고치려 합니다. 스킬은 끝까지 만들어 잘 나온 결과에 대한 사용자 피드백으로만 고칩니다(전역 지침). "
                "[사용자] 바뀔 줄을 미리 보고 승인한 변경일 때만 허용해 주세요. "
                "[모델] 승인 전이면 먼저 바뀔 줄을 보여 주고, 고치기 전에 기존 파일을 백업한다.")


def _work_root(p):
    """작업 폴더 뿌리(바탕화면 Claude 폴더, 또는 G: …/AI작업/Claude). 그 아래가 아니면 None."""
    ap = os.path.abspath(p)
    if os.path.normcase(ap).startswith(os.path.normcase(DESK) + os.sep):
        return DESK
    m = DRIVE_PREFIX.match(ap)
    if m:
        return ap[:m.start(1)].rstrip("\\/")
    return None


def _climb(base, root):
    """base 에서 root 바로 아래까지 올라가며 폴더를 내준다(root 자신은 빼고)."""
    cur = os.path.abspath(base)
    for _ in range(64):
        if (root and os.path.normcase(cur.rstrip("\\/")) == os.path.normcase(os.path.abspath(root).rstrip("\\/"))) or len(cur.rstrip("\\/")) <= 2:
            return
        yield cur
        nb = os.path.dirname(cur.rstrip("\\/"))
        if not nb or nb == cur:
            return
        cur = nb


def _configured_memory_dir(cwd):
    """프로젝트 .claude/settings(.local).json 의 autoMemoryDirectory (없으면 ""). 하위 폴더·worktree·G: 로 연 세션도 프로젝트 폴더의 설정을 본다."""
    if not cwd:
        return ""
    for base in project_bases(cwd):
        for d in _climb(base, _work_root(base)):
            for name in ("settings.local.json", "settings.json"):
                try:
                    with open(os.path.join(d, ".claude", name), encoding="utf-8-sig") as f:
                        v = (json.load(f) or {}).get("autoMemoryDirectory")
                    if v:
                        return os.path.abspath(os.path.expanduser(str(v)))
                except Exception:
                    continue
    return ""


def _own_memory_names(cwd):
    """이 세션이 써도 되는 메모리 폴더 이름들(소문자): 프로젝트 폴더와 그 위 폴더들(하위 폴더·worktree 에서 연 세션), G:·정션으로 연 세션의 바탕화면 쪽 이름."""
    names = set()
    if not cwd:
        return names
    for base in project_bases(cwd):
        for d in _climb(base, _work_root(base)):
            names.add(project_key(d).lower())
            names.add(os.path.basename(d.rstrip("\\/")).lower())
    names.discard("")
    return names


def _mem_hits(text):
    """글 안의 메모리 폴더 경로 [(시작, 끝, 폴더 이름)]."""
    hits = []
    for rx in (MEM_PATH_RE, MEM_KEY_RE):
        for m in rx.finditer(text):
            hits.append((m.start(), m.end(), next((g for g in m.groups() if g), "")))
    return hits


def _foreign_label(name, cwd, cache):
    """다른 프로젝트 것이면 보여 줄 이름, 자기 것이면 ""."""
    if re.search(r"[$*?({]", name):
        return "여러 프로젝트(이름을 알 수 없음)"
    if "names" not in cache:
        cache["names"] = _own_memory_names(cwd)
        cache["dir"] = os.path.normcase(_configured_memory_dir(cwd)).replace("\\", "/").rstrip("/")
    low = name.strip().lower()
    if low in cache["names"]:
        return ""
    d = cache["dir"]
    if d and (d.endswith("/" + low + "/memory") or d.endswith("/" + low)):
        return ""
    return name.strip()


def foreign_memory_name(path, cwd):
    """Edit·Write 대상 path 가 다른 프로젝트의 메모리 폴더 안이면 그 폴더 이름, 아니면 ""."""
    if not path or not cwd:
        return ""
    n = os.path.normpath(os.path.expanduser(str(path))).replace("\\", "/")
    cache = {}
    for _s, _e, name in _mem_hits(n):
        lab = _foreign_label(name, cwd, cache)
        if lab:
            d = cache.get("dir") or ""
            a = os.path.normcase(os.path.abspath(n)).replace("\\", "/")
            if d and (a == d or a.startswith(d + "/")):
                return ""
            return lab
    return ""


def _first_arg(text, pos, which=0):
    """여는 괄호 바로 뒤(pos)부터 which 번째 인자 글. 객체 인자면 file_path·path 값만 돌려준다."""
    depth, q, start, idx, i, end = 0, "", pos, 0, pos, min(len(text), pos + 800)
    while i < end:
        c = text[i]
        if q:
            if c == q and text[i - 1] != "\\":
                q = ""
        elif c in "\"'`":
            q = c
        elif c in "([{":
            depth += 1
        elif c in ")]}":
            if depth == 0:
                break
            depth -= 1
        elif c == "," and depth == 0:
            if idx == which:
                break
            idx, start = idx + 1, i + 1
        i += 1
    arg = text[start:i] if idx == which else ""
    if arg.lstrip().startswith("{"):
        m = re.search(r"(?:file_path|notebook_path|path)[\"']?\s*:\s*([^,}]*)", arg)
        arg = m.group(1) if m else ""
    return arg, start


def _tainted_vars(text, hits):
    """보호 대상 경로를 담은 변수 이름 → 이름표. 메모리 뿌리(.claude/projects)만 담은 변수는 '여러 프로젝트'."""
    out = {}
    for m in _ASSIGN_RE.finditer(text):
        s, e = m.start(2), m.end(2)
        lab = next((h[2] for h in hits if s <= h[0] < e), "")
        if lab:
            out[m.group(1)] = lab
    return out


def _func_write_target(text, hits, tainted, roots=None):
    """쓰기 함수(write·edit·writeFileSync·tools.Write …)의 경로 인자가 보호 대상이면 그 이름표."""
    for m in _FUNC_RE.finditer(text):
        fn = m.group(1).lower()
        arg, a0 = _first_arg(text, m.end(), 1 if fn.startswith("copyfile") else 0)
        if not arg.strip():
            continue
        a1 = a0 + len(arg)
        for hs, _he, lab in hits:
            if a0 <= hs < a1:
                return lab
        for v, lab in tainted.items():
            if re.search(r"(?<![\w$.])" + re.escape(v) + r"(?![\w$])", arg):
                return lab
        if roots and "memory" in arg.lower():
            for v in roots:
                if re.search(r"(?<![\w$.])" + re.escape(v) + r"(?![\w$])", arg):
                    return "여러 프로젝트(이름을 알 수 없음)"
    return ""


def _shell_write_target(text, hits, tainted):
    """셸 명령 글에서 쓰기의 대상(> 뒤, rm·mv·tee·Set-Content 의 인자, cp 의 도착지)이 보호 대상이면 그 이름표."""
    pos = 0
    for part in _SEG_SPLIT.split(text) + [None]:
        if part is None:
            break
        s0 = text.find(part, pos) if part else pos
        s0 = pos if s0 < 0 else s0
        e0 = s0 + len(part)
        pos = e0
        body = part
        words = body.strip().lstrip("$(`").split()
        while words and (words[0].lower() in ("await", "sudo", "command", "&") or re.fullmatch(r"[A-Za-z_]\w*=.*", words[0])):
            words = words[1:]
        verb = re.sub(r"^.*[/\\]", "", words[0].strip("\"'")).lower() if words else ""
        verb = re.sub(r"\.exe$", "", verb)
        if verb == "git" and len(words) > 1 and words[1].lower() in ("mv", "rm"):
            verb = words[1].lower()
        inplace = (verb == "sed" and re.search(r"\s(?:-[A-Za-z]*i[A-Za-z]*\b|--in-place)", body)) or \
                  (verb == "perl" and re.search(r"\s-[A-Za-z]*i", body)) or (verb == "find" and "-delete" in body)
        seg_hits = [h for h in hits if s0 <= h[0] < e0]
        for hs, he, lab in seg_hits:
            before = text[s0:hs]
            if re.search(r"(?<![=\-0-9&>])>>?\s*[\"'`]?[^\s\"'`]*$", before):
                return lab
            if verb in _VERB_ANY or inplace:
                return lab
            if verb in _VERB_LAST:
                rest = re.sub(r"^[^\s\"'`]*[\"'`]?", "", text[he:e0])
                if not [w for w in rest.split() if not w.startswith("-") and not w.startswith("/") or w.startswith("/") and len(w) > 3]:
                    return lab
        if (verb in _VERB_ANY or inplace) and tainted:
            for v, lab in tainted.items():
                if re.search(r"\$\{?" + re.escape(v) + r"(?![\w])|\$\{[^}]*(?<![\w$])" + re.escape(v) + r"(?![\w$])", body):
                    return lab
    return ""


def guarded_write_in_text(text, tool, hits_fn, use_roots=False):
    """셸·REPL 글에서 보호 대상(hits_fn 이 찾는 경로)에 쓰려는 것이 있으면 이름표, 없으면 ""."""
    t = _NULL_REDIR.sub(" ", str(text or "").replace("\\\\", "/").replace("\\", "/"))
    hits = hits_fn(t)
    tainted = _tainted_vars(t, hits) if hits else {}
    roots = [m.group(1) for m in _ASSIGN_RE.finditer(t) if MEM_ROOT_RE.search(m.group(2)) and m.group(1) not in tainted] if use_roots else []
    if not hits and not roots:
        return ""
    lab = _func_write_target(t, hits, tainted, roots)
    if lab:
        return lab
    if tool == "REPL":
        subs = [m.group(1) for m in re.finditer(r"\$`([^`]*)`", t)]
        subs += [m.group(2) for m in re.finditer(r"(?:command[\"']?\s*:|\$\()\s*([\"'])(.*?)\1", t, re.S)]
    else:
        subs = [t]
    for sub in subs:
        lab = _shell_write_target(sub, hits_fn(sub), tainted)
        if lab:
            return lab
    return ""


def _skill_hits(text):
    out = []
    for m in SKILL_TEXT_RE.finditer(text):
        p = m.group(0)
        if "/plugins/" in p.lower():
            continue
        full = os.path.expanduser(p)
        if os.path.isabs(full) and not os.path.isfile(full):
            continue  # 아직 없는 스킬 파일(새로 만들기)은 묻지 않는다.
        out.append((m.start(), m.end(), "SKILL.md"))
    return out


def _guard_ok_load():
    try:
        with open(GUARD_OK_FILE, encoding="utf-8") as f:
            d = json.load(f)
        return d if isinstance(d, dict) else {}
    except Exception:
        return {}


def guard_ok_recent(sid, kind, key):
    try:
        t = _guard_ok_load().get(f"{sid}|{kind}|{str(key).lower()}")
        return bool(sid and t and (dt.datetime.now().timestamp() - float(t)) < GUARD_OK_SECONDS)
    except Exception:
        return False


def guard_ok_record(sid, kind, key):
    """사용자가 승인 창에서 허용해 도구가 실제로 돈 뒤(PostToolUse)에만 부른다."""
    if not sid:
        return
    try:
        now = dt.datetime.now().timestamp()
        d = {k: v for k, v in _guard_ok_load().items() if now - float(v) < GUARD_OK_SECONDS}
        d[f"{sid}|{kind}|{str(key).lower()}"] = now
        with open(GUARD_OK_FILE, "w", encoding="utf-8") as f:
            json.dump(d, f, ensure_ascii=False)
    except Exception:
        pass


def _skill_real(path):
    try:
        return os.path.normcase(os.path.realpath(os.path.expanduser(str(path)))).replace("\\", "/")
    except Exception:
        return str(path).replace("\\", "/").lower()


def memory_index_notice(mi):
    """MEMORY.md 색인이 정리 알림 기준을 넘으면 한 줄 안내."""
    try:
        with open(mi, encoding="utf-8-sig") as f:
            k = len([l for l in f.read().splitlines() if l.strip().startswith("- ")])
    except Exception:
        return ""
    if k <= MEMORY_TIDY_LINES:
        return ""
    q = mi.replace(chr(92), "/")
    return (f"{q} 색인이 {k}줄로 정리 기준({MEMORY_TIDY_LINES}줄)을 넘었다. 지금 맡은 작업이 끝나면 메모리마다 유지·중복·옮길 곳(장부·스킬·작업히스토리)·낡음을 가려 "
            "지울 목록과 백업 위치를 사용자에게 한 번에 보여 주고, 명시 승인을 받은 뒤 백업하고 지운다.")


def own_memory_index(cwd):
    """이 세션 프로젝트의 MEMORY.md 경로(설정으로 지정한 폴더, G:·worktree 로 연 세션의 바탕화면 쪽 폴더 포함). 없으면 ""."""
    if not cwd:
        return ""
    cands = []
    d = _configured_memory_dir(cwd)
    if d:
        cands.append(d)
    conf = os.environ.get("CLAUDE_CONFIG_DIR") or os.path.join(os.path.expanduser("~"), ".claude")
    for base in project_bases(cwd):
        cands.append(os.path.join(conf, "projects", project_key(base), "memory"))
    for c in cands:
        mi = os.path.join(c, "MEMORY.md")
        if os.path.isfile(mi):
            return mi
    return ""


def new_folder_text(cwd):
    """작업 폴더(바탕화면 Claude, G: AI작업/Claude) 아래인데 CLAUDE.md·확정기준.md 가 그 폴더와 위 폴더(같은 프로젝트의 바탕화면 쪽 포함)에 없으면 안내."""
    if not cwd:
        return ""
    in_work = False
    for base in project_bases(cwd):
        root = _work_root(base)
        if not root:
            continue
        in_work = True
        for d in _climb(base, root):
            if os.path.isfile(os.path.join(d, "CLAUDE.md")) or os.path.isfile(os.path.join(d, LEDGER_NAME)):
                return ""
    if not in_work:
        return ""
    return ("[새 프로젝트 폴더] 이 폴더에는 CLAUDE.md와 확정기준.md가 없다. 다른 프로젝트의 규칙·스킬·메모리를 그대로 기준으로 삼거나 고치지 않는다. "
            "참고가 필요하면 먼저 사용자에게 묻고, 이 프로젝트의 규칙·결정·영상 제작법은 이 폴더 안에 CLAUDE.md·확정기준.md·제작법 파일로 새로 만들어 관리한다"
            "(사용자 12-14 23:02 지시).")


def hook_lint():
    """PostToolUse(Write|Edit): 지침·메모리 파일을 고친 직후 줄 수와 메모리 색인을 본다."""
    data = read_stdin_json()
    fp = str((data.get("tool_input") or {}).get("file_path") or "")
    n = fp.replace("\\", "/")
    if not n.lower().endswith(".md") or not os.path.isfile(fp):
        return
    # 이 훅은 도구가 실제로 돈 뒤에만 불린다 = 승인 창이 떴다면 사용자가 허용했다. 같은 대상은 30분 동안 다시 묻지 않게 적어 둔다.
    try:
        lcwd = os.environ.get("CLAUDE_PROJECT_DIR") or data.get("cwd") or ""
        fm = foreign_memory_name(fp, lcwd)
        if fm:
            guard_ok_record(data.get("session_id"), "mem", fm)
        elif SKILL_FILE_RE.search(_skill_real(fp)):
            guard_ok_record(data.get("session_id"), "skill", _skill_real(fp))
    except Exception:
        pass
    # 영상 제작법 파일은 이름이 제각각이라(영상-작업-지침.md 등) 맨 위 '종류: 영상 제작법'으로도 본다(20단계 ⑨).
    if not re.search(r"(CLAUDE\.md|확정기준\.md|/memory/[^/]+\.md|/guides/[^/]+\.md|SKILL\.md)$", n, re.I) and not is_video_method(fp):
        return
    # '적용 범위: 기록' 파일은 규칙이 아니라 찾아볼 때만 여는 기록이라 lint_one 이 따지지 않는다.
    msgs = lint_one(fp)
    m = re.search(r"^(.*/memory)/([^/]+\.md)$", n)
    if m and m.group(2) != "MEMORY.md":
        mi = os.path.join(m.group(1), "MEMORY.md")
        if os.path.isfile(mi) and m.group(2) not in read_text(mi):
            msgs.append(f"메모리 파일 {m.group(2)} 이 MEMORY.md 색인에 없다. 색인에 없는 메모리는 다음 세션에 읽히지 않는다. 색인에 한 줄 넣어라. 승인·지적·기다리는 결정이라면 메모리 말고 프로젝트 확정기준.md에 적어라.")
            msgs.append("메모리에는 지금 이 PC·도구·계정·폴더가 어떻게 되어 있는지(사실·도구 사용법)만 둔다. 방금 적은 내용이 앞으로의 행동을 금지·강제하거나 작업 절차를 정하는 것이라면 "
                        "메모리에서 빼고 프로젝트 확정기준.md(기준)나 스킬(승인된 방법)로 옮긴다. 같은 주제 메모리가 MEMORY.md에 이미 있으면 새 파일 대신 그 파일을 합쳐 고친다.")
    if msgs:
        emit_json({"hookSpecificOutput": {"hookEventName": "PostToolUse", "additionalContext": " ".join(msgs)}})


def hook_guard():
    data = read_stdin_json()
    tool = data.get("tool_name", "")
    ti = data.get("tool_input") or {}

    def deny(reason):
        emit_json({"hookSpecificOutput": {"hookEventName": "PreToolUse",
                                          "permissionDecision": "deny",
                                          "permissionDecisionReason": reason}})

    def ask(reason):
        emit_json({"hookSpecificOutput": {"hookEventName": "PreToolUse",
                                          "permissionDecision": "ask",
                                          "permissionDecisionReason": reason}})

    gcwd = os.environ.get("CLAUDE_PROJECT_DIR") or data.get("cwd") or ""
    sid = data.get("session_id")

    def text_guard(text):
        """셸·REPL 글: 다른 프로젝트 메모리나 이미 있는 SKILL.md 가 쓰기의 대상이면 승인 창. 읽기는 통과."""
        try:
            cache = {}

            def mem_hits(t):
                out = []
                for s, e, name in _mem_hits(t):
                    lab = _foreign_label(name, gcwd, cache)
                    if lab:
                        out.append((s, e, lab))
                return out
            fm = guarded_write_in_text(text, tool, mem_hits, use_roots=True) if gcwd else ""
            if fm:
                if not guard_ok_recent(sid, "mem", fm):
                    ask(MEM_REASON.format(name=fm))
                return True
            if guarded_write_in_text(text, tool, _skill_hits):
                ask(SKILL_REASON)
                return True
        except Exception:
            pass
        return False

    if tool in ("Edit", "Write", "MultiEdit", "NotebookEdit"):
        target = str(ti.get("file_path") or ti.get("notebook_path") or "")
        norm = target.replace("\\", "/").lower()
        if "/.handoff/" in norm or norm.startswith(".handoff/"):
            deny("인계 파일(.handoff/)은 직접 고치지 않는다. 플랜 변경은 사용자 요청 시 /handoff의 set-intent, 진행 기록은 /handoff save로만 한다.")
            return
        try:
            fm = foreign_memory_name(target, gcwd)
            if fm:
                if not guard_ok_recent(sid, "mem", fm):
                    ask(MEM_REASON.format(name=fm))
            else:
                real = _skill_real(target)
                if SKILL_FILE_RE.search(real) and "/plugins/" not in real and os.path.isfile(target) and not guard_ok_recent(sid, "skill", real):
                    ask(SKILL_REASON)
        except Exception:
            pass
        return
    if tool == "REPL":
        # REPL 은 code 에 스크립트가 온다. 옛 .handoff 규칙은 Bash·PowerShell 에만 쓰고, 여기서는 메모리·스킬 보호만 본다.
        text_guard(str(ti.get("code") or ""))
        return
    if tool in ("Bash", "PowerShell"):
        raw = str(ti.get("command") or "")
        cmd = raw.replace("\\", "/").lower()
        uses_script = "handoff.py" in cmd
        touches = ".handoff" in cmd or "intent.md" in cmd
        if uses_script:
            if touches and (">" in cmd or "set-content" in cmd or "out-file" in cmd):
                deny("handoff.py 실행과 인계 파일 직접 쓰기를 한 명령에 섞을 수 없다.")
                return
            elif re.search(r"handoff\.py[\"']?\s+set-intent", cmd):
                ask("최초 플랜(intent.md)을 바꾸는 명령이다. 사용자가 직접 요청한 변경인지 확인.")
                return
            elif re.search(r"handoff\.py[\"']?\s+end\b", cmd):
                ask("인계 폴더를 삭제하고 작업을 끝내는 명령이다.")
                return
            text_guard(raw)
            return
        if touches:
            deny("셸 명령으로 .handoff/ 파일을 다루지 않는다. 읽기는 Read 도구, 쓰기는 /handoff 명령(handoff.py)만 쓴다.")
            return
        text_guard(raw)


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("hook-session-start")
    sub.add_parser("hook-context")
    sub.add_parser("hook-guard")
    sub.add_parser("hook-precompact")
    sub.add_parser("hook-lint")
    s = sub.add_parser("snapshot"); s.add_argument("--transcript", required=True); s.add_argument("--sid", default="manual"); s.add_argument("--cwd", default="")
    s = sub.add_parser("start"); s.add_argument("--issue", required=True); s.add_argument("--intent", required=True)
    s = sub.add_parser("set-intent"); s.add_argument("--intent", required=True)
    s = sub.add_parser("save"); s.add_argument("--progress", required=True)
    sub.add_parser("jira-done"); sub.add_parser("end"); sub.add_parser("status")
    a = ap.parse_args()
    if a.cmd.startswith("hook-"):
        try:
            {"hook-session-start": hook_session_start, "hook-context": hook_context, "hook-guard": hook_guard, "hook-precompact": hook_precompact, "hook-lint": hook_lint}[a.cmd]()
        except Exception as e:  # a hook must never break the session
            sys.stderr.buffer.write(f"handoff hook error: {type(e).__name__}: {e}\n".encode("utf-8"))
        return
    if a.cmd == "snapshot":
        r = write_snapshot(a.transcript, a.sid, a.cwd, "수동")
        say(r[0] if r else "없음")
        return
    {"start": cmd_start, "set-intent": cmd_set_intent, "save": cmd_save, "jira-done": cmd_jira_done,
     "end": cmd_end, "status": cmd_status}[a.cmd](a)


if __name__ == "__main__":
    main()
