# AI Studio <-> Antigravity Hookless Workflow Compatibility Layer (`BP_AISTUDIO_ANTIGRAVITY_COMPAT_LAYER`)

> STYLE|symbolic-EN

## 0. Meta & Lineage
BP_META|id=BP_AISTUDIO_ANTIGRAVITY_COMPAT_LAYER|format=full|domain_vec=ai-ml:1.00,software:1.00,ux-product:1.00|door=1-way|tier=T3|status=DONE|h1_wave=W62

## 1. Value & Non-Goals
VALUE|Raise `ai-studio-cloud` deterministic workflow/QA/governance parity from ~35% (ad-hoc manual CLI, full-repo noisy gitless scans, skipped blueprint/QA/co-evolve/ship gates) to >=95% of Antigravity deterministic gates via 2-rail `preflight`/`postflight` (`<=150ms` gitless turn diff, `<=25L` output) w/ 0 regressions on Antigravity (`116/116` baseline tests preserved).
WARDLEY|Commodity: Python 3 stdlib (`difflib`,`hashlib`,`os.walk`,`json`,`re`,`subprocess`); Product reuse: `host_context.py`, `complexity_triage.py`, `blueprint_engine.py`, `verify_universal.py`, `qa_gate.py`, `meta_governance.py`, `token_governor.py`, `self_evolve.py`; Genesis custom: `hookless_compat.py` gitless turn snapshot/diff + single-thread adversarial cold-pass protocol.
NON_GOAL|NEVER fake multi-agent subagent spawns or pretend `hooks.json` auto-fires inside AI Studio; explicitly expose `has_native_hooks=false`, `has_subagents=false`, `execution_mode=hookless-single-agent`.
NON_GOAL|NEVER modify CavernizeAndroid C# files in W62 (`0` `.cs` files edited; Turn 1 audio/library bugs remain queued for next turn).
NON_GOAL|NEVER add third-party pip/npm dependencies, create `.git` inside `/app/applet`, or breach `file_budget_limits` (`<=920` fail / `999` cap) or `token_budget` doc ratchets.

## 2. Live SOTA & Blind Morphogenesis
SOTA_SOURCES|Audited Antigravity `hooks.json` (7 lifecycle hooks), `verify_universal.py` (`get_changed_files`/`get_added_lines` gitless fallback scanning ~700 untouched files), `host_context.py`, `qa_gate.py`, `meta_governance.py`, `token_governor.py`, & `AGENTS.md` Sec 0/3; naive gitless fallbacks fail because `!has_git` causes whole-repo false positives & scattered manual commands cause >40% gate omission across turns.
TRIZ_CONTRADICTION|Increasing governance & adversarial QA enforcement on hookless single-agent hosts vs increasing CLI/token friction & whole-repo scan noise -> TRIZ #5 (Merging) + #10 (Prior Action): collapse 10 scattered checks into 2 deterministic turn-bracket rails (`plan_tool.py preflight` pre-edit snapshot+triage+blueprint; `plan_tool.py postflight` exact snapshot-diff static/QA/co-evolve/gov/token gates + inline cold-pass critique + host-adapted `SHIP_CMD|`).
CANDIDATE|A|Prompt-only checklist in `AGENTS.md` listing 10 manual commands (`blueprint match`, `verify_universal`, `qa verify-contracts`, `co_evolve`, `closeout`, `ship`) w/ 0 code changes.
REJECTED_BECAUSE|A|Fails under context compaction/long sessions (>40% omission observed) && leaves `verify_universal.py` gitless `get_changed_files()` scanning ~700 untouched files & `get_added_lines()` dumping entire files into `diff_rules`/`key_parity_rules`.
CANDIDATE|B|Initialize shadow `.git` repo inside `/app/applet` + background filesystem hook daemon mirroring `hooks.json`.
REJECTED_BECAUSE|B|Adds >=15 MB `.git` object bloat inside workspace, risks infinite edit loops w/ `live_sync_watcher.py` & preview server, && breaks strict `file_budget` / mirror assumptions on AI Studio containers.
CANDIDATE|C|Universal pure-stdlib `hookless_compat.py` storing lightweight stat+text turn baselines outside workspace (`/tmp/.dfp_turn_state/<ws_sha12>/`), feeding exact `added_lines_override` into `verify_universal.run_static_checks()`, extending `host_context.detect_host()` w/ honest capability flags, && wiring `plan_tool.py preflight|postflight`.
WINNER|Candidate C dominates A & B: `0` extra files inside repo workspace, exact turn-scoped `created/modified/deleted` + unified added-line hunks in `<=150ms`, deterministic exit-code-1 blocking on T0/T1 regressions, honest single-thread cold-pass adversarial critique (`ADVERSARIAL_SELF_REVIEW|`), && 0-overhead backward compatibility on Antigravity.

