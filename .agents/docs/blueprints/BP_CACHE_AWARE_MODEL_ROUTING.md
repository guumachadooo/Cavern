# Cache-Aware Helium/Neon Model Advisor & Phase Gate (`BP_CACHE_AWARE_MODEL_ROUTING`)

> STYLE|symbolic-EN

## 0. Meta & Value
BP_META|id=BP_CACHE_AWARE_MODEL_ROUTING|format=compact|bp_schema=2|domain_vec=software:0.70,agent-infra:0.30|door=2-way|tier=T2|status=DONE|h1_wave=W1
HYGIENE_NOTE|Shipped DFP v2.31.0 cache-aware Helium/Neon model advisor + phase gate + Cavern profile
VALUE|Eliminate `8.6x` Orchestrator KV-cache switch tax & `90-120s` Helium TTL misses via deterministic `<5ms` phase-gate advisor (`Neon` `30-60m` cache for plan/QA/`L3`+PRoot vs `Helium High` fresh-chat bursts for `L0-L2`) + automatic `HANDOFF.md` `NEXT_MODEL|` routing.
WARDLEY|Commodity: Antigravity hooks (`SessionStart`/`PreInvocation`/`PreToolUse`) & `HANDOFF.md`; Product: `dynamic-fractal-planner` `model_mode_cache.py` & `wave_scheduler.py`; Custom: `scripts/model_advisor.py` phase/TTL classifier & `plan_tool.py model-advise`.
OSS_REFS|antigravity-sdk-python|Apache-2.0|https://github.com/google-antigravity/antigravity-sdk-python|Multi-model routing & explicit per-agent model tier isolation without mid-thread model switching
NON_GOAL|NO hard-blocking edits when user explicitly overrides model choice (`force`/`continua mesmo assim`) & NO runtime network calls inside hooks (`0ms` net).
NON_GOAL|NO breaking legacy `gemini-4-hydrogen` / `profile_v1..v4` compatibility tests or increasing `AGENTS.md`/`rules/AGENTS.md` byte counts past `doc_baselines`.

## 1. Morphogenesis & Risk Guards
CANDIDATE|A|Static Always-Helium Execution Policy|Route all non-planning turns to `Gemini Helium (High)` regardless of `SLICE_DAG` tier, PRoot build duration, or human pause latency.
REJECTED_BECAUSE|A|Fails on Termux PRoot builds (`>120s`) & `L3` debugging where Helium's `90-120s` KV cache drops to `5%` hit rate past `4m`, re-paying full uncached context vs Neon's `30-60m` cache (`68%` hit).
CANDIDATE|B|Native Antigravity Orchestrator (`Neon+Helium` auto-handoff)|Keep single thread in Orchestrator mode and let Antigravity switch models per turn automatically.
REJECTED_BECAUSE|B|Triggers `8.6x` uncached input jump (`38k` vs `3k` median) on every handoff and leaves Helium cold whenever Neon plans `>2m`, burning `~3.8x` quota vs `~1x` Helium / `~2.2x` Neon Medium.
WINNER|Deterministic `scripts/model_advisor.py` (`<5ms`, `0` net): seeds `gemini-helium` (`lean`), adds `"helium"` to `execution_phase_model_patterns` & `"gemini-helium-medium"` to `swarm_medium_model`; inspects `HANDOFF.md` + active `BP_*.md` (`SLICE|`/`SLICE_DAG|`/`STUB|`) + host + `modelName` -> emits `[MODEL_PHASE_GATE|SWITCH_FIRST]`, `[MODEL_ADVISOR|...]`, & `[PLAN_THEN_FRESH_CHAT]`; auto-stamps `NEXT_MODEL|` in `plan_tool.py handoff`.
THREAT|Hook injection bloat (`>1200c`/`>1250c`) or false-positive gate loops blocking `"continua"` -> enforce `<=150c` advisor line inside `_append_within_budget`, session dedup, & explicit user-override bypass (`continua mesmo assim|force|ignora modelo`).
KILL|R1|Hook bloat or false gate loop|`session_start_chars > 1200 || pre_invocation_chars > 1250 || plugin_test_fails > 0 || advisor_ms > 20`|W1 test suite + live hook sim|`undo-turn` or set `delegation.model_advisor.enabled=false` in profile.
SPIKE|S1|VoI=0.20*4=0.80|Verify `BP_CAVERNIZE_TARGET_ARCHITECTURE.md` `W4` (`tier=L3`, `locks=...,manifest,...`) classifies as `exec_neon` (`Gemini Neon (Medium)`) while `W3`/`L2` classifies as `exec_helium` (`Gemini Helium (High)`) & `W6` `STUB|` classifies as `planning` (`Gemini Neon (High)`)|Pass: `advise_rc == 0 && w4_phase == exec_neon && w6_phase == planning && hook_chars <= 1200`

