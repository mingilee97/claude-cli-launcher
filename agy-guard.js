// PreToolUse 훅: agy(제미나이)를 이름으로 통째로 끄는 명령을 막는다.
// 이름으로 끄면 런처의 제미나이 탭까지 모두 죽는다(2026-12-06 확인). 끌 agy는 PID로만 끈다.
let raw = '';
process.stdin.setEncoding('utf8');
process.stdin.on('data', c => raw += c);
process.stdin.on('end', () => {
  let cmd = '';
  try { const j = JSON.parse(raw); cmd = String((j.tool_input && (j.tool_input.command || j.tool_input.code)) || ''); } catch (_) { process.exit(0); }
  // 명령 자리(줄 맨 앞, ; & | ( ` 뒤, $( 뒤)에 올 때만 본다. 커밋 메시지 같은 글 속 언급은 막지 않는다.
  const S = '(?:^|[;&|(\x60{]\\s*|\\$\\(\\s*)\\s*';
  const pats = [
    S + 'taskkill(?:\\.exe)?\\b[^\\n;&|]*?\\/{1,2}IM\\s+["\']?agy(?:\\.exe)?\\b',
    S + '(?:Stop-Process|spps|kill)\\b[^\\n;|]*?-(?:Name|ProcessName)\\s+["\']?agy\\b',
    S + 'Get-Process\\s+(?:-Name\\s+)?["\']?agy\\b[^\\n]*\\|[^\\n]*(?:Stop-Process|\\.Kill\\(\\))',
    S + '(?:pkill|killall)\\s+(?:-\\S+\\s+)*["\']?agy\\b',
    S + 'wmic\\b[^\\n]*name\\s*=\\s*["\']?agy(?:\\.exe)?["\']?[^\\n]*\\b(?:delete|terminate)\\b',
  ].map(p => new RegExp(p, 'im'));
  if (pats.some(p => p.test(cmd))) {
    process.stderr.write('막힘: agy를 이름으로 끄면 런처에 열린 제미나이 탭까지 모두 꺼집니다. 직접 띄운 agy의 PID를 확인해서 PID로만 끄세요(예: Stop-Process -Id 1234 또는 taskkill /PID 1234 /T /F).');
    process.exit(2);
  }
  process.exit(0);
});