## 3. Cold-Ctx Red-Team, Pre-Mortem & Kill Criteria
PREMORTEM|T+6mo|On gitless AI Studio after container restart (wiping `/tmp`), agent invokes `postflight` without running `preflight` first -> naive diff engine sees `0` changed files and returns `PASS`, allowing broken syntax, doc-ratchet breach, or broken QA contracts to ship.
THREAT|Silent snapshot-missing bypass, recursive `postflight -> run_plugin_tests -> postflight` fork loop, cross-workspace `/tmp` state collision, OR stale blueprint pass on T2+ code edits -> Defense: workspace-hash isolated state dir (`/tmp/.dfp_turn_state/<sha12>/`, overridable via `DFP_TURN_STATE_DIR`), explicit `SNAPSHOT_MISSING|FALLBACK_STATIC_SCAN` fallback running safe workspace checks when snapshot absent on gitless host, `PLANNER_RUNNING_PLUGIN_TESTS=1` recursion guard, & strict `rc=1` exit on any T0/T1 failure.
KILL|K1|Turn snapshot/preflight latency regression|`preflight_ms > 500ms` on ~700-file workspace|W62 unit bench + live dogfood|Skip binaries & files `>512KB` from text cache; keep stat+sha256 fast-path.
KILL|K2|Antigravity hook or test regression|`existing_tests_fail > 0 || session_start_chars > 1200c`|`run_plugin_tests.py --fast` + `token-audit`|Revert `host_context.py` / `verify_universal.py` delta immediately.
KILL|K3|Governance doc token-ratchet breach|`AGENTS.md > 19842c || rules/AGENTS.md > 15275c`|`plan_tool.py token-audit`|Compress redundant phrasing in-place so net delta stays `<=0c` below cap.
KILL|K4|Coherence, monolith, or T0 canary breach|`coherence_fails > 0 || canary_kill_rate < 1.00 || coherence_engine_lines > 450L`|`coherence check --local` + `coherence canary`|Run `coherence sync --local` && keep `coherence_engine.py` untouched (`448L<=450L`).

## 4. Invariants, Budgets & QAS
BUDGET|latency=preflight<=500ms,diff<=150ms,postflight_static<=2500ms|mem<=32MB|cost=0_external_deps,0_repo_tmp_files,<=25L_stdout|degraded_floor=missing_snapshot_runs_safe_fallback_scan_with_explicit_warn_never_silent_pass
PLANES|offline=preflight_snapshot+triage+bp_match+lessons|rt=0ms_extra_hook_overhead_on_antigravity_and_<=150ms_turn_diff|async=postflight_static+qa_contracts+co_evolve+gov+token+cold_pass_critique+ship_cmd
QAS|Q1|Gitless workspace (`!has_git`) executes `preflight`, creates+modifies+deletes files, then runs `postflight`|isolated tmp workspace w/o `.git`|`postflight` computes exact 3-way delta (`created`/`modified`/`deleted`) & exact added-line hunks `(line_no,text)` ignoring untouched files|`precision == 1.00 && recall == 1.00 && diff_ms <= 150ms`|`python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast`
QAS|Q2|Inject broken `.py` syntax, `diff_rules` violation, pending `EXTRA_REQUESTS.md`, OR missing/sub-85 blueprint on T2+ code edit in gitless workspace|isolated tmp workspace|`postflight` blocks w/ actionable `[FAIL]` line and non-zero exit code|`catch_rate == 1.00 && rc == 1`|`python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast`
QAS|Q3|Live dogfooding on `/app/applet` (`ai-studio-cloud`) after W62 rollout|Cavern workspace on `ai-studio-cloud`|`preflight` emits `<=25L` w/ `mode=hookless-single-agent`; `postflight` runs static+QA+co_evolve+gov+token+`ADVERSARIAL_SELF_REVIEW|`+`SHIP_CMD|` w/ `0` fails|`rc == 0 && preflight_lines <= 25 && token_audit_ok == true`|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py preflight --prompt "verify compat layer" && python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py postflight --no-sync --no-plugin-tests`
QAS|Q4|Cross-host capability & parity check (`antigravity-termux`, `ai-studio-cloud`, `ci-runner`)|Cavern repo + synthetic host envs|`detect_host()` reports honest `has_native_hooks`/`has_subagents`/`execution_mode`; all `116+` tests, `coherence check --local`, `coherence canary`, `host-audit`, `co_evolve.py --check`, & `file_budget_guard.py --check` pass|`fails == 0 && canary_kill_rate == 1.00 && repo_files <= 920`|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py closeout --no-sync`

## 5. Epistemic Wave-0 Spikes
SPIKE|S1|VoI=0.35*High|Verify gitless stat+text snapshot latency on ~700-file Cavern workspace && `added_lines_override` compatibility across all 22 `@verify_check` checks in `verify_universal.py` without breaking existing callers|`snapshot_ms <= 150ms && existing_116_tests_pass == true`

