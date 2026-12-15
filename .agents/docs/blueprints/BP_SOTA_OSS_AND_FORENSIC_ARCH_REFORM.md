# SOTA OSS Upgrade & Forensic Architecture Reform (`BP_SOTA_OSS_AND_FORENSIC_ARCH_REFORM`)

> STYLE|symbolic-EN

## 0. Meta & Value
BP_META|id=BP_SOTA_OSS_AND_FORENSIC_ARCH_REFORM|format=compact|domain_vec=software:0.70,dsp-hw:0.30|door=2-way|tier=T2|status=PARTIAL|h1_wave=W1|completed_waves=W1,W2,W3
HYGIENE_NOTE|W1-W3 COMPLETE (2026-12-15): 999-file cap removed; DFP v2.30.0 shipped+synced (w/ !hydrogen-xhigh->gemini-4-neon-medium); 4-axis read-only checkup complete; BP_CAVERNIZE_TARGET_ARCHITECTURE.md (full, bp_schema=2, DRAFT, 100/100) ready for user approval before any CavernizeAndroid C# refactor.
VALUE|Upgrade DFP SOTA/Fitness (`v2.29.1->v2.30.0`) w/ production OSS+license gating, aggregated `partial` God-Class detection (catching `MainActivity` `~34.7kL/36` partials/`~600` fields), & 4-axis forensic checkup flow before refactoring CavernizeAndroid (0 new app features).
WARDLEY|Commodity git/AST/regex checks & SQLite/Android AudioFocus standards; Product reuse DFP `blueprint_engine.py`/`fitness_ratchet.py`/`verify_universal.py`; Custom `bp_schema=2` `OSS_REFS|` license gate + `partial_class_ratchet` + Cavernize target architecture.
NON_GOAL|NO new Cavernize player features (plugins/streaming/smart playlists) until Stage 1-3 approved.
NON_GOAL|NO breaking existing legacy blueprints (`bp_schema=2` enforces `OSS_REFS|` ONLY on new `compact`/`full` scaffolds; legacy stays `>=85/100`).
NON_GOAL|NO re-doing W1-W4 (BP_STRUCTURAL_REVITALIZATION_4WAVE, DONE) feature code or W64.8/QA R1-R6 fixes; W2 runs read-only Forensic Checkup directly on clean master.

## 1. Morphogenesis & Risk Guards
CANDIDATE|A|Immediate ad-hoc C# refactor w/o DFP SOTA/fitness upgrade|Start editing `MainActivity.*.cs` directly without OSS license gating or `partial` aggregate ratchet
REJECTED_BECAUSE|A|Misses production Android OSS patterns & repeats `partial`-split loophole leaving 36-partial/`~600`-field God Class hidden under `monoliths_gt2000=0`.
CANDIDATE|B|Enforce `OSS_REFS|` retroactively on all existing legacy blueprints|Require `OSS_REFS|` strict gate across all existing `.agents/docs/blueprints/BP_*.md` files
REJECTED_BECAUSE|B|Breaks `blueprint hygiene --strict` & `verify_universal.py` across existing blueprints, forcing churn >20 files.
WINNER|Versioned `bp_schema=2` upgrade in DFP `v2.30.0` (`W1-A/B/D/C`) -> 4-axis read-only Forensic Checkup (`W2`) on clean `master` -> `full` target-architecture BP (`W3`) before any CavernizeAndroid C# edits.
THREAT|Premature C# refactor before Stage 1-3 sign-off or `token-audit` doc-ratchet breach -> keep `W2` strictly read-only on clean `master` & enforce clean controller replacement + `token-audit` OK.
KILL|R1|Legacy blueprint hygiene or plugin test regression|hygiene_rc != 0 || plugin_test_fails > 0|Stage 1 DFP gate|Revert `bp_schema=2` lint gate to warn-only on legacy & re-run `run_plugin_tests.py`.

