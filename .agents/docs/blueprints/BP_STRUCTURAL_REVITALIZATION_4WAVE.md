# Structural Revitalization 4-Wave Plan (`BP_STRUCTURAL_REVITALIZATION_4WAVE`)

> STYLE|symbolic-EN

## 0. Meta & Lineage
BP_META|id=BP_STRUCTURAL_REVITALIZATION_4WAVE|format=full|domain_vec=dsp-hw:0.60,software:0.40|door=2-way|tier=T3|status=ACTIVE|h1_wave=W2|completed_waves=W1,W2

## 1. Value & Non-Goals
VALUE|Eliminate P0 crashes, UI freezes, ENOSPC/UAF leaks, audio ringbuffer/HotSwap glitches, & W66 guard bypasses across Cavern, OmniAgent, & DFP via 3 root levers & 4 verified waves (`file_budget<850`, `0E/0W`, permanent `REG-*` contracts).
WARDLEY|Commodity POSIX `flock`/`/proc` ancestry, Android `MediaStore`/`StopForeground(Detach)`, & lock-free SPSC ringbuffers; Product reuse `Cavern`/`Cavern.Format`/`check_android_cs.py`/`hookless_compat.py`; Custom core `TransientSeekReset` vs `FullLoadReset`, two-phase `SwitchActiveTrackVariant`, & MVSEP terminal state machine.
NON_GOAL|NEVER rewrite DSP math heuristics, NEVER break C# 8.0 `netstandard2.1` core parity, NEVER weaken `qa_gate`/`verify_universal` thresholds, and NEVER run parallel `.NET` builds on Termux PRoot.
NON_GOAL|NEVER implement Wave 2-4 C# edits until Wave 1 passes all static, unit, Coherence, Triad sync, and `FastQualityGuard.yml` CI gates.

## 2. Live SOTA & Blind Morphogenesis
SOTA_SOURCES|ITU-R BS.1770-5 gated loudness metering, Android AAudio/Oboe SPSC peek/commit ringbuffers, Android API 35 FGS lifecycle (`StopForegroundFlags.Detach`), POSIX `fcntl.flock` atomic state updates; naive full-reset/inline-UI-I/O/synthetic-baseline shortcuts cause loudness re-priming clicks, 7-11s ANR freezes, UAF crashes, and silent guard bypasses.
TRIZ_CONTRADICTION|Rapid seek/HotSwap & live guard parity vs state continuity & UI responsiveness -> Principle 1 (Segmentation) + Principle 10 (Prior Action): split `TransientSeekReset` from `FullLoadReset`, move decode/I/O into immutable two-phase off-UI bundles, and enforce `flock` + real blob snapshots.
CANDIDATE|A|In-place ad-hoc hotfixes with full state wipes on seek/HotSwap and main-thread JSON/WAV loading|Reset all stage states uniformly on seek/HotSwap and keep existing guard status read-modify-write patterns
REJECTED_BECAUSE|A|Wipes `primedTrackLufs` & `microLagOffsetSamples` (`>3dB` loudness jump), causes 7-11s UI freezes, leaves `SwitchActiveTrackVariant` UAF races, and permits `set -- $_st` / `--no-verify` guard bypasses.
CANDIDATE|B|Rewrite playback engine & cloud mesh into isolated native C++ daemon processes|Move all track loading, MVSEP orchestration, and DSP stage graphs across binder IPC
REJECTED_BECAUSE|B|High IPC serialization overhead (`>15ms` HotSwap latency), violates W^X / `Cavern.Format` shared library parity, and explodes file budget beyond `920/999`.
WINNER|3-lever surgical architecture: (1) `TransientSeekReset` vs `FullLoadReset` preserving loudness/micro-lag anchors; (2) Two-phase immutable off-UI Commit-then-Dispose ownership + Service-owned FGS state machine; (3) Unified `flock` W66 SSOT with real snapshot blobs, recursive `/proc` shims, & non-bypassable `cmd_ship` postflight.

## 3. Cold-Ctx Red-Team, Pre-Mortem & Kill Criteria
PREMORTEM|T+6mo|C# tiny-file consolidation breaks an explicit `.csproj` item or `REG-*` path regex, or `--no-verify`/concurrent watcher race silently overwrites `/tmp/.dfp_guard_status.json` allowing broken builds or secret leaks onto `master`.
THREAT|Concurrent `live_sync_watcher` + `run_auto_gate` races on `/tmp/.dfp_guard_status.json`, POSIX `set -- $_st` mutating `$@` in shell shims, and `SwitchActiveTrackVariant` disposing active `ArtworkBitmap`/PCM buffers mid-render -> enforce `fcntl.flock`, recursive `/proc` `read`, & generation-checked two-phase swap.
KILL|R1|Wave 1 file consolidation or DFP fixes break existing builds/tests or CI parity|ci_parity_errs > 0 || fast_guard_rc != 0|Wave 1 verification gate|Revert offending file batch & re-verify `check_android_cs.py --ci-parity` + `run_w46_unit_tests.py`.
KILL|R2|Wave 2-4 audio/lifecycle changes regress RT CPU or introduce ANR/leak|cpu_p95_ms > 4.16 || contract_fails > 0|Per-wave gate & S25U verification|Halt wave progression & isolate offending commit via `REG-*` regression tests.