## 2. Budgets, QAS & Slices
BUDGET|latency=advisor<5ms,hook_delta<10ms|mem=0B_persistent_extra,inject<=150c|degraded_floor=if BP/HANDOFF absent or unreadable, advisor returns empty string (0 chars injected, 0 exceptions)
QAS|Q1|SessionStart + PreInvocation with `Orchestrator`, `Hydrogen`, `Helium` on `STUB`/`L3`, & `Neon` on `L2` burst|Unit + hook sim (`run_plugin_tests.py --fast`)|Correct phase (`planning|exec_neon|exec_helium|qa`) + `SWITCH_FIRST`/`PLAN_THEN_FRESH_CHAT` + `<=1200c`/`<=1250c` caps|`fails == 0 && hook_chars <= 1250 && advisor_ms < 20`|python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast
QAS|Q2|End-to-end `plan_tool.py model-advise`, `handoff` auto-`NEXT_MODEL|`, `verify_universal.py --git-stat`, & global<->embedded plugin sync|Cavern repo (`antigravity-termux`)|0 static/doc-ratchet/coherence errors & global==embedded semver `2.31.0`|`verify_rc == 0 && doc_ratchet_fails == 0 && plugin_skew == 0`|python3 -B .agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py --git-stat

### H1 Atomic Slices
SLICE|W1|Plugin core (`model_advisor.py`, `model_mode_cache.py`, `schema_migrations.py`, `planner_session_start.py`, `planner_pre_invocation.py`, `planner_guard_delegation.py`, `plan_tool.py`, `qa_gate.py`, `wave_scheduler.py`, `plugin.json` `v2.31.0`, `rules/AGENTS.md`, `skills/sota-blueprint/SKILL.md`, tests)|stale Hydrogen refs + manual model guesswork->cache-aware Helium/Neon phase-gate + auto `NEXT_MODEL|` handoff|python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast
SLICE_DAG|W1|deps=none|writes=.agents/plugins/dynamic-fractal-planner/{plugin.json,CHANGELOG.md,rules/AGENTS.md,skills/sota-blueprint/SKILL.md,scripts/{model_advisor,model_mode_cache,schema_migrations,plan_tool,qa_gate,wave_scheduler}.py,hooks/{planner_session_start,planner_pre_invocation,planner_guard_delegation}.py,tests/run_plugin_tests.py}|reads=.agents/docs/HANDOFF.md,.agents/docs/blueprints/BP_CAVERNIZE_TARGET_ARCHITECTURE.md|locks=none|tier=L2
SLICE|W2|Cavern host profile & ledgers (`.agents/planner_profile.json`, `AGENTS.md`, `.agents/docs/{HANDOFF,EXTERNAL_AI_SYNC,PROJECT_HISTORY}.md`, plugin sync `global<->embedded`, `coherence sync`, `verify_universal.py --git-stat`)|Cavern v2.30.3 profile->v2.31.0 Helium/Neon cache-aware config + live `NEXT_MODEL|` in `HANDOFF.md`|python3 -B .agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py --git-stat
SLICE_DAG|W2|deps=W1|writes=.agents/planner_profile.json,AGENTS.md,.agents/docs/{HANDOFF,EXTERNAL_AI_SYNC,PROJECT_HISTORY,PLANS_HUB}.md|reads=.agents/plugins/dynamic-fractal-planner/plugin.json|locks=settings_ssot|tier=L1

### H2+ Outcome Stubs
STUB|W3|Optional read-only local conversation telemetry audit for empirical cache-hit reporting -> gate: zero write locks on live storage & opt-in CLI trigger.
