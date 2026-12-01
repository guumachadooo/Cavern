# Quad New Chat, Model/Mode Switcher & Read-Only DOM Inspector (`BP_QUAD_NEW_CHAT_AND_DOM_INSPECT`)

> STYLE|symbolic-EN

## 0. Meta & Value
BP_META|id=BP_QUAD_NEW_CHAT_AND_DOM_INSPECT|format=compact|domain_vec=agent:0.60,software:0.40|door=2-way|tier=T2|status=PARTIAL|h1_wave=W1
HYGIENE_NOTE|W1 coded & shipped: OmniAgent v2.3.30 (a950f7f3, CI Run #30 PASS 0e/0w, 251/251 EN/PT-BR strings, partial split 1087L+1329L, 19/19 Node DOM tests + 45/45 Python tests); installer launched on S25U, awaiting user 1-tap install + live quad_inspect_dom verification.
VALUE|Enable zero-reimport AI Studio Build chat reset (`quad_new_chat` + tile `+` button), dynamic model selection in Settings (`quad_set_model`), dynamic `Max`/`Plan`/`Default` mode switching (`quad_set_mode`), and read-only `quad_inspect_dom` on any idle Quad tile (`<=2s` RPC, `0` disrupted active runs).
WARDLEY|Commodity WebView `WebMessagePort` IPC + Angular Material DOM probing; custom minimal JS state machine inside `QuadEmbeddedBridgeScript.cs` + typed C# `TaskCompletionSource` RPC in `QuadAiStudioBridgeService.cs` (zero third-party deps).
NON_GOAL|No arbitrary remote `eval()` / JS execution surface on WebViews (`quad_inspect_dom` runs fixed read-only probes only).
NON_GOAL|No Cavern C# DSP or `package.json` web framework modifications; no auto-cancelling active agent runs.

## 1. Morphogenesis & Risk Guards
CANDIDATE|A|URL navigation & hardcoded mode assumptions|Navigate tile to `/u/N/apps` via `quad_open_url` and assume all models expose `Max`/`Plan`/`Default`
REJECTED_BECAUSE|A|Leaving `/apps/<id>` drops imported workspace context (`>60s` re-import), fails to detect active streaming runs, and breaks on models that omit `Plan`/`Max` mode options.
CANDIDATE|B|Naive single-click selector|Click first `+` or `mat-icon="add"` button via fire-and-forget `EvaluateJavascript`
REJECTED_BECAUSE|B|AI Studio Build renders TWO `+` buttons (top chat-header switcher next to `Gemini` vs bottom-left composer attachment `(+)`), opens a multi-chat dropdown before `"New chat"`, ignores clicks while running (`>50%` misclick/silent-fail rate).
WINNER|Bidirectional `WebMessagePort` `rpc_result` (`requestId` + `TaskCompletionSource`, bypassing mirror-off gate) powering (1) strict busy-guard (`stop`/`progressbar`/`aria-busy`/`disabled`), (2) composer-excluded top-header `+` -> 2-step menu (`New chat`/`Novo chat` + `listOnly` + direct fallback), (3) Settings `⚙` dynamic model picker (`quad_set_model`), (4) dynamic `Max`/`Plan`/`Default` mode picker w/ `mode_not_available` & `fallbackMode` (`quad_set_mode`), and (5) read-only `quad_inspect_dom`.
THREAT|Clicking bottom composer `(+)`, disrupting active LLM turn, or leaving overlays open on unsupported model/mode -> strict composer exclusion, pre-click busy-guard, `Escape` cleanup, `redactSecrets()` + `16 KB` cap, zero arbitrary eval.
KILL|R1|OmniAgent CI fails or busy-guard clicks during active turn|ci_errors > 0 || busy_false_click > 0|1 CI run + Node DOM test suite + live S25U `quad_inspect_dom`|Revert `OmniAgent` commit & disable remote `quad_new_chat`/`quad_set_model`/`quad_set_mode` dispatch.

## 2. Budgets, QAS & Slices
BUDGET|latency=<=2000ms RPC round-trip|mem=<=16KB JSON payload cap|degraded_floor=Returns structured `{ok:false,status,availableModes/availableModels/menuItems}` + `Escape` overlay cleanup without corrupting active chat
QAS|Q1|Busy-guard, composer-exclusion, 2-step new-chat menu, dynamic `Max`/`Plan`/`Default` availability/fallback, and Settings model switcher|Node.js mock DOM suite (`test_worker_v4.mjs`) against exact JS extracted from `QuadEmbeddedBridgeScript.cs`|0 clicks when busy, skips composer `(+)`, creates new chat via menu, switches models & handles missing mode options cleanly|pass_rate == 100% && false_clicks == 0|node --test .agents/agent/test_worker_v4.mjs
QAS|Q2|OmniAgent v2.3.30 compiles clean (`0e/0w`) with `quad_new_chat` + `quad_set_mode` + `quad_set_model` + `quad_inspect_dom`, EN/PT-BR parity (`251/251`), and live S25U `quad_inspect_dom`|GitHub Actions `BuildOmniAgent.yml` + S25U OmniAgent|CI builds signed APK `0` errors/`0` warnings; live `quad_inspect_dom` returns `isBusy`, `plusButton`, `modeButton`, `settingsButton` `<2000ms`|compile_errors == 0 && compile_warnings == 0|python3 -B .agents/scripts/omni_agent.py --channel android cmd quad_inspect_dom --args '{"slot":0}'

### H1 Atomic Slices
SLICE|W1|OmniAgent `QuadEmbeddedBridgeScript.cs`, `QuadAiStudioBridgeService.cs`, `QuadWorkspaceController.cs`, `OmniAgentForegroundService.cs`, `OmniStrings.cs`, `OmniAgentAndroid.csproj` + Cavern `test_worker_v4.mjs`|Typed `WebMessagePort` RPC + `quad_inspect_dom` + `quad_new_chat` + `quad_set_mode` + `quad_set_model` + per-tile `+` button -> verified CI APK v2.3.30 + live S25U inspection|node --test .agents/agent/test_worker_v4.mjs && python3 -B .agents/agent/test_omni_agent.py && BuildOmniAgent.yml green
SLICE_DAG|W1|deps=none|writes=.agents/agent/test_worker_v4.mjs,/tmp/cavern-federation/omniagent/OmniAgentAndroid/**|reads=none|locks=none|tier=L2

### H2+ Outcome Stubs
STUB|W2|Optional `quad_switch_chat` by title/index inside the same app's `+` chat list menu once live S25U `quad_inspect_dom` confirms exact menu DOM schema.