## 4. Invariants, Budgets & QAS
BUDGET|latency=shim<=5ms,co_evolve<=250ms,rt_block<=1ms,ui_headroom_p95<=4.16ms|mem=pss<=2600MB,rt_gc_bytes=0B|cost=files<850/999,0_new_deps|degraded_floor=non-root/Termux skips shims cleanly; WebGPU/cloud errors degrade safely to CPU/terminal states
PLANES|offline=lazy WAV/FFmpeg decode + MVSEP polling + C# static/Roslyn checks|rt=0-alloc 0-lock SPSC peek/commit + clickless LGSR/HotSwap DSP|async=Service-owned FGS + two-phase UI generation commit
QAS|Q1|Wave 1 fixes W66 shims/postflight/flock, OmniAgent `06_OmniAgentAndroid` + off-UI auth audit, Triad sync, `REG-W61..W66-*`, & `<850` file budget|`antigravity-termux` + `ubuntu-latest` `FastQualityGuard.yml`|All 6/6 Roslyn layers, DFP fast tests, OmniAgent tests, Coherence (`warn=0`), & CI pass|files < 850 && errors == 0 && ci_rc == 0|`python3 -B .agents/scripts/file_budget_guard.py --check --warn 850 --fail 920 && python3 -B .agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py --all`
QAS|Q2|Waves 2-4 eliminate queue/WAV ANR, ENOSPC, MVSEP terminal hangs, FGS stop race, HotSwap UAF, SPSC drops, seek/LGSR clicks, & UI disk I/O with permanent `REG-*` tests|CavernizeAndroid + S25U `net11.0-android`|Zero crashes/UAF/freezes, `0E/0W` CI-parity, and clean S25U APK build|contracts_fail == 0 && cs_errors == 0|`python3 -B .agents/scripts/check_android_cs.py --ci-parity --strict-warnings && python3 -B .agents/scripts/run_w46_unit_tests.py`

## 5. Epistemic Wave-0 Spikes
SPIKE|S1|VoI=0.9*0.8=0.72|Consolidating 63 tiny `Exceptions`/`Consts`/`CommandLine` files into 5 cohesive files removes ~58 files with zero Roslyn/csproj/test breakage|cs_errors == 0 && unit_tests_fail == 0

