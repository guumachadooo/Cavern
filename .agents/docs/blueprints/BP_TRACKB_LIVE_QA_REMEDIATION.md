# Track B Live QA Remediation (`BP_TRACKB_LIVE_QA_REMEDIATION`)

> STYLE|lossless symbolic telegraphic EN ONLY (`!articles/copulas/filler`, ops `-> | && || ! w/ w/o`).

BP_META|id=BP_TRACKB_LIVE_QA_REMEDIATION|format=compact|domain_vec=dsp-hw:0.95,ai-ml:0.75,ux-product:0.90,software:0.95|door=2-way|tier=T2|status=PARTIAL|h1_wave=W61
HYGIENE_NOTE|W61.1-W61.4 coded & locally verified (CI-parity 0E/0W, 62/62 C# unit incl. T62, C11, co_evolve, test_bug_hunter 36/36, scarlett_loopback_delta, headroom_gate, closeout OK); awaiting v2.9.107 APK CI build & live S25U Track B re-verification (w/ Scarlett 2i2 Gen4 connected for D1).
VALUE|Remediate all 7 live S25U v2.9.106 Track B defects: D1 Gen4 FCP seq=0 + >=1.8s Path B warmup; D2 RT CPU 86%->=<=50% (<25% target); D3 RT GC 46->0; D4 lock wait 15.97ms->=<=4ms; D5 Path B 64f XRuns 198->0; D6 UI frozen 4->0 & 120Hz headroom; D7 FD leak +37->=<=+8.
WARDLEY|Core DSP (BS.1770-5 FIR, Allen & Berkley ISM, HRIR)=Product; Focusrite FCP Gen4 USB protocol=Custom-Built (Linux mixer_scarlett2.c/fcp.c spec); Android 120Hz UI + Path B libusb=Product.
NON_GOAL|!weaken headroom_gate.py, ui.headroom_50pct (4.16ms/8.33ms/0 frozen), or regression_contracts.json thresholds.
NON_GOAL|!bypass BS.1770-5 Annex 2 4x True-Peak or ISM physics; !re-run Track B baseline on v2.9.106 prior to v2.9.107 APK delivery.
BUDGET|rt_cpu_p95<=50% (target<25%), rt_gc==0, render_lock_wait_ms<=4.0, path_b_xruns==0, ui_cpu_p95<=4.16ms, ui_total_p95<=8.33ms, frozen_frames==0, fd_delta<=+8, path_b_warmup>=1.8s, files<920/999.

## 1. Root-Cause Evidence
- D1: Live log proved CmdInit1(0x00000000) returned 16B all-zeros (`seq=0`), rejected because NextScarlettSeqLocked started at seq=2 && Step0 requested 24B vs 84B; Gen4 DAC ~1.5s mute exceeded 0.5s/0.12s lead silence.
- D2: S25U hot-exec bench (256f=5333us): LoudnessMeter 519us + TruePeakLimiter 581us (triple 48-tap FIR) + FilterStudio OFF 56us + Virtualizer 1066us + ISM 1022us (scalar circular 16ch x 24 taps incl. 14 silent stereo channels).
- D3/D4/D5: Parallelizer boxes int + WaitCallback 17x/block; blocking GC.Collect(2,blocking:true) runs during playback/ONNX/Chaos; RenderBlockInstrumented conflated CPU time with lock contention; Path B flush lacked clean re-prime.
- D6/D7: OpenContent runs sync MediaMetadataHelper.Extract on UI thread && overwrites LoadedFile w/o disposing old AudioFile/ContainerReader/decodedTrueHDTrack; SelfAudit never resets stale startup FrameMetrics before audit window.

## 2. Options & Decision
CANDIDATE|A|Relax Headroom Gates or Disable ISM/TruePeak|Raise rtCpuP95 cap to 95%, disable 4x BS.1770 True-Peak / ISM Room, or ignore GC/FD metrics.
REJECTED_BECAUSE|A|Violates zero-fake-DSP & non-weakening QA invariants; leaves Scarlett FCP broken, FD leak unbounded, and real XRuns/jank unfixed.
CANDIDATE|B|Rewrite Entire Virtualizer/ISM/Limiter in C++ JNI|Port VirtualizerFilter, IsmRoomEngine, and TruePeakLimiter out of netstandard2.1 C# core into native C++.
REJECTED_BECAUSE|B|Breaks Cavern core netstandard2.1 portability & desktop/CI testability when managed double-buffer + SIMD + zero-GC Parallelizer + silent-channel skip already cuts RT CPU >3x (<25%) cleanly in C# 8.0.
WINNER|Root-cause W61 wave: (1) seq=0 CmdInit1 + 84B Step0/Init2 + >=1.8s Path B warmup; (2) Zero-GC Parallelizer + branchless unrolled TruePeakDetector + TruePeakLimiter unity-skip + FilterStudio observer gate + ISM/Virtualizer SIMD & tail-safe silent skip; (3) Playback-safe GC guard + true renderLock wait metric + Path B clean flush re-prime; (4) UI I/O offload + clean SelfAudit FrameMetrics scoping + deterministic AudioFile/ContainerReader disposal.

## 3. Threats, Kill Criteria & QAS
THREAT|Silent-channel skip truncates HRIR/ISM tail or unrolled TruePeakDetector drifts from BS.1770-5 Annex 2|Mitigate via tail-drain sample counters (>=maxDelay+impulseLen+512) & bit-near (<1e-4) reference unit tests.
THREAT|Removing blocking GC.Collect during playback increases peak managed heap under ONNX churn|Mitigate via deferred non-blocking compaction when !IsPlaying && !IsLiveMonitoringOrCalibrating, preserving <1 GB heap cap.
KILL|R1|TruePeakDetector/Limiter deviates from BS.1770-5 Annex 2|max_abs_err > 1e-4 OR isp_overshoot_db > 0.02|run_w46_unit_tests.py + run_audio_ground_truth.py|Revert to reference 4-branch loop w/ branchless double-buffer.
KILL|R2|Virtualizer/ISM silent-channel skip truncates tail or clicks|tail_err_dbfs > -90 OR click_delta > 1e-3|run_w46_unit_tests.py impulse tail tests|Increase tail-drain margin by +512 samples.
KILL|R3|Gen4 FCP seq=0 or Path B flush re-prime regresses Gen3/Path B|c_unit_rc != 0 OR contracts_failed > 0|test_proaudio_native.c + run_w46_unit_tests.py|Keep TryParseResponseHeader accepting both seq==expectedSeq and CmdInit1&&seq==0.

QAS|Q1|4x TruePeak + Limiter + ISM + Virtualizer @ 48kHz 256f|C# unit + S25U hot_exec|Exact BS.1770 parity (<1e-4), tail-safe silent skip, RT CPU <=50% (<25% target), 0 RT allocs|rt_cpu_p95<=50.0 && rt_gc==0 && tp_err<1e-4|python3 -B .agents/scripts/run_w46_unit_tests.py && python3 -B .agents/scripts/check_android_cs.py --ci-parity --strict-warnings
QAS|Q2|Scarlett Gen4 FCP seq=0 + Path B >=1.8s warmup + flush re-prime|C11 + C# + Python|CmdInit1(seq=0) 16B zero ACK -> CmdInit2(seq=1) FW parse -> Gen4 table verified; warmup >=1.8s|fcp_init1_ok==1 && warmup_sec>=1.8|gcc -O2 -Wall -Wextra -Werror -std=c11 CavernSamples/CavernizeAndroid/Native/cavernize_proaudio/cavernize_uac2_core.c CavernSamples/CavernizeAndroid/Native/cavernize_proaudio/test_proaudio_native.c -o /tmp/test_proaudio_native -lm && /tmp/test_proaudio_native && python3 -B .agents/scripts/scarlett_loopback_delta.py --self-test
QAS|Q3|Track-switch FD cleanup, true lock-wait metric, & 120Hz UI headroom|C# unit + co_evolve + closeout|AudioFile/OpenContent dispose prior handles; true renderLock wait <=4ms; UI frozen==0|fd_delta<=8 && lock_wait_ms<=4.0 && frozen_frames==0|python3 -B .agents/scripts/co_evolve.py --check && python3 -B .agents/agent/test_bug_hunter.py && python3 -B .agents/plugins/dynamic-fractal-planner/scripts/plan_tool.py closeout

## 4. Execution Slices (`W61`)
SLICE|W61.1|D1: Gen4 FCP seq=0 CmdInit1 + 84B Step0/Init2 (`Scarlett2Protocol.cs`, `UsbProAudioDeviceManager.cs`, `cavernize_path_b_libusb.cpp`) + >=1.8s Path B warmup (`scarlett_loopback_delta.py`, `QuickEqCalibrationService.cs`)|Gen4 FCP unit + scarlett_loopback_delta --self-test + C11 PASS|`run_w46_unit_tests.py && scarlett_loopback_delta.py --self-test && /tmp/test_proaudio_native`
SLICE|W61.2|D2+D3 Core DSP: Zero-GC `Parallelizer.cs`, branchless `TruePeakDetector` (`LoudnessMeter.cs`), unity-skip `TruePeakLimiter.cs`, observer-gated `FilterStudioPostProcessingStage.cs`, SIMD+silent-skip `IsmRoomEngine.cs` & `VirtualizerFilter.cs`|RT CPU <=50% (<25% target) && 0 RT allocs && BS.1770/ISM/HRIR parity|`run_w46_unit_tests.py && run_audio_ground_truth.py`
SLICE|W61.3|D3+D4+D5 RT Stability: Guard blocking GC.Collect during active audio (`RealtimePlayerEngine.Streaming.cs`, `NativeOnnxRuntimeBridge.cs`, `MainActivity.NeuralWorkflows.cs`, `LiveChaosBugHunter.cs`), true renderLock wait telemetry (`RealtimePlayerEngine`, `AndroidAudioOutput`), Path B clean flush re-prime (`cavernize_path_b_libusb.cpp`)|rtGcCount==0 && renderLockContentionMs<=4ms && XRuns==0|`check_android_cs.py --ci-parity --strict-warnings && /tmp/test_proaudio_native`
SLICE|W61.4|D6+D7 UI & FDs: Dispose prior `LoadedFile`/`ContainerReader`/`decodedTrueHDTrack` (`MainActivity.MediaLoader.cs`, `AudioFile.cs`), offload sync `MediaMetadataHelper.Extract`, clean `SelfAudit` FrameMetrics scoping (`MainActivity.SelfAudit.cs`), bump v2.9.107 & verify+ship|All local CI/unit/contract/co_evolve/closeout gates PASS + v2.9.107 CI build|`co_evolve.py --check && check_android_cs.py --ci-parity --strict-warnings && run_w46_unit_tests.py && test_bug_hunter.py && plan_tool.py closeout`
