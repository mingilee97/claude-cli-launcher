# /goal 이 인계·압축 뒤 이어지는지 (작동시험 2026-12-15)

시험한 때: 2026-12-15 08:00~08:25. 시험한 사람: 하위 에이전트(영역 goal-이어받기).

## 먼저 읽을 것 (결론)

- 되는 것: 켜진 goal 은 인계 때 실제 값 그대로 잡힌다. 해제(clear)·달성(met)된 goal 은 되살리지 않는다. 런처 인계 지시가 goal 뒤에 붙어 저장되던 오염은 새 판·옛 판 모두 잘라 낸다. 압축 뒤 복구 글에도 켜진 goal 절이 들어간다.
- 옛 판(12-14 22:05 exe, 3차 수정 전 handoff.py)과 새 판(12-15 07:49 exe, 지금 handoff.py)은 goal 처리가 **같다**. 이번 새 판 수정은 goal 에 손대지 않았다(handoff.py.bak 과 지금 handoff.py 에서 'goal' 이 든 줄을 비교하면 차이 0줄). 그래서 "옛 판에서 깨지고 새 판에서 통과"는 이 두 판 사이에는 없고, 더 옛 exe(12-14 19:18)와 고장 낸 handoff.py 사본으로만 보였다.
- 한계(고칠지는 사용자 결정): 모델 요약 글이 goal 뒤에 섞이면 안 잘림(시험 12) / goal 만으로 연 세션은 압축 복구 글이 안 나옴(19) / 손으로 연 새 세션에는 goal 다시 켜기 안내가 없음(22) / exe 는 tool_result 줄에 인용된 '/goal clear' 를 해제로 읽음(28).
- 못 한 것: 수정 뒤 빌드의 실제 런처가 새 탭에 /goal 을 입력하는 장면(창·실제 세션 필요). 이전에 오염된 빌드로는 실제로 입력된 기록이 있다(시험 21).

## 읽는 법