## 6. Rolling-Wave DSM Graph
DAG_POLICY|default_mode=seq|max_width_termux=2|max_width_local=4|barrier=epoch
### H1 Atomic Slices
SLICE|W2-C|MVSEP terminal state machine + 4x parallel streaming download (`MvsepCloudClient` `success` bool/expanded `IsFailed`/4xx vs transient 5xx retry/monotonic `Stopwatch`/4x `SemaphoreSlim`+`ResponseHeadersRead`+30s idle stall/download error `onJobTerminal`, `AppSettingsStore` `OrdinalIgnoreCase`, `MainActivity.NeuralWorkflows` `mvsep_dl_*` startup sweep + safe CTS `Dispose`)|MvsepCloudClient + AppSettingsStore + NeuralWorkflows->bounded terminal SM + fast 4x download + zero hung jobs|`python3 -B .agents/scripts/run_w46_unit_tests.py --filter W2`
SLICE|W2-D|ENOSPC preflights/cleanup, atomic boot CrashMarker consume, & FloatingOverlay lifecycle guards (`AndroidFileHelper`, `AppLogger`, `CloudLogSyncService`, `DiagnosticAudioTapWriter`, `DiagnosticFlightRecorderService`, `NeuralTrackCacheService`, `FloatingRecorderOverlayController`, `MainActivity.StudioExport`)|Storage + Logging + Overlay->StatFs preflights, single-boot marker, leak/lifecycle-safe UI|`python3 -B .agents/scripts/check_android_cs.py --ci-parity --strict-warnings`
SLICE|W2-A|MediaLoader two-phase HotSwap ownership & off-UI queue/open (`MainActivity.MediaLoader`, `MainActivity.PlayerMusic.Core`: `variantSwapLock`+`trackResourceLock` preventing UAF, `ArtworkBitmap` post-commit dispose, off-UI `EnsureActiveQueueForCurrentFileAsync` + `OpenContent`, `.thd`/`.wav` `StatFs` + cleanup)|MediaLoader + PlayerMusic.Core->zero UI disk I/O + zero UAF/bitmap leaks|`python3 -B .agents/scripts/check_android_cs.py --ci-parity --strict-warnings`
SLICE|W2-B|Service-owned FGS detach/stop lifecycle (`MediaPlaybackNotificationManager`, `ExportMediaProcessingService`, `LiveBridgeWakeService`: locked state, `ActionDetach`/`ActionStop`, `TryEnterForeground`/`StartForegroundCompat` before stop, MainLooper `StopSelfResult(lastStartId)`, `OnTimeout`/`OnDestroy` cleanup, zero external `StopService`)|3 FGS services->zero `ForegroundServiceDidNotStartInTimeException` & zero stale-task stops|`python3 -B .agents/scripts/check_android_cs.py --ci-parity --strict-warnings`
SLICE_DAG|W2-C|deps=none|writes=CavernSamples/Reusable/Cavernize.Logic/Spatial/MvsepCloudClient.cs,CavernSamples/CavernizeAndroid/Services/AppSettingsStore.cs,CavernSamples/CavernizeAndroid/MainActivity.NeuralWorkflows.cs,CavernSamples/CavernizeAndroid/MainActivity.cs|reads=none|locks=none|tier=L2
SLICE_DAG|W2-D|deps=none|writes=CavernSamples/CavernizeAndroid/Services/{AndroidFileHelper,AppLogger,CloudLogSyncService,DiagnosticAudioTapWriter,DiagnosticFlightRecorderService,NeuralTrackCacheService}.cs,CavernSamples/CavernizeAndroid/Views/FloatingRecorderOverlayController.cs,CavernSamples/CavernizeAndroid/MainActivity.StudioExport.cs|reads=none|locks=none|tier=L2
SLICE_DAG|W2-A|deps=W2-D|writes=CavernSamples/CavernizeAndroid/MainActivity.MediaLoader.cs,CavernSamples/CavernizeAndroid/MainActivity.PlayerMusic.Core.cs|reads=CavernSamples/CavernizeAndroid/Services/AndroidFileHelper.cs|locks=none|tier=L2
SLICE_DAG|W2-B|deps=none|writes=CavernSamples/CavernizeAndroid/Services/{MediaPlaybackNotificationManager,ExportMediaProcessingService,LiveBridgeWakeService}.cs|reads=none|locks=none|tier=L2

### H2+ Outcome Stubs
STUB|W3|Audio/DSP, LGSR & HotSwap (`AndroidAudioOutput` SPSC peek/commit + HW/DSP rate split + `lifecycleLock`, `TransientSeekReset` vs `FullLoadReset`, clickless LGSR/HotSwap, HRIR 48kHz, `LosslessTwinDiscovery` downmix, `AudioQualityAnalyzer` leak/cancel).
STUB|W4|UI/Storage polish & S25U APK (`Settings.Neural` off-UI modal I/O, `SelfAudit` category restore, `MediaStore` APK versioning, `OneUiComponents` detach/lifecycle guard, `RunOnUiThreadSync` timeout, full S25U APK verification).

## 7. Fitness Functions & Evolution
CODE_ANCHORS|.agents/plugins/dynamic-fractal-planner/scripts/aistudio_guard_core.py:update_guard_status; .agents/plugins/dynamic-fractal-planner/scripts/aistudio_shell_shims.py:render_shim_script; .agents/plugins/dynamic-fractal-planner/scripts/hookless_compat.py:run_postflight,run_auto_gate; .agents/agent/omni_agent_client.py:cmd_ship; .agents/agent/live_sync_watcher.py:sync_once; CavernSamples/Reusable/Cavernize.Logic/Spatial/MvsepCloudClient.cs:SeparateTrackAsync,GetSeparationStatusAsync,DownloadStemBytesAsync; CavernSamples/CavernizeAndroid/MainActivity.MediaLoader.cs:SwitchActiveTrackVariant,EnsureActiveQueueForCurrentFileAsync; CavernSamples/CavernizeAndroid/Services/AppLogger.cs:Initialize; CavernSamples/CavernizeAndroid/Services/ExportMediaProcessingService.cs:OnStartCommand,EndExportSession; CavernSamples/CavernizeAndroid/Services/MediaPlaybackNotificationManager.cs:CancelNotification
FITNESS|python3 -B .agents/scripts/file_budget_guard.py --check --warn 850 --fail 920 && python3 -B .agents/plugins/dynamic-fractal-planner/scripts/verify_universal.py --all && python3 -B .agents/scripts/check_android_cs.py --ci-parity --strict-warnings && python3 -B .agents/scripts/run_w46_unit_tests.py
EVOLVE_RULE|dual-project+plugin: DFP `v2.28.1` hardened flock/shims/real-blob postflight synced across Triad (`Cavern`, `OmniAgent`, `dynamic-fractal-planner`); Cavern waves locked by `REG-W61..W66-*` & `REG-W2..W4-*`.
