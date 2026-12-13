// agy(제미나이) 훅: 런처가 띄운 터미널에서 돈 agy일 때만 런처 상태 파일을 쓴다.
// 런처 밖에서 돈 agy면 아무것도 하지 않는다. 훅이 실패하면 agy가 도구 실행을 멈추므로, 어떤 경우에도 0으로 끝낸다.
//  - 제미나이 탭(CLAUDE_LAUNCHER_KIND=gemini): status/<탭>.json(클로드 상태줄과 같은 꼴), status/<탭>-busy, cache/gemini-sessions.json
//  - 클로드 탭이 부른 agy: status/<탭>-gem-agents.json 에 에이전트 카드
const fs = require('fs'), path = require('path');
const WINDOW = 512000; // agy 대화 기록(.db)에서 본 컨텍스트 창 크기. 공개 문서로 확인한 값은 아니다.
try { main(); } catch (e) { try { log('error ' + (e && e.stack || e)); } catch (_) {} }
process.exit(0);

function log(s) {
  const dir = process.env.CLAUDE_LAUNCHER_DIR; if (!dir) return;
  fs.appendFileSync(path.join(dir, 'cache', 'gemini-hook.log'), new Date().toISOString() + ' ' + s + '\n');
}
function readJson(f, d) { try { return JSON.parse(fs.readFileSync(f, 'utf8')); } catch (_) { return d; } }
function writeJson(f, o) { const tmp = f + '.' + process.pid + '.tmp'; fs.writeFileSync(tmp, JSON.stringify(o)); fs.renameSync(tmp, f); }

// 대화 기록(transcript_full.jsonl)에서 마지막 모델 응답의 토큰을 읽는다. 입력 = input_tokens + cache_read_tokens.
function lastUsage(tp) {
  let out = 0, last = null;
  try {
    const lines = fs.readFileSync(tp, 'utf8').split('\n');
    for (const l of lines) {
      if (!l.includes('"PLANNER_RESPONSE"')) continue;
      try { const j = JSON.parse(l); if (j.input_tokens != null) { last = j; out += j.output_tokens || 0; } } catch (_) {}
    }
  } catch (_) {}
  return last ? { input: (last.input_tokens || 0) + (last.cache_read_tokens || 0), cached: last.cache_read_tokens || 0, out, model: last.model } : null;
}
function effortOf(model) { const m = /-(low|medium|high|xhigh|max)$/.exec(model || ''); return m ? m[1] : null; }
function pretty(model) {
  if (!model) return null;
  const m = /^gemini-([\d.]+)-([a-z]+)/.exec(model);
  return m ? 'Gemini ' + m[1] + ' ' + m[2][0].toUpperCase() + m[2].slice(1) : model;
}

function main() {
  const key = process.env.CLAUDE_LAUNCHER_TAB, dir = process.env.CLAUDE_LAUNCHER_DIR;
  if (!key || !dir || !/^[\w-]+$/.test(key)) return;
  const ev = process.argv[2] || '';
  let inp = {}; try { inp = JSON.parse(fs.readFileSync(0, 'utf8') || '{}'); } catch (_) {}
  const st = path.join(dir, 'status'); fs.mkdirSync(st, { recursive: true }); fs.mkdirSync(path.join(dir, 'cache'), { recursive: true });
  const conv = inp.conversationId || '';
  if (process.env.CLAUDE_LAUNCHER_KIND === 'gemini') tabEvent(dir, st, key, ev, inp, conv);
  else agentEvent(st, key, ev, inp, conv);
}