- 옛 판 = ClaudeLauncher.old-202612150750.exe(12-14 22:05) + handoff.py.bak(3차 수정 전). 새 판 = ClaudeLauncher.exe(12-15 07:49) + 지금 handoff.py.
- exe 시험은 `--carry-test <기록> <폴더> <출력>` 의 맨 끝 `[goal]` 줄. python 시험은 `handoff.py snapshot`(원문 파일의 '켜져 있는 목표' 절)과 `hook-session-start`(stdin 에 source=compact, 압축 복구 글).
- 입력 기록: 가짜는 scratch/goal/tr/*.jsonl, 실제는 ~/.claude/projects 아래(읽기만). 이름 앞 g 는 가짜, r_ 는 실제.
- scratch = C:/Users/lacos/AppData/Local/Temp/claude/2fb1ba73380d3dc4/69502a66-8ecc-4ab4-bc10-8707b901fbbb/scratchpad/goal (아래 '경로').

## 시험표

| # | 시험 | 입력 | 옛 판 | 새 판 | 판정 | 근거 |
|---|---|---|---|---|---|---|
| 1 | goal 하나 켬 | g1_set (명령줄 + goal_status sentinel) | exe [goal]=69자 원문, py 복구 글에 '## 켜져 있는 목표 (/goal 원문, 이것이 완료 기준이다)' | 같음 | 통과 | out/old.carry-test.g1_set.txt, new.carry-test.g1_set.txt 끝줄 [goal]; out/new.compact.g1_set.txt |
| 2 | 켰다가 /goal clear (사용자 줄) | g2_clear, g2c(Clear), g2d(off) | (없음), 복구 글에 goal 절 없음 | 같음 | 통과 | out/*.carry-test.g2*.txt = "(없음)", compact hdr=false |
| 3 | 실제 형식의 clear (goal_status met:true + type:system 명령 줄 + "Goal cleared") | g2r_realClear | (없음) | 같음 | 통과 | 실제 기록 59d84083 10774~10776줄이 이 형식(명령 줄이 type user 가 아니라 system). exe 는 type user 만 보지만 met:true 로 해제됨 |
| 4 | 달성(met:true) 뒤 인계 | 실제 r_26a6ecb3, r_48dbc57c, r_c31e61eb, 가짜 g2b | (없음) | 같음 | 통과 | 위 실제 기록의 마지막 goal_status 가 met:true (ev.py 출력) |
| 5 | 두 번 바꿈 | g3_two(A→B), g3b(A→clear→B), g3c(A→B→clear), g3r(실제 형식 clear 뒤 B) | B, B, (없음), B | 같음 | 통과 | 마지막 값만 남고 clear 가 마지막이면 없음 (out/*.carry-test.g3*.txt) |
| 6 | 새 goal 명령만 있고 goal_status 는 아직 없음 | g3d (A 설정 뒤 B 명령만) | A 가 남음 | 같음 | 한계(낮음) | goal 값은 goal_status 에서만 읽는다. 실제 기록은 goal_status 가 명령 줄과 같은 초에 먼저 써짐(c37218c4 13·15줄, 48dbc57c 698·699줄, 59d84083 4406·4407줄)이라 실제 영향은 확인 못 함 |
| 7 | goal_status 만 있고 명령 줄은 없는 기록(이어 열기) | g9 | 켜짐 | 같음 | 통과 | out/*.carry-test.g9*.txt |
| 8 | clear 뒤에 낡은 goal_status(met:false)가 또 나오는 경우 | g14 | 되살아남 | 같음 | 확인 못 함 | 실제 기록은 해제 뒤 goal_status 가 더 안 나옴(59d84083 10774 뒤 없음). 가짜로만 되살아남을 확인 |
| 9 | "Goal paused" 안내가 나온 goal | g12_paused (system informational) | goal 유지 | 같음 | 통과(해석) | 일시중지는 해제가 아니라서 인계 때 다시 켠다. 사용자 의도에 맞는지는 사용자 확인 필요 |
| 10 | 런처 인계 지시가 goal 뒤에 붙어 저장된 오염 | g4a, g4b, g4c(꼬리만), 실제 r_fafe42fa(goal_status 2785자) | goal 69자 / 69자 / (없음) / 1262자 (깨끗) | 같음 | 통과 | out/old|new.carry-test.g4*.txt, r_fafe42fa. **옛 판에서 옳은 이유로 깨지는지**: 12-14 19:18 빌드와 01:49 빌드 exe 는 g4a 148자, g4b 110자, g4c 148자, r_fafe42fa 2785자로 꼬리가 남고 21:03 빌드부터 69자·69자·(없음)·1262자로 깨끗하다 (out/o202612141918.carry-test.*.txt, o202612140149.*, o202612142103.*). python 은 clean_goal 을 무력화한 사본(goal/handoff_nofix.py)이 g4a 148자·g4b 110자·g4c 꼬리 그대로·r_fafe42fa 2785자로 오염, 지금 판은 깨끗(g4c 는 없음) |
| 11 | 이전 스냅숏의 오염된 처음 의도 이어받기 | chain1 (옛 스냅숏에 '[/goal] 목표 + [런처 인계]…' 있음) | handoff.py.bak 도 꼬리 없이 goal 원문만(goal/snap-chain-old/chain1.md) | '처음 의도'가 goal 원문만 | 통과 | 현재 handoff.py → 꼬리 없음, 고장 사본 → 꼬리 남음 (실행 출력: snap-chain/chain1.md, snap-chain-nofix/chain1.md) |
| 12 | 모델 요약 글이 goal 뒤에 섞임 | g4d(영문 "This session is being continued… Summary:"), g4e("## 요약 모델이 쓴 요약…" 뒤에 [압축 뒤 복구]) | 207자·111자 그대로(요약 일부 남음) | 같음 | **미흡** | 자르는 표시는 5개(`[런처 인계]`, `이전 세션에서 넘겨받은 인계 기록입니다`, `[세션 메시지`, `<<<HANDOFF`, `[압축 뒤 복구]`, Program.cs 4112, handoff.py 333)뿐이다. 모델 요약이 섞인 실제 사례는 못 찾음(실제 오염 5건은 모두 런처 인계 지시 꼬리) |
| 13 | 정당한 goal 글에 표시 문구가 들어 있음 | g4f ('…[세션 메시지 양식]…') | "고객에게 보낼"(7자)로 잘림 | 같음 | 한계(낮음) | 표시 앞까지만 남기는 방식의 부작용. 실제 사례는 확인 못 함 |
| 14 | 아주 긴 goal | g5_long5k(3,899자), g5_long20k(24,999자) | 전부 유지 | 같음 | 한계 | 복구 글(압축 뒤)은 1,200자 + " …"로 잘림(handoff.py 817, 6000자 예산의 1/5). **Claude Code 는 /goal 조건 4001자부터 거부**한다(4000자까지 허용, 시험 24). 런처는 길이를 안 본다(Program.cs 3737)지만 실제 기록의 goal 은 4000자 이하라 실제로는 안 걸림 |
| 15 | 여러 줄·따옴표·역슬래시 goal | g6_multiline | 원문 그대로 | 같음 | 통과 | 런처가 다시 켤 때는 줄바꿈을 한 칸으로 합친다(Program.cs 3737). 합친 글이 원문과 의미가 같은지는 사용자 글에 달림 |
| 16 | goal 안에 '<' 가 있음 | g13_lt | 22자 그대로 | 같음 | 통과 | goal 값은 JSON condition 에서 읽어 영향 없음. 명령 줄 정규식은 '<' 에서 끊김(실제 fafe42fa 225줄 오염 명령은 args 를 못 읽음) |
| 17 | 압축(/compact) 뒤 복구 글에 goal | hook-session-start source=compact, 위 입력 전부 | goal 절 있음/없음이 시험 1~16 판정과 같음 | 같음 | 통과 | out/*.compact.*.txt. 처음 의도가 곧 goal 이면 '- 위 처음 의도와 같은 글이다. 이것이 완료 기준이다.'(r_c37218c4, r_fafe42fa, r_68a34828, r_db3b1766) |
| 18 | 압축 뒤 goal 이 살아 있는가(Claude Code 쪽) | 실제 기록 compact_boundary 다음 줄들 | - | - | 확인됨 | 59d84083 압축 7257 → goal_status(sentinel) 7274, 48dbc57c 4320 → 4337, be7b0607 8546 → 8564·14468 → 14486. 압축 뒤 Claude Code 가 goal 을 다시 기록하므로 goal 자체는 유지되고, 복구 글은 알려 주는 역할 |
| 19 | goal 만으로 일을 맡긴 세션(다른 사용자 말·규칙·스킬 없음) | g15_goalOnly, 그리고 실제 형식 hl_active(헤드리스로 만든 실제 기록에서 마지막 goal_status 줄을 뺀 것, 같은 결과 NOSNAP) | python snapshot "없음", 압축 훅 출력 비어 있음, exe [goal] 은 잡음 | 같음 | **한계(실제 가능)** | write_snapshot 이 사용자 말·규칙·스킬이 없으면 None(handoff.py 614~617). 그래서 '/goal 로만 일을 맡겼으면 그 원문이 처음 의도'(639~641)에 닿지 않고 압축 복구 글이 안 나온다. 인계(exe)는 goal 절을 따로 붙여서 영향 없음 |
| 20 | 새 세션이 '/goal 을 다시 켜라'는 안내를 받는가 | 코드 읽기 + 실제 인계 기록 5건(handoff/*.md) | 인계 기록에 '## 켜져 있던 목표 (/goal)… 런처가 새 세션 첫 차례가 끝나면 같은 문구로 /goal 을 다시 켠다. 원문: > …' 절이 붙음. 첫 지시(FirstInstruction)에는 goal 언급 없음 | 같음 | 통과(설계대로) | Program.cs 4380, 4287~. 모델이 켜는 게 아니라 런처가 입력한다. 실제 인계 기록 5건 중 4건(기록 파일 시각 12-14 11:20·13:40·14:32·16:17)은 이 절이 2874자로 오염됨, 09:08 건만 깨끗. 수정(21:03 빌드) 뒤 goal 이 있는 실제 인계 기록은 없다 |
| 21 | 런처가 새 탭에 /goal 을 실제로 입력하는가 | 실제 fafe42fa 새 세션 기록 | - | - | 수정 전 빌드로는 확인됨, 새 판은 미시험 | 07:19:07 첫 답 끝 → 07:19:08 goal_status(sentinel) → /goal 명령 줄(type user) → "Goal set: …" → "A session-scoped Stop hook is now active…" (14·224~227줄). 단 이때 goal 조건은 오염된 2785자였다(명령 줄 전체는 2913자). 새 판은 창이 있어야 해서 못 돌림 |
| 22 | 인계 버튼 없이 손으로 연 새 세션 | 코드 읽기(handoff.py prior_work_text 1321~1412) | goal 안내 없음 | 같음 | 한계 | 앞 작업 안내에 goal 이 없다(앞 원문 파일 경로만 알려줌, 그 파일에는 '켜져 있는 목표' 절이 있음). 실행 시험 안 함 |
| 23 | 다시 켜기의 약한 고리 | 코드 읽기(Program.cs 487, 3734~3740, 4443) | - | - | 한계(코드로만) | PendingGoal 은 메모리에만 있다(런처 재시작·탭 닫기면 사라짐). 한 번만 시도하고(null 로 바꾼 뒤 TypeLine) 탭 입력 연결이 없으면 조용히 실패. 실행 못 함 |
| 25 | 실제 '설정 뒤 해제' 기록 | 실제 r_59d84083 (goal_status 50줄, 마지막 met:true, 뒤따른 /goal clear 가 type system) | exe (없음), py 없음 | 같음 | 통과 | out/old|new.carry-test.r_59d84083.txt, snap*/r_59d84083.md 의 '## 켜져 있는 목표' = 없음 |
| 26 | 과제에 적힌 실제 기록 중 goal 이 없는 것 | r_3ab8603e, r_434626da, r_054940e1 | exe (없음), py 없음 | 같음 | 통과 | 세 기록의 goal_status 는 0줄. '/goal' 명령 태그는 tool_result 줄 안 인용(3ab8603e 3줄, 054940e1 1줄)이다. 즉 이 셋은 실제로 goal 을 쓴 기록이 아니다 |
| 27 | --carry-test2 (고정 기준 + 원문 + goal) | g1_set, g4a, r_fafe42fa, g2r_realClear | [goal] 69자 / 69자 / 1262자 / (없음) | 같음 | 통과 | out/*.carry-test2.*.txt. 옛 exe 도 현재 ~/.claude/handoff/handoff.py 를 부른다(RunSnapshot 에 고정, Program.cs 4124 근처). 그래서 이 줄은 '옛 exe + 새 python'이다. '처음 의도'는 r_fafe42fa 에서 '[/goal] …'(1272자, 꼬리 없음) |
| 28 | goal 이 켜진 채 tool_result 줄이 '/goal clear' 태그를 인용 | g16_toolresultClear (설정 → tool_result 줄에 `<command-args>clear</command-args>` 인용, 그 뒤 goal_status 없음) | exe (없음), py goal 유지(69자) | 같음 | **어긋남** | exe ActiveGoal 은 `"type":"user"`+명령 태그만 보므로 tool_result 줄(type user)을 해제로 읽는다(Program.cs 4103~4105). handoff.py 는 tool_result 를 건너뛴다. 해제 직후 goal_status 가 또 나오면 되살아나 가려진다(위 처음 g16 시도). 실제로 겪은 사례는 못 찾음 |
| 24 | **헤드리스 `claude -p` 로 /goal 재현** | claude 2.1.330, haiku, --restricted | - | - | 일부 재현 | 아래 '헤드리스' 절 |

## 헤드리스(claude -p) 시도 결과

- 되는 것: `/goal`(인자 없음) → "No goal set. Usage: `/goal <condition>`" (out/hl5.jsonl). `/goal <조건>` → 설정되고 모델이 바로 일함 (out/hl6.jsonl 결과 "목표를 설정했습니다: … GOALTEST-OK").
- 기록 형식이 대화형과 같다: goal_status(sentinel, met:false) → user `<command-name>/goal</command-name>…<command-args>조건</command-args>` → user "A session-scoped Stop hook is now active with condition: …" (hltr/hl_real.jsonl 3~6줄). 로그인이 없는 scratch 설정(CLAUDE_CONFIG_DIR)으로 돌려 API 오류가 나면 goal_status(met:true)가 한 줄 더 써진다. 그 기록에서 마지막 줄을 뺀 사본(hltr/hl_active.jsonl)을 옛·새 exe 에 넣으면 둘 다 1265자 goal 을 잡고, 그대로(hl_metdone)는 둘 다 (없음).
- **4000자 한도 실측**: 조건이 4001자부터 "Goal condition is limited to 4000 characters (got 4001)"로 거부되고 기록이 안 남는다. 3,999자·4,000자는 통과(로그인이 없어 'Not logged in'까지 감), 3,903자는 설정 기록이 남음.
- 함정: Git Bash 가 `claude -p "/goal"` 의 /goal 을 'C:/Program Files/Git/goal' 로 바꿔 버린다. MSYS_NO_PATHCONV=1 을 줘야 한다(처음 두 번이 이 때문에 헛돎).
- 못 하는 것: 런처가 PTY 에 /goal 을 입력하는 장면, Stop hook 이 막다가 멈추는 흐름(Goal paused), 인계 뒤 다시 켜기 전체, /goal clear 의 해제 형식(-p 마다 새 세션이라 앞선 goal 이 없다. 형식은 실제 기록 59d84083 으로 확인).
- 실제 모델 호출은 haiku 로 5번(hl1·hl2·hl3·hl4·hl6; hl3·hl4 는 Git Bash 가 /goal 을 경로로 바꿔 엉뚱한 질문이 나갔다. hl5 는 모델 호출 없는 local 명령) 했고 --no-session-persistence 라 기록은 안 남았다. 설정 파일은 --restricted 로 무시했다.

## 남긴 파일·건드린 곳

- 실제 handoff.py·settings.json·장부·플랜·메모리·런처-실시험-r1 원본은 고치지 않았다. exe 는 scratch 에 복사해 `--carry-test`·`--carry-test2` 로만 실행했다(창 없음). 실제 런처(pid 23804)는 건드리지 않았다.
- 실제 ~/.claude/handoff/snapshots 에는 쓰지 않았다(HANDOFF_SNAP_DIR 를 scratch 로 줌, 시험 뒤 find 로 08:05 이후 새 파일 없음 확인). 런처 logs/handoff.log 도 그대로(exe 가 scratch 에서 돌아 로그도 scratch/goal/exe/ 쪽).
- ~/.claude/projects 에는 'scratchpad-goal' 이 든 폴더가 없다(ls | grep 개수 0, 헤드리스는 --no-session-persistence 또는 scratch 설정). 시험 중 바뀐 다른 파일: ~/.claude/.credentials.json, ~/.claude/.last-cleanup, ~/.claude/backups/.claude.json.backup.*(5개), ~/.claude.json 은 귀속 확인 못 함(실행 중인 실제 세션·다른 에이전트도 쓴다. 내 실제 설정 헤드리스 호출 5번이 로그인 정보를 갱신했을 수는 있으나 확인 못 함).
- scratch 공용 폴더(scratchpad 바로 아래)에 처음 몇 번 시험 파일(exe/new.exe, exe/old.exe, tr/, out/, ev.py, cmdshow.py, snap/, proj/)을 만들었고 다른 에이전트의 파일과 섞였다(exe/new.exe·old.exe 는 같은 내용으로 다른 에이전트가 덮어쓴 흔적이 있다). 이후는 scratchpad/goal/ 아래에서만 했다.

## 경로 (scratch = scratchpad/goal)

- 가짜 기록: tr/*.jsonl (g1_set … g15_goalOnly, chain1). 실제 기록은 읽기만.
- 결과 출력: out/ (old|new.carry-test.<이름>.txt, old|new.snap/compact.<이름>.txt, o20261214….carry-test.*, hl*.jsonl)
- 스냅숏 출력: snap/(새), snap-old/(옛), snap-nofix/, snap-chain*/
- 헤드리스: hltr/hl_real.jsonl, hl_len1262·3899.jsonl, hl_active.jsonl, hl_metdone.jsonl
- 시험 도구: ev.py(goal 사건 목록), handoff_nofix.py(clean_goal 무력화 사본), exe/{old,new,o2026…}.exe