## 2. Budgets, QAS & Slices
BUDGET|latency=lint<=50ms,ratchet<=100ms|mem=rss<=128MB|degraded_floor=legacy bp_schema<2 stays >=85/100 & opt-in partial_class_ratchet defaults observe-only until enabled
QAS|Q1|DFP `v2.30.0` `bp_schema=2` + `partial_class_ratchet`|Termux PRoot|All existing legacy BPs `>=85/100`, new `bp_schema=2` enforces `OSS_REFS|`+license, detects `MainActivity` `>2000L` aggregate|`fails == 0 && legacy_min_score >= 85`|`python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast && python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py blueprint hygiene --strict`
QAS|Q2|Repo governance & token budget|Cavern workspace|Token budgets & blueprint hygiene pass after plan+upgrade|`token_rc == 0 && hygiene_rc == 0`|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py token-audit && python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py blueprint hygiene --strict`

### H1 Atomic Slices
SLICE|W1-A|`OSS_REFS|` + license gate `MIT|Apache-2.0|BSD|GPLv3-cleanroom` for `bp_schema>=2` + `forensic-checkup` protocol in `blueprint_engine.py`, `domains.json`, `skills/sota-blueprint/SKILL.md`|specs->bp_schema=2 linter+skill|`python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast`
SLICE|W1-B|Aggregated `partial` God-Class ratchet + layer-boundary rules in `fitness_ratchet.py`, `schema_migrations.py`, `verify_universal.py`|cs partials->aggregate LOC+field check|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py --all`
SLICE|W1-D|Domain-Sharded QA Destroyer + Offloaded Verify Receipt + Incremental R2+ (delta+callers) in qa_gate.py (emit-loop --sharded, domain boundary grouping w/ callers, R1 full vs R2+ delta+callers, pre-verified runner receipt skipping redundant heavy test reruns in pro)|monolithic ~18m QA->sharded ~4-6m QA w/ >=detection|python3 -B .agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py --fast
SLICE|W1-C|`run_plugin_tests.py` + `plugin.json` `2.30.0` + `CHANGELOG.md` + `rules/AGENTS.md` `<=14868B` (`token-audit` OK) + Triad `evolve sync-all --apply`|DFP v2.30.0->Triad synced|`python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py blueprint hygiene --strict`
SLICE_DAG|W1-A|deps=none|writes=.agents/plugins/dynamic-fractal-planner/scripts/blueprint_engine.py,.agents/plugins/dynamic-fractal-planner/scripts/domains.json,.agents/plugins/dynamic-fractal-planner/skills/sota-blueprint/SKILL.md|reads=none|locks=none|tier=L2
SLICE_DAG|W1-B|deps=none|writes=.agents/plugins/dynamic-fractal-planner/scripts/fitness_ratchet.py,.agents/plugins/dynamic-fractal-planner/scripts/schema_migrations.py,.agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py|reads=none|locks=none|tier=L2
SLICE_DAG|W1-D|deps=none|writes=.agents/plugins/dynamic-fractal-planner/scripts/qa_gate.py,.agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py|reads=none|locks=none|tier=L2
SLICE_DAG|W1-C|deps=W1-A,W1-B,W1-D|writes=.agents/plugins/dynamic-fractal-planner/tests/run_plugin_tests.py,.agents/plugins/dynamic-fractal-planner/plugin.json,.agents/plugins/dynamic-fractal-planner/CHANGELOG.md,.agents/plugins/dynamic-fractal-planner/rules/AGENTS.md|reads=none|locks=none|tier=L2

### H2+ Outcome Stubs
STUB|W2|Run 4-axis read-only Forensic Architecture Checkup on clean post-W4/W64.8/QA-converged `master` (MainActivity 36-partial coupling + AppSettingsStore; PlaybackSessionService+AudioFocus+BecomingNoisy+locks; SQLite+IMusicSourceProvider+Cavernize.Logic+`:worker`+Nullable; real Android OSS audit of Auxio/Gramophone/Media3/RootlessJamesDSP/Echo/Spotube w/ license tags) -> gate: 0 app C# edits & 4 axis reports complete.
STUB|W3|Author user-approved `full` `bp_schema=2` SOTA Blueprint (`>=85/100 --strict`, 2x isolated `pro [L3]` + 1x cold `pro [L3]` Red-Team) for decoupled CavernizeAndroid architecture -> gate: user approval pre-C# refactor.