function tabEvent(dir, st, key, ev, inp, conv) {
  const busy = path.join(st, key + '-busy');
  const planId = process.env.CLAUDE_LAUNCHER_PLAN || conv;
  if (ev === 'SessionStart' && conv) {
    // 세션 목록: 대화 ID, 작업 폴더, 첫 요청, 플랜 ID를 남긴다(이어 열기와 플랜 칸이 쓴다).
    const f = path.join(dir, 'cache', 'gemini-sessions.json');
    const all = readJson(f, {});
    const old = all[conv] || {};
    all[conv] = { id: conv, cwd: inp.cwd || old.cwd, first: old.first || (inp.lastUserInput || '').slice(0, 300), plan: old.plan || planId,
      model: inp.modelName || old.model, time: Date.now() };
    writeJson(f, all);
  }
  if (ev === 'PreInvocation' && !fs.existsSync(busy)) fs.writeFileSync(busy, '1');
  // 첫 요청이 런처 안내문이면, 사용자가 처음 보낸 요청으로 바꿔 세션 제목에 쓴다.
  if (ev === 'PreInvocation' && conv && inp.lastUserInput && !String(inp.lastUserInput).startsWith('[런처 안내]')) {
    const f = path.join(dir, 'cache', 'gemini-sessions.json'); const all = readJson(f, {});
    if (all[conv] && (!all[conv].first || all[conv].first.startsWith('[런처 안내]'))) { all[conv].first = String(inp.lastUserInput).slice(0, 300); writeJson(f, all); }
  }
  if (ev === 'Stop' && inp.fullyIdle !== false) { try { fs.unlinkSync(busy); } catch (_) {} touchSession(dir, conv); }
  // 도구 이벤트마다 대화 기록 전체를 읽으면 기록이 커질수록 도구 실행이 늦어진다(감사 14번). 차례 시작·끝에서만 사용량을 다시 센다.
  const u = inp.transcriptPath && !/ToolUse$/.test(ev) ? lastUsage(inp.transcriptPath) : null;
  const f = path.join(st, key + '.json');
  const prev = readJson(f, {});
  const model = inp.modelName || (u && u.model) || (prev.model && prev.model.id);
  const o = Object.assign({}, prev, {
    kind: 'gemini', session_id: planId, conversation_id: conv || prev.conversation_id, transcript_path: inp.transcriptPath || prev.transcript_path,
    cwd: inp.cwd || prev.cwd, model: { id: model, display_name: pretty(model) }, effort: { level: effortOf(model) }, _at: Date.now() });
  if (u) {
    o.context_window = { total_input_tokens: u.input, context_window_size: WINDOW, used_percentage: Math.round(u.input * 1000 / WINDOW) / 10, estimated_window: true };
    o.prompt_cache = { kind: 'gemini', caching_observed: true, hit_ratio: u.input > 0 ? u.cached / u.input : 0 };
    o.tokens = { output: u.out };
  }
  writeJson(f, o);
}
function touchSession(dir, conv) {
  if (!conv) return;
  const f = path.join(dir, 'cache', 'gemini-sessions.json'); const all = readJson(f, {});
  if (all[conv]) { all[conv].time = Date.now(); writeJson(f, all); }
}

// 클로드 세션이 Bash로 부른 agy: 에이전트 칸에 제미나이 카드로 보인다.
function agentEvent(st, key, ev, inp, conv) {
  if (!conv) return;
  const f = path.join(st, key + '-gem-agents.json');
  const d = readJson(f, { agents: [] }); const list = Array.isArray(d.agents) ? d.agents : [];
  let a = list.find(x => x.id === conv);
  if (!a) { a = { id: conv, type: 'gemini', status: 'running', startedAt: Date.now(), endedAt: null, description: (inp.lastUserInput || '제미나이').replace(/\s+/g, ' ').slice(0, 80), doing: '' }; list.push(a); }
  a.at = Date.now(); // 마지막 소식 시각: 런처가 소식이 끊긴 카드를 끝난 것으로 본다.
  a.model = inp.modelName || a.model; a.effort = effortOf(a.model);
  if (ev === 'PreToolUse' && inp.toolCall) { const tc = inp.toolCall; a.doing = (tc.args && tc.args.toolSummary) || tc.name || ''; }
  if (ev === 'PreInvocation' && a.status !== 'running') { a.status = 'running'; a.endedAt = null; }
  if (ev === 'Stop' && inp.fullyIdle !== false) { a.status = inp.error ? 'failed' : 'completed'; a.endedAt = Date.now(); a.doing = ''; }
  const u = inp.transcriptPath && !/ToolUse$/.test(ev) ? lastUsage(inp.transcriptPath) : null;
  if (u) { a.tokens = u.input; a.size = WINDOW; a.out = u.out; }
  // 오래된 카드는 정리한다: 끝난 지 6시간 넘은 것, 그리고 30개를 넘는 것.
  const now = Date.now();
  d.agents = list.filter(x => !(x.endedAt && now - x.endedAt > 6 * 3600 * 1000)).slice(-30);
  writeJson(f, d);
}