## 6. Rolling-Wave DSM Graph
DAG_POLICY|default_mode=seq|max_width_termux=2|max_width_local=4|barrier=epoch

### H1 Atomic Slices
SLICE|W62.1|Extend `host_context.detect_host()` w/ honest runtime capabilities (`has_native_hooks`, `has_subagents`, `execution_mode`: `native-hooks-multi-agent` vs `hookless-single-agent`) & surface in `host-boot`/`host-status` without breaching `SessionStart` char cap|`detect_host(repo,env)` -> capability dict + compact `CAPABILITIES|` line|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py host-boot --json`
SLICE_DAG|W62.1|deps=none|writes=.agents/plugins/dynamic-fractal-planner/scripts/host_context.py|reads=.agents/host_matrix.json|locks=none|tier=L2
SLICE|W62.2|Create pure-stdlib `scripts/hookless_compat.py` (gitless turn snapshot+`difflib` added-line engine, `run_preflight`, `run_postflight`, Blueprint-First gate, `ADVERSARIAL_SELF_REVIEW|` single-thread cold-pass packet, `evolve classify`, host-adapted `SHIP_CMD|`) + wire optional `added_lines_override` into `verify_universal.py`|prompt + workspace snapshot -> exact turn diff + deterministic exit code & bounded receipt|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/hookless_compat.py --help`
SLICE_DAG|W62.2|deps=W62.1|writes=.agents/plugins/dynamic-fractal-planner/scripts/hookless_compat.py,.agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py|reads=.agents/plugins/dynamic-fractal-planner/scripts/*.py|locks=none|tier=L2
SLICE|W62.3|Wire thin `preflight` and `postflight` subcommands into `plan_tool.py` (`<=60L` net delta, well under 2000L monolith cap)|`plan_tool.py preflight|postflight` -> delegates `1:1` to `hookless_compat.main`|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py preflight --help`
SLICE_DAG|W62.3|deps=W62.2|writes=.agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py|reads=.agents/plugins/dynamic-fractal-planner/scripts/hookless_compat.py|locks=none|tier=L1
SLICE|W62.4|Add comprehensive `TestW62HooklessCompatLayer` suite in `tests/run_plugin_tests.py` testing host capabilities, gitless snapshot/diff precision, preflight budget/triage/lessons, postflight blocking/passing/fallback/recursion-guard, & `ADVERSARIAL_SELF_REVIEW|`/`SHIP_CMD|` outputs|unit test suite -> 100% pass across all 116+ existing & new W62 tests|`python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast`
SLICE_DAG|W62.4|deps=W62.3|writes=.agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py|reads=.agents/plugins/dynamic-fractal-planner/scripts/hookless_compat.py|locks=none|tier=L2
SLICE|W62.5|Dual-scope rollout (`DFP v2.26.0`): bump `plugin.json`, `CHANGELOG.md`, `rules/AGENTS.md` (compressed `<=15275c`), Cavern `AGENTS.md` (`<=19842c`), `.agents/host_matrix.json`, `.agents/planner_profile.json`, `coherence sync --local`, `blueprint hub --sync`, ledgers (`HANDOFF.md`, `EXTERNAL_AI_SYNC.md`, `PROJECT_HISTORY.md`) & `omni_agent.py ship`|v2.26.0 artifacts -> 0 drift across `coherence`, `token-audit`, `host-audit`, `co_evolve`, & shipped commit|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py closeout --no-sync`
SLICE_DAG|W62.5|deps=W62.4|writes=.agents/plugins/dynamic-fractal-planner/plugin.json,.agents/plugins/dynamic-fractal-planner/CHANGELOG.md,.agents/plugins/dynamic-fractal-planner/rules/AGENTS.md,AGENTS.md,.agents/host_matrix.json,.agents/planner_profile.json,.agents/docs/HANDOFF.md,.agents/docs/EXTERNAL_AI_SYNC.md,.agents/docs/PROJECT_HISTORY.md|reads=.agents/docs/COHERENCE_HUB.md|locks=none|tier=L1

### H2+ Outcome Stubs
STUB|W63|Expose last `postflight` verdict & snapshot timestamp in AI Studio `.agents/preview/dashboard.mjs` status bar (gate: `node --test .agents/preview/dashboard.test.mjs` PASS, 0 new deps).

## 7. Fitness Functions & Evolution
CODE_ANCHORS|.agents/plugins/dynamic-fractal-planner/scripts/hookless_compat.py:capture_turn_snapshot,compute_turn_diff,run_preflight,run_postflight; .agents/plugins/dynamic-fractal-planner/scripts/host_context.py:detect_host; .agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py:run_static_checks
FITNESS|python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast && python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py closeout --no-sync
EVOLVE_RULE|dual-project+plugin: universal hookless compat engine in dynamic-fractal-planner v2.26.0 + Cavern host_matrix/AGENTS integration; sync via `plan_tool.py evolve sync-plugin --apply` && `omni_agent.py ship`
