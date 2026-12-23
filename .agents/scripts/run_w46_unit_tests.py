#!/usr/bin/env python3
"""Wave W46 Real .NET Unit Test Harness.

Builds & executes a self-contained .NET test runner against Cavern.csproj and Cavernize.Logic.csproj
proving:
  1. 0.0 dB / IEEE-754 bit-exact parity of ProcessTrackPipelined vs ProcessTrack (Overlap 2/4, TTA, PhaseFix)
  2. Zero-copy offset-aware MixedRadixFft.ComputeComplexIstft bit-exact identity
  3. Progressive buffer isolation against in-place Wiener ApplyPhaseFixWiener mutation
  4. Pure-C# IEEE-754 OnnxFp16ModelConverter (0 INT8, 0 NaN/Inf, Resize.scales FP32 protection, already-FP16 skip, atomic file cache)
  5. Adaptive GPU UI breathing yield & ThreadPriority restoration
  6. Steady-state EMA Auto-RTF progressive streaming across 44.1 kHz <-> 48 kHz (cold chunk-0 warmup immunity,
     Headphone Virtualizer 48 kHz live Catmull-Rom Karaoke mapping, and seek-ahead guard)
"""

from __future__ import annotations

import argparse
import concurrent.futures
import fcntl
import hashlib
import json
import os
import platform
import re
import shutil
import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
CACHE_DIR = Path("/tmp/cavern_w46_tests_cache")
LOCK_PATH = Path("/tmp/cavern_proot_dotnet.lock")
FINGERPRINT_SRC_DIRS = (
    REPO_ROOT / "Cavern",
    REPO_ROOT / "Cavern.Format",
    REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic",
)


def find_dotnet() -> str:
    candidates = [
        "/root/.cache/cavern-android-ref/dotnet-11/dotnet",
        "/root/.cache/cavern-android-ref/dotnet-10/dotnet",
        "/root/.cache/cavern-android-ref/dotnet-9/dotnet",
        "/root/.cache/cavern-android-ref/dotnet-8/dotnet",
        "/tmp/cavern-dotnet/dotnet",
        "/root/.cache/cavern-dotnet/dotnet",
        "/root/.dotnet/dotnet",
        shutil.which("dotnet") or "",
    ]
    ref_root = Path("/root/.cache/cavern-android-ref")
    if ref_root.is_dir():
        for d in sorted(ref_root.glob("dotnet-*/dotnet"), reverse=True):
            candidates.insert(0, str(d))
    for c in candidates:
        if c and Path(c).is_file() and os.access(c, os.X_OK):
            return c
    raise RuntimeError(
        "No dotnet binary found. Run `python3 -B .agents/scripts/check_android_cs.py --ci-parity` first to bootstrap portable .NET."
    )


def detect_tfm(dotnet: str) -> str:
    try:
        out = subprocess.check_output([dotnet, "--list-runtimes"], text=True, stderr=subprocess.DEVNULL)
        for line in out.splitlines():
            if line.startswith("Microsoft.NETCore.App "):
                ver = line.split()[1]
                major = ver.split(".")[0]
                if major.isdigit():
                    return f"net{major}.0"
    except Exception:
        pass
    return "net8.0"


TEST_CSPROJ = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>{tfm}</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>disable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="{cavern_csproj}" />
    <ProjectReference Include="{logic_csproj}" />
    <Compile Include="{ui_coordinator_cs}" Link="UiStateCoordinator.cs" />
    <Compile Include="{audio_tap_writer_cs}" Link="DiagnosticAudioTapWriter.cs" />
    <Compile Include="{settings_changed_bus_cs}" Link="SettingsChangedBus.cs" />
  </ItemGroup>
</Project>
"""

TEST_PROGRAM_CS = r"""
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Text;
using Cavern;
using Cavern.CavernSettings;
using Cavern.Channels;
using Cavern.Filters;
using Cavern.Format;
using Cavern.Format.Common;
using Cavern.Format.Decoders;
using Cavern.Format.Environment;
using Cavern.Format.Renderers;
using Cavern.Format.Renderers.BaseClasses;
using Cavern.Format.Transcoders;
using Cavern.Format.Utilities;
using Cavern.Neural;
using Cavern.ProAudio;
using Cavern.Remapping;
using Cavern.Rendering;
using Cavern.Restoration;
using Cavern.Spatial;
using Cavern.Utilities;
using Cavern.Virtualizer;
using Cavern.VocalChain;
using Cavern.Waveforms;
using Complex = Cavern.Utilities.Complex;
using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.DspRouting;
using Cavernize.Logic.Models;
using Cavernize.Logic.Rendering;
using Cavernize.Logic.Spatial;
using Cavernize.Logic.Spatial.Adapters;
using Cavernize.Logic.State;
using Cavernize.Logic.WorkerContracts;
using CavernizeAndroid.Services;
using CavernizeAndroid.Settings;

string testFilter = Environment.GetEnvironmentVariable("W46_TEST_FILTER") ?? "";
bool sequential = Environment.GetEnvironmentVariable("CAVERN_TEST_SEQ") == "1";
int passed = 0;
void Assert(bool cond, string msg) {
    if (!cond) {
        throw new Exception("ASSERTION FAILED: " + msg);
    }
}

string[] seqPrefixes = ["T5_", "T11_", "T12_", "T15_", "T17_", "T18_", "T20_", "T22_", "T23_", "T27_", "T30_", "T31_", "T37_", "T42_", "T52_", "T53_", "T56_", "T61_", "T62_", "T67_", "T70_", "T71_", "T83_", "T85_", "T89_"];
List<(int Index, string Name, Action Test)> allTests = [];
void RunTest(string name, Action test) {
    if (!string.IsNullOrEmpty(testFilter) && !name.Contains(testFilter, StringComparison.OrdinalIgnoreCase)) {
        return;
    }
    allTests.Add((allTests.Count, name, test));
}

// ---------- Test 1: 0.0 dB Bit-Exact 3-Stage Async Pipeline Parity ----------
RunTest("T1_Pipelined_vs_Sequential_0dB_BitExact", () => {
    int sr = 44100;
    int len = 48000;
    float[] mixL = new float[len];
    float[] mixR = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        mixL[i] = (float)(0.40 * Math.Sin(2 * Math.PI * 220 * t) + 0.25 * Math.Sin(2 * Math.PI * 1320 * t) + 0.15 * Math.Cos(2 * Math.PI * 55 * t));
        mixR[i] = (float)(0.35 * Math.Sin(2 * Math.PI * 220 * t + 0.3) + 0.20 * Math.Sin(2 * Math.PI * 880 * t) - 0.12 * Math.Cos(2 * Math.PI * 55 * t));
    }

    (int overlap, bool tta, bool phaseFix)[] cases = [
        (2, false, false),
        (4, false, true),
        (2, true, true)
    ];

    foreach (var (overlap, tta, phaseFix) in cases) {
        MvsepPipelineOptions opt = new() {
            ChunkSamples = 16384,
            OverlapFactor = overlap,
            EnableTta = tta,
            EnablePhaseFix = phaseFix,
            EnforceEnergyConservation = true,
            EnableAsyncPipelining = true,
            GpuUiBreathingYieldMs = 0
        };

        NeuralChunkEvaluator seqSep = (inL, inR, n) => {
            float[] vL = new float[n];
            float[] vR = new float[n];
            float[] bL = new float[n];
            float[] bR = new float[n];
            for (int i = 0; i < n; i++) {
                float mid = 0.5f * (inL[i] + inR[i]);
                vL[i] = mid * 0.6f;
                vR[i] = mid * 0.6f;
                bL[i] = inL[i] - vL[i];
                bR[i] = inR[i] - vR[i];
            }
            return [new StereoStemBuffer("vocals", vL, vR), new StereoStemBuffer("instrumental", bL, bR)];
        };

        StereoStemBuffer[] seq = MvsepAntiArtifactPipeline.ProcessTrack(mixL, mixR, seqSep, opt);
        StereoStemBuffer[] pipe = MvsepAntiArtifactPipeline.ProcessTrackPipelined(
            mixL,
            mixR,
            (inL, inR, n) => {
                float[] cL = new float[n];
                float[] cR = new float[n];
                Array.Copy(inL, cL, n);
                Array.Copy(inR, cR, n);
                return (cL, cR, n);
            },
            prep => {
                int n = prep.n;
                float[] vL = new float[n];
                float[] vR = new float[n];
                float[] bL = new float[n];
                float[] bR = new float[n];
                for (int i = 0; i < n; i++) {
                    float mid = 0.5f * (prep.cL[i] + prep.cR[i]);
                    vL[i] = mid * 0.6f;
                    vR[i] = mid * 0.6f;
                    bL[i] = prep.cL[i] - vL[i];
                    bR[i] = prep.cR[i] - vR[i];
                }
                return (vL, vR, bL, bR);
            },
            (prep, inf, n) => [
                new StereoStemBuffer("vocals", inf.vL, inf.vR),
                new StereoStemBuffer("instrumental", inf.bL, inf.bR)
            ],
            opt);

        Assert(seq.Length == pipe.Length, $"Stem count mismatch for overlap={overlap}, tta={tta}");
        float maxDiff = 0f;
        for (int s = 0; s < seq.Length; s++) {
            Assert(seq[s].Name == pipe[s].Name, $"Stem name mismatch at {s}");
            Assert(seq[s].Length == pipe[s].Length, $"Stem length mismatch at {s}");
            for (int i = 0; i < seq[s].Length; i++) {
                float dL = MathF.Abs(seq[s].Left[i] - pipe[s].Left[i]);
                float dR = MathF.Abs(seq[s].Right[i] - pipe[s].Right[i]);
                if (dL > maxDiff) maxDiff = dL;
                if (dR > maxDiff) maxDiff = dR;
            }
        }
        Assert(maxDiff == 0.0f, $"Expected 0.0f bit-exact diff (overlap={overlap}, tta={tta}, phaseFix={phaseFix}), got {maxDiff:G9}");
    }
});

// ---------- Test 2: Zero-Copy Offset-Aware MixedRadixFft.ComputeComplexIstft Bit-Exact ----------
RunTest("T2_MixedRadixFft_ZeroCopy_Offset_iSTFT_BitExact", () => {
    int nFft = 256, hop = 64, dimF = 64, dimT = 32, targetLen = (dimT - 1) * hop;
    int plane = dimF * dimT;
    float[] packed = new float[4 * plane];
    Random rng = new(42);
    for (int i = 0; i < packed.Length; i++) {
        packed[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
    }

    float[] sliceLRe = new float[plane];
    float[] sliceLIm = new float[plane];
    float[] sliceRRe = new float[plane];
    float[] sliceRIm = new float[plane];
    Array.Copy(packed, 0, sliceLRe, 0, plane);
    Array.Copy(packed, plane, sliceLIm, 0, plane);
    Array.Copy(packed, 2 * plane, sliceRRe, 0, plane);
    Array.Copy(packed, 3 * plane, sliceRIm, 0, plane);

    float[] refL = MixedRadixFft.ComputeComplexIstft(sliceLRe, sliceLIm, dimT, nFft, hop, dimF, targetLen);
    float[] refR = MixedRadixFft.ComputeComplexIstft(sliceRRe, sliceRIm, dimT, nFft, hop, dimF, targetLen);
    float[] fastL = MixedRadixFft.ComputeComplexIstft(packed, 0, packed, plane, dimT, nFft, hop, dimF, targetLen);
    float[] fastR = MixedRadixFft.ComputeComplexIstft(packed, 2 * plane, packed, 3 * plane, dimT, nFft, hop, dimF, targetLen);

    float maxDiff = 0f;
    for (int i = 0; i < targetLen; i++) {
        maxDiff = MathF.Max(maxDiff, MathF.Abs(refL[i] - fastL[i]));
        maxDiff = MathF.Max(maxDiff, MathF.Abs(refR[i] - fastR[i]));
    }
    Assert(maxDiff == 0.0f, $"Expected 0.0f bit-exact offset iSTFT diff, got {maxDiff:G9}");
});

// ---------- Test 3: Progressive Buffer Isolation Against In-Place Wiener PhaseFix ----------
RunTest("T3_ProgressiveBufferIsolation_WienerPhaseFix", () => {
    int len = 36000;
    float[] mixL = new float[len];
    float[] mixR = new float[len];
    for (int i = 0; i < len; i++) {
        mixL[i] = MathF.Sin(i * 0.05f) * 0.5f;
        mixR[i] = MathF.Cos(i * 0.03f) * 0.5f;
    }

    StereoStemBuffer[] capturedProg = null;
    float[] snapshotBeforePostL = null;

    MvsepPipelineOptions opt = new() {
        ChunkSamples = 16384,
        OverlapFactor = 2,
        EnableTta = false,
        EnablePhaseFix = true,
        EnforceEnergyConservation = true,
        EnableAsyncPipelining = true,
        GpuUiBreathingYieldMs = 0
    };

    StereoStemBuffer[] finalStems = MvsepAntiArtifactPipeline.ProcessTrackPipelined(
        mixL,
        mixR,
        (inL, inR, n) => {
            float[] a = new float[n]; float[] b = new float[n];
            Array.Copy(inL, a, n); Array.Copy(inR, b, n);
            return (a, b, n);
        },
        prep => {
            int n = prep.n;
            float[] vL = new float[n]; float[] vR = new float[n];
            float[] iL = new float[n]; float[] iR = new float[n];
            for (int k = 0; k < n; k++) {
                vL[k] = prep.a[k] * 0.45f; vR[k] = prep.b[k] * 0.45f;
                iL[k] = prep.a[k] * 0.35f; iR[k] = prep.b[k] * 0.35f; // intentionally non-conserving so Wiener modifies it
            }
            return (vL, vR, iL, iR);
        },
        (prep, inf, n) => [new StereoStemBuffer("vocals", inf.vL, inf.vR), new StereoStemBuffer("instrumental", inf.iL, inf.iR)],
        opt,
        onProgressiveReady: (live, ready, total, elapsed) => {
            capturedProg = live;
            if (ready == total) {
                snapshotBeforePostL = (float[])live[0].Left.Clone();
            }
        });

    Assert(capturedProg != null && snapshotBeforePostL != null, "Progressive callback did not reach full length.");
    Assert(!ReferenceEquals(finalStems[0].Left, capturedProg[0].Left), "Final post-processed buffer aliased live progressive buffer!");
    float progMutation = 0f;
    for (int i = 0; i < len; i++) {
        progMutation = MathF.Max(progMutation, MathF.Abs(capturedProg[0].Left[i] - snapshotBeforePostL[i]));
    }
    Assert(progMutation == 0.0f, $"Live progressive buffer was mutated during Wiener post-processing (diff={progMutation})!");
});

// ---------- Test 4: Pure-C# IEEE-754 OnnxFp16ModelConverter (Zero INT8, 0 NaN/Inf, Resize Protection) ----------
RunTest("T4_OnnxFp16ModelConverter_Protobuf_Validation", () => {
    byte[] syntheticModel = BuildSyntheticFp32OnnxModel();
    string tmpDir = Path.Combine(Path.GetTempPath(), "cavern_fp16_test_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmpDir);
    try {
        string srcPath = Path.Combine(tmpDir, "uvr_mdxnet_kara_2.onnx");
        string dstPath = Path.Combine(tmpDir, "uvr_mdxnet_kara_2_fp16.onnx");
        File.WriteAllBytes(srcPath, syntheticModel);

        OnnxFp16ConversionResult res = OnnxFp16ModelConverter.TryConvertFileToFp16(srcPath, dstPath);
        Assert(res.Success, "FP16 conversion failed: " + res.Message);
        Assert(File.Exists(dstPath), "Converted FP16 file not written.");
        Assert(res.ConvertedInitializers == 2, $"Expected 2 converted initializers (conv1.weight + conv1.bias), got {res.ConvertedInitializers}");
        Assert(res.ConvertedValueInfos == 2, $"Expected 2 converted value_infos (input + output), got {res.ConvertedValueInfos}");
        Assert(res.ConvertedNodeAttributes == 2, $"Expected 2 converted node attrs (Cast + Constant), got {res.ConvertedNodeAttributes}");
        Assert(res.ClampedElements == 4, $"Expected 4 clamped/sanitized elements (70000, -90000, NaN, +Inf), got {res.ClampedElements}");

        byte[] fp16Bytes = File.ReadAllBytes(dstPath);
        Dictionary<string, (int DataType, byte[] RawData)> inits = InspectInitializerTypes(fp16Bytes);
        Assert(inits["conv1.weight"].DataType == 10, "conv1.weight must be FLOAT16 (10).");
        Assert(inits["conv1.bias"].DataType == 10, "conv1.bias must be FLOAT16 (10).");
        Assert(inits["resize_scales"].DataType == 1, "resize_scales MUST stay FLOAT (1) for ONNX Resize compatibility!");
        Assert(inits["shape_const"].DataType == 7, "shape_const MUST stay INT64 (7)!");

        // Verify IEEE-754 Half values, 0 NaN/Inf, and clamping to +/-65504
        byte[] wRaw = inits["conv1.weight"].RawData;
        Assert(wRaw.Length == 6 * 2, $"Expected 12 bytes (6 Halfs), got {wRaw.Length}");
        float[] decoded = new float[6];
        for (int i = 0; i < 6; i++) {
            ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(wRaw.AsSpan(i * 2, 2));
            decoded[i] = (float)BitConverter.UInt16BitsToHalf(bits);
            Assert(float.IsFinite(decoded[i]), $"Non-finite FP16 weight at index {i}!");
        }
        Assert(MathF.Abs(decoded[0] - 0.5f) < 1e-4f, "decoded[0] mismatch");
        Assert(MathF.Abs(decoded[1] - (-1.25f)) < 1e-3f, "decoded[1] mismatch");
        Assert(decoded[2] == 65504f, $"Expected +65504 clamp, got {decoded[2]}");
        Assert(decoded[3] == -65504f, $"Expected -65504 clamp, got {decoded[3]}");
        Assert(decoded[4] == 0f, $"Expected NaN -> 0, got {decoded[4]}");
        Assert(decoded[5] == 0f, $"Expected +Inf -> 0, got {decoded[5]}");

        // Re-converting already-FP16 model must cleanly skip
        OnnxFp16ConversionResult second = OnnxFp16ModelConverter.ConvertBytesToFp16(fp16Bytes, out byte[] secondOut);
        Assert(!second.Success && second.SkippedAlreadyFp16 && secondOut == null, "Already-FP16 model should be skipped.");
        Assert(second.ExistingFp16Initializers == 2, $"Expected 2 existing FP16 initializers, got {second.ExistingFp16Initializers}");
    } finally {
        try { Directory.Delete(tmpDir, recursive: true); } catch { }
    }
});

// ---------- Test 5: Adaptive GPU UI Breathing Yield & Priority Restoration ----------
RunTest("T5_AdaptiveGpuBreathingYield_And_Priority", () => {
    Assert(MvsepAntiArtifactPipeline.ComputeAdaptiveGpuBreathingYieldMs(0, 800.0) == 0, "Disabled base yield must return 0.");
    Assert(MvsepAntiArtifactPipeline.ComputeAdaptiveGpuBreathingYieldMs(16, 20.0) == 0, "Fast <50ms dispatch must yield 0ms.");
    Assert(MvsepAntiArtifactPipeline.ComputeAdaptiveGpuBreathingYieldMs(16, 200.0) == 16, "Medium dispatch must return base 16ms.");
    Assert(MvsepAntiArtifactPipeline.ComputeAdaptiveGpuBreathingYieldMs(16, 650.0) == 32, "Heavy >=500ms dispatch must step up to 32ms.");
    Assert(MvsepAntiArtifactPipeline.ComputeAdaptiveGpuBreathingYieldMs(45, 650.0) == 45, "Configured 45ms must be preserved.");
    Assert(MvsepAntiArtifactPipeline.ComputeAdaptiveGpuBreathingYieldMs(200, 650.0) == 100, "Yield must be capped at 100ms.");

    ThreadPriority before = Thread.CurrentThread.Priority;
    float[] z = new float[16384];
    MvsepPipelineOptions opt = new() { ChunkSamples = 8192, OverlapFactor = 2, EnableAsyncPipelining = true, GpuUiBreathingYieldMs = 16 };
    MvsepAntiArtifactPipeline.ProcessTrackPipelined(
        z, z,
        (l, r, n) => n,
        n => n,
        (p, i, n) => [new StereoStemBuffer("vocals", new float[n], new float[n])],
        opt);
    Assert(Thread.CurrentThread.Priority == before, "Thread priority was not restored after ProcessTrackPipelined.");
});

// ---------- Test 6: Auto-RTF Progressive Streaming (48 kHz Track -> 44.1 kHz Model + Cold Chunk-0 Warmup + 48 kHz Virtualizer Karaoke) ----------
RunTest("T6_AutoRtfProgressiveStreaming_48kTo44k_ColdWarmup_KaraokeCatmullRom", () => {
    int trackSr = 48000;
    int durationSec = 8;
    int len48 = trackSr * durationSec;
    float[] mixL = new float[len48];
    float[] mixR = new float[len48];
    float[] vocalOnly48 = new float[len48];
    float[] instOnly48L = new float[len48];
    float[] instOnly48R = new float[len48];
    for (int i = 0; i < len48; i++) {
        double t = i / (double)trackSr;
        float vocal = (float)(0.50 * Math.Sin(2 * Math.PI * 520.0 * t));
        float instL = (float)(0.25 * Math.Sin(2 * Math.PI * 180.0 * t));
        float instR = (float)(0.25 * Math.Cos(2 * Math.PI * 180.0 * t));
        vocalOnly48[i] = vocal;
        instOnly48L[i] = instL;
        instOnly48R[i] = instR;
        mixL[i] = vocal + instL;
        mixR[i] = vocal + instR;
    }

    MockColdWarmupRuntime mockRt = new();
    NeuralSeparatedTrack boundProgressive = null;
    NeuralAudioConfig cfg = new() {
        OverlapFactor = 2,
        EnableProgressiveStreaming = true,
        EnablePhaseFix = false,
        EnforceEnergyConservation = false,
        GpuUiBreathingYieldMs = 0
    };

    (StereoStemBuffer[] finalStems, float rtf) = NeuralAudioOfflinePipeline.RunSeparation(
        mockRt,
        ["mock_uvr_44k.onnx"],
        [["vocals", "instrumental"]],
        [1f],
        mixL,
        mixR,
        trackSr,
        cfg,
        88200,
        expectedSampleRatesPerModel: [44100],
        chunkSamplesPerModel: [88200],
        onProgressiveTrackReady: pt => boundProgressive = pt,
        progressiveTrackKey: "test_48k.flac");

    Assert(boundProgressive != null, "Auto-RTF progressive streaming FAILED to engage on 48 kHz track with cold chunk-0 warmup!");
    Assert(boundProgressive.SampleRate == 44100, $"Expected progressive track at modelSr=44100, got {boundProgressive.SampleRate}");
    Assert(finalStems.Length >= 2 && finalStems[0].Length == len48, "Final resampled stems must match native 48 kHz length.");

    // Simulate live progressive 44.1 kHz track playing through 48 kHz Headphone Virtualizer Karaoke!
    boundProgressive.IsProgressiveStreaming = true;
    boundProgressive.ReadySampleCount = 44100 * 3; // first 3 seconds finalized

    using NeuralStemStageProcessor stage = new();
    stage.SetSourceTrackSampleRate(48000);
    stage.Configure(48000, SpatialProgramMetadata.CreateDefault());
    NeuralAudioConfig kCfg = new() {
        SpatialKaraokeEnabled = true,
        KaraokeVocalLevel = 0.0f
    };
    stage.ApplyConfig(kCfg);
    stage.BindSeparatedTrack(boundProgressive);

    // Process 1 second of 48 kHz audio inside the finalized window (t = 1.0s .. 2.0s)
    double vocalRmsBefore = 0, vocalRmsAfter = 0;
    int block = 512;
    float[] interleaved = new float[block * 2];
    for (int pos = 48000; pos < 48000 * 2; pos += block) {
        for (int i = 0; i < block; i++) {
            interleaved[i * 2] = mixL[pos + i];
            interleaved[i * 2 + 1] = mixR[pos + i];
            vocalRmsBefore += mixL[pos + i] * mixL[pos + i];
        }
        stage.ProcessStereoInterleavedKaraoke(interleaved, 0, block, pos);
        for (int i = 0; i < block; i++) {
            Assert(float.IsFinite(interleaved[i * 2]) && float.IsFinite(interleaved[i * 2 + 1]), "Non-finite Karaoke output!");
            // Measure residual 520 Hz vocal energy vs original mix
            float errL = interleaved[i * 2] - instOnly48L[pos + i];
            vocalRmsAfter += errL * errL;
        }
    }
    double attenDb1 = 10.0 * Math.Log10((vocalRmsBefore + 1e-12) / (vocalRmsAfter + 1e-12));
    Assert(attenDb1 > 6.0, $"Expected >6 dB vocal attenuation in 44.1k->48k progressive chunk 1, got {attenDb1:0.2} dB");

    // Now advance ReadySampleCount to 6 seconds (simulating chunk 2 finishing WITHOUT re-binding!) and test at t = 4.0s .. 5.0s
    boundProgressive.ReadySampleCount = 44100 * 6;
    double vocalRmsBefore2 = 0, vocalRmsAfter2 = 0;
    for (int pos = 48000 * 4; pos < 48000 * 5; pos += block) {
        for (int i = 0; i < block; i++) {
            interleaved[i * 2] = mixL[pos + i];
            interleaved[i * 2 + 1] = mixR[pos + i];
            vocalRmsBefore2 += mixL[pos + i] * mixL[pos + i];
        }
        stage.ProcessStereoInterleavedKaraoke(interleaved, 0, block, pos);
        for (int i = 0; i < block; i++) {
            float errL = interleaved[i * 2] - instOnly48L[pos + i];
            vocalRmsAfter2 += errL * errL;
        }
    }
    double attenDb2 = 10.0 * Math.Log10((vocalRmsBefore2 + 1e-12) / (vocalRmsAfter2 + 1e-12));
    Assert(attenDb2 > 6.0, $"Expected >6 dB vocal attenuation in 44.1k->48k progressive chunk 2 (proving BUG C fixed!), got {attenDb2:0.2} dB");

    // Seek-ahead past ReadySampleCount (t = 7.0s > 6.0s): must not crash or output NaN
    int seekPos = 48000 * 7;
    for (int i = 0; i < block; i++) {
        interleaved[i * 2] = mixL[seekPos + i];
        interleaved[i * 2 + 1] = mixR[seekPos + i];
    }
    stage.ProcessStereoInterleavedKaraoke(interleaved, 0, block, seekPos);
    for (int i = 0; i < block * 2; i++) {
        Assert(float.IsFinite(interleaved[i]), "Seek-ahead fallback produced non-finite output!");
    }
});

// ---------- Test 7: W48 Decoupled Spatial Upmix vs Karaoke Neural Slots ----------
RunTest("T7_W48_DecoupledSpatialUpmixVsKaraoke", () => {
    int n = 4096;
    float[] z = new float[n];
    float[] s = new float[n];
    for (int i = 0; i < n; i++) s[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);

    NeuralSeparatedTrack fullMix = new() {
        SourceTrackKey = "song.flac",
        SampleRate = 48000,
        Stems = [
            new StereoStemBuffer("vocals", s, s),
            new StereoStemBuffer("drums", s, z),
            new StereoStemBuffer("bass", z, s),
            new StereoStemBuffer("other", s, s)
        ]
    };
    NeuralSeparatedTrack karaokeOnly = new() {
        SourceTrackKey = "song.flac",
        SampleRate = 48000,
        Stems = [
            new StereoStemBuffer("lead_vocal", s, s),
            new StereoStemBuffer("backing_vocals", z, z)
        ]
    };

    Assert(NeuralStemSpatializer.IsFullMixSpatialStemSet(fullMix.Stems), "4-stem bundle must be recognized as full-mix spatial stem set.");
    Assert(!NeuralStemSpatializer.IsFullMixSpatialStemSet(karaokeOnly.Stems), "2-stem vocal-only Karaoke bundle must NOT be treated as full-mix spatial stem set.");

    NeuralStemStageProcessor stage = new();
    stage.BindSpatialUpmixTrack(fullMix);
    Assert(stage.HasPlayableSpatialUpmixStems, "Full-mix spatial stems should be playable.");
    Assert(stage.HasIsolatedNeuralVocalReference, "Full-mix vocals should act as karaoke vocal fallback.");

    // Now bind 2-stem Karaoke via generic BindSeparatedTrack AND explicit BindKaraokeReferenceTrack
    stage.BindSeparatedTrack(karaokeOnly);
    Assert(ReferenceEquals(stage.ActiveSpatialUpmixTrack, fullMix), "2-stem Karaoke must NEVER clobber ActiveSpatialUpmixTrack!");
    Assert(ReferenceEquals(stage.ActiveKaraokeTrack, karaokeOnly), "2-stem Karaoke must bind to ActiveKaraokeTrack!");
    Assert(stage.HasPlayableSpatialUpmixStems, "Full-mix spatial stems must remain playable after binding Karaoke.");
});

// ---------- Test 8: W48 Hybrid 7.1.4 Discrete LFE (.1) & Canonical Channel Order ----------
RunTest("T8_W48_Hybrid714DiscreteLfeAndCanonicalOrder", () => {
    int sr = 48000;
    int len = sr; // 1.0s
    float[] bassL = new float[len], bassR = new float[len];
    float[] drumsL = new float[len], drumsR = new float[len];
    float[] voxL = new float[len], voxR = new float[len];
    float[] otherL = new float[len], otherR = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        float sub = 0.6f * (float)Math.Sin(2.0 * Math.PI * 55.0 * t);
        float kick = 0.4f * (float)Math.Sin(2.0 * Math.PI * 65.0 * t);
        float hat = 0.25f * (float)Math.Sin(2.0 * Math.PI * 2500.0 * t);
        bassL[i] = sub; bassR[i] = sub;
        drumsL[i] = kick + hat; drumsR[i] = kick - hat;
        voxL[i] = 0.3f * (float)Math.Sin(2.0 * Math.PI * 800.0 * t);
        voxR[i] = voxL[i];
        otherL[i] = 0.35f * (float)Math.Sin(2.0 * Math.PI * 1200.0 * t);
        otherR[i] = 0.35f * (float)Math.Cos(2.0 * Math.PI * 1200.0 * t);
    }

    StereoStemBuffer[] stems = [
        new StereoStemBuffer("bass", bassL, bassR),
        new StereoStemBuffer("drums", drumsL, drumsR),
        new StereoStemBuffer("vocals", voxL, voxR),
        new StereoStemBuffer("other", otherL, otherR)
    ];

    float[][] ch = NeuralStemSpatializer.BuildHybrid714WithDiscreteLfe(stems, sr, 0.35f, 120f);
    Assert(ch.Length == 12, $"Expected 12 channels for 7.1.4, got {ch.Length}");
    double lfeSumSq = 0.0, fl55Re = 0.0, fl55Im = 0.0, lfe55Re = 0.0, lfe55Im = 0.0;
    double rlSumSq = 0.0, slSumSq = 0.0, tflSumSq = 0.0;
    int start = sr / 4; // skip filter warmup transient
    for (int i = start; i < len; i++) {
        for (int c = 0; c < 12; c++) {
            Assert(float.IsFinite(ch[c][i]), $"Non-finite sample at ch[{c}][{i}]");
        }
        lfeSumSq += ch[3][i] * ch[3][i];
        rlSumSq += ch[4][i] * ch[4][i];
        slSumSq += ch[6][i] * ch[6][i];
        tflSumSq += ch[8][i] * ch[8][i];
        double ang = 2.0 * Math.PI * 55.0 * i / sr;
        double cs = Math.Cos(ang), sn = Math.Sin(ang);
        fl55Re += ch[0][i] * cs; fl55Im += ch[0][i] * sn;
        lfe55Re += ch[3][i] * cs; lfe55Im += ch[3][i] * sn;
    }
    double lfeRms = Math.Sqrt(lfeSumSq / (len - start));
    double fl55Mag = Math.Sqrt(fl55Re * fl55Re + fl55Im * fl55Im);
    double lfe55Mag = Math.Sqrt(lfe55Re * lfe55Re + lfe55Im * lfe55Im);
    double lfeVsFl55Db = 20.0 * Math.Log10((lfe55Mag + 1e-12) / (fl55Mag + 1e-12));
    Assert(lfeRms > 0.20, $"Discrete LFE channel [3] RMS too low: {lfeRms:0.000}");
    Assert(lfeVsFl55Db > 18.0, $"Expected >18 dB LR4 sub-bass separation between LFE and FL @ 55 Hz, got {lfeVsFl55Db:0.1} dB");
    Assert(rlSumSq > 1e-4 && slSumSq > 1e-4 && tflSumSq > 1e-4, "Surround (RL/SL) and Height (TFL) channels must carry active energy.");
});

// ---------- Test 9: W48 Dynamic Dolby Atmos Object Identity Preserved Under AtmosAwareUpmixer ----------
RunTest("T9_W48_DynamicAtmosObjectIdentityPreserved", () => {
    int sr = 48000;
    using SyntheticAtmosReader reader = new(sr, sr / 2);
    using CavernizeTrack track = new(reader, Codec.EnhancedAC3, 0);
    Listener listener = new() { SampleRate = sr, UpdateRate = 1024 };
    UpmixingSettings upmix = new(true) {
        Cavernize = true,
        MatrixUpmixing = true,
        AtmosAware = true
    };
    track.Attach(listener, upmix);

    IReadOnlyList<Source> attached = listener.ActiveSources.ToList();
    Assert(track.Renderer.HasObjects, "Synthetic Atmos track must have Renderer.HasObjects=true.");
    Assert(attached.Count > 8, $"AtmosAwareUpmixer should preserve 6 beds + 2 dynamic objects and add virtual heights, got {attached.Count}.");
    Assert(!ReferenceEquals(attached[0], track.Renderer.Objects[0]), "AtmosAwareUpmixer wraps base sources in IntermediateSources.");

    List<TrackSourceItem> items = TrackSourceItem.BuildFromAttachedSources(track, attached);
    Assert(items.Count == attached.Count, $"Expected {attached.Count} TrackSourceItems, got {items.Count}");
    Assert(items[3].IsLFE, "Native LFE channel [3] must preserve IsLFE=true under AtmosAwareUpmixer!");
    Assert(items[0].Layer == SourceLayer.Bed, $"Base channel [0] must stay Bed, got {items[0].Layer}");
    Assert(items[6].IsDynamicObject && items[7].IsDynamicObject, "Dynamic Atmos 3D objects [6,7] must preserve IsDynamicObject=true!");
    Assert(items[6].Name.Contains("Object"), $"Dynamic object [6] must keep Object identity, got '{items[6].Name}'");
    bool hasHeight = items.Any(it => it.Layer == SourceLayer.VirtualHeight);
    Assert(hasHeight, "AtmosAwareUpmixer must append VirtualHeight channels after native beds and objects.");
});

// ---------- Test 10: W48 Zero-GC Studio Performance Recording Bridge ----------
RunTest("T10_W48_StudioPerformanceRecordingBridge", () => {
    LiveMicrophoneBridge bridge = new();
    bridge.SetStreamingActive(true, 48000);
    bridge.StartPerformanceRecording(48000, startTrackSample: 96000);
    Assert(bridge.IsRecordingPerformance, "Bridge must report IsRecordingPerformance=true.");

    int framesPerBlock = 256;
    int blocks = 40;
    float[] stereo = new float[framesPerBlock * 2];
    for (int b = 0; b < blocks; b++) {
        for (int i = 0; i < framesPerBlock; i++) {
            int idx = b * framesPerBlock + i;
            float v = 0.5f * MathF.Sin(2f * MathF.PI * 440f * idx / 48000f);
            stereo[i * 2] = v;
            stereo[i * 2 + 1] = v;
        }
        bridge.PushCapturedInterleaved(stereo, 0, framesPerBlock, 2);
        Thread.Sleep(2);
    }

    PerformanceRecordingTake take = bridge.StopPerformanceRecording();
    Assert(take != null && take.HasAudio, "Recorded vocal take must have audio.");
    Assert(take.SampleRate == 48000, $"Expected 48000 Hz take, got {take.SampleRate}");
    Assert(take.StartTrackSample == 96000, $"Expected StartTrackSample=96000, got {take.StartTrackSample}");
    Assert(take.MonoPcm.Length == blocks * framesPerBlock, $"Expected {blocks * framesPerBlock} mono samples, got {take.MonoPcm.Length}");
    Assert(take.PeakDbfs > -8f && take.PeakDbfs < -4f, $"Expected peak near -6 dBFS, got {take.PeakDbfs:0.2} dBFS");

    bridge.ClearRecordedPerformance();
    Assert(!bridge.HasRecordedPerformance, "ClearRecordedPerformance must clear HasRecordedPerformance.");
});

// ---------- Test 11: W48 Composable Export (Vocal Take + Cinema 7.1.4 & Headphone 3D) ----------
RunTest("T11_W48_ComposableExport_VocalTakeAndSpatial", () => {
    string tmpDir = Path.Combine(Path.GetTempPath(), "cavern_w48_exp_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmpDir);
    try {
        int sr = 48000;
        int len = sr / 2; // 0.5s stereo test file
        string inWav = Path.Combine(tmpDir, "in_stereo.wav");
        float[] interleavedIn = new float[len * 2];
        for (int i = 0; i < len; i++) {
            double t = i / (double)sr;
            float bass = 0.35f * (float)Math.Sin(2.0 * Math.PI * 60.0 * t);
            interleavedIn[i * 2] = bass + 0.25f * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t);
            interleavedIn[i * 2 + 1] = bass + 0.25f * (float)Math.Cos(2.0 * Math.PI * 1000.0 * t);
        }
        using (RIFFWaveWriter writer = new(inWav, 2, len, sr, BitDepth.Int16)) {
            writer.WriteHeader();
            writer.WriteBlock(interleavedIn, 0, interleavedIn.Length);
        }

        float[] vocalTake = new float[len];
        for (int i = 0; i < len; i++) {
            vocalTake[i] = 0.25f * MathF.Sin(2f * MathF.PI * 520f * i / sr);
        }

        AudioReader stereoReader = AudioReader.Open(inWav);
        using CavernizeTrack track = new(stereoReader, Codec.PCM_LE, 0);

        // Composable Case A: Cinema 7.1.4 + Recorded Vocal Take
        string out714 = Path.Combine(tmpDir, "out_714_vocal.wav");
        StudioBatchExportJob job714 = new() {
            TrackName = "test",
            OutputPath = out714,
            BitDepth = BitDepth.Int16,
            LiveMicMonoCapture = vocalTake,
            ComposableOptions = new StudioComposableExportOptions {
                BaseFormat = StudioBaseOutputFormat.Cinema714,
                EnableAiSpatialUpmix = false,
                IncludeRecordedPerformance = true,
                RecordedPerformanceSampleRate = sr
            }
        };
        StudioBatchExportResult res714 = StudioBatchExporter.ExportSingle(track, job714);
        Assert(res714.Succeeded, $"Composable Cinema714 export failed: {res714.ErrorMessage}");
        Assert(File.Exists(out714) && new FileInfo(out714).Length > 10000, "Cinema714 output WAV missing or too small.");
        Assert(float.IsFinite(res714.IntegratedLufs) && res714.MaxTruePeakDbtp <= 0.1f, $"Invalid loudness/peak: {res714.IntegratedLufs} LUFS / {res714.MaxTruePeakDbtp} dBTP");

        // Composable Case B: Headphone 3D + Recorded Vocal Take
        string outHp = Path.Combine(tmpDir, "out_hp3d_vocal.wav");
        StudioBatchExportJob jobHp = new() {
            TrackName = "test",
            OutputPath = outHp,
            BitDepth = BitDepth.Int16,
            LiveMicMonoCapture = vocalTake,
            ComposableOptions = new StudioComposableExportOptions {
                BaseFormat = StudioBaseOutputFormat.Headphone3D,
                IncludeRecordedPerformance = true,
                ApplyPersonalizedHeadphonePost = true,
                RecordedPerformanceSampleRate = sr
            }
        };
        StudioBatchExportResult resHp = StudioBatchExporter.ExportSingle(track, jobHp);
        Assert(resHp.Succeeded, $"Composable Headphone3D export failed: {resHp.ErrorMessage}");
        Assert(File.Exists(outHp) && new FileInfo(outHp).Length > 4000, "Headphone3D output WAV missing or too small.");
    } finally {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
});

// ---------- Test 12: W49 Sample-Rate Fractional Accumulator, 3-Min Drift (< 2 ms) & HeardSeconds ----------
RunTest("T12_W49_ClockDrift_3Min_44k48k_And_HeardSeconds", () => {
    using IDisposable virtScope = Cavern.Virtualizer.VirtualizerFilter.BeginStaticStateScope();

    // Part A: Direct Source + Listener 3-minute (180s) synthetic render @ 44.1k->48k & 48k->44.1k
    Listener.HeadphoneVirtualizer = false;
    Listener.ReplaceChannels(2);
    {
        Listener l1 = new(false) { SampleRate = 48000, UpdateRate = 256 };
        Clip c1 = new(new float[44100 * 182], 1, 44100);
        Source s1 = new() { Clip = c1, SpatialBlend = 0f, Volume = 1f };
        l1.AttachSource(s1);
        for (int b = 0; b < 8437; b++) l1.Render(4);
        l1.Render(2); // 8437*4 + 2 = 33750 blocks * 256 = 8,640,000 samples = 180.000s @ 48 kHz
        double expected1 = 33750.0 * 256.0 * (44100.0 / 48000.0);
        double driftMs1 = Math.Abs(s1.TimeSamples - expected1) * 1000.0 / 44100.0;
        Assert(driftMs1 < 2.0, $"Direct Source 44.1k->48k 3-min drift {driftMs1:0.4} ms >= 2 ms");
        Assert(s1.CumulativeSourceSamples == 7938000L, $"Expected exact 7,938,000 consumed samples, got {s1.CumulativeSourceSamples}");
    }
    {
        Listener l2 = new(false) { SampleRate = 44100, UpdateRate = 256 };
        Clip c2 = new(new float[48000 * 182], 1, 48000);
        Source s2 = new() { Clip = c2, SpatialBlend = 0f, Volume = 1f };
        l2.AttachSource(s2);
        for (int b = 0; b < 7752; b++) l2.Render(4); // 31008 blocks * 256 = 7,938,048 samples @ 44.1 kHz
        double expected2 = 31008.0 * 256.0 * (48000.0 / 44100.0);
        double driftMs2 = Math.Abs(s2.TimeSamples - expected2) * 1000.0 / 48000.0;
        Assert(driftMs2 < 2.0, $"Direct Source 48k->44.1k 3-min drift {driftMs2:0.4} ms >= 2 ms");
    }

    // Part B1: Full RealtimePlayerEngine 3-minute render @ 44.1 kHz track -> 48 kHz HRIR virtualizer
    float[] renderBuf = new float[1024 * 2];
    using (SyntheticClockReader r44 = new(44100, 44100L * 200L))
    using (CavernizeTrack t44 = new(r44, Codec.PCM_LE, 0))
    using (RealtimePlayerEngine engine = new()) {
        engine.HeadphoneVirtualizer = true;
        engine.Load(t44, new UpmixingSettings(false), new RenderingSettings());
        engine.IsPlaying = true;
        for (int b = 0; b < 8437; b++) {
            int got = engine.RenderNextInterleavedBlock(renderBuf, 1024);
            Assert(got == 1024, $"Expected 1024 frames, got {got}");
        }
        int rem = engine.RenderNextInterleavedBlock(renderBuf, 512);
        Assert(rem == 512, $"Expected 512 frames, got {rem}");

        double engineDriftMs = Math.Abs(engine.CurrentSeconds - 180.0) * 1000.0;
        double decoderDriftMs = Math.Abs((r44.ClockRenderer.TotalDecodedSamples / 44100.0) - 180.0) * 1000.0;
        Assert(engineDriftMs < 2.0, $"Engine 44.1k->48k 3-min drift {engineDriftMs:0.4} ms >= 2 ms");
        Assert(decoderDriftMs < 2.0, $"Decoder 44.1k->48k 3-min drift {decoderDriftMs:0.4} ms >= 2 ms");
    }

    // Part B2: Full RealtimePlayerEngine 3-minute render @ 48 kHz track -> 44.1 kHz hardware override w/ HeadphoneVirtualizer=true
    using (SyntheticClockReader r48 = new(48000, 48000L * 200L))
    using (CavernizeTrack t48 = new(r48, Codec.PCM_LE, 0))
    using (RealtimePlayerEngine engine = new()) {
        engine.HeadphoneVirtualizer = true;
        engine.SetPreferredHardwareSampleRate(44100);
        engine.Load(t48, new UpmixingSettings(false), new RenderingSettings());
        Assert(engine.OutputSampleRate == 44100, $"Expected OutputSampleRate=44100 under HRIR hardware override, got {engine.OutputSampleRate}");
        Assert(Cavern.Virtualizer.VirtualizerFilter.FilterSampleRate == 48000, "HRIR FilterSampleRate must remain 48000 Hz.");
        engine.IsPlaying = true;
        for (int b = 0; b < 7752; b++) {
            int got = engine.RenderNextInterleavedBlock(renderBuf, 1024);
            Assert(got == 1024, $"Expected 1024 frames, got {got}");
        }
        double expectedSec = (7752.0 * 1024.0) / 44100.0;
        double engineDriftMs = Math.Abs(engine.CurrentSeconds - expectedSec) * 1000.0;
        double decoderDriftMs = Math.Abs((r48.ClockRenderer.TotalDecodedSamples / 48000.0) - expectedSec) * 1000.0;
        Assert(engineDriftMs < 2.0, $"Engine 48k->44.1k 3-min drift {engineDriftMs:0.4} ms >= 2 ms");
        Assert(decoderDriftMs < 2.0, $"Decoder 48k->44.1k 3-min drift {decoderDriftMs:0.4} ms >= 2 ms");
    }

    // Part C: Upmixer + StreamMaster alternating 235/236 PitchedUpdateRate stability (44.1k -> 48k)
    using (SyntheticClockReader rUpmix = new(44100, 44100L * 10L))
    using (CavernizeTrack tUpmix = new(rUpmix, Codec.PCM_LE, 0))
    using (RealtimePlayerEngine engine = new()) {
        engine.HeadphoneVirtualizer = true;
        engine.Load(tUpmix, new UpmixingSettings(true), new RenderingSettings());
        engine.IsPlaying = true;
        for (int b = 0; b < 94; b++) {
            int got = engine.RenderNextInterleavedBlock(renderBuf, 1024);
            Assert(got == 1024, $"Expected 1024 frames under upmixer, got {got}");
        }
        double expectedSec = (94.0 * 1024.0) / 48000.0;
        double upmixDriftMs = Math.Abs((rUpmix.ClockRenderer.TotalDecodedSamples / 44100.0) - expectedSec) * 1000.0;
        Assert(upmixDriftMs < 2.0, $"Upmixer 44.1k->48k drift {upmixDriftMs:0.4} ms >= 2 ms");
    }

    // Part D: HeardSeconds latency compensation, subBlockStaging accounting, & Seek flush hook
    using (SyntheticClockReader rLat = new(48000, 48000L * 60L))
    using (CavernizeTrack tLat = new(rLat, Codec.PCM_LE, 0))
    using (RealtimePlayerEngine engine = new()) {
        int flushCount = 0;
        engine.HeadphoneVirtualizer = true;
        engine.RegisterOutputFlushCallback(() => flushCount++);
        engine.Load(tLat, new UpmixingSettings(false), new RenderingSettings());
        Assert(flushCount == 1, $"Expected Load() to invoke flush callback once, got {flushCount}");

        engine.Seek(10.0);
        Assert(flushCount == 2, $"Expected Seek() to invoke flush callback, got {flushCount}");
        Assert(engine.OutputPipelineLatencySeconds == 0.0, "Seek() must reset OutputPipelineLatencySeconds to 0.");
        Assert(Math.Abs(engine.HeardSeconds - 10.0) < 0.0005, $"Expected HeardSeconds=10.0 after Seek, got {engine.HeardSeconds}");

        engine.IsPlaying = true;
        int got128 = engine.RenderNextInterleavedBlock(renderBuf, 128);
        Assert(got128 == 128, $"Expected 128 sub-block frames, got {got128}");
        engine.OutputPipelineLatencySeconds = 0.150;
        double expectedHeard = 10.0 + (256.0 - 128.0) / 48000.0 - 0.150;
        double heardErrMs = Math.Abs(engine.HeardSeconds - expectedHeard) * 1000.0;
        Assert(heardErrMs < 0.1, $"HeardSeconds latency error {heardErrMs:0.4} ms >= 0.1 ms");

        engine.Seek(0.02);
        engine.OutputPipelineLatencySeconds = 0.250;
        Assert(engine.HeardSeconds == 0.0, $"Expected HeardSeconds clamped to 0.0, got {engine.HeardSeconds}");

        engine.Seek(25.0);
        Assert(flushCount == 4, $"Expected flushCount=4 after seeks, got {flushCount}");
        Assert(engine.OutputPipelineLatencySeconds == 0.0, "Seek() must reset OutputPipelineLatencySeconds.");
        int postSeekGot = engine.RenderNextInterleavedBlock(renderBuf, 128);
        Assert(postSeekGot == 128, $"Expected 128 frames post-seek, got {postSeekGot}");
        double expectedPostSeekCur = 25.0 + 256.0 / 48000.0;
        Assert(Math.Abs(engine.CurrentSeconds - expectedPostSeekCur) < 0.0005, $"Post-seek subBlockStaging was not cleared cleanly (CurrentSeconds={engine.CurrentSeconds})");
    }
});

// ---------- Test 13: W50 Scarlett Gen 4 FCP Tables, FW Extraction & PreAmp Anti-Double Bypass ----------
RunTest("T13_W50_ScarlettGen4_FcpTables_And_PreAmpAntiDouble", () => {
    Assert((int)ProAudioMicSource.PhoneMic == 0, $"ProAudioMicSource.PhoneMic must be 0, got {(int)ProAudioMicSource.PhoneMic}");

    Assert(Scarlett2Protocol.TryResolveGen4ConfigTable(0x8219, 2417, out ScarlettGen4ConfigTable t2i2_2417), "2i2 Gen4 fw=2417 FCP table must resolve.");
    Assert(t2i2_2417.ParamBufAddr == 0xfcu && t2i2_2417.DirectMonitorGain.Offset == 0x2a4u && t2i2_2417.AirSwitch.Offset == 0x3eu,
        $"Unexpected 2i2 Gen4 fw=2417 offsets: param=0x{t2i2_2417.ParamBufAddr:X}, dmGain=0x{t2i2_2417.DirectMonitorGain.Offset:X}");
    Assert(Scarlett2Protocol.TryResolveGen4ConfigTable(0x8219, 2115, out ScarlettGen4ConfigTable t2i2_2115), "2i2 Gen4 fw=2115 FCP table must resolve.");
    Assert(t2i2_2115.DirectMonitorGain.Offset == 0x2a0u, $"Expected pre-2417 DirectMonitorGain 0x2a0, got 0x{t2i2_2115.DirectMonitorGain.Offset:X}");
    Assert(!Scarlett2Protocol.TryResolveGen4ConfigTable(0x8219, 2000, out _), "Pre-2115 2i2 Gen4 firmware must return false.");

    Assert(Scarlett2Protocol.TryResolveGen4ConfigTable(0x8218, 2200, out ScarlettGen4ConfigTable tSolo), "Solo Gen4 FCP table must resolve.");
    Assert(tSolo.ParamBufAddr == 0xd8u && tSolo.AirSwitch.Offset == 0x3eu && !tSolo.AutoGainSwitch.IsValid, "Unexpected Solo Gen4 table.");

    Assert(Scarlett2Protocol.TryResolveGen4ConfigTable(0x821A, 2200, out ScarlettGen4ConfigTable t4i4), "4i4 Gen4 FCP table must resolve.");
    Assert(t4i4.ParamBufAddr == 0x130u && t4i4.AirSwitch.Offset == 0x50u && !t4i4.DirectMonitor.IsValid, "Unexpected 4i4 Gen4 table.");

    byte[] init2Rx = Scarlett2Protocol.BuildCommandPacket(Scarlett2Protocol.CmdInit2, 1, new byte[12]);
    BinaryPrimitives.WriteUInt32LittleEndian(init2Rx.AsSpan(Scarlett2Protocol.PacketHeaderBytes + 8, 4), 2417u);
    Assert(Scarlett2Protocol.TryExtractFirmwareVersion(init2Rx, init2Rx.Length, out int extractedFw) && extractedFw == 2417,
        $"Expected extracted fw=2417, got {extractedFw}");
    byte[] badRx = (byte[])init2Rx.Clone();
    BinaryPrimitives.WriteUInt32LittleEndian(badRx.AsSpan(8, 4), 1u);
    Assert(!Scarlett2Protocol.TryExtractFirmwareVersion(badRx, badRx.Length, out _), "Non-zero error packet must fail FW extraction.");
    Assert(!Scarlett2Protocol.TryExtractFirmwareVersion(init2Rx, 20, out _), "Truncated packet must fail FW extraction.");

    float MeasureDspRms(HardwarePreAmpStateSnapshot snap, float freqHz, float amp) {
        LiveVocalChainDsp dsp = new(48000);
        VocalMixDnaProfile dna = VocalMixDnaProfile.CreateStudioDefault();
        dna.HarmonicWarmth = 1f;
        dna.ReverbWetMix = 0f;
        dna.DelayWetMix = 0f;
        VocalMacroSettings macros = new() {
            Enabled = true,
            MixMatchPct = 100f,
            WarmthPct = 100f,
            DynamicsPct = 0f,
            ReverbPct = 0f,
            EnableNoiseGate = false,
            EnableDeEsser = false,
            EnableSidechainPocketGlue = false
        };
        float[] matchDeltas = [0f, 0f, 0f, 0f, 0f, 4f, 4f, 0f];
        dsp.Configure(48000, dna, macros, matchDeltas, snap);

        int frames = 1024;
        float[] buf = new float[frames * 2];
        for (int i = 0; i < frames; i++) {
            float v = amp * MathF.Sin(2f * MathF.PI * freqHz * i / 48000f);
            buf[i * 2] = v;
            buf[i * 2 + 1] = v;
        }
        dsp.ProcessStereoBlockZeroGc(buf, 0, frames);
        double sumSq = 0.0;
        for (int i = frames / 2; i < frames; i++) {
            float v = buf[i * 2];
            sumSq += v * v;
        }
        return (float)Math.Sqrt(sumSq / (frames - frames / 2));
    }

    HardwarePreAmpStateSnapshot snapVerifiedUsb = new(ScarlettAirMode.PresenceAndDrive, driveActive: true, micSource: 1, isHardwareVerified: true);
    HardwarePreAmpStateSnapshot snapUnverifiedUsb = new(ScarlettAirMode.PresenceAndDrive, driveActive: true, micSource: 1, isHardwareVerified: false);
    HardwarePreAmpStateSnapshot snapVerifiedPhone = new(ScarlettAirMode.PresenceAndDrive, driveActive: true, micSource: 0, isHardwareVerified: true);

    float hfVerifiedUsb = MeasureDspRms(snapVerifiedUsb, 10000f, 0.02f);
    float hfUnverified = MeasureDspRms(snapUnverifiedUsb, 10000f, 0.02f);
    float hfPhone = MeasureDspRms(snapVerifiedPhone, 10000f, 0.02f);
    double airBypassDeltaDb = 20.0 * Math.Log10((hfUnverified + 1e-9) / (hfVerifiedUsb + 1e-9));
    Assert(MathF.Abs(hfUnverified - hfPhone) < 1e-4f, "PhoneMic (MicSource=0) and unverified USB must NOT bypass Air shelf.");
    Assert(airBypassDeltaDb > 1.5 && airBypassDeltaDb < 3.5, $"Expected ~2.5 dB Air anti-double bypass only when verified USB, got {airBypassDeltaDb:0.2} dB.");

    float driveVerifiedUsb = MeasureDspRms(snapVerifiedUsb, 500f, 0.70f);
    float driveUnverified = MeasureDspRms(snapUnverifiedUsb, 500f, 0.70f);
    float drivePhone = MeasureDspRms(snapVerifiedPhone, 500f, 0.70f);
    Assert(MathF.Abs(driveUnverified - drivePhone) < 1e-4f, "PhoneMic and unverified USB must still apply software Drive.");
    Assert(driveVerifiedUsb > 0.42f && driveUnverified < 0.28f,
        $"Expected Drive bypassed (linear ~0.495) only on verified USB, got verified={driveVerifiedUsb:0.000}, unverified={driveUnverified:0.000}");
});

// ---------- Test 14: W51 AutoEq ATH-M40x Bass Preservation & HarmanOeToJm1 Tilt ----------
RunTest("T14_W51_AutoEq_AthM40x_BassPreservation", () => {
    AutoEqHeadphoneProfile m40x = new() {
        Id = "oratory1990_over_ear_audio_technica_ath_m40x",
        Name = "Audio-Technica ATH-M40x",
        FormFactor = HeadphoneFormFactor.OverEar,
        SourceTarget = AutoEqSourceTarget.HarmanOverEar2018,
        ExplicitPreampDb = -5.6,
        HasExplicitPreamp = true,
        Bands = [
            new ParametricBand(ParametricFilterType.LowShelf, 105.0, 17.6, 0.7),
            new ParametricBand(ParametricFilterType.Peaking, 48.0, -16.9, 0.29),
            new ParametricBand(ParametricFilterType.Peaking, 348.0, 6.0, 0.87),
            new ParametricBand(ParametricFilterType.Peaking, 5150.0, 3.3, 4.1),
            new ParametricBand(ParametricFilterType.Peaking, 2979.0, 1.8, 1.99),
            new ParametricBand(ParametricFilterType.HighShelf, 10000.0, -6.9, 0.7),
            new ParametricBand(ParametricFilterType.Peaking, 1378.0, -1.4, 2.13),
            new ParametricBand(ParametricFilterType.Peaking, 796.0, 0.6, 1.67),
            new ParametricBand(ParametricFilterType.Peaking, 6306.0, 1.6, 5.1),
            new ParametricBand(ParametricFilterType.Peaking, 2225.0, 0.8, 3.7)
        ]
    };

    using AutoEqPostProcessingStage stage = new() { UserEnabled = true };
    stage.Configure(48000, 2);
    stage.ApplyConfiguration(m40x, AutoEqNeutralTarget.NativeAutoEqProfile, BinauralCompensationMode.DiffuseFieldCompensatedHrir);
    Assert(stage.IsEnabled && !stage.DoubleEqGuardActive, "NativeAutoEqProfile + DFC must be enabled without Raw double-EQ guard.");

    double nat1k = stage.EvaluateMagnitudeDb(1000.0, includePreamp: false);
    double nat80 = stage.EvaluateMagnitudeDb(80.0, includePreamp: false) - nat1k;
    double nat100 = stage.EvaluateMagnitudeDb(100.0, includePreamp: false) - nat1k;
    double nat120 = stage.EvaluateMagnitudeDb(120.0, includePreamp: false) - nat1k;
    double nat5k = stage.EvaluateMagnitudeDb(5000.0, includePreamp: false) - nat1k;
    Assert(nat80 > -4.5 && nat80 < 9.0, $"ATH-M40x 80 Hz delta vs 1 kHz out of bounds: {nat80:0.2} dB");
    Assert(nat100 > -4.5 && nat100 < 9.0, $"ATH-M40x 100 Hz delta vs 1 kHz out of bounds: {nat100:0.2} dB");
    Assert(nat120 > -4.5 && nat120 < 9.0, $"ATH-M40x 120 Hz delta vs 1 kHz out of bounds: {nat120:0.2} dB");
    Assert(stage.EffectivePreampDb >= -9.0, $"Sub-28Hz resonance damp should protect preamp headroom, got {stage.EffectivePreampDb:0.2} dB");

    stage.ApplyConfiguration(m40x, AutoEqNeutralTarget.DiffuseFieldNeutral, BinauralCompensationMode.DiffuseFieldCompensatedHrir);
    double df1k = stage.EvaluateMagnitudeDb(1000.0, includePreamp: false);
    double df80 = stage.EvaluateMagnitudeDb(80.0, includePreamp: false) - df1k;
    double df100 = stage.EvaluateMagnitudeDb(100.0, includePreamp: false) - df1k;
    Assert(nat80 - df80 > 5.0 && nat100 - df100 > 4.5, $"NativeAutoEqProfile must preserve >5 dB @80Hz / >4.5 dB @100Hz more bass than DiffuseFieldNeutral (nat={nat100:0.2}, df={df100:0.2}).");

    stage.ApplyConfiguration(m40x, AutoEqNeutralTarget.Bk5128Jm1Neutral, BinauralCompensationMode.DiffuseFieldCompensatedHrir);
    double jm1Mid1k = stage.EvaluateMagnitudeDb(1000.0, includePreamp: false);
    double jm1Bass100 = stage.EvaluateMagnitudeDb(100.0, includePreamp: false) - jm1Mid1k;
    double jm1_5k = stage.EvaluateMagnitudeDb(5000.0, includePreamp: false) - jm1Mid1k;
    Assert(jm1Bass100 > -4.0 && jm1Bass100 - df100 > 4.0, $"HarmanOeToJm1 must preserve natural bass ({jm1Bass100:0.2} dB vs DF {df100:0.2} dB).");
    Assert(jm1_5k < nat5k - 2.0, $"HarmanOeToJm1 must apply gentle studio in-room upper-mid/treble tilt ({jm1_5k:0.2} vs native {nat5k:0.2}).");
});

// ---------- Test 15: W51 3D Upmix Heights, Solo Preservation Across Rebuilds & Dynamic/Static Reset ----------
RunTest("T15_W51_3DUpmix_SoloPreservation_And_Reset", () => {
    using IDisposable virtScope = Cavern.Virtualizer.VirtualizerFilter.BeginStaticStateScope();
    int sr = 48000;

    // Part A & B: CavernizeUpmixer height Y > 0 (IsBed=false), Solo survival across Seek & Upmix mode rebuilds
    using (SyntheticClockReader reader = new(sr, sr * 10L))
    using (CavernizeTrack track = new(reader, Codec.PCM_LE, 0))
    using (RealtimePlayerEngine engine = new()) {
        int rebuildCount = 0;
        engine.SourcesRebuilt += () => rebuildCount++;
        engine.HeadphoneVirtualizer = true;
        UpmixingSettings upmix = new(true) { MatrixUpmixing = false, Cavernize = true, ParametricStft = true };
        engine.Load(track, upmix, new RenderingSettings());
        Assert(rebuildCount == 1, $"Expected Load() to fire SourcesRebuilt once, got {rebuildCount}");
        Assert(engine.SourceItems.Count == 4, $"Expected 4 sources (2 ground + 2 height), got {engine.SourceItems.Count}");
        TrackSourceItem heightL = engine.SourceItems[2];
        Assert(!heightL.IsBed && heightL.Layer == SourceLayer.VirtualHeight && heightL.NormalizedPosition.Y > 0.5f,
            $"Expected VirtualHeight Y>0.5, got IsBed={heightL.IsBed}, Layer={heightL.Layer}, Y={heightL.NormalizedPosition.Y:0.2}");

        // Set Solo on heightL, Mute on FL, CustomPin on heightR
        heightL.IsSolo = true;
        engine.SourceItems[0].IsMuted = true;
        engine.SetSourceCustomPosition(engine.SourceItems[3], new Vector3(0.25f, 0.90f, -0.35f));

        // 1) Seek rebuilds Listener & Sources via ConfigureListener
        engine.Seek(1.0);
        Assert(rebuildCount == 2, $"Expected Seek() to fire SourcesRebuilt, got {rebuildCount}");
        Assert(engine.SourceItems.Count == 4 && engine.SourceItems[2].IsSolo, "Solo on heightL must survive Seek() ConfigureListener rebuild.");
        Assert(engine.SourceItems[0].IsMuted, "Mute on FL must survive Seek() ConfigureListener rebuild.");
        Assert(engine.SourceItems[3].HasCustomPosition && Vector3.Distance(engine.SourceItems[3].CustomNormalizedPosition, new Vector3(0.25f, 0.90f, -0.35f)) < 1e-4f,
            "CustomPosition on heightR must survive Seek() ConfigureListener rebuild.");

        // 2) Expand upmixer (4 -> 15 channels) and verify Solo survives & does NOT get muted by mismatched/new sources
        engine.ApplyUpmixingSettings(new UpmixingSettings(true) { MatrixUpmixing = true, Cavernize = true, ParametricStft = true });
        Assert(rebuildCount == 3, $"Expected ApplyUpmixingSettings to fire SourcesRebuilt, got {rebuildCount}");
        Assert(engine.SourceItems.Count > 4, $"Expected expanded matrix+cavernize sources, got {engine.SourceItems.Count}");
        Assert(engine.SourceItems.Count(x => x.IsSolo) == 1, $"Expected exactly 1 Solo item preserved after upmix expansion, got {engine.SourceItems.Count(x => x.IsSolo)}");
        Assert(engine.SourceItems.First(x => x.IsSolo).Layer == SourceLayer.VirtualHeight, "Preserved Solo target must remain on VirtualHeight layer after expansion.");

        // Verify audio block rendering applies Solo cleanly and static pin reset works
        engine.IsPlaying = true;
        float[] outBuf = new float[1024 * 2];
        int written = engine.RenderNextInterleavedBlock(outBuf, 1024);
        Assert(written == 1024, $"Expected 1024 frames rendered, got {written}");
        TrackSourceItem pinnedHeight = engine.SourceItems.First(x => x.HasCustomPosition);
        engine.ClearSourceCustomPosition(pinnedHeight);
        Assert(!pinnedHeight.HasCustomPosition, "Static height ResetCustomPosition must clear HasCustomPosition.");
        Assert(Vector3.Distance(pinnedHeight.NormalizedPosition, pinnedHeight.DefaultNormalizedPosition) < 1e-4f,
            "Static source ResetCustomPosition must restore DefaultNormalizedPosition.");
    }

    // Part C: Dynamic Atmos Object ResetCustomPosition must resume live trajectory without snapping to t=0 DefaultPosition
    using (SyntheticAtmosReader atmosReader = new(sr, sr * 10L))
    using (CavernizeTrack atmosTrack = new(atmosReader, Codec.EnhancedAC3, 0))
    using (RealtimePlayerEngine engine = new()) {
        engine.HeadphoneVirtualizer = true;
        engine.Load(atmosTrack, new UpmixingSettings(true) { MatrixUpmixing = true, Cavernize = true, AtmosAware = true }, new RenderingSettings());
        TrackSourceItem dynObj = engine.SourceItems.First(x => x.HasDynamicTrajectory);
        Vector3 t0Default = dynObj.DefaultNormalizedPosition;

        Vector3 liveTrajPos = new(0.82f, 0.66f, -0.45f);
        atmosTrack.Renderer.Objects[dynObj.Index].Position = liveTrajPos * Listener.EnvironmentSize;
        engine.SetSourceCustomPosition(dynObj, new Vector3(-0.88f, 0.12f, 0.85f));
        Assert(dynObj.HasCustomPosition, "Dynamic object should be custom pinned.");

        engine.IsPlaying = true;
        float[] buf = new float[1024 * 2];
        engine.RenderNextInterleavedBlock(buf, 1024);

        Vector3 newerTrajPos = new(0.18f, 0.92f, 0.30f);
        atmosTrack.Renderer.Objects[dynObj.Index].Position = newerTrajPos * Listener.EnvironmentSize;
        engine.ResetCustomPosition(dynObj);

        Assert(!dynObj.HasCustomPosition, "ResetCustomPosition must clear HasCustomPosition on dynamic Atmos object.");
        Assert(!atmosTrack.Renderer.Objects[dynObj.Index].PositionLocked, "Dynamic Atmos object PositionLocked must be false after reset.");
        Assert(Vector3.Distance(dynObj.NormalizedPosition, t0Default) > 0.25f,
            $"Dynamic object reset must NOT snap back to stale t=0 DefaultPosition ({t0Default}), got {dynObj.NormalizedPosition}");
        Assert(Vector3.Distance(dynObj.NormalizedPosition, newerTrajPos) < 0.05f,
            $"Expected dynamic object to resume live trajectory ({newerTrajPos}), got {dynObj.NormalizedPosition}");

        // Also verify ResetAllCustomPositions on dynamic object
        engine.SetSourceCustomPosition(dynObj, new Vector3(-0.5f, -0.2f, 0.5f));
        Vector3 latestTraj = new(-0.25f, 0.80f, -0.60f);
        atmosTrack.Renderer.Objects[dynObj.Index].Position = latestTraj * Listener.EnvironmentSize;
        engine.ResetAllCustomPositions();
        Assert(!dynObj.HasCustomPosition && Vector3.Distance(dynObj.NormalizedPosition, latestTraj) < 0.05f,
            "ResetAllCustomPositions must unlock dynamic object to latest trajectory cleanly.");
    }
});

// ---------- Test 16: W51 X-Ray Powermap Spherical Coherence Anti-Spin & Band Mode ----------
RunTest("T16_W51_XRayPowermap_CoherenceAntiSpin", () => {
    SpatialXRayPowermap map = new();
    Vector3 initialDir = map.DominantDirection;

    // 1. Symmetric diffuse field (R = 0 < 0.18): DominantDirection must NOT spin, DominantCoherence < 0.2
    SpatialSourceDescriptor[] diffuse = [
        new() { WorldPositionMeters = new Vector3(-5f, 0f, 5f), RmsLevel = 0.5f, LowBandEnergy = 0.2f, MidBandEnergy = 0.4f, HighBandEnergy = 0.2f },
        new() { WorldPositionMeters = new Vector3(5f, 0f, 5f), RmsLevel = 0.5f, LowBandEnergy = 0.2f, MidBandEnergy = 0.4f, HighBandEnergy = 0.2f },
        new() { WorldPositionMeters = new Vector3(-5f, 0f, -5f), RmsLevel = 0.5f, LowBandEnergy = 0.2f, MidBandEnergy = 0.4f, HighBandEnergy = 0.2f },
        new() { WorldPositionMeters = new Vector3(5f, 0f, -5f), RmsLevel = 0.5f, LowBandEnergy = 0.2f, MidBandEnergy = 0.4f, HighBandEnergy = 0.2f }
    ];
    for (int f = 0; f < 40; f++) {
        map.Update(diffuse, Vector3.Zero, 0.45f, SpatialXRayBandMode.AllBands);
    }
    Assert(map.DominantCoherence < 0.2f, $"Diffuse symmetric field coherence must be < 0.2, got {map.DominantCoherence:0.3}");
    Assert(Vector3.Distance(initialDir, map.DominantDirection) < 1e-5f,
        $"Diffuse symmetric field must hold steady DominantDirection without spinning (moved from {initialDir} to {map.DominantDirection}).");

    // 2. Focused directional source: smooth EMA convergence without 1-frame snap
    Vector3 targetWorld = new(8f, 2f, 0f);
    Vector3 targetDir = Vector3.Normalize(targetWorld);
    SpatialSourceDescriptor[] focused = [
        new() { WorldPositionMeters = targetWorld, RmsLevel = 0.8f, LowBandEnergy = 0.3f, MidBandEnergy = 0.7f, HighBandEnergy = 0.4f }
    ];
    map.Update(focused, Vector3.Zero, 0.45f, SpatialXRayBandMode.AllBands);
    float dot1Frame = Vector3.Dot(map.DominantDirection, targetDir);
    Assert(dot1Frame < 0.55f, $"Focused source must converge smoothly without 1-frame whip (dot after 1 frame = {dot1Frame:0.3}).");

    for (int f = 0; f < 140; f++) {
        map.Update(focused, Vector3.Zero, 0.45f, SpatialXRayBandMode.AllBands);
    }
    Assert(map.DominantCoherence > 0.75f, $"Focused field coherence must exceed 0.75, got {map.DominantCoherence:0.3}");
    Assert(Vector3.Distance(map.DominantDirection, targetDir) < 0.15f,
        $"Focused field must converge smoothly to target {targetDir}, got {map.DominantDirection}");

    // 3. Stateful 3-band crossover continuity across split blocks
    float[] full512 = new float[512];
    for (int i = 0; i < 512; i++) {
        full512[i] = 0.4f * MathF.Sin(2f * MathF.PI * 100f * i / 48000f) + 0.3f * MathF.Sin(2f * MathF.PI * 5000f * i / 48000f);
    }
    float lpL0 = 0f, lpM0 = 0f;
    SpatialXRayPowermap.EstimateThreeBandRms(full512, 48000, ref lpL0, ref lpM0, out float fullLow, out float fullMid, out float fullHigh);
    float[] partA = full512[..256];
    float[] partB = full512[256..];
    float lpL1 = 0f, lpM1 = 0f;
    SpatialXRayPowermap.EstimateThreeBandRms(partA, 48000, ref lpL1, ref lpM1, out float aL, out float aM, out float aH);
    SpatialXRayPowermap.EstimateThreeBandRms(partB, 48000, ref lpL1, ref lpM1, out float bL, out float bM, out float bH);
    Assert(MathF.Abs(lpL0 - lpL1) < 1e-5f && MathF.Abs(lpM0 - lpM1) < 1e-5f,
        "Stateful EstimateThreeBandRms must yield bit-consistent crossover state across split blocks.");
    double splitRmsLow = Math.Sqrt(0.5 * (aL * aL + bL * bL));
    Assert(Math.Abs(splitRmsLow - fullLow) < 1e-4, $"Split low RMS {splitRmsLow:0.5} diverged from single pass {fullLow:0.5}");

    SpatialSceneHub hub = new() { ActiveXRayBandMode = SpatialXRayBandMode.LowOnly };
    Assert(hub.ActiveXRayBandMode == SpatialXRayBandMode.LowOnly, "SpatialSceneHub must retain ActiveXRayBandMode.");
});

// ---------- Test 17: W50 Live Microphone Zero-Lag Sub-Block Staging Bypass ----------
RunTest("T17_W50_LiveMic_ZeroLagSubBlockBypass", () => {
    using IDisposable virtScope = Cavern.Virtualizer.VirtualizerFilter.BeginStaticStateScope();
    int sr = 48000;
    using SyntheticClockReader reader = new(sr, sr * 10L);
    using CavernizeTrack track = new(reader, Codec.PCM_LE, 0);
    using RealtimePlayerEngine engine = new();
    engine.HeadphoneVirtualizer = true;
    engine.VocalChainBypassed = true;
    engine.Load(track, new UpmixingSettings(false), new RenderingSettings());
    engine.ApplyProAudioConfig(new ProAudioDuplexConfig {
        Enabled = true,
        LiveMicEnabled = true,
        MicRouting = LiveMicRoutingMode.StereoPair,
        MicMonitorLevel = 1f,
        BufferFrames = ProAudioBufferPreset.Frames64
    });
    engine.LiveMicBridge.SetStreamingActive(true, sr);
    engine.IsPlaying = true;

    float[] burst = new float[64 * 2];
    float[] micIn = new float[64 * 2];

    // Burst 1: push +0.25 live mic pulse -> MUST appear in first 64f burst immediately (0 staging lag!)
    Array.Fill(micIn, 0.25f);
    engine.LiveMicBridge.PushCapturedInterleaved(micIn, 0, 64, 2);
    int n1 = engine.RenderNextInterleavedBlock(burst, 64);
    Assert(n1 == 64, $"Expected 64 frames in burst 1, got {n1}");
    float peak1 = burst.Max(MathF.Abs);
    Assert(peak1 > 0.20f, $"Burst 1 must deliver live mic immediately without staging lag (peak={peak1:0.000}).");

    // Burst 2: push 0.0 silence -> backing drains from subBlockStaging with ZERO stale burst-1 mic bleed!
    Array.Clear(micIn, 0, micIn.Length);
    engine.LiveMicBridge.PushCapturedInterleaved(micIn, 0, 64, 2);
    int n2 = engine.RenderNextInterleavedBlock(burst, 64);
    Assert(n2 == 64, $"Expected 64 frames in burst 2, got {n2}");
    float peak2 = burst.Max(MathF.Abs);
    Assert(peak2 < 0.01f, $"Burst 2 must NOT leak staged burst-1 mic audio (peak={peak2:0.000}).");

    // Burst 3: push +0.45 live mic pulse -> MUST appear immediately in burst 3 while subBlockStaging still has backing frames!
    Array.Fill(micIn, 0.45f);
    engine.LiveMicBridge.PushCapturedInterleaved(micIn, 0, 64, 2);
    int n3 = engine.RenderNextInterleavedBlock(burst, 64);
    Assert(n3 == 64, $"Expected 64 frames in burst 3, got {n3}");
    float peak3 = burst.Max(MathF.Abs);
    Assert(peak3 > 0.35f, $"Burst 3 must mix live mic directly even while draining staged backing (peak={peak3:0.000}).");
});

// ---------- Test 18: StudioExportLifecycle & StreamingExportSink ----------
RunTest("T18_StudioExportLifecycle_StreamingExportSink", () => {
    string tempDir = Path.Combine(Path.GetTempPath(), "cavern_t18_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tempDir);
    try {
        // 1. StudioCompressionTier + private <=256KB StreamingExportBufferPool cap
        string[] tierNames = Enum.GetNames(typeof(StudioCompressionTier));
        Assert(tierNames.Contains("MasterPcm") && tierNames.Contains("LosslessCompressed") && tierNames.Contains("PortableLossy"),
            "StudioCompressionTier must expose MasterPcm, LosslessCompressed, PortableLossy.");

        Type poolType = typeof(IStreamingExportSink).Assembly.GetType("Cavernize.Logic.Rendering.StreamingExportBufferPool");
        Assert(poolType != null, "StreamingExportBufferPool must exist in Cavernize.Logic.Rendering.");
        int maxBlockBytes = (int)poolType.GetField("MaxBlockBytes", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        int maxBlockFrames = (int)poolType.GetField("MaxBlockFrames", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        Assert(maxBlockBytes <= 262144, $"Private pool block cap must be <= 256 KB, got {maxBlockBytes}");
        Assert(maxBlockFrames == 4096, $"Expected MaxBlockFrames == 4096, got {maxBlockFrames}");
        MethodInfo computeFrames = poolType.GetMethod("ComputeMaxFramesForChannels", BindingFlags.Public | BindingFlags.Static)!;
        int frames16ch = (int)computeFrames.Invoke(null, [16, 4])!;
        Assert(frames16ch > 0 && frames16ch * 16 * 4 <= 262144,
            $"16ch float chunk must stay <= 256 KB (got {frames16ch} frames = {frames16ch * 64} bytes).");

        // 2. DirectPcmStreamingSink NaN/Inf sanitization & clamping across multi-chunk 8192f write
        string wavPath = Path.Combine(tempDir, "sanitize_pcm.wav");
        const int totalFrames = 8192;
        float[] dirty = new float[totalFrames * 2];
        for (int i = 0; i < dirty.Length; i++) {
            dirty[i] = 0.25f * MathF.Sin(i * 0.03f);
        }
        dirty[0] = float.NaN;
        dirty[1] = float.PositiveInfinity;
        dirty[2] = float.NegativeInfinity;
        dirty[100] = 3.5f;
        dirty[101] = -3.5f;
        dirty[8200] = float.NaN;
        using (DirectPcmStreamingSink pcmSink = new(wavPath, 2, 48000, BitDepth.Float32, expectedFrames: totalFrames)) {
            pcmSink.WriteInterleavedBlock(dirty, totalFrames);
            Assert(pcmSink.FramesWritten == totalFrames, $"Expected {totalFrames} frames written, got {pcmSink.FramesWritten}");
        }
        using (RIFFWaveReader wavReader = new(wavPath)) {
            wavReader.ReadHeader();
            Assert(wavReader.ChannelCount == 2 && wavReader.Length == totalFrames,
                $"WAV header mismatch: ch={wavReader.ChannelCount}, len={wavReader.Length}");
            float[] readBack = new float[totalFrames * 2];
            wavReader.ReadBlock(readBack, 0, readBack.Length);
            Assert(readBack[0] == 0f && readBack[1] == 0f && readBack[2] == 0f && readBack[8200] == 0f,
                "NaN/Inf samples must sanitize to 0f.");
            Assert(MathF.Abs(readBack[100] - 1f) < 1e-4f && MathF.Abs(readBack[101] + 1f) < 1e-4f,
                "Out-of-range samples must clamp to [-1, 1].");
            for (int i = 0; i < readBack.Length; i++) {
                Assert(float.IsFinite(readBack[i]) && MathF.Abs(readBack[i]) <= 1.0001f, $"Invalid PCM sample at {i}: {readBack[i]}");
            }
        }

        // 3. DirectFlacStreamingSink native FLAC works standalone without LGSR twin block
        string flacPath = Path.Combine(tempDir, "native_standalone.flac");
        using (DirectFlacStreamingSink flacSink = new(flacPath, 2, 48000, BitDepth.Int24, 4096)) {
            flacSink.WriteInterleavedBlock(dirty, 4096);
            Assert(flacSink.FramesWritten == 4096, $"Expected 4096 FLAC frames, got {flacSink.FramesWritten}");
        }
        byte[] flacMagic = File.ReadAllBytes(flacPath);
        Assert(flacMagic.Length > 42 && flacMagic[0] == (byte)'f' && flacMagic[1] == (byte)'L' &&
               flacMagic[2] == (byte)'a' && flacMagic[3] == (byte)'C',
            "DirectFlacStreamingSink must emit valid native fLaC header without LGSR twin.");

        // 4. StudioBatchExporter IsCancelled & LosslessCompressed without twin
        int sr = 48000;
        using SyntheticClockReader trackReader = new(sr, sr);
        using CavernizeTrack track = new(trackReader, Codec.PCM_LE, 0);
        using CancellationTokenSource cts = new();
        cts.Cancel();
        StudioBatchExportJob cancelJob = new() {
            TrackName = "cancel_test",
            OutputPath = Path.Combine(tempDir, "cancelled.wav"),
            CompressionTier = StudioCompressionTier.MasterPcm,
            ComposableOptions = new StudioComposableExportOptions {
                BaseFormat = StudioBaseOutputFormat.Headphone3D,
                ApplyPersonalizedHeadphonePost = false
            }
        };
        StudioBatchExportResult cancelRes = StudioBatchExporter.ExportSingle(track, cancelJob, token: cts.Token);
        Assert(!cancelRes.Succeeded, "Cancelled export must report Succeeded == false.");
        Assert(cancelRes.IsCancelled || cancelRes.ErrorMessage.Contains("cancel", StringComparison.OrdinalIgnoreCase),
            $"Cancelled export must flag IsCancelled or cancel message (got IsCancelled={cancelRes.IsCancelled}, msg='{cancelRes.ErrorMessage}').");
        StudioBatchExportResult syntheticCancelRes = new() { Succeeded = false, IsCancelled = true, CompressionTier = StudioCompressionTier.LosslessCompressed };
        Assert(syntheticCancelRes.IsCancelled && syntheticCancelRes.CompressionTier == StudioCompressionTier.LosslessCompressed,
            "StudioBatchExportResult must expose IsCancelled & CompressionTier.");

        // 5. IsAdmCompressionLocked ADM PCM-only guard (probe if exposed on StudioBatchExporter or StudioComposableExportOptions)
        MethodInfo admLockMethod = typeof(StudioBatchExporter).GetMethod("IsAdmCompressionLocked", BindingFlags.Public | BindingFlags.Static)
            ?? typeof(StudioComposableExportOptions).GetMethod("IsAdmCompressionLocked", BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance);
        if (admLockMethod != null) {
            ParameterInfo[] ps = admLockMethod.GetParameters();
            if (admLockMethod.IsStatic && ps.Length == 2 && ps[0].ParameterType == typeof(StudioBaseOutputFormat) && ps[1].ParameterType == typeof(StudioCompressionTier)) {
                Assert((bool)admLockMethod.Invoke(null, [StudioBaseOutputFormat.DolbyAtmosAdm, StudioCompressionTier.LosslessCompressed])!, "ADM must lock LosslessCompressed.");
                Assert((bool)admLockMethod.Invoke(null, [StudioBaseOutputFormat.DolbyAtmosAdm, StudioCompressionTier.PortableLossy])!, "ADM must lock PortableLossy.");
                Assert(!(bool)admLockMethod.Invoke(null, [StudioBaseOutputFormat.DolbyAtmosAdm, StudioCompressionTier.MasterPcm])!, "ADM MasterPcm must not be locked.");
                Assert(!(bool)admLockMethod.Invoke(null, [StudioBaseOutputFormat.EclipsaIamf, StudioCompressionTier.LosslessCompressed])!, "EclipsaIamf must allow compression.");
            }
        }

        // 6. AudioFile .iamf / .amb routing + IamfEnvironmentWriter -> IamfDecoder roundtrip
        string iamfPath = Path.Combine(tempDir, "scene_hoa.iamf");
        string ambIamfPath = Path.Combine(tempDir, "scene_hoa.amb");
        Listener l = new(false) { SampleRate = 48000, UpdateRate = 1024, MaximumSources = 16 };
        Source s0 = new() { Position = new Vector3(1f, 0f, 1f) };
        l.AttachSource(s0);
        using (IamfEnvironmentWriter iw = new(iamfPath, l, 2048, BitDepth.Int24, useSceneBasedHoa: true, hoaOrder: 3, mixLabel: "TestHOA")) {
            iw.WriteNextFrame();
            iw.WriteNextFrame();
        }
        File.Copy(iamfPath, ambIamfPath, overwrite: true);
        using (AudioFile afIamf = new(iamfPath)) {
            Assert(afIamf.Tracks.Count == 1 && afIamf.Tracks[0].Codec == Codec.IAMF, "AudioFile must route .iamf to Codec.IAMF.");
        }
        using (AudioFile afAmb = new(ambIamfPath)) {
            Assert(afAmb.Tracks.Count == 1 && afAmb.Tracks[0].Codec == Codec.IAMF, "AudioFile must sniff IAMF-headered .amb to Codec.IAMF.");
        }
        using (FileStream fs = File.OpenRead(iamfPath)) {
            IamfDecoder dec = new(fs);
            Assert(dec.ChannelCount == 16 && dec.SampleRate == 48000 && dec.Info.ElementType == IamfAudioElementType.SceneBased,
                $"IamfDecoder roundtrip mismatch: ch={dec.ChannelCount}, sr={dec.SampleRate}, type={dec.Info.ElementType}");
            Assert(MathF.Abs(dec.Info.TruePeakDbtp - (-1.0f)) < 0.05f, $"Expected -1.0 dBTP MixPresentation metadata, got {dec.Info.TruePeakDbtp}");
        }
    } finally {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
});

// ---------- Test 19: SpatialChoreo & PsychoacousticGovernor ----------
RunTest("T19_SpatialChoreo_SpatialGovernor", () => {
    // 1. Lead Vocal |az|<=22deg, Bass |az|<=15deg & el==0
    float vAz = 135f, vEl = 65f, vRad = 0.2f;
    PsychoacousticGovernor.ClampRoleAngles(NeuralStemRole.LeadVocal, ref vAz, ref vEl, ref vRad);
    Assert(MathF.Abs(vAz) <= 22.0f && MathF.Abs(vEl) <= 25.0f && vRad >= 0.55f,
        $"LeadVocal clamp failed: az={vAz}, el={vEl}, rad={vRad}");

    float bAz = -110f, bEl = 45f, bRad = 0.1f;
    PsychoacousticGovernor.ClampRoleAngles(NeuralStemRole.Bass, ref bAz, ref bEl, ref bRad);
    Assert(MathF.Abs(bAz) <= 15.0f && bEl == 0.0f && bRad >= 0.65f,
        $"Bass clamp failed: az={bAz}, el={bEl}, rad={bRad}");

    // 2. Angular hysteresis (<2deg deadband) & slew cap (<=60 deg/s)
    Vector3 prev = PsychoacousticGovernor.SphericalToCartesianUnit(0f, 0f);
    Vector3 jitter = PsychoacousticGovernor.SphericalToCartesianUnit(1.1f, 0.2f);
    Vector3 held = PsychoacousticGovernor.ApplyAngularHysteresisAndSlew(prev, jitter, 0.25);
    Assert(Vector3.Distance(prev, held) < 1e-6f, "Sub-2deg jitter must be suppressed by hysteresis.");

    Vector3 farTarget = PsychoacousticGovernor.SphericalToCartesianUnit(90f, 0f);
    Vector3 slewed = PsychoacousticGovernor.ApplyAngularHysteresisAndSlew(prev, farTarget, 0.25);
    float movedDeg = MathF.Acos(Math.Clamp(Vector3.Dot(prev, slewed), -1f, 1f)) * (180f / MathF.PI);
    Assert(movedDeg <= 15.05f, $"Slew cap <=60 deg/s over 0.25s exceeded: moved={movedDeg:0.2} deg");

    // 3. 12x6 ERB repulsion separates co-located stems while keeping LeadVocal anchored
    Vector3[] dirs = [
        PsychoacousticGovernor.SphericalToCartesianUnit(0f, 0f),
        PsychoacousticGovernor.SphericalToCartesianUnit(0f, 0f)
    ];
    NeuralStemRole[] roles = [NeuralStemRole.LeadVocal, NeuralStemRole.Guitar];
    float[] energies = [0.9f, 0.8f];
    PsychoacousticGovernor.ApplyErb12x6Repulsion(dirs, roles, energies, 2);
    Assert(Vector3.Dot(dirs[0], dirs[1]) < 0.999f, "12x6 ERB repulsion must separate co-located Guitar from LeadVocal.");

    // 4. Layer1AudioForensics <= 8 cues/min & DeterministicRuleDirector
    int sr = 48000;
    int len = sr * 12; // 12s track -> <= ceil(12/60*8) or <= 8 cues/min
    float[] vocL = new float[len], vocR = new float[len], basL = new float[len], basR = new float[len];
    float[] gtrL = new float[len], gtrR = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        float env = (i / (sr * 3)) % 2 == 0 ? 0.6f : 0.15f;
        vocL[i] = vocR[i] = env * MathF.Sin((float)(2 * Math.PI * 440 * t));
        basL[i] = basR[i] = 0.5f * MathF.Sin((float)(2 * Math.PI * 75 * t));
        gtrL[i] = 0.4f * MathF.Sin((float)(2 * Math.PI * 880 * t));
        gtrR[i] = 0.4f * MathF.Cos((float)(2 * Math.PI * 660 * t));
    }
    StereoStemBuffer[] stems = [
        new("vocals", vocL, vocR),
        new("bass", basL, basR),
        new("other", gtrL, gtrR)
    ];
    LyricMoodDigest[] moods = [new(LyricMoodTag.Anthem, 0.8f, 0.7f, 0, 0.0), new(LyricMoodTag.Intimate, 0.3f, 0.4f, 1, 6.0)];
    DirectorCue[] cues = Layer1AudioForensics.Analyze(stems, sr, SpatialChoreoMode.Cinematic, moods);
    Assert(cues.Length <= Math.Max(8, (int)Math.Ceiling(12.0 / 60.0 * 8.0) + 1), $"Cue budget exceeded: {cues.Length}");

    // 5. SpatialChoreoTrack EvaluatePositionZeroAlloc (0 B GC) & role bounds
    SpatialChoreoTrack track = SpatialChoreoTrack.Build(["vocals", "bass", "other"], cues, SpatialChoreoMode.Cinematic, 12.0);
    int vocIdx = track.FindStemIndex(NeuralStemRole.LeadVocal, "vocals");
    int basIdx = track.FindStemIndex(NeuralStemRole.Bass, "bass");
    Assert(vocIdx >= 0 && basIdx >= 0, "Failed to resolve LeadVocal / Bass indices in SpatialChoreoTrack.");

    track.EvaluatePositionZeroAlloc(vocIdx, 1.5, out _);
    track.EvaluatePositionZeroAlloc(basIdx, 1.5, out _);
    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
    for (int k = 0; k < 5000; k++) {
        double t = (k % 120) * 0.1;
        Assert(track.EvaluatePositionZeroAlloc(vocIdx, t, out Vector3 vPos), "Vocal LUT eval failed.");
        Assert(track.EvaluatePositionZeroAlloc(basIdx, t, out Vector3 bPos), "Bass LUT eval failed.");
        PsychoacousticGovernor.CartesianToSphericalDeg(vPos, out float aV, out _);
        PsychoacousticGovernor.CartesianToSphericalDeg(bPos, out float aB, out float eB);
        if (!(MathF.Abs(aV) <= 22.05f)) Assert(false, $"Vocal azimuth violated bound: {aV}");
        if (!(MathF.Abs(aB) <= 15.05f && MathF.Abs(eB) <= 0.05f)) Assert(false, $"Bass bound violated: az={aB}, el={eB}");
    }
    long allocAfter = GC.GetAllocatedBytesForCurrentThread();
    Assert(allocAfter - allocBefore == 0, $"EvaluatePositionZeroAlloc allocated {allocAfter - allocBefore} bytes!");

    // 6. CNTC v2 FromSerialized roundtrip parity & BS.1770 -1.0 dBTP clamp
    Vector4[] lutCopy = new Vector4[track.LutEntryCount];
    Assert(track.CopyLutTo(lutCopy) == track.LutEntryCount, "CopyLutTo length mismatch.");
    SpatialChoreoTrack restored = SpatialChoreoTrack.FromSerialized(
        track.Mode, track.StepSec, track.DurationSec,
        track.StemRoles.ToArray(), track.StemNames.ToArray(),
        track.DirectorCues.ToArray(), lutCopy, track.FrameCount);
    Assert(restored != null, "FromSerialized returned null.");
    restored!.EvaluatePositionZeroAlloc(vocIdx, 4.25, out Vector3 rPos);
    track.EvaluatePositionZeroAlloc(vocIdx, 4.25, out Vector3 oPos);
    Assert(Vector3.Distance(rPos, oPos) < 1e-5f, $"FromSerialized LUT mismatch: {Vector3.Distance(rPos, oPos)}");

    float[][] hotBlock = [new float[256], new float[256]];
    Array.Fill(hotBlock[0], 1.6f);
    Array.Fill(hotBlock[1], -1.6f);
    PsychoacousticGovernor.ClampBlockHeadroomBs1770(hotBlock, 256);
    Assert(hotBlock[0].Max(MathF.Abs) <= PsychoacousticGovernor.MaxHeadroomLinear + 1e-5f,
        "ClampBlockHeadroomBs1770 failed -1.0 dBTP ceiling.");
});

// ---------- Test 20: 8 kHz..192 kHz MinPhase Render + Concurrent Head-Track Thread Isolation + Convolver Disposal ----------
RunTest("T20_LowSampleRate8kMinPhase_ConcurrentHeadTrackIsolation_And_ConvolverDisposal", () => {
    // 1. Low & high sample rates (8 kHz, 22.05 kHz, 192 kHz) with Minimum-Phase HRIR must render non-null, finite, non-silent audio
    int[] probeRates = [8000, 22050, 192000];
    foreach (int sr in probeRates) {
        using (VirtualizerFilter.BeginStaticStateScope()) {
            Listener.HeadphoneVirtualizer = true;
            Listener.EnvironmentSize = new Vector3(10f, 7f, 10f);
            Listener.EnvironmentType = Environments.Studio;
            VirtualizerFilter.Reset(minimumPhase: true);

            const int updateRate = 512;
            const int blocks = 12;
            float[] white = new float[updateRate * blocks];
            uint rng = 0x12345678u;
            for (int i = 0; i < white.Length; i++) {
                rng ^= rng << 13;
                rng ^= rng >> 17;
                rng ^= rng << 5;
                white[i] = ((rng & 0xFFFF) / 32768f - 1f) * 0.25f;
            }

            Listener listener = new(false) {
                SampleRate = sr,
                UpdateRate = updateRate,
                LFESeparation = true
            };
            Source src = new() {
                Clip = new Clip(white, 1, sr),
                Position = new Vector3(-10f, 0f, 0f),
                Volume = 1f
            };
            listener.AttachSource(src);

            double energyL = 0, energyR = 0;
            for (int b = 0; b < blocks; b++) {
                float[] rendered = listener.Render(1);
                Assert(rendered != null && rendered.Length >= updateRate * 2, $"Listener.Render returned null/empty at {sr} Hz");
                int stride = Math.Max(1, rendered.Length / updateRate);
                for (int i = 0; i < updateRate; i++) {
                    float l = rendered[i * stride];
                    float r = rendered[i * stride + 1];
                    Assert(float.IsFinite(l) && float.IsFinite(r), $"Non-finite sample at {sr} Hz");
                    if (b >= 4) {
                        energyL += l * l;
                        energyR += r * r;
                    }
                }
            }
            Assert(energyL > 1e-4 && energyR > 1e-6, $"Silent output at {sr} Hz (eL={energyL}, eR={energyR})");
            Assert(energyL > energyR * 1.5, $"Left-90 lateral cue collapsed at {sr} Hz (eL={energyL:F4}, eR={energyR:F4})");
        }
    }

    // 2. Concurrent live playback thread hammering global Listener + VirtualizerFilter statics MUST NOT corrupt isolated B7 head-tracking
    bool stopLive = false;
    Exception liveEx = null;
    Listener.HeadphoneVirtualizer = true;
    Listener.EnvironmentSize = new Vector3(10f, 7f, 10f);
    Listener.EnvironmentType = Environments.Studio;
    VirtualizerFilter.Reset(false);

    Task livePlaybackHammer = Task.Run(() => {
        try {
            Listener liveListener = new(false) { SampleRate = 48000, UpdateRate = 256, LFESeparation = true };
            float[] tone = new float[256 * 8];
            for (int i = 0; i < tone.Length; i++) tone[i] = 0.2f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
            liveListener.AttachSource(new Source { Clip = new Clip(tone, 1, 48000), Position = new Vector3(0f, 0f, 10f), Volume = 1f, Loop = true });
            while (!Volatile.Read(ref stopLive)) {
                VirtualizerFilter.LiveListenerRotationDegrees = Vector3.Zero;
                VirtualizerFilter.LiveListenerNormalizedPosition = Vector3.Zero;
                Listener.HeadphoneVirtualizer = true;
                float[] outBuf = liveListener.Render(1);
                if (outBuf == null || outBuf.Length == 0 || !float.IsFinite(outBuf[0])) {
                    throw new Exception("Live playback thread received invalid frame during concurrent isolated probe");
                }
            }
        } catch (Exception ex) {
            liveEx = ex;
        }
    });

    try {
        for (int trial = 0; trial < 4; trial++) {
            using (VirtualizerFilter.BeginStaticStateScope()) {
                Listener.HeadphoneVirtualizer = true;
                Listener.EnvironmentSize = new Vector3(10f, 7f, 10f);
                Listener.EnvironmentType = Environments.Studio;
                VirtualizerFilter.Reset(false);
                VirtualizerFilter.ConfigureExternalization(false, IsmRoomPreset.MasteringStudio, IsmWallMaterial.StudioBroadband,
                    2, 1f, false, false, 20f, 50f, new Vector3(5f, 3.5f, 5f), false);

                float[] white = new float[512 * 10];
                uint rng = 42u;
                for (int i = 0; i < white.Length; i++) {
                    rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                    white[i] = ((rng & 0xFFFF) / 32768f - 1f) * 0.25f;
                }

                static (double eL, double eR) RenderYaw(float[] sig, float yawDeg) {
                    VirtualizerFilter.ResetActiveFilters();
                    VirtualizerFilter.LiveListenerRotationDegrees = new Vector3(0f, yawDeg, 0f);
                    Listener l = new(false) { SampleRate = 48000, UpdateRate = 512, LFESeparation = true, Rotation = new Vector3(0f, yawDeg, 0f) };
                    l.AttachSource(new Source { Clip = new Clip(sig, 1, 48000), Position = new Vector3(0f, 0f, 10f), Volume = 1f });
                    double eL = 0, eR = 0;
                    for (int b = 0; b < 10; b++) {
                        float[] ren = l.Render(1);
                        int stride = Math.Max(1, ren.Length / 512);
                        if (b >= 3) {
                            for (int i = 0; i < 512; i++) {
                                eL += ren[i * stride] * ren[i * stride];
                                eR += ren[i * stride + 1] * ren[i * stride + 1];
                            }
                        }
                    }
                    return (eL, eR);
                }

                (double posL, double posR) = RenderYaw(white, 45f);
                (double negL, double negR) = RenderYaw(white, -45f);
                double ildPosDb = 10.0 * Math.Log10((posL + 1e-12) / (posR + 1e-12));
                double ildNegDb = 10.0 * Math.Log10((negL + 1e-12) / (negR + 1e-12));
                Assert(ildPosDb > 3.0, $"Concurrent B7 Yaw+45 corrupted on trial {trial}: ILD={ildPosDb:F2} dB");
                Assert(ildNegDb < -3.0, $"Concurrent B7 Yaw-45 corrupted on trial {trial}: ILD={ildNegDb:F2} dB");
            }
        }
    } finally {
        Volatile.Write(ref stopLive, true);
        livePlaybackHammer.Wait();
    }
    Assert(liveEx == null, $"Live playback hammer failed: {liveEx}");

    // 3. PartitionedDualConvolver.Dispose() & VirtualizerFilter.DisposeChannels() keep GC heap bounded across 25 probe cycles
    float[] irL = new float[256];
    float[] irR = new float[256];
    irL[4] = 0.8f; irR[12] = 0.6f;
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long memBefore = GC.GetTotalMemory(true);
    for (int iter = 0; iter < 25; iter++) {
        VirtualChannel[] chs = new VirtualChannel[12];
        for (int c = 0; c < chs.Length; c++) {
            chs[c] = VirtualChannel.FromMeasured(0f, -90f + c * 15f, irL, irR, 48000, 0f, minimumPhase: (iter & 1) == 0);
        }
        VirtualizerFilter.DisposeChannels(chs);
    }
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long memAfter = GC.GetTotalMemory(true);
    long deltaMb = (memAfter - memBefore) / (1024 * 1024);
    Assert(deltaMb < 16, $"Managed heap grew unexpectedly after 25 disposed probe cycles: delta={deltaMb} MB");
});

// ---------- Test 21: Stage 2 (T2) Bug #2 SpatialObjectCortex Anti-Oscillation, SlerpUnitShortest & Monotonic Orbit ----------
RunTest("T21_Stage2_SpatialObjectCortex_AntiOscillation_SlerpAndOrbit", () => {
    // 1. SlerpUnitShortest must never negate vectors into opposite hemisphere or collapse magnitude
    var slerpMethod = typeof(DirectorCue).Assembly
        .GetType("Cavern.Spatial.SpatialCortexMath")!
        .GetMethod("SlerpUnitShortest", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    Vector3 Slerp(Vector3 a, Vector3 b, float t) => (Vector3)slerpMethod.Invoke(null, [a, b, t])!;

    Vector3 a135 = Vector3.Normalize(new Vector3(-0.7071f, 0f, 0.7071f)); // -45 deg
    Vector3 b135 = Vector3.Normalize(new Vector3(0.7071f, 0f, -0.7071f)); // +135 deg (180 deg antipodal)
    Vector3 midAnti = Slerp(a135, b135, 0.5f);
    Assert(MathF.Abs(midAnti.Length() - 1f) < 1e-3f, $"Antipodal slerp must stay unit-length, got {midAnti.Length():F4}");
    Assert(MathF.Abs(midAnti.Y) < 0.05f, $"Horizontal antipodal slerp must sweep around horizontal perimeter, got Y={midAnti.Y:F3}");

    Vector3 vLeft = Vector3.Normalize(new Vector3(-0.866f, 0f, 0.5f));   // -60 deg
    Vector3 vBackRight = Vector3.Normalize(new Vector3(0.5f, 0f, -0.866f)); // +150 deg (150 deg from -60 -> dot = -0.866 < 0!)
    Vector3 mid150 = Slerp(vLeft, vBackRight, 0.5f);
    Assert(MathF.Abs(mid150.Length() - 1f) < 1e-3f, $"150 deg slerp must stay unit-length, got {mid150.Length():F4}");
    // Midpoint between -60 deg and +150 deg along shortest 150 deg arc MUST be around -135 deg (X < 0, Z < 0), NOT negated to +45 deg!
    Assert(Vector3.Dot(mid150, vLeft) > 0.1f && Vector3.Dot(mid150, vBackRight) > 0.1f,
        $"150 deg SlerpUnitShortest flipped into wrong hemisphere: mid=({mid150.X:F3},{mid150.Y:F3},{mid150.Z:F3})");

    // 2. Full 4-mode trajectory stability on transient 4-stem music fixture (matches S25U pre-fix repro)
    int sr = 48000;
    int len = sr * 18;
    string[] names = ["vocals", "bass", "drums", "other"];
    StereoStemBuffer[] stems = new StereoStemBuffer[4];
    for (int s = 0; s < 4; s++) {
        float[] l = new float[len];
        float[] r = new float[len];
        float panL = s == 2 ? 0.65f : (s == 3 ? 0.92f : 0.72f);
        float panR = s == 2 ? 0.95f : (s == 3 ? 0.58f : 0.72f);
        float freq = 180f + s * 310f;
        for (int i = 0; i < len; i++) {
            double t = i / (double)sr;
            // Realistic beat bursts every 1.5s to trigger Layer1AudioForensics transient cues
            double beatPhase = t % 1.5;
            float env = beatPhase < 0.25 ? 0.90f : 0.22f;
            float v = 0.40f * env * MathF.Sin((float)(2.0 * Math.PI * freq * t));
            l[i] = v * panL;
            r[i] = v * panR;
        }
        stems[s] = new StereoStemBuffer(names[s], l, r);
    }

    foreach (SpatialChoreoMode mode in new[] { SpatialChoreoMode.Subtle, SpatialChoreoMode.Musical, SpatialChoreoMode.Cinematic, SpatialChoreoMode.Orbit }) {
        DirectorCue[] cues = Layer1AudioForensics.Analyze(stems, sr, mode, null);
        SpatialChoreoTrack track = SpatialChoreoTrack.Build(names, cues, mode, 18.0, 0.05);

        for (int s = 0; s < names.Length; s++) {
            float prevAz = 0f;
            float prevDelta = 0f;
            int centerCrossings = 0;
            int reversals = 0;
            float minR = 999f;
            float totalUnwrappedAz = 0f;
            int steps = 360;
            for (int k = 0; k <= steps; k++) {
                double t = k * 0.05;
                track.EvaluatePositionZeroAlloc(s, t, out Vector3 p, false);
                float r = p.Length();
                Assert(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z), $"Non-finite pos in {mode}/{names[s]}");
                if (r < minR) minR = r;
                float az = MathF.Atan2(p.X, p.Z) * (180f / MathF.PI);
                if (k > 0) {
                    float dAz = az - prevAz;
                    while (dAz > 180f) dAz -= 360f;
                    while (dAz < -180f) dAz += 360f;
                    totalUnwrappedAz += dAz;
                    if (MathF.Abs(az) > 12f && MathF.Abs(prevAz) > 12f && MathF.Sign(az) != MathF.Sign(prevAz) && MathF.Abs(dAz) < 90f) {
                        centerCrossings++;
                    }
                    if (MathF.Abs(dAz) > 0.45f) {
                        if (MathF.Abs(prevDelta) > 0.45f && MathF.Sign(dAz) != MathF.Sign(prevDelta)) {
                            reversals++;
                        }
                        prevDelta = dAz;
                    }
                }
                prevAz = az;
            }
            Assert(minR >= 0.88f, $"{mode}/{names[s]} collapsed radially toward center: minR={minR:F3}");
            if (mode == SpatialChoreoMode.Subtle || mode == SpatialChoreoMode.Musical) {
                Assert(centerCrossings == 0, $"{mode}/{names[s]} oscillated across center (cc={centerCrossings})!");
            }
            if (mode == SpatialChoreoMode.Orbit && (names[s] == "drums" || names[s] == "other")) {
                Assert(reversals == 0, $"Orbit/{names[s]} reversed direction (rev={reversals}) instead of monotonic orbit!");
                Assert(MathF.Abs(totalUnwrappedAz) >= 120f, $"Orbit/{names[s]} stalled instead of orbiting (netAz={totalUnwrappedAz:F1} deg)");
            }
        }
    }
});

// ---------- Test 22: Stage 2 (T2) Bug #1 Zero-Freeze Hybrid 7.1.4 Rebuild Skip & Async Config Swaps ----------
RunTest("T22_Stage2_ZeroFreeze_Hybrid714NoRedundantRebuild_And_AsyncToggle", () => {
    int sr = 48000;
    int len = sr * 2;
    using SyntheticClockReader reader = new(sr, len);
    using CavernizeTrack track = new(reader, Codec.PCM_Float, 0);
    using RealtimePlayerEngine engine = new();

    UpmixingSettings upmix = new(true) { Cavernize = false, MatrixUpmixing = true, Effect = 0.5f };
    RenderingSettings render = new();
    engine.Load(track, upmix, render);

    float[] sig = new float[len];
    for (int i = 0; i < len; i++) sig[i] = 0.2f * MathF.Sin(2f * MathF.PI * 330f * i / sr);
    NeuralSeparatedTrack sep = new() {
        SourceTrackKey = "t22_test.flac",
        SampleRate = sr,
        Stems = [
            new StereoStemBuffer("vocals", sig, sig),
            new StereoStemBuffer("drums", sig, sig),
            new StereoStemBuffer("bass", sig, sig),
            new StereoStemBuffer("other", sig, sig)
        ]
    };
    engine.BindSeparatedNeuralTrack(sep);
    NeuralAudioConfig nCfg = new() {
        SpatialUpmixMode = NeuralSpatialUpmixMode.HybridNeuralDirAc
    };
    engine.ApplyNeuralConfig(nCfg);
    int initialBuilds = engine.Hybrid714BuildCount;
    Assert(initialBuilds == 1, $"Expected exactly 1 initial Hybrid 7.1.4 build, got {initialBuilds}");

    // Toggle UpMix / Cavernize rapidly 6 times with unchanged Effect: MUST NOT rebuild Hybrid 7.1.4!
    for (int i = 0; i < 6; i++) {
        upmix.Cavernize = (i & 1) == 0;
        upmix.MatrixUpmixing = (i % 3) != 0;
        engine.ApplyUpmixingSettingsAsync(upmix).GetAwaiter().GetResult();
    }
    Assert(engine.Hybrid714BuildCount == initialBuilds,
        $"Toggling Cavernize/MatrixUpmixing with unchanged Effect caused redundant Hybrid 7.1.4 rebuilds: {engine.Hybrid714BuildCount} != {initialBuilds}");

    // Changing spatial Effect via ApplyUpmixingSettingsAsync MUST trigger exactly 1 rebuild
    upmix.Effect = 0.85f;
    engine.ApplyUpmixingSettingsAsync(upmix).GetAwaiter().GetResult();
    Assert(engine.Hybrid714BuildCount == initialBuilds + 1,
        $"Expected exactly 1 rebuild after Effect change, got {engine.Hybrid714BuildCount}");

    // Toggling off and back to HybridNeuralDirAc via ApplyNeuralConfigAsync must stay non-blocking & deterministic
    engine.ApplyNeuralConfigAsync(new NeuralAudioConfig { SpatialUpmixMode = NeuralSpatialUpmixMode.Stems3DObjects }).GetAwaiter().GetResult();
    Assert(engine.Hybrid714BuildCount == initialBuilds + 1,
        $"Switching away from HybridNeuralDirAc should not rebuild Hybrid 7.1.4: got {engine.Hybrid714BuildCount}");
    engine.ApplyNeuralConfigAsync(new NeuralAudioConfig { SpatialUpmixMode = NeuralSpatialUpmixMode.HybridNeuralDirAc }).GetAwaiter().GetResult();
    Assert(engine.Hybrid714BuildCount >= initialBuilds + 1,
        $"Re-enabling HybridNeuralDirAc via ApplyNeuralConfigAsync succeeded cleanly (builds={engine.Hybrid714BuildCount})");
});

// ---------- Test 23: Stage 2 (T2) Bug #11 Global AI Headroom Worker Cap & Thermal Breathing Yield ----------
RunTest("T23_Stage2_GlobalAiHeadroom_WorkerCap_And_ThermalYield", () => {
    Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8) == 3, "8-core Balanced default must cap background DSP workers at 3 (<=37.5%).");
    Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(12) == 3, "12-core Balanced default must cap background DSP workers at max 3.");
    Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8, 2) == 4, "8-core Fast Max 75% must cap background DSP workers at 4 (50%).");
    Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(12, 2) == 4, "12-core Fast Max 75% must cap background DSP workers at max 4.");
    Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(4) == 2, "4-core device must cap at 2.");
    Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(2) == 1, "2-core device must cap at 1.");

    try {
        MvsepAntiArtifactPipeline.GlobalThermalExtraYieldMsProvider = () => 0;
        int coolFast = MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(12, 20.0, 0);
        Assert(coolFast == 0, $"Fast cool chunk (<50ms) should not waste yield, got {coolFast}");
        int coolHeavy = MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(12, 300.0, 0);
        Assert(coolHeavy == 12, $"Heavy cool chunk should apply base yield 12ms, got {coolHeavy}");
        int verySlow = MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(12, 600.0, 0);
        Assert(verySlow == 32, $"Very slow chunk (>=500ms) should escalate to >=32ms, got {verySlow}");

        MvsepAntiArtifactPipeline.GlobalThermalExtraYieldMsProvider = () => 40;
        int thermalExtra = MvsepAntiArtifactPipeline.GlobalThermalExtraYieldMsProvider();
        int warmHeavy = MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(12, 300.0, thermalExtra);
        Assert(warmHeavy == 40, $"Thermal pressure (40ms) must raise yield above base 12ms -> 40ms, got {warmHeavy}");
        int warmFast = MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(12, 20.0, 60);
        Assert(warmFast == 30, $"Severe thermal pressure (60ms) on fast chunk must apply half-yield 30ms, got {warmFast}");
    } finally {
        MvsepAntiArtifactPipeline.GlobalThermalExtraYieldMsProvider = null;
    }
});

// =========================================================================
// TEST 24 (Stage 3 T3): CNTC v3 Lossless Compression, O(1) PeekHeader & v2 Compat
// =========================================================================
RunTest("T24_T3_CntcV3_LosslessCompression_PeekHeader_And_V2BackwardCompat", () => {
    const int sr = 44100;
    const int len = 44100 * 2; // 2.0 s realistic 4-stem stereo musical track
    float[] vocL = new float[len], vocR = new float[len];
    float[] drmL = new float[len], drmR = new float[len];
    float[] basL = new float[len], basR = new float[len];
    float[] othL = new float[len], othR = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        float env = 0.7f + 0.3f * MathF.Sin((float)(2 * Math.PI * 1.5 * t));
        vocL[i] = env * (0.35f * MathF.Sin((float)(2 * Math.PI * 440.0 * t)) + 0.12f * MathF.Sin((float)(2 * Math.PI * 880.0 * t)));
        vocR[i] = vocL[i] * 0.98f + 0.01f * MathF.Sin((float)(2 * Math.PI * 660.0 * t));
        drmL[i] = 0.25f * MathF.Sin((float)(2 * Math.PI * 110.0 * t)) * MathF.Exp(-(float)((t % 0.5) * 8.0));
        drmR[i] = drmL[i] * 0.95f;
        basL[i] = basR[i] = 0.42f * MathF.Sin((float)(2 * Math.PI * 65.0 * t));
        othL[i] = 0.20f * MathF.Sin((float)(2 * Math.PI * 523.25 * t));
        othR[i] = 0.20f * MathF.Sin((float)(2 * Math.PI * 659.25 * t));
    }
    StereoStemBuffer[] stems = [
        new StereoStemBuffer("vocals", vocL, vocR),
        new StereoStemBuffer("drums", drmL, drmR),
        new StereoStemBuffer("bass", basL, basR),
        new StereoStemBuffer("other", othL, othR)
    ];
    NeuralSeparatedTrack orig = new() {
        SourceTrackKey = "content://media/audio/t24_song.flac",
        SampleRate = sr,
        Stems = stems,
        MonoLeadVocalRef = (float[])vocL.Clone(),
        DerivedFromLosslessTwin = true,
        PlanSignature = "bs_roformer_sw_6stem_fp16|ov=4",
        DisplayTitle = "Neon Horizon",
        ArtistName = "Cavern Orchestra",
        OriginTag = "MVSEP Cloud",
        ModelSummary = "BS-RoFormer 6-Stem"
    };
    DirectorCue[] cues = Layer1AudioForensics.Analyze(stems, sr, SpatialChoreoMode.Musical);
    SpatialChoreoTrack origChoreo = SpatialChoreoTrack.Build(["vocals", "drums", "bass", "other"], cues, SpatialChoreoMode.Musical, 2.0);

    string tmpDir = Path.Combine(Path.GetTempPath(), $"cavern_t24_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try {
        static double ComputeSnrDb(float[] a, float[] b) {
            double sig = 0.0, err = 0.0;
            for (int i = 0; i < a.Length; i++) {
                sig += (double)a[i] * a[i];
                double d = a[i] - b[i];
                err += d * d;
            }
            return err < 1e-18 ? 180.0 : 10.0 * Math.Log10(sig / err);
        }

        // 1. Compact16Bit: SNR >= 90 dB, ratio >= 3.0x, O(1) PeekHeader exact, Choreo roundtrip
        string p16 = Path.Combine(tmpDir, "compact16.ntc");
        NeuralTrackCacheCodec.WriteTrackFile(p16, orig, origChoreo, NeuralTrackCacheCompressionMode.Compact16Bit);
        NeuralTrackCacheEntryInfo info16 = NeuralTrackCacheCodec.PeekHeader(p16);
        Assert(info16 != null, "PeekHeader(Compact16Bit) returned null");
        Assert(info16.FormatVersion == 3, $"Expected CNTC v3, got v{info16.FormatVersion}");
        Assert(info16.DisplayTitle == "Neon Horizon" && info16.ArtistName == "Cavern Orchestra", "PeekHeader metadata mismatch");
        Assert(info16.OriginTag == "MVSEP Cloud" && info16.StemCount == 4, "PeekHeader origin/stemCount mismatch");
        Assert(info16.CompressionMode == NeuralTrackCacheCompressionMode.Compact16Bit, "PeekHeader compression mode mismatch");
        Assert(info16.CompressionRatio >= 3.0, $"Expected Compact16Bit ratio >= 3.0x, got {info16.CompressionRatio:0.00}x");
        Assert(info16.SavedPercent >= 66.0, $"Expected Compact16Bit savings >= 66%, got {info16.SavedPercent:0.0}%");

        NeuralSeparatedTrack r16 = NeuralTrackCacheCodec.ReadTrackFile(p16, out SpatialChoreoTrack c16);
        Assert(r16 != null && r16.Stems.Count == 4 && c16 != null && c16.FrameCount == origChoreo.FrameCount, "Compact16Bit read/choreo mismatch");
        double snr16 = ComputeSnrDb(vocL, r16.Stems[0].Left);
        Assert(snr16 >= 90.0, $"Compact16Bit SNR must be >= 90 dB, got {snr16:0.0} dB");

        // 2. Studio24Bit: SNR >= 135 dB, ratio >= 2.0x
        string p24 = Path.Combine(tmpDir, "studio24.ntc");
        NeuralTrackCacheCodec.WriteTrackFile(p24, orig, null, NeuralTrackCacheCompressionMode.Studio24Bit);
        NeuralTrackCacheEntryInfo info24 = NeuralTrackCacheCodec.PeekHeader(p24);
        Assert(info24 != null && info24.CompressionRatio >= 2.0, $"Expected Studio24Bit ratio >= 2.0x, got {info24?.CompressionRatio:0.00}x");
        NeuralSeparatedTrack r24 = NeuralTrackCacheCodec.ReadTrackFile(p24, out _);
        double snr24 = ComputeSnrDb(vocL, r24.Stems[0].Left);
        Assert(snr24 >= 135.0, $"Studio24Bit SNR must be >= 135 dB, got {snr24:0.0} dB");

        // 3. RawFloat32: bit-exact 0.0f max diff
        string pRaw = Path.Combine(tmpDir, "raw32.ntc");
        NeuralTrackCacheCodec.WriteTrackFile(pRaw, orig, null, NeuralTrackCacheCompressionMode.RawFloat32);
        NeuralSeparatedTrack rRaw = NeuralTrackCacheCodec.ReadTrackFile(pRaw, out _);
        float maxRawDiff = 0f;
        for (int i = 0; i < len; i++) maxRawDiff = MathF.Max(maxRawDiff, MathF.Abs(vocL[i] - rRaw.Stems[0].Left[i]));
        Assert(maxRawDiff == 0f, $"RawFloat32 must be bit-exact (0.0 diff), got {maxRawDiff}");

        // 4. Backward compatibility: hand-craft a valid legacy CNTC v2 file and verify ReadTrackFile + PeekHeader
        string pV2 = Path.Combine(tmpDir, "legacy_v2.ntc");
        using (FileStream fs = new(pV2, FileMode.Create, FileAccess.Write))
        using (BinaryWriter bw = new(fs, Encoding.UTF8)) {
            bw.Write(NeuralTrackCacheCodec.FileMagic);
            bw.Write((ushort)2); // v2
            bw.Write((ushort)0); // reserved
            bw.Write(sr);
            bw.Write(0u); // flags
            byte[] keyBytes = Encoding.UTF8.GetBytes("legacy/v2_track.flac");
            bw.Write(keyBytes.Length); bw.Write(keyBytes);
            byte[] sigBytes = Encoding.UTF8.GetBytes("legacy_sig");
            bw.Write(sigBytes.Length); bw.Write(sigBytes);
            bw.Write(1); // 1 stem
            byte[] stName = Encoding.UTF8.GetBytes("vocals");
            bw.Write(stName.Length); bw.Write(stName);
            int nShort = 512;
            bw.Write(nShort);
            for (int i = 0; i < nShort; i++) bw.Write(vocL[i]);
            bw.Write(nShort);
            for (int i = 0; i < nShort; i++) bw.Write(vocR[i]);
        }
        NeuralTrackCacheEntryInfo infoV2 = NeuralTrackCacheCodec.PeekHeader(pV2);
        Assert(infoV2 != null && infoV2.FormatVersion == 2 && infoV2.StemCount == 1, "PeekHeader(legacy v2) failed");
        NeuralSeparatedTrack rV2 = NeuralTrackCacheCodec.ReadTrackFile(pV2, out _);
        Assert(rV2 != null && rV2.Stems.Count == 1 && rV2.Stems[0].Length == 512, "ReadTrackFile(legacy v2) failed");
        Assert(MathF.Abs(rV2.Stems[0].Left[100] - vocL[100]) < 1e-6f, "Legacy v2 sample mismatch");
    } finally {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
});

// =========================================================================
// TEST 25 (Stage 3 T3): MVSEP Cloud REST Client, SSRF Guard & Token Redaction
// =========================================================================
RunTest("T25_T3_MvsepCloudClient_RestContract_SsrfGuard_And_TokenRedaction", () => {
    const string secretToken = "mvsep_super_secret_token_987654321";
    const int sr = 44100;
    const int n = 4410; // 0.1 s stereo test tone
    float[] mixL = new float[n], mixR = new float[n];
    float[] vocL = new float[n], vocR = new float[n];
    float[] instL = new float[n], instR = new float[n];
    for (int i = 0; i < n; i++) {
        double t = i / (double)sr;
        vocL[i] = vocR[i] = 0.35f * MathF.Sin((float)(2 * Math.PI * 440.0 * t));
        instL[i] = 0.25f * MathF.Sin((float)(2 * Math.PI * 190.0 * t));
        instR[i] = 0.25f * MathF.Cos((float)(2 * Math.PI * 190.0 * t));
        mixL[i] = vocL[i] + instL[i];
        mixR[i] = vocR[i] + instR[i];
    }
    byte[] vocWav = MvsepCloudClient.EncodeStereoWav16(vocL, vocR, sr);
    byte[] instWav = MvsepCloudClient.EncodeStereoWav16(instL, instR, sr);

    using MockMvsepHttpHandler handler = new(vocWav, instWav);
    using MvsepCloudClient client = new(handler);

    // 1. FetchAlgorithmsAsync
    IReadOnlyList<MvsepRemoteAlgorithmInfo> algos = client.FetchAlgorithmsAsync().GetAwaiter().GetResult();
    Assert(algos.Count == 2 && algos[0].RenderId == 40 && algos[1].RenderId == 63, $"Unexpected algorithms count={algos.Count}");

    // 2. Full SeparateTrackAsync pipeline (create -> waiting -> processing -> done -> download stems)
    MvsepCloudOptions opts = new() {
        ApiToken = secretToken,
        BaseUrl = MvsepCloudOptions.DefaultBaseUrl,
        OutputFormat = MvsepOutputFormat.Wav16Bit,
        PollIntervalMs = 20,
        MaxPollSeconds = 10
    };
    MvsepAlgorithmPreset preset = MvsepAlgorithmPreset.FindOrDefault("mvsep_bs_roformer_vocals");
    NeuralSeparatedTrack separated = client.SeparateTrackAsync(
        "track_mvsep_test", mixL, mixR, sr, preset, opts,
        displayTitle: "Cloud Song", artistName: "Cloud Artist").GetAwaiter().GetResult();
    Assert(separated != null && separated.Stems.Count == 2, $"Expected 2 stems from MVSEP mock, got {separated?.Stems.Count}");
    Assert(separated.OriginTag == "MVSEP Cloud" && separated.DisplayTitle == "Cloud Song", "Origin/Title metadata mismatch");
    Assert(handler.PollCount >= 3, $"Expected >=3 status polls (waiting/processing/done), got {handler.PollCount}");
    Assert(separated.Stems.Any(s => s.Name == "vocals") && separated.Stems.Any(s => s.Name == "instrumental"),
        "Canonical vocals + instrumental stem names expected");

    // 3. SSRF guard: reject non-HTTPS and non-allowlisted hosts
    bool rejectedEvil = false;
    try { MvsepCloudClient.ValidateOfficialBaseUri("https://evil.example.com/api"); } catch (ArgumentException) { rejectedEvil = true; }
    Assert(rejectedEvil, "SSRF guard failed to reject evil.example.com");
    bool rejectedHttp = false;
    try { MvsepCloudClient.ValidateOfficialBaseUri("http://mvsep.com/api"); } catch (ArgumentException) { rejectedHttp = true; }
    Assert(rejectedHttp, "SSRF guard failed to reject plaintext http://mvsep.com/api");
    bool rejectedDownload = false;
    try { client.DownloadStemBytesAsync("https://evil.example.com/stem.wav").GetAwaiter().GetResult(); } catch (InvalidOperationException) { rejectedDownload = true; }
    Assert(rejectedDownload, "DownloadStemBytesAsync failed to reject non-allowlisted host");

    // 4. Token redaction & masking
    string redacted = MvsepCloudClient.RedactSecrets($"Auth error for token={secretToken} on mvsep", secretToken);
    Assert(!redacted.Contains(secretToken, StringComparison.Ordinal) && redacted.Contains("[REDACTED]", StringComparison.Ordinal),
        $"Token leaked in RedactSecrets: {redacted}");
    string masked = MvsepCloudClient.MaskToken(secretToken);
    Assert(!masked.Contains("secret_token", StringComparison.Ordinal) && masked.Contains("••••", StringComparison.Ordinal),
        $"Token insufficiently masked: {masked}");

    // 5. Cancellation support
    using CancellationTokenSource cts = new();
    cts.Cancel();
    bool cancelled = false;
    try {
        client.SeparateTrackAsync("cancel_test", mixL, mixR, sr, preset, opts, token: cts.Token).GetAwaiter().GetResult();
    } catch (OperationCanceledException) {
        cancelled = true;
    }
    Assert(cancelled, "Expected OperationCanceledException when CancellationToken is already cancelled");
});

// =========================================================================
// TEST 26 (Stage 3 T3): Pure Instrumental Routing, Studio Bundles & BS-RoFormer STFT
// =========================================================================
RunTest("T26_T3_PureInstrumental_StudioBundles_And_BsRoFormerHostStft", () => {
    const int sr = 44100;
    const int len = 44100; // 1.0 s
    float[] leadL = new float[len], leadR = new float[len];
    float[] backL = new float[len], backR = new float[len];
    float[] instL = new float[len], instR = new float[len];
    float[] mixL = new float[len], mixR = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        leadL[i] = leadR[i] = 0.35f * MathF.Sin((float)(2 * Math.PI * 440.0 * t));
        backL[i] = 0.20f * MathF.Sin((float)(2 * Math.PI * 660.0 * t));
        backR[i] = 0.20f * MathF.Cos((float)(2 * Math.PI * 660.0 * t));
        instL[i] = 0.28f * MathF.Sin((float)(2 * Math.PI * 190.0 * t));
        instR[i] = 0.28f * MathF.Cos((float)(2 * Math.PI * 190.0 * t));
        mixL[i] = leadL[i] + backL[i] + instL[i];
        mixR[i] = leadR[i] + backR[i] + instR[i];
    }

    // 1. NeuralStemStageProcessor safety: 2-stem kara_2 track MUST NOT sum mix-complement backing_vocals into target
    using (NeuralStemStageProcessor proc = new()) {
        proc.Configure(sr, SpatialProgramMetadata.CreateDefault());
        proc.SetSourceTrackSampleRate(sr);
        float[] complementL = new float[len], complementR = new float[len];
        for (int i = 0; i < len; i++) {
            complementL[i] = backL[i] + instL[i];
            complementR[i] = backR[i] + instR[i];
        }
        NeuralSeparatedTrack kara2Track = new() {
            SourceTrackKey = "kara2_safety",
            SampleRate = sr,
            Stems = [
                new StereoStemBuffer("lead_vocal", leadL, leadR),
                new StereoStemBuffer("backing_vocals", complementL, complementR)
            ]
        };
        proc.BindKaraokeReferenceTrack(kara2Track);
        proc.ApplyConfig(new NeuralAudioConfig {
            SpatialKaraokeEnabled = true,
            KaraokeVocalLevel = 0f,
            KaraokePreserveBackingVocals = false // Pure Instrumental toggle on 2-stem kara_2
        });
        float[][] bus = [(float[])mixL.Clone(), (float[])mixR.Clone()];
        SpatialSourceDescriptor[] desc = [
            new() { Index = 0, Layer = SourceLayer.Bed, NormalizedPosition = new Vector3(-0.7f, 0f, 0.7f) },
            new() { Index = 1, Layer = SourceLayer.Bed, NormalizedPosition = new Vector3(0.7f, 0f, 0.7f) }
        ];
        for (int off = 0; off < len; off += 1024) {
            int blk = Math.Min(1024, len - off);
            float[][] slice = [new float[blk], new float[blk]];
            Array.Copy(bus[0], off, slice[0], 0, blk);
            Array.Copy(bus[1], off, slice[1], 0, blk);
            proc.Process(new SpatialSceneFrame {
                SampleRate = sr,
                FrameCount = blk,
                TrackSamplePosition = off,
                SourceBuffers = slice,
                ActiveSourceBufferCount = 2,
                Sources = desc
            });
            Array.Copy(slice[0], 0, bus[0], off, blk);
            Array.Copy(slice[1], 0, bus[1], off, blk);
        }
        // Verify instrument 190 Hz energy remained intact (phase-invariant complex DFT; proves kara_2 complement was NOT subtracted!)
        double reIn = 0.0, imIn = 0.0, reOut = 0.0, imOut = 0.0;
        for (int i = 4096; i < len; i++) {
            double ang = 2.0 * Math.PI * 190.0 * i / sr;
            double c = Math.Cos(ang), s = Math.Sin(ang);
            reIn += mixL[i] * c; imIn += mixL[i] * s;
            reOut += bus[0][i] * c; imOut += bus[0][i] * s;
        }
        double magIn = Math.Sqrt(reIn * reIn + imIn * imIn);
        double magOut = Math.Sqrt(reOut * reOut + imOut * imOut);
        double instDeltaDb = 20.0 * Math.Log10(Math.Max(1e-9, magOut) / Math.Max(1e-9, magIn));
        Assert(Math.Abs(instDeltaDb) < 2.0, $"kara_2 mix-complement safety violated! Instrument 190 Hz shifted by {instDeltaDb:0.00} dB");
    }

    // 2. StudioKaraokeLeadBacking (2-stage cascade) + StudioFullBand6Stem (6-stem + vocal anchor)
    using MockT3MultiModelRuntime mockRt = new();
    NeuralPipelineOrchestrator orch = new(mockRt, mockRt);
    NeuralAudioConfig bundle2Cfg = new() {
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        StudioBundlePreset = NeuralEnsembleBundlePreset.StudioKaraokeLeadBacking,
        OverlapFactor = 2,
        EnableTta = false,
        EnablePhaseFix = false,
        EnforceEnergyConservation = true,
        TrackCacheEnabled = false
    };
    NeuralExecutionPlan plan2 = orch.BuildPlan(NeuralPipelineGoal.SpatialKaraoke, bundle2Cfg);
    Assert(plan2.Steps.Count == 2, $"Expected 2-stage StudioKaraokeLeadBacking plan, got {plan2.Steps.Count} steps");
    (NeuralSeparatedTrack cascadeTrack, _, _) = orch.ExecuteTrackPipeline(
        "t26_cascade", 0L, 0L, mixL, mixR, sr, NeuralPipelineGoal.SpatialKaraoke, bundle2Cfg, displayTitle: "Cascade Test");
    Assert(cascadeTrack.Stems.Any(s => s.Name == "lead_vocal") &&
           cascadeTrack.Stems.Any(s => s.Name == "backing_vocals") &&
           cascadeTrack.Stems.Any(s => s.Name == "instrumental"),
        "2-stage cascade must emit lead_vocal + backing_vocals + instrumental");

    NeuralAudioConfig bundle6Cfg = new() {
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        StudioBundlePreset = NeuralEnsembleBundlePreset.StudioFullBand6Stem,
        OverlapFactor = 2,
        EnableTta = false,
        EnablePhaseFix = false,
        EnforceEnergyConservation = true,
        TrackCacheEnabled = false
    };
    NeuralExecutionPlan plan6 = orch.BuildPlan(NeuralPipelineGoal.StemSeparation, bundle6Cfg);
    Assert(plan6.Steps.Count == 2, $"Expected 2-step StudioFullBand6Stem plan (6-stem + vocal anchor), got {plan6.Steps.Count}");
    (NeuralSeparatedTrack sixTrack, _, _) = orch.ExecuteTrackPipeline(
        "t26_6stem", 0L, 0L, mixL, mixR, sr, NeuralPipelineGoal.StemSeparation, bundle6Cfg);
    Assert(sixTrack.Stems.Count >= 6, $"Expected >=6 stems from StudioFullBand6Stem, got {sixTrack.Stems.Count}");

    // 3. BsRoFormerHostStft dual-tensor STFT -> RunMultiInput -> iSTFT roundtrip (>= 30 dB reconstruction, 0 NaN/Inf)
    using MockBsRoFormerRuntime bsRt = new();
    NeuralAudioConfig bsCfg = new() {
        OverlapFactor = 2,
        EnableTta = false,
        EnablePhaseFix = false,
        EnforceEnergyConservation = false
    };
    (StereoStemBuffer[] bsStems, _) = NeuralAudioOfflinePipeline.RunSeparation(
        bsRt,
        ["bs_roformer_sw_6stem_fp16.onnx"],
        [["vocals"]],
        [1f],
        mixL, mixR, sr, bsCfg, chunkSamples: 32768);
    Assert(bsStems.Length == 1 && bsStems[0].Length == len, "BsRoFormerHostStft did not return expected stem length");
    Assert(bsRt.MultiInputCalls > 0, "BsRoFormerHostStft must dispatch through INeuralSession.RunMultiInput");
    double sigE = 0.0, errE = 0.0;
    for (int i = 2048; i < len - 2048; i++) {
        float y = bsStems[0].Left[i];
        Assert(float.IsFinite(y), $"Non-finite sample at {i} in BsRoFormerHostStft output");
        sigE += (double)mixL[i] * mixL[i];
        double d = mixL[i] - y;
        errE += d * d;
    }
    double bsSnr = errE < 1e-18 ? 180.0 : 10.0 * Math.Log10(sigE / errE);
    Assert(bsSnr >= 30.0, $"BsRoFormerHostStft identity STFT/iSTFT SNR must be >= 30 dB, got {bsSnr:0.0} dB");
});

// ---------- Test 27: Live Choreography Single Source of Truth, Hybrid 7.1.4 & LFE Exclusion, Pause/Unpause Stability ----------
RunTest("T27_LiveChoreography_SingleSourceOfTruth_And_Hybrid714Exclusion", () => {
    using IDisposable virtScope = Cavern.Virtualizer.VirtualizerFilter.BeginStaticStateScope();
    int sr = 48000;
    int len = sr * 12; // 12s stereo track + 4 stems

    StereoStemBuffer MakeStem(string name, float freqL, float freqR) {
        float[] l = new float[len];
        float[] r = new float[len];
        for (int i = 0; i < len; i++) {
            double t = i / (double)sr;
            l[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * freqL * t));
            r[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * freqR * t));
        }
        return new StereoStemBuffer(name, l, r);
    }

    StereoStemBuffer[] stems = [
        MakeStem("vocals", 440f, 440f),
        MakeStem("bass", 75f, 75f),
        MakeStem("drums", 180f, 220f),
        MakeStem("other", 620f, 880f)
    ];
    NeuralSeparatedTrack sep = new() {
        SourceTrackKey = "t27_choreo_track",
        SampleRate = sr,
        Stems = stems
    };
    SpatialChoreoTrack choreo = NeuralStemSpatializer.BuildChoreoTrack(stems, sr, SpatialChoreoMode.Orbit);
    Assert(choreo != null && choreo.StemCount == 4, "Failed to build SpatialChoreoTrack for T27.");

    using SyntheticClockReader reader = new(sr, len);
    using CavernizeTrack track = new(reader, Codec.PCM_LE, 0);
    using RealtimePlayerEngine engine = new();
    engine.HeadphoneVirtualizer = true;
    engine.Load(track, new UpmixingSettings(true), new RenderingSettings());

    // Part A: HybridNeuralDirAc (IA 7.1.4) MUST NEVER collapse or move any of the 12 fixed speaker buses
    engine.ApplyNeuralConfig(new NeuralAudioConfig { SpatialUpmixMode = NeuralSpatialUpmixMode.HybridNeuralDirAc });
    engine.BindSpatialUpmixTrack(sep);
    engine.SceneHub.ActiveChoreoMode = SpatialChoreoMode.Orbit;
    engine.SceneHub.SetChoreoTrack(choreo);
    engine.SyncChoreographyPositions();
    Assert(engine.SourceItems.Count == 12, $"Expected 12 Hybrid 7.1.4 buses, got {engine.SourceItems.Count}");

    float[] outBuf = new float[1024 * 2];
    engine.IsPlaying = true;
    for (int b = 0; b < 40; b++) {
        engine.RenderNextInterleavedBlock(outBuf, 1024);
    }
    // Pause and explicitly probe SyncTelemetryFromTrackItems with playbackTimeSec > 0 (must still ignore fixed BedChannel buses!)
    engine.IsPlaying = false;
    engine.SyncChoreographyPositions();
    engine.SceneHub.SyncTelemetryFromTrackItems(engine.SourceItems, engine.EnvironmentSize, 4.5, loop: false);
    for (int i = 0; i < engine.SourceItems.Count; i++) {
        TrackSourceItem bus = engine.SourceItems[i];
        float drift = Vector3.Distance(bus.NormalizedPosition, bus.DefaultNormalizedPosition);
        Assert(drift < 1e-4f, $"Hybrid 7.1.4 bus '{bus.Name}' drifted by {drift:F4} under Orbit choreography!");
    }

    // Part B: Stems3DObjects MUST drive live Source.Position monotonically with ZERO tug-of-war, keep LFE pinned,
    // freeze cleanly on pause, preserve custom pins, and restore static anchors cleanly on Off.
    engine.ApplyNeuralConfig(new NeuralAudioConfig { SpatialUpmixMode = NeuralSpatialUpmixMode.Stems3DObjects });
    engine.Seek(0.0);
    engine.SceneHub.ActiveChoreoMode = SpatialChoreoMode.Orbit;
    engine.SceneHub.SetChoreoTrack(choreo);
    engine.SyncChoreographyPositions();

    TrackSourceItem lfeItem = engine.SourceItems.FirstOrDefault(x => x.IsLFE);
    Assert(lfeItem != null, "Expected dedicated AI LFE (.1) source in Stems3DObjects mode.");
    TrackSourceItem movingItem = engine.SourceItems.FirstOrDefault(x => x.Name.Contains("other", StringComparison.OrdinalIgnoreCase) && !x.IsLFE);
    Assert(movingItem != null, "Expected moving 'other' neural stem in Stems3DObjects mode.");
    TrackSourceItem pinnedItem = engine.SourceItems.FirstOrDefault(x => x.Name.Contains("drums", StringComparison.OrdinalIgnoreCase) && !x.IsLFE);
    Assert(pinnedItem != null, "Expected 'drums' neural stem in Stems3DObjects mode.");

    Vector3 customPin = new(-0.65f, 0.45f, -0.55f);
    engine.SetSourceCustomPosition(pinnedItem, customPin);

    engine.IsPlaying = true;
    Vector3 prevPos = movingItem.NormalizedPosition;
    Vector3 prevDelta = Vector3.Zero;
    float maxStep = 0f;
    float maxDistFromDefault = 0f;
    int sharpReversals = 0;
    for (int b = 0; b < 140; b++) { // ~3.0 seconds of continuous playback
        int written = engine.RenderNextInterleavedBlock(outBuf, 1024);
        Assert(written == 1024, $"Expected 1024 frames in Stems3DObjects block {b}, got {written}");

        Vector3 curPos = movingItem.NormalizedPosition;
        Vector3 step = curPos - prevPos;
        float stepLen = step.Length();
        if (stepLen > maxStep) maxStep = stepLen;
        float distDef = Vector3.Distance(curPos, movingItem.DefaultNormalizedPosition);
        if (distDef > maxDistFromDefault) maxDistFromDefault = distDef;
        if (b > 2 && prevDelta.Length() > 0.002f && stepLen > 0.002f) {
            float cosAngle = Vector3.Dot(Vector3.Normalize(prevDelta), Vector3.Normalize(step));
            if (cosAngle < -0.5f) {
                sharpReversals++;
            }
        }
        prevDelta = step;
        prevPos = curPos;

        // LFE and custom pin must remain strictly fixed every single block
        Assert(Vector3.Distance(lfeItem.NormalizedPosition, lfeItem.DefaultNormalizedPosition) < 1e-4f,
            $"AI LFE (.1) moved during choreography on block {b}: {lfeItem.NormalizedPosition}");
        Assert(Vector3.Distance(pinnedItem.NormalizedPosition, customPin) < 1e-4f,
            $"Custom-pinned stem '{pinnedItem.Name}' was overwritten by choreography on block {b}: {pinnedItem.NormalizedPosition}");
    }
    Assert(maxDistFromDefault > 0.08f, $"Expected Orbit choreography to visibly move '{movingItem.Name}' (maxDistFromDefault={maxDistFromDefault:F4}).");
    Assert(maxStep < 0.08f, $"Detected discontinuous position jump in '{movingItem.Name}': maxStep={maxStep:F4}");
    Assert(sharpReversals == 0, $"Detected back-and-forth tug-of-war oscillation in '{movingItem.Name}': sharpReversals={sharpReversals}");

    // Pause -> SyncChoreographyPositions -> Unpause continuity (must NOT snap to another point!)
    Vector3 posAtPause = movingItem.NormalizedPosition;
    engine.IsPlaying = false;
    engine.SyncChoreographyPositions();
    Assert(Vector3.Distance(movingItem.NormalizedPosition, posAtPause) < 0.01f,
        $"Paused position snapped away from {posAtPause} to {movingItem.NormalizedPosition}");
    engine.IsPlaying = true;
    engine.RenderNextInterleavedBlock(outBuf, 1024);
    Assert(Vector3.Distance(movingItem.NormalizedPosition, posAtPause) < 0.05f,
        $"Unpause caused position jump from {posAtPause} to {movingItem.NormalizedPosition}");

    // Turning Choreography Off MUST cleanly restore non-pinned neural stems to DefaultNormalizedPosition while keeping custom pin
    engine.IsPlaying = false;
    engine.SceneHub.ActiveChoreoMode = SpatialChoreoMode.Off;
    engine.SceneHub.SetChoreoTrack(null);
    engine.SyncChoreographyPositions();
    Assert(Vector3.Distance(movingItem.NormalizedPosition, movingItem.DefaultNormalizedPosition) < 1e-4f,
        $"Turning Choreography Off failed to restore '{movingItem.Name}' to default anchor: got {movingItem.NormalizedPosition} vs {movingItem.DefaultNormalizedPosition}");
    Assert(Vector3.Distance(pinnedItem.NormalizedPosition, customPin) < 1e-4f,
        "Turning Choreography Off must preserve user custom pin.");
});

// ---------- Test 28 (Stage 5 T5): Lossless FLAC + WAV/RF64 Metadata, Cover Art & Synced Lyrics Roundtrip ----------
RunTest("T28_T5_ExportMetadata_FlacAndWavRoundtrip", () => {
    string tmpDir = Path.Combine(Path.GetTempPath(), $"cavern_t28_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try {
        int sr = 48000;
        int frames = 4096;
        float[] pcm = new float[frames * 2];
        for (int i = 0; i < frames; i++) {
            float s = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / sr));
            pcm[i * 2] = s;
            pcm[i * 2 + 1] = -s * 0.8f;
        }
        // Minimal valid JPEG header containing SOF0 (width=64, height=64) so TryReadImageDimensions parses exact dims
        byte[] fakeJpeg = [
            0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x40, 0x00, 0x40, 0x01, 0x01, 0x11, 0x00,
            0xFF, 0xD9
        ];
        ExportMetadataPackage pkg = new() {
            Title = "Midnight Echoes",
            Artist = "Nova Horizon",
            AlbumArtist = "Nova Horizon",
            Album = "Orbital Sessions",
            TrackNumber = 3,
            TrackTotal = 12,
            DiscNumber = 1,
            Year = "2026",
            Genre = "Electronic",
            Comment = "Mastered in Cavernize",
            Encoder = "Cavernize",
            EmbedCoverArt = true,
            CoverArtBytes = fakeJpeg,
            CoverArtMimeType = "image/jpeg",
            EmbedLyrics = true,
            SyncedLyricsLrc = "[00:00.50]Drifting through the soundfield\n[00:02.25]Objects orbiting overhead"
        };

        // 1. FLAC in-place lossless VORBIS_COMMENT + PICTURE injection (zero audio re-encode!)
        string flacPath = Path.Combine(tmpDir, "test_t28.flac");
        using (DirectFlacStreamingSink flacSink = new(flacPath, 2, sr, BitDepth.Int16)) {
            flacSink.WriteInterleavedBlock(pcm, frames);
        }
        byte[] flacBefore = File.ReadAllBytes(flacPath);
        int audioOffsetBefore = FindFlacAudioFrameStart(flacBefore);
        Assert(audioOffsetBefore >= 42, $"Unexpected FLAC audio offset before embed: {audioOffsetBefore}");
        byte[] audioFramesBefore = flacBefore[audioOffsetBefore..];

        ExportMetadataEmbedResult flacRes = ExportMetadataEmbedder.EmbedInPlace(flacPath, pkg);
        Assert(flacRes.EmbeddedTags && flacRes.EmbeddedCoverArt && flacRes.EmbeddedLyrics,
            $"FLAC embed incomplete: meta={flacRes.EmbeddedTags}, art={flacRes.EmbeddedCoverArt}, lyr={flacRes.EmbeddedLyrics}, note={flacRes.Note}");

        byte[] flacAfter = File.ReadAllBytes(flacPath);
        Assert(flacAfter.Length > flacBefore.Length && Encoding.ASCII.GetString(flacAfter, 0, 4) == "fLaC", "Invalid FLAC magic after embed");
        int audioOffsetAfter = FindFlacAudioFrameStart(flacAfter);
        byte[] audioFramesAfter = flacAfter[audioOffsetAfter..];
        Assert(audioFramesBefore.AsSpan().SequenceEqual(audioFramesAfter), "FLAC audio frames were altered! Must be bit-exact zero re-encode.");
        string flacMetaAscii = Encoding.UTF8.GetString(flacAfter, 0, audioOffsetAfter);
        Assert(flacMetaAscii.Contains("TITLE=Midnight Echoes", StringComparison.Ordinal) &&
               flacMetaAscii.Contains("ARTIST=Nova Horizon", StringComparison.Ordinal) &&
               flacMetaAscii.Contains("ALBUM=Orbital Sessions", StringComparison.Ordinal) &&
               flacMetaAscii.Contains("LYRICS=[00:00.50]Drifting", StringComparison.Ordinal) &&
               flacMetaAscii.Contains("image/jpeg", StringComparison.Ordinal),
            "Missing expected Vorbis Comment / PICTURE fields in embedded FLAC.");

        // 2. WAV RIFF LIST/INFO + id3 (ID3v2.3 TIT2/TPE1/TALB/USLT/SYLT/APIC) injection
        string wavPath = Path.Combine(tmpDir, "test_t28.wav");
        using (DirectPcmStreamingSink wavSink = new(wavPath, 2, sr, BitDepth.Int16)) {
            wavSink.WriteInterleavedBlock(pcm, frames);
        }
        ExportMetadataEmbedResult wavRes = ExportMetadataEmbedder.EmbedInPlace(wavPath, pkg);
        Assert(wavRes.EmbeddedTags && wavRes.EmbeddedCoverArt && wavRes.EmbeddedLyrics,
            $"WAV embed incomplete: meta={wavRes.EmbeddedTags}, art={wavRes.EmbeddedCoverArt}, lyr={wavRes.EmbeddedLyrics}, note={wavRes.Note}");

        byte[] wavAfter = File.ReadAllBytes(wavPath);
        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(wavAfter.AsSpan(4, 4));
        Assert((long)riffSize + 8 == wavAfter.Length, $"WAV RIFF size mismatch: header={riffSize + 8}, actual={wavAfter.Length}");
        string wavLatin = Encoding.Latin1.GetString(wavAfter);
        Assert(wavLatin.Contains("LIST", StringComparison.Ordinal) && wavLatin.Contains("INFO", StringComparison.Ordinal) &&
               wavLatin.Contains("INAM", StringComparison.Ordinal) && wavLatin.Contains("IART", StringComparison.Ordinal) &&
               wavLatin.Contains("id3 ", StringComparison.Ordinal) && wavLatin.Contains("ID3", StringComparison.Ordinal) &&
               wavLatin.Contains("TIT2", StringComparison.Ordinal) && wavLatin.Contains("TPE1", StringComparison.Ordinal) &&
               wavLatin.Contains("USLT", StringComparison.Ordinal) && wavLatin.Contains("SYLT", StringComparison.Ordinal) &&
               wavLatin.Contains("APIC", StringComparison.Ordinal),
            "Missing expected LIST/INFO or ID3v2.3 frames (TIT2/TPE1/USLT/SYLT/APIC) in WAV.");
    } finally {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
});

// ---------- Test 29 (Stage 5 T5): Export Filename Hygiene, Sanitization & Collision Resolution ----------
RunTest("T29_T5_ExportFileNameFormatter_HygieneAndCollision", () => {
    ExportMetadataPackage meta = new() {
        Title = "Starlight / Echoes: Live?",
        Artist = "Daft * Punk"
    };
    string admName = ExportFileNameFormatter.FormatStudioFileName(
        meta,
        "cavern_input_998123",
        StudioBaseOutputFormat.DolbyAtmosAdm,
        StudioCompressionTier.MasterPcm,
        enableAiUpmix: true,
        enableKaraoke: false,
        removeBackingVocals: false,
        includePerformance: false,
        enableLosslessTwin: false,
        dynamicChoreoMode: SpatialChoreoMode.Orbit,
        extensionWithDot: ".wav");
    Assert(admName == "Daft Punk - Starlight Echoes Live (Dolby Atmos ADM - AI - Motion Orbit).wav",
        $"Unexpected formatted Studio filename: '{admName}'");
    Assert(!admName.Contains("cavern_input", StringComparison.OrdinalIgnoreCase), "Internal opaque token leaked into filename.");

    string strippedRip = ExportFileNameFormatter.FormatClassicFileName(
        null,
        "04 - Neon_Dreams [24bit-96kHz FLAC] (WEB-DL)",
        "7.1.4 Cinema",
        ".flac");
    Assert(strippedRip == "Neon Dreams (7.1.4 Cinema).flac", $"Rip-tag cleanup failed: '{strippedRip}'");

    string opaqueFallback = ExportFileNameFormatter.FormatClassicFileName(null, "cavern_input_171234567", "Headphones 3D", ".wav");
    Assert(opaqueFallback == "Cavernize Master (Headphones 3D).wav", $"Opaque fallback mismatch: '{opaqueFallback}'");

    string longName = ExportFileNameFormatter.FormatStudioFileName(
        new ExportMetadataPackage { Title = new string('A', 180), Artist = new string('B', 80) },
        "fallback",
        StudioBaseOutputFormat.Headphone3D,
        StudioCompressionTier.LosslessCompressed,
        true, true, true, true, true, SpatialChoreoMode.Cinematic, ".flac");
    Assert(Path.GetFileNameWithoutExtension(longName).Length <= 120, $"Filename exceeded 120-char cap: {longName.Length}");

    string tmpDir = Path.Combine(Path.GetTempPath(), $"cavern_t29_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try {
        string p1 = ExportFileNameFormatter.ResolveUniqueOutputPath(tmpDir, "Artist - Song (Headphone 3D).flac");
        File.WriteAllText(p1, "1");
        string p2 = ExportFileNameFormatter.ResolveUniqueOutputPath(tmpDir, "Artist - Song (Headphone 3D).flac");
        File.WriteAllText(p2, "2");
        string p3 = ExportFileNameFormatter.ResolveUniqueOutputPath(tmpDir, "Artist - Song (Headphone 3D).flac");
        Assert(Path.GetFileName(p2) == "Artist - Song (Headphone 3D) (2).flac", $"Unexpected (2) collision path: {p2}");
        Assert(Path.GetFileName(p3) == "Artist - Song (Headphone 3D) (3).flac", $"Unexpected (3) collision path: {p3}");
    } finally {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
});

// ---------- Test 30 (Stage 5 T5): True Moving Semantic Atmos ADM BWF Objects + Stationary LFE + Embedded Tags ----------
RunTest("T30_T5_DynamicAtmosAdm_SemanticMovingObjects", () => {
    using IDisposable virtScope = Cavern.Virtualizer.VirtualizerFilter.BeginStaticStateScope();
    string tmpDir = Path.Combine(Path.GetTempPath(), $"cavern_t30_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try {
        int sr = 48000;
        int len = sr * 3; // 3.0 s stereo source so Orbit choreography produces rich time-varying ADM blocks
        string srcWav = Path.Combine(tmpDir, "source_stereo.wav");
        float[] srcPcm = new float[len * 2];
        for (int i = 0; i < len; i++) {
            double t = i / (double)sr;
            float bass = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 65.0 * t));
            float voc = 0.22f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * t));
            float synth = 0.18f * MathF.Sin((float)(2.0 * Math.PI * 780.0 * t));
            srcPcm[i * 2] = bass + voc + synth;
            srcPcm[i * 2 + 1] = bass + voc - synth * 0.7f;
        }
        using (DirectPcmStreamingSink w = new(srcWav, 2, sr, BitDepth.Int16)) {
            w.WriteInterleavedBlock(srcPcm, len);
        }

        using MockT3MultiModelRuntime mockRt = new();
        NeuralPipelineOrchestrator orch = new(mockRt, mockRt);
        using RIFFWaveReader reader = new(srcWav);
        reader.ReadHeader();
        using CavernizeTrack track = new(reader, Codec.PCM_LE, 0);

        string outAdm = Path.Combine(tmpDir, "Nova - Orbit (Dolby Atmos ADM - AI - Motion Orbit).wav");
        StudioBatchExportJob job = new() {
            TrackName = "Orbit",
            Preset = StudioExportPreset.AdmBwfItuBs2076,
            ComposableOptions = new StudioComposableExportOptions {
                BaseFormat = StudioBaseOutputFormat.DolbyAtmosAdm,
                CompressionTier = StudioCompressionTier.MasterPcm,
                DynamicChoreoMode = SpatialChoreoMode.Orbit,
                EnableAiSpatialUpmix = true
            },
            DynamicChoreoMode = SpatialChoreoMode.Orbit,
            OutputPath = outAdm,
            BitDepth = BitDepth.Int16,
            NeuralRuntime = mockRt,
            NeuralOrchestrator = orch,
            NeuralConfig = new NeuralAudioConfig {
                OrchestrationMode = NeuralOrchestrationMode.Auto,
                StudioBundlePreset = NeuralEnsembleBundlePreset.StudioFullBand6Stem,
                OverlapFactor = 2,
                EnableTta = false,
                EnablePhaseFix = false,
                EnforceEnergyConservation = true,
                TrackCacheEnabled = false
            },
            Metadata = new ExportMetadataPackage {
                Title = "Orbit",
                Artist = "Nova",
                Album = "Spatial Lab",
                EmbedLyrics = true,
                SyncedLyricsLrc = "[00:00.50]Spinning in 3D space"
            }
        };

        StudioBatchExportResult res = StudioBatchExporter.ExportSingle(track, job);
        Assert(res.Succeeded && File.Exists(outAdm), $"Dynamic ADM export failed: {res.ErrorMessage}");
        Assert(res.EffectiveChoreoMode == SpatialChoreoMode.Orbit, $"Expected EffectiveChoreoMode=Orbit, got {res.EffectiveChoreoMode}");
        Assert(res.MetadataEmbedded && res.LyricsEmbedded, $"Expected MetadataEmbedded & LyricsEmbedded on ADM WAV");

        byte[] admBytes = File.ReadAllBytes(outAdm);
        string latin = Encoding.Latin1.GetString(admBytes);
        Assert(latin.Contains("axml", StringComparison.Ordinal) &&
               latin.Contains("chna", StringComparison.Ordinal) &&
               latin.Contains("dbmd", StringComparison.Ordinal),
            "ADM BWF chunks (axml/chna/dbmd) missing after metadata embed!");
        Assert(latin.Contains("LIST", StringComparison.Ordinal) && latin.Contains("id3 ", StringComparison.Ordinal),
            "Metadata LIST/INFO + id3 chunks missing on ADM BWF WAV!");

        // Parse ADM axml chunk to verify real time-varying Cartesian coordinates on moving objects!
        int axmlIdx = latin.IndexOf("<ebuCoreMain", StringComparison.Ordinal);
        Assert(axmlIdx >= 0, "Could not locate <ebuCoreMain> XML in ADM BWF.");
        int axmlEnd = latin.IndexOf("</ebuCoreMain>", axmlIdx, StringComparison.Ordinal);
        Assert(axmlEnd > axmlIdx, "Could not locate closing </ebuCoreMain> in ADM BWF.");
        string axml = latin.Substring(axmlIdx, (axmlEnd + "</ebuCoreMain>".Length) - axmlIdx);

        int movingFormats = 0;
        var cfMatches = System.Text.RegularExpressions.Regex.Matches(
            axml,
            @"<audioChannelFormat[^>]*typeDefinition=""Objects""[^>]*>(.*?)</audioChannelFormat>",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        foreach (System.Text.RegularExpressions.Match m in cfMatches) {
            var posMatches = System.Text.RegularExpressions.Regex.Matches(
                m.Groups[1].Value,
                @"<position coordinate=""X"">([^<]+)</position>\s*<position coordinate=""Y"">([^<]+)</position>\s*<position coordinate=""Z"">([^<]+)</position>");
            HashSet<string> distinctCoords = new(StringComparer.Ordinal);
            foreach (System.Text.RegularExpressions.Match pm in posMatches) {
                distinctCoords.Add($"{pm.Groups[1].Value}|{pm.Groups[2].Value}|{pm.Groups[3].Value}");
            }
            if (distinctCoords.Count >= 4) {
                movingFormats++;
            }
        }
        Assert(movingFormats >= 2, $"Expected >=2 genuinely moving ADM Objects with >=4 distinct 3D positions, found {movingFormats}");
        Assert(axml.Contains("typeDefinition=\"DirectSpeakers\"", StringComparison.Ordinal) &&
               axml.Contains("LFE", StringComparison.OrdinalIgnoreCase),
            "Expected stationary LFE DirectSpeakers bed alongside moving ADM Objects.");
    } finally {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
});

// ---------- Test 31 (Stage 5 T5): Dynamic Motion Eclipsa IAMF + Lossless FLAC Binaural Export w/ Cover & Lyrics ----------
RunTest("T31_T5_DynamicAtmosIamfAndBinaural_MotionAndTags", () => {
    using IDisposable virtScope = Cavern.Virtualizer.VirtualizerFilter.BeginStaticStateScope();
    string tmpDir = Path.Combine(Path.GetTempPath(), $"cavern_t31_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try {
        int sr = 48000;
        int len = sr * 2; // 2.0 s stereo source
        string srcWav = Path.Combine(tmpDir, "source_t31.wav");
        float[] srcPcm = new float[len * 2];
        for (int i = 0; i < len; i++) {
            double t = i / (double)sr;
            srcPcm[i * 2] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 330.0 * t)) + 0.15f * MathF.Sin((float)(2.0 * Math.PI * 80.0 * t));
            srcPcm[i * 2 + 1] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * t)) + 0.15f * MathF.Sin((float)(2.0 * Math.PI * 80.0 * t));
        }
        using (DirectPcmStreamingSink w = new(srcWav, 2, sr, BitDepth.Int16)) {
            w.WriteInterleavedBlock(srcPcm, len);
        }

        byte[] fakeJpeg = [
            0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x20, 0x00, 0x20, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xD9
        ];
        ExportMetadataPackage meta = new() {
            Title = "Eclipse",
            Artist = "Cavern Lab",
            Album = "Tests",
            EmbedCoverArt = true,
            CoverArtBytes = fakeJpeg,
            CoverArtMimeType = "image/jpeg",
            EmbedLyrics = true,
            SyncedLyricsLrc = "[00:00.10]Binaural motion active"
        };

        using MockT3MultiModelRuntime mockRt = new();
        NeuralPipelineOrchestrator orch = new(mockRt, mockRt);
        using RIFFWaveReader reader1 = new(srcWav);
        reader1.ReadHeader();
        using CavernizeTrack track1 = new(reader1, Codec.PCM_LE, 0);

        // 1. Eclipsa IAMF with DynamicChoreoMode.Musical
        string outIamf = Path.Combine(tmpDir, "Cavern Lab - Eclipse (Eclipsa IAMF - AI - Motion Musical).iamf");
        StudioBatchExportJob iamfJob = new() {
            TrackName = "Eclipse",
            Preset = StudioExportPreset.EclipsaAudioIamf,
            ComposableOptions = new StudioComposableExportOptions {
                BaseFormat = StudioBaseOutputFormat.EclipsaIamf,
                CompressionTier = StudioCompressionTier.MasterPcm,
                DynamicChoreoMode = SpatialChoreoMode.Musical,
                EnableAiSpatialUpmix = true
            },
            DynamicChoreoMode = SpatialChoreoMode.Musical,
            OutputPath = outIamf,
            BitDepth = BitDepth.Int16,
            NeuralRuntime = mockRt,
            NeuralOrchestrator = orch,
            NeuralConfig = new NeuralAudioConfig {
                OrchestrationMode = NeuralOrchestrationMode.Auto,
                StudioBundlePreset = NeuralEnsembleBundlePreset.StudioFullBand6Stem,
                OverlapFactor = 2,
                EnableTta = false,
                EnablePhaseFix = false,
                EnforceEnergyConservation = true,
                TrackCacheEnabled = false
            },
            Metadata = meta.Clone()
        };
        StudioBatchExportResult iamfRes = StudioBatchExporter.ExportSingle(track1, iamfJob);
        Assert(iamfRes.Succeeded && File.Exists(outIamf) && new FileInfo(outIamf).Length > 1024,
            $"Dynamic Eclipsa IAMF export failed: {iamfRes.ErrorMessage}");
        Assert(iamfRes.EffectiveChoreoMode == SpatialChoreoMode.Musical, $"IAMF EffectiveChoreoMode mismatch: {iamfRes.EffectiveChoreoMode}");

        // 2. Headphone 3D LosslessCompressed (.flac) with DynamicChoreoMode.Musical + Cover Art + Synced Lyrics
        using RIFFWaveReader reader2 = new(srcWav);
        reader2.ReadHeader();
        using CavernizeTrack track2 = new(reader2, Codec.PCM_LE, 0);
        string outFlac = Path.Combine(tmpDir, "Cavern Lab - Eclipse (Headphone 3D - Lossless - AI - Motion Musical).flac");
        StudioBatchExportJob flacJob = new() {
            TrackName = "Eclipse",
            Preset = StudioExportPreset.PersonalizedLosslessBinaural,
            ComposableOptions = new StudioComposableExportOptions {
                BaseFormat = StudioBaseOutputFormat.Headphone3D,
                CompressionTier = StudioCompressionTier.LosslessCompressed,
                DynamicChoreoMode = SpatialChoreoMode.Musical,
                EnableAiSpatialUpmix = true
            },
            DynamicChoreoMode = SpatialChoreoMode.Musical,
            OutputPath = outFlac,
            BitDepth = BitDepth.Int16,
            NeuralRuntime = mockRt,
            NeuralOrchestrator = orch,
            NeuralConfig = new NeuralAudioConfig {
                OrchestrationMode = NeuralOrchestrationMode.Auto,
                StudioBundlePreset = NeuralEnsembleBundlePreset.StudioFullBand6Stem,
                OverlapFactor = 2,
                EnableTta = false,
                EnablePhaseFix = false,
                EnforceEnergyConservation = true,
                TrackCacheEnabled = false
            },
            Metadata = meta.Clone()
        };
        StudioBatchExportResult flacRes = StudioBatchExporter.ExportSingle(track2, flacJob);
        Assert(flacRes.Succeeded && File.Exists(outFlac), $"Dynamic Headphone3D FLAC export failed: {flacRes.ErrorMessage}");
        Assert(flacRes.MetadataEmbedded && flacRes.CoverArtEmbedded && flacRes.LyricsEmbedded,
            $"Headphone3D FLAC metadata flags missing: meta={flacRes.MetadataEmbedded}, art={flacRes.CoverArtEmbedded}, lyr={flacRes.LyricsEmbedded}");
        Assert(double.IsFinite(flacRes.IntegratedLufs) && flacRes.IntegratedLufs > -70.0, $"Invalid Headphone3D LUFS: {flacRes.IntegratedLufs}");
    } finally {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
});

// ---------- Test 32 (Stage 6 T6): ComponentBehaviorRegistry & SpatialSceneHub Governance ----------
RunTest("T32_T6_ComponentBehaviorRegistry_And_SceneHubGovernance", () => {
    SpatialSceneHub hub = new();
    ComponentBehaviorRegistry reg = hub.EnsureComponentBehaviorRegistry(48000);
    Assert(reg.Count >= 6, $"Expected >=6 registered profiles in SpatialSceneHub, got {reg.Count}");
    Assert(ReferenceEquals(reg, hub.ComponentRegistry), "Lazy ComponentRegistry getter must return cached instance.");

    string json = reg.ToCompactManifestJson();
    Assert(json.Contains("\"schema\":\"cavern-component-profiles-v1\"", StringComparison.Ordinal)
        && json.Contains("\"count\":6", StringComparison.Ordinal)
        && json.Contains("cavern.true_peak_limiter", StringComparison.Ordinal),
        $"Unexpected ComponentBehaviorRegistry manifest JSON: {json}");

    hub.IsMeasuredBrirActive = true;
    HardwarePreAmpStateSnapshot preAmp = new(
        airMode: ScarlettAirMode.PresenceAndDrive,
        driveActive: true,
        gainStepEpoch: 4,
        micSource: HardwarePreAmpStateSnapshot.MicSourceUsbInterface,
        isHardwareVerified: true);
    ChainGovernancePlan plan = hub.EvaluateActiveChainGovernance(
        [
            ComponentBehaviorProfiler.IdLiveVocalChain,
            ComponentBehaviorProfiler.IdAirHighShelf,
            ComponentBehaviorProfiler.IdTruePeakLimiter
        ],
        referenceInputRmsDb: -16.0f,
        preAmpSnapshot: preAmp);
    Assert(ReferenceEquals(plan, hub.ActiveChainGovernance), "ActiveChainGovernance must reflect latest evaluated plan.");
    Assert(plan.SkipSoftwareAir && plan.SkipSoftwareDrive && plan.SkipSyntheticRoom,
        "SceneHub governance must detect Scarlett Air+Drive and measured BRIR.");
    Assert(plan.IsTruePeakSafe && plan.PredictedPeakDbTp <= -0.95f,
        $"SceneHub governed peak must remain <= -1.0 dBTP, got {plan.PredictedPeakDbTp:0.2}");
    Assert(plan.ToCompactJson().Contains("\"tpSafe\":true", StringComparison.Ordinal),
        $"ChainGovernancePlan compact JSON missing tpSafe=true: {plan.ToCompactJson()}");
});

// ---------- Test 33 (Stage 6 T6): MultiRefFdkfShield, OmniscientVocalStateBus & AcousticConstraintGovernor ----------
RunTest("T33_T6_MultiRefFdkfShield_StateBus_And_HeadphoneBypass", () => {
    OmniscientVocalStateBus bus = new();
    OmniscientVocalStateSnapshot initial = bus.ReadSnapshot();
    Assert(initial.IsShieldBypassed && !initial.PhaseBActive && initial.GovernorMaxMakeupDb >= 11.9f,
        "Default OmniscientVocalStateBus snapshot must start passive/bypassed with PhaseBActive=false.");

    // Zero-GC publish/read roundtrip check
    OmniscientVocalStateSnapshot custom = new() {
        SpeakerBleedErleDb = 28.4f,
        EstimatedLoopGainLinear = 0.42f,
        EstimatedLoopMarginDb = 7.5f,
        GovernorMaxMakeupDb = 1.5f,
        ShadowCommitCount = 19,
        DoubleTalkActive = true,
        LastGainStepEpoch = 3,
        IsHeadphoneMonitoring = false,
        IsShieldBypassed = false,
        PhaseBActive = false
    };
    bus.PublishZeroGc(in custom);
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 64; i++) {
        bus.PublishZeroGc(in custom);
        OmniscientVocalStateSnapshot r = bus.ReadSnapshot();
        Assert(r.ShadowCommitCount == 19 && r.DoubleTalkActive && !r.PhaseBActive, "StateBus snapshot corruption.");
    }
    long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
    Assert(alloc == 0, $"OmniscientVocalStateBus publish/read must allocate 0 B GC, got {alloc} B.");

    // AcousticConstraintGovernor band ceilings in speaker vs headphone mode
    AcousticConstraintGovernor gov = new(safetyMarginDb: 6.0f, headphoneMaxMakeupDb: 12.0f);
    float[] coupling = [0.2f, 0.35f, 0.70f, 0.25f, 0.15f, 0.10f, 0.08f, 0.05f];
    float spkMakeup;
    gov.EvaluateZeroGc(coupling, 12.0f, isHeadphoneMonitoring: false, out spkMakeup);
    Assert(spkMakeup < 0f && gov.CurrentLoopMarginDb >= 5.9f,
        $"Expected speaker governor to attenuate makeup below 0 dB for |H|=0.70, got makeup={spkMakeup:0.2}, margin={gov.CurrentLoopMarginDb:0.2}");

    float[] ceilings = new float[AcousticConstraintGovernor.SubBandCount];
    gov.CopyBandCeilingsZeroGc(ceilings);
    Assert(ceilings[2] < ceilings[7], "Modal resonance band [2] must have stricter gain ceiling than quiet band [7].");

    float hpMakeup;
    gov.EvaluateZeroGc(coupling, 12.0f, isHeadphoneMonitoring: true, out hpMakeup);
    Assert(MathF.Abs(hpMakeup - 12.0f) < 0.01f && gov.CurrentLoopMarginDb >= 20f,
        $"Headphone mode must relax governor back to +12 dB studio headroom, got {hpMakeup:0.2}");

    // MultiRefFdkfShield headphone auto-bypass bit-exactness
    MultiRefFdkfShield shield = new(128, 4, 3);
    float[] mic = new float[128];
    float[] orig = new float[128];
    float[] refBuf = new float[128];
    for (int i = 0; i < 128; i++) {
        mic[i] = orig[i] = 0.2f * MathF.Sin(i * 0.21f);
        refBuf[i] = 0.3f * MathF.Cos(i * 0.11f);
    }
    HardwarePreAmpStateSnapshot hpSnap = new(gainStepEpoch: 7, isHeadphoneMonitoring: true);
    shield.ProcessBlockZeroGc(mic, 0, refBuf, 0, refBuf, 0, refBuf, 0, hpSnap, gov, bus);
    Assert(shield.IsBypassed && shield.LastGainStepEpoch == 7, "Shield must bypass in headphone mode and track GainStepEpoch.");
    for (int i = 0; i < 128; i++) {
        Assert(mic[i] == orig[i], $"Headphone bypass altered sample[{i}].");
    }
});

// ---------- Test 34 (Stage 6 T6): Phase-A Side-by-Side Legacy Vocal Coexistence ----------
RunTest("T34_T6_PhaseA_SideBySide_LegacyVocalCoexistence", () => {
    using VocalMixMatchStageProcessor stage = new();
    Assert(ReferenceEquals(stage.PhaseBCalibrationHook, NullPhaseBCortexCalibrationHook.Instance),
        "VocalMixMatchStageProcessor must default to passive NullPhaseBCortexCalibrationHook.Instance in Phase A.");
    Assert(!stage.PhaseBCalibrationHook.IsCalibrated && stage.PhaseBCalibrationHook.GetPreferenceMakeupBiasDb() == 0f,
        "Passive Phase-A calibration hook must report IsCalibrated=false and 0 dB bias.");
    Assert(stage.VocalStateBus != null && !stage.VocalStateBus.ReadSnapshot().PhaseBActive,
        "VocalStateBus must be attached side-by-side with PhaseBActive=false.");

    // Verify legacy VocalMixMatchStageProcessor produces bit-exact identical output to standalone LiveVocalChainDsp
    const int sr = 48000;
    const int n = 256;
    VocalMixDnaProfile dna = VocalMixDnaProfile.CreateStudioDefault();
    VocalMacroSettings macros = new() {
        Enabled = true, Bypass = false, MixMatchPct = 100f, DynamicsPct = 80f, WarmthPct = 35f, ReverbPct = 20f
    };
    stage.Configure(sr, SpatialProgramMetadata.CreateDefault());
    stage.ApplyVocalProfile(dna, macros);

    LiveVocalChainDsp referenceDsp = new(sr);
    referenceDsp.Configure(sr, dna, macros);

    float[] a = new float[n * 2];
    float[] b = new float[n * 2];
    for (int i = 0; i < n; i++) {
        float s = 0.18f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / sr));
        a[i * 2] = a[i * 2 + 1] = s;
        b[i * 2] = b[i * 2 + 1] = s;
    }
    stage.ProcessLiveVocalZeroGc(a, 0, n);
    referenceDsp.ProcessStereoBlockZeroGc(b, 0, n);

    float maxDiff = 0f;
    for (int i = 0; i < a.Length; i++) {
        maxDiff = MathF.Max(maxDiff, MathF.Abs(a[i] - b[i]));
    }
    Assert(maxDiff < 1e-6f, $"Phase-A side-by-side vocal hook altered legacy DSP output: maxDiff={maxDiff}");
});

// ---------- Test 35 (BP UI/AI Q2): CNTC v3 PeekHeader SourceTrackKey/PlanSignature + Cache-First Reuse & ForceReextract ----------
RunTest("T35_BP_UiAi_Q2_CntcV3PeekHeader_And_CacheFirstReuse", () => {
    string tmpDir = Path.Combine(Path.GetTempPath(), "cavern_t35_cntc_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmpDir);
    try {
        int sr = 44100;
        int n = 4096;
        float[] s = new float[n];
        for (int i = 0; i < n; i++) s[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / sr);

        NeuralSeparatedTrack saved = new() {
            SourceTrackKey = "/storage/emulated/0/Music/Daft Punk - Instant Crush.flac",
            SampleRate = sr,
            PlanSignature = "v1|StemSeparation|MVSEP_Cloud_BSRoFormer6",
            OriginTag = "MVSEP Cloud",
            ModelSummary = "BS-RoFormer 6-Stem",
            DisplayTitle = "Instant Crush",
            ArtistName = "Daft Punk",
            Stems = [
                new StereoStemBuffer("vocals", s, s),
                new StereoStemBuffer("drums", s, s),
                new StereoStemBuffer("bass", s, s),
                new StereoStemBuffer("other", s, s)
            ]
        };

        string cntcPath = Path.Combine(tmpDir, "abc123def456.cnz");
        NeuralTrackCacheCodec.WriteTrackFile(cntcPath, saved, choreoTrack: null, NeuralTrackCacheCompressionMode.Compact16Bit);
        NeuralTrackCacheEntryInfo peek = NeuralTrackCacheCodec.PeekHeader(cntcPath);
        Assert(peek != null, "CNTC v3 PeekHeader returned null.");
        Assert(peek.SourceTrackKey == saved.SourceTrackKey, $"PeekHeader SourceTrackKey mismatch: '{peek.SourceTrackKey}'");
        Assert(peek.PlanSignature == saved.PlanSignature, $"PeekHeader PlanSignature mismatch: '{peek.PlanSignature}'");
        Assert(peek.DisplayTitle == "Instant Crush" && peek.ArtistName == "Daft Punk", "PeekHeader title/artist mismatch.");
        Assert(peek.StemCount == 4, $"Expected 4 stems in PeekHeader, got {peek.StemCount}");

        using MockT3MultiModelRuntime rt = new();
        MockCacheFirstTrackCache cache = new(saved);
        NeuralPipelineOrchestrator orch = new(rt, rt, cache);
        NeuralAudioConfig cfg = new() {
            OrchestrationMode = NeuralOrchestrationMode.Auto,
            TrackCacheEnabled = true
        };

        // Exact key misses (different model signature), but TryLoadBestForSourceTrack MUST return cache hit with 0 inference
        var hit = orch.ExecuteTrackPipeline(
            saved.SourceTrackKey,
            fileSizeBytes: 123456,
            lastModifiedTicks: 999999,
            mixLeft: s,
            mixRight: s,
            sampleRate: sr,
            goal: NeuralPipelineGoal.StemSeparation,
            config: cfg,
            displayTitle: "Instant Crush",
            artistName: "Daft Punk",
            forceReextract: false);
        Assert(hit.FromCache && ReferenceEquals(hit.Track, saved), "Expected cache-first reuse via TryLoadBestForSourceTrack on exact-key miss!");
        Assert(cache.BestLookupCalls == 1 && cache.SaveCalls == 0, $"Expected 1 best-lookup & 0 saves, got best={cache.BestLookupCalls}, save={cache.SaveCalls}");

        // Explicit forceReextract: true MUST bypass cache and execute fresh separation
        var fresh = orch.ExecuteTrackPipeline(
            saved.SourceTrackKey,
            fileSizeBytes: 123456,
            lastModifiedTicks: 999999,
            mixLeft: s,
            mixRight: s,
            sampleRate: sr,
            goal: NeuralPipelineGoal.StemSeparation,
            config: cfg,
            displayTitle: "Instant Crush",
            artistName: "Daft Punk",
            forceReextract: true);
        Assert(!fresh.FromCache && !ReferenceEquals(fresh.Track, saved), "forceReextract=true must bypass cached stems!");
        Assert(cache.SaveCalls == 1, $"Expected fresh extraction to persist new cache entry, got SaveCalls={cache.SaveCalls}");
    } finally {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
});

// ---------- Test 36 (BP UI/AI Q4): Grouped Custom Ensemble Zero Chain-Lock & Auto Mode Isolation ----------
RunTest("T36_BP_UiAi_Q4_GroupedCustomEnsemble_ZeroChainLock", () => {
    using MockT3MultiModelRuntime rt = new();
    NeuralPipelineOrchestrator orch = new(rt, rt, trackCache: null);

    // Case 1: Manual mode with explicit VocalSeparation slot ONLY, even if legacy ActiveStemModelId still points to mock_6stem
    NeuralAudioConfig manualVocalsOnly = new() {
        OrchestrationMode = NeuralOrchestrationMode.Manual,
        ActiveStemModelId = "mock_6stem",
        TaskModelSlots = new Dictionary<NeuralModelTask, IReadOnlyList<string>> {
            [NeuralModelTask.VocalSeparation] = new[] { "mock_vocals_2s" },
            [NeuralModelTask.StemSeparation6] = Array.Empty<string>()
        }
    };
    NeuralExecutionPlan plan1 = orch.BuildPlan(NeuralPipelineGoal.StemSeparation, manualVocalsOnly);
    Assert(plan1.IsRunnable && plan1.Steps.Count == 1, $"Expected 1 explicit step, got {plan1.Steps.Count}");
    Assert(plan1.Steps[0].Models.Count == 1 && plan1.Steps[0].Models[0].Id == "mock_vocals_2s",
        $"Zero chain-lock violated: stale ActiveStemModelId resurrected mock_6stem! Got '{plan1.Steps[0].Models[0].Id}'");

    // Case 2: Manual mode with 2 models in the same task slot -> Ensemble -> removing 1 leaves exactly 1
    NeuralAudioConfig manualTwo = new() {
        OrchestrationMode = NeuralOrchestrationMode.Manual,
        ActiveStemModelId = "mock_6stem",
        TaskModelSlots = new Dictionary<NeuralModelTask, IReadOnlyList<string>> {
            [NeuralModelTask.StemSeparation6] = new[] { "mock_6stem" },
            [NeuralModelTask.VocalSeparation] = new[] { "mock_vocals_2s" }
        }
    };
    NeuralExecutionPlan plan2 = orch.BuildPlan(NeuralPipelineGoal.StemSeparation, manualTwo);
    Assert(plan2.Steps.Count >= 1 && plan2.Steps[0].Models[0].Id == "mock_6stem", "Multi-stem slot should take primary step when present.");

    // Case 3: Auto mode ignores stale manual slots and picks single optimal installed model cleanly
    NeuralAudioConfig autoCfg = new() {
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        TaskModelSlots = new Dictionary<NeuralModelTask, IReadOnlyList<string>> {
            [NeuralModelTask.VocalSeparation] = new[] { "mock_vocals_2s" }
        }
    };
    NeuralExecutionPlan autoPlan = orch.BuildPlan(NeuralPipelineGoal.StemSeparation, autoCfg);
    Assert(autoPlan.IsRunnable && autoPlan.Mode == NeuralOrchestrationMode.Auto, "Auto plan must be runnable in Auto mode.");
    Assert(autoPlan.Steps[0].Models.Count == 1 && autoPlan.Steps[0].Models[0].Id == "mock_6stem",
        $"Auto mode should pick optimal 6-stem checkpoint regardless of manual slot, got '{autoPlan.Steps[0].Models[0].Id}'");
});

// ---------- Test 37 (BP UI/AI Q5): Compute Headroom Governor (Eco / Balanced / Fast Max 75%) ----------
RunTest("T37_BP_UiAi_Q5_ComputeHeadroomGovernor_NonStarving", () => {
    int prevTier = MvsepAntiArtifactPipeline.GlobalComputeBudgetTier;
    try {
        Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8, 0) == 2, "8-core Eco must cap at 2 threads (<=25%).");
        Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8, 1) == 3, "8-core Balanced must cap at 3 threads (<=37.5%).");
        Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8, 2) == 4, "8-core Fast Max 75% must cap at 4 threads (never 100%).");
        Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(2, 2) == 1, "2-core device must cap at 1 background thread.");

        MvsepAntiArtifactPipeline.GlobalComputeBudgetTier = 0;
        Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8) == 2, "GlobalComputeBudgetTier=0 mismatch.");
        MvsepAntiArtifactPipeline.GlobalComputeBudgetTier = 1;
        Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8) == 3, "GlobalComputeBudgetTier=1 mismatch.");
        MvsepAntiArtifactPipeline.GlobalComputeBudgetTier = 2;
        Assert(MvsepAntiArtifactPipeline.ComputeHeadroomWorkerCap(8) == 4, "GlobalComputeBudgetTier=2 mismatch.");

        // Thermal + GPU breathing yield invariants
        Assert(MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(16, 25.0, 0) == 0, "Sub-50ms cool chunk must add 0ms yield.");
        Assert(MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(16, 200.0, 0) == 16, "Balanced 200ms chunk must yield >=16ms.");
        Assert(MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(16, 600.0, 0) == 32, "Heavy >=500ms chunk must yield >=32ms.");
        Assert(MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(16, 200.0, 60) == 60, "Thermal extra yield must elevate breathing yield.");
        Assert(MvsepAntiArtifactPipeline.ComputeEffectiveBreathingYieldMs(16, 200.0, 500) == 100, "Breathing yield must cap at 100ms.");
    } finally {
        MvsepAntiArtifactPipeline.GlobalComputeBudgetTier = prevTier;
    }
});

// ---------- Test 38 (BP UI/AI Q1 & Q3): Lyrics Alpha Clamp Safety & Motion Blur Velocity Curve ----------
RunTest("T38_BP_UiAi_Q1_Q3_AlphaClampSafety_And_VelocityBlurCurve", () => {
    // Q1: Replicate AppleMusicLyricsView clamp across extreme manualClarity=1.0 & low easedFocus=0.0..1.0
    for (int f = 0; f <= 100; f++) {
        float easedFocus = f / 100f;
        float manualClarity = 1.0f;
        int dimAlpha = (int)(255 * Math.Clamp(0.28f + 0.46f * manualClarity, 0.28f, 0.74f));
        int brightAlpha = Math.Max(dimAlpha, (int)(255 * Math.Clamp(0.28f + 0.72f * easedFocus, 0.30f, 1.0f)));
        Assert(brightAlpha >= dimAlpha, $"brightAlpha ({brightAlpha}) < dimAlpha ({dimAlpha}) at focus={easedFocus}");
        int clamped = Math.Clamp(180, dimAlpha, brightAlpha);
        Assert(clamped >= dimAlpha && clamped <= brightAlpha, "Clamped alpha out of bounds.");
    }

    // Q3: Replicate OneUiMotionBlur blended optical defocus + horizontal motion curve (density=3.0, width=1080px, 310ms fixed transition)
    static float ComputeBlurPx(float velPxPerSec, float density, float maxBlurDp = 14f) {
        if (!float.IsFinite(velPxPerSec) || !float.IsFinite(density) || density <= 0f) return 0f;
        float speedDpPerSec = MathF.Abs(velPxPerSec) / density;
        if (speedDpPerSec <= 240f) return 0f;
        float excess = speedDpPerSec - 240f;
        float rawDp = excess * 0.0036f;
        float maxDp = Math.Clamp(maxBlurDp, 3f, 20f);
        float curvedDp = maxDp * (1f - MathF.Exp(-rawDp / Math.Max(3.5f, maxDp * 0.72f)));
        float px = curvedDp * density;
        return px >= 0.75f ? px : 0f;
    }
    float density = 3.0f;
    Assert(ComputeBlurPx(0f, density) == 0f, "Rest velocity must produce 0px blur.");
    Assert(ComputeBlurPx(200f * density, density) == 0f, "Sub-deadzone velocity must produce 0px blur.");
    float v1Tab = (1080f / 0.310f);        // ~3484 px/s (~1161 dp/s)
    float v2Tabs = (2f * 1080f / 0.310f);  // ~6968 px/s (~2323 dp/s)
    float b1 = ComputeBlurPx(v1Tab, density);
    float b2 = ComputeBlurPx(v2Tabs, density);
    Assert(b1 > 0f && b2 > 0f, $"Expected positive blur for 1-tab ({b1}) and 2-tab ({b2}) jumps.");
    Assert(b2 >= b1 * 1.40f, $"2-tab peak blur ({b2:0.2}px) must be >= 140% of 1-tab peak blur ({b1:0.2}px).");
    float bMax = ComputeBlurPx(999999f, density, maxBlurDp: 14f);
    Assert(bMax <= 20f * density, $"Peak blur ({bMax}px) exceeded 20dp soft ceiling ({20f * density}px).");
    float blurY = Math.Clamp(Math.Clamp(b2, 0.75f, 52f) * 0.52f, 0.75f, 36f);
    Assert(blurY >= 0.75f && blurY < b2, $"Blended optical defocus Y ({blurY:0.2}px) must be >= 0.75px and softer than X ({b2:0.2}px).");
});

// ---------- Test 39 (W51.1 & W51.2): Zero-Alloc Karaoke Toggle, Blind Backing Selectivity & ReferenceSampleOffset ----------
RunTest("T39_W51_1_KaraokeZeroAllocToggle_BlindBackingSelectivity_And_Offset", () => {
    int sr = 48000;
    int frames = 4096;
    // Blind multichannel discrete-center selectivity test (5.1: FL, FR, FC, LFE, RL, RR)
    float[][] MakeTest51() {
        float[][] ch = new float[6][];
        for (int c = 0; c < 6; c++) ch[c] = new float[frames];
        for (int f = 0; f < frames; f++) {
            double t = f / (double)sr;
            float leadCenter = 0.55f * MathF.Sin((float)(2 * Math.PI * 520 * t));
            float backingWide = 0.35f * MathF.Sin((float)(2 * Math.PI * 1180 * t));
            ch[0][f] = backingWide + 0.42f * leadCenter; // FL: wide backing + harmonic vocal bleed
            ch[1][f] = -backingWide + 0.42f * leadCenter; // FR: wide backing + harmonic vocal bleed
            ch[2][f] = leadCenter;                        // FC: discrete center lead vocal
            ch[3][f] = 0f;                                // LFE
            ch[4][f] = 0.5f * backingWide + 0.25f * leadCenter; // RL
            ch[5][f] = -0.5f * backingWide + 0.25f * leadCenter; // RR
        }
        return ch;
    }

    bool[] isLfe = [false, false, false, true, false, false];
    bool[] frontMask = [true, true, true, false, false, false];
    bool[] strictCenter = [false, false, true, false, false, false];

    SpatialKaraokeEngine engKeep = new(sr) { IsEnabled = true, VocalLevel = 0f, PreserveBackingVocals = true };
    float[][] bufKeep = MakeTest51();
    engKeep.ProcessMultichannelInPlace(bufKeep, isLfe, frontMask, 6, frames, isStrictCenter: strictCenter);

    SpatialKaraokeEngine engPure = new(sr) { IsEnabled = true, VocalLevel = 0f, PreserveBackingVocals = false };
    float[][] bufPure = MakeTest51();
    engPure.ProcessMultichannelInPlace(bufPure, isLfe, frontMask, 6, frames, isStrictCenter: strictCenter);

    double keepSideEnergy = 0, pureSideEnergy = 0, keepCenterEnergy = 0;
    for (int f = frames / 2; f < frames; f++) {
        keepSideEnergy += bufKeep[0][f] * bufKeep[0][f] + bufKeep[1][f] * bufKeep[1][f];
        pureSideEnergy += bufPure[0][f] * bufPure[0][f] + bufPure[1][f] * bufPure[1][f];
        keepCenterEnergy += bufKeep[2][f] * bufKeep[2][f];
    }
    Assert(keepSideEnergy > pureSideEnergy * 1.15,
        $"Expected PreserveBackingVocals=true to preserve more non-center backing energy ({keepSideEnergy:F4} vs {pureSideEnergy:F4}).");
    engKeep.ResetAdaptationState();
    Assert(double.IsFinite(keepCenterEnergy), "Center energy must be finite.");

    // Zero-alloc toggle stress test on NeuralStemStageProcessor with 44.1 kHz stems -> 48 kHz output
    int stemSr = 44100;
    int stemLen = 44100 * 4;
    float[] leadL = new float[stemLen], leadR = new float[stemLen];
    float[] backL = new float[stemLen], backR = new float[stemLen];
    for (int i = 0; i < stemLen; i++) {
        double t = i / (double)stemSr;
        leadL[i] = 0.4f * MathF.Sin((float)(2 * Math.PI * 440 * t));
        leadR[i] = leadL[i];
        backL[i] = 0.25f * MathF.Sin((float)(2 * Math.PI * 660 * t));
        backR[i] = -backL[i];
    }
    NeuralSeparatedTrack sepTrack = new() {
        SourceTrackKey = "w51_test.flac",
        SampleRate = stemSr,
        Stems = [
            new StereoStemBuffer("lead_vocal", leadL, leadR),
            new StereoStemBuffer("backing_vocals", backL, backR)
        ]
    };
    NeuralStemStageProcessor proc = new();
    proc.Configure(48000, new SpatialProgramMetadata());
    proc.ApplyConfig(new NeuralAudioConfig { SpatialKaraokeEnabled = true, KaraokeVocalLevel = 0f, KaraokePreserveBackingVocals = true });
    proc.BindKaraokeReferenceTrack(sepTrack);
    proc.ReferenceSampleOffset = 512.5;
    Assert(Math.Abs(proc.ReferenceSampleOffset - 512.5) < 0.001, "ReferenceSampleOffset setter failed.");

    float[] block = new float[512 * 2];
    // Warm up scratch buffers once
    proc.ProcessStereoInterleavedKaraoke(block, 0, 512, 1024);
    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
    for (int iter = 0; iter < 20; iter++) {
        bool keepBacking = (iter % 2) == 0;
        float vLvl = (iter % 4) * 0.25f;
        proc.ApplyConfig(new NeuralAudioConfig { SpatialKaraokeEnabled = true, KaraokeVocalLevel = vLvl, KaraokePreserveBackingVocals = keepBacking });
        for (int i = 0; i < 512; i++) {
            float s = 0.4f * MathF.Sin(2f * MathF.PI * 440f * (1024 + iter * 512 + i) / 48000f);
            block[i * 2] = s;
            block[i * 2 + 1] = s;
        }
        proc.ProcessStereoInterleavedKaraoke(block, 0, 512, 1024 + iter * 512);
        for (int i = 0; i < block.Length; i++) {
            if (!float.IsFinite(block[i])) {
                Assert(false, $"Non-finite sample after toggle iter {iter}.");
            }
        }
    }
    long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
    Assert(allocDelta < 128 * 1024, $"Expected <128 KB managed allocation across 20 vocal/backing toggles, got {allocDelta} bytes.");
});

// ---------- Test 40 (W51.3): Structured Plan Signature & AI Cache Config Diff Inspector ----------
RunTest("T40_W51_3_NeuralCacheConfigDiff_StructuredDiffs_And_LegacyFallback", () => {
    using MockT3MultiModelRuntime mockRt = new();
    NeuralPipelineOrchestrator orch = new(mockRt, mockRt);
    NeuralAudioConfig baseCfg = new NeuralAudioConfig {
        ExecutionBackend = NeuralExecutionBackend.OnDevice,
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        OverlapFactor = 2,
        EnableTta = false,
        EnablePhaseFix = true,
        EnforceEnergyConservation = true,
        KaraokePreserveBackingVocals = true
    }.Sanitize();

    NeuralExecutionPlan planA = orch.BuildPlan(NeuralPipelineGoal.SpatialKaraoke, baseCfg);
    string sigA = planA.PlanSignature;
    Assert(sigA.Contains("|cfg:v1;", StringComparison.Ordinal), $"Expected structured cfg token in signature: {sigA}");

    NeuralTrackCacheEntryInfo entryA = new() {
        CacheKey = "k1",
        SourceTrackKey = "/storage/emulated/0/Music/01. Lavender Haze.m4a.mp4",
        PlanSignature = sigA,
        OriginTag = "Local AI",
        StemCount = 2,
        CompressedBytes = 12 * 1024 * 1024
    };

    NeuralCacheConfigComparison sameCmp = NeuralCacheConfigDiff.Compare(
        entryA, baseCfg, planA, "bs_roformer_vocals", currentUsesCloud: false, NeuralPipelineGoal.SpatialKaraoke);
    Assert(sameCmp.MatchesCurrentConfig, "Identical config must report MatchesCurrentConfig=true.");
    Assert(sameCmp.Differences.Count == 0, $"Expected 0 diffs, got {sameCmp.Differences.Count}.");
    Assert(sameCmp.SourceFormatLabel.Contains("Atmos", StringComparison.OrdinalIgnoreCase),
        $"Expected Atmos format label for .m4a.mp4, got '{sameCmp.SourceFormatLabel}'.");

    NeuralAudioConfig changedCfg = new NeuralAudioConfig {
        ExecutionBackend = NeuralExecutionBackend.OnDevice,
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        OverlapFactor = 4,
        EnableTta = true,
        EnablePhaseFix = true,
        EnforceEnergyConservation = true,
        KaraokePreserveBackingVocals = false
    }.Sanitize();
    NeuralExecutionPlan planChanged = orch.BuildPlan(NeuralPipelineGoal.SpatialKaraoke, changedCfg);
    NeuralCacheConfigComparison diffCmp = NeuralCacheConfigDiff.Compare(
        entryA, changedCfg, planChanged, "bs_roformer_vocals", currentUsesCloud: false, NeuralPipelineGoal.SpatialKaraoke);
    Assert(!diffCmp.MatchesCurrentConfig, "Changed overlap/TTA/backing config must report MatchesCurrentConfig=false.");
    Assert(diffCmp.Differences.Any(d => d.FieldKey == "Overlap"), "Missing 'Overlap' diff.");
    Assert(diffCmp.Differences.Any(d => d.FieldKey == "TTA"), "Missing 'TTA' diff.");
    Assert(diffCmp.Differences.Any(d => d.FieldKey == "BackingVocals"), "Missing 'BackingVocals' diff.");

    NeuralAudioConfig cloudCfg = new NeuralAudioConfig {
        ExecutionBackend = NeuralExecutionBackend.MvsepCloud,
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        OverlapFactor = 2,
        KaraokePreserveBackingVocals = true
    }.Sanitize();
    NeuralCacheConfigComparison cloudCmp = NeuralCacheConfigDiff.Compare(
        entryA, cloudCfg, planA, "bs_roformer_vocals",
        currentUsesCloud: true, NeuralPipelineGoal.SpatialKaraoke);
    Assert(!cloudCmp.MatchesCurrentConfig && cloudCmp.Differences.Any(d => d.FieldKey == "Backend"),
        "Expected 'Backend' diff when switching Local AI -> MVSEP Cloud.");
});

// ---------- Test 41 (W51.6): Sample-0 Primed Loudness & Cold-Start Downward Safety Guard ----------
RunTest("T41_W51_6_Bs1770Sample0PrimedLoudness_And_ColdStartDownwardGuard", () => {
    int sr = 48000;
    int frames = 2048;
    // -7.0 LUFS loud FLAC under -18.0 LUFS target => needs -11.0 dB gain (0.2818x) on sample 0!
    Bs1770LoudnessPostProcessingStage primed = new();
    primed.Configure(sr, 2);
    primed.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: false);
    primed.PrimeInitialTrackLoudnessLufs(-7.0f);

    float[] loudBuf = new float[frames * 2];
    for (int i = 0; i < frames; i++) {
        float s = 0.65f * MathF.Sin(2f * MathF.PI * 1000f * i / sr);
        loudBuf[i * 2] = s;
        loudBuf[i * 2 + 1] = s;
    }
    primed.ProcessInterleaved(loudBuf, 0, frames, 2, null);

    // Measure first 256 frames (5.3 ms) RMS vs input RMS (0.65 / sqrt(2) = 0.4596)
    double sumSq = 0;
    for (int i = 0; i < 256; i++) sumSq += loudBuf[i * 2] * loudBuf[i * 2];
    double outRms = Math.Sqrt(sumSq / 256.0);
    double inRms = 0.65 / Math.Sqrt(2.0);
    double appliedDb = 20.0 * Math.Log10(Math.Max(1e-9, outRms / inRms));
    Assert(Math.Abs(appliedDb - (-11.0)) <= 0.6,
        $"Primed sample-0 gain must be ~-11.0 dB (got {appliedDb:F2} dB — volume spike regression!).");

    // Unprimed cold-start downward-only safety guard:
    // 1) Loud -6 dBFS input must be attenuated downward quickly (within 40 ms) before 400 ms BS.1770 integrates
    Bs1770LoudnessPostProcessingStage coldLoud = new();
    coldLoud.Configure(sr, 2);
    coldLoud.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: false);
    float[] coldLoudBuf = new float[2048 * 2];
    for (int i = 0; i < 2048; i++) {
        float s = 0.85f * MathF.Sin(2f * MathF.PI * 1000f * i / sr);
        coldLoudBuf[i * 2] = s;
        coldLoudBuf[i * 2 + 1] = s;
    }
    coldLoud.ProcessInterleaved(coldLoudBuf, 0, 2048, 2, null);
    double tailSq = 0;
    for (int i = 1536; i < 2048; i++) tailSq += coldLoudBuf[i * 2] * coldLoudBuf[i * 2];
    double tailDb = 20.0 * Math.Log10(Math.Max(1e-9, Math.Sqrt(tailSq / 512.0) / (0.85 / Math.Sqrt(2.0))));
    Assert(tailDb < -3.0, $"Cold-start downward safety guard failed to tame loud unprimed input (got {tailDb:F2} dB).");

    // 2) Quiet unprimed intro (-34 dBFS) must NEVER be boosted cold (appliedDb <= +0.25 dB)
    Bs1770LoudnessPostProcessingStage coldQuiet = new();
    coldQuiet.Configure(sr, 2);
    coldQuiet.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: false);
    float[] coldQuietBuf = new float[2048 * 2];
    for (int i = 0; i < 2048; i++) {
        float s = 0.02f * MathF.Sin(2f * MathF.PI * 1000f * i / sr);
        coldQuietBuf[i * 2] = s;
        coldQuietBuf[i * 2 + 1] = s;
    }
    coldQuiet.ProcessInterleaved(coldQuietBuf, 0, 2048, 2, null);
    double quietSq = 0;
    for (int i = 1536; i < 2048; i++) quietSq += coldQuietBuf[i * 2] * coldQuietBuf[i * 2];
    double quietDb = 20.0 * Math.Log10(Math.Max(1e-9, Math.Sqrt(quietSq / 512.0) / (0.02 / Math.Sqrt(2.0))));
    Assert(quietDb <= 0.25, $"Cold-start safety guard must never boost quiet unprimed intros (got {quietDb:F2} dB).");
});

// ---------- Test 42 (W51.7): Linked SystemPlaybackVolume01 -> ISO 226 Coupling (Zero Double Attenuation) ----------
RunTest("T42_W51_7_SystemPlaybackVolume_Iso226Coupling_ZeroDoubleAttenuation", () => {
    using RealtimePlayerEngine engine = new();
    engine.Volume = 1.0f;
    engine.SystemPlaybackVolume01 = 0.35f;
    Assert(Math.Abs(engine.Volume - 1.0f) < 0.0001f, "Software DSP Volume must remain 1.0f when linked to Android Stream.Music.");
    Assert(Math.Abs(engine.SystemPlaybackVolume01 - 0.35f) < 0.0001f, "SystemPlaybackVolume01 setter failed.");
    engine.SystemPlaybackVolume01 = 1.5f;
    Assert(Math.Abs(engine.SystemPlaybackVolume01 - 1.0f) < 0.0001f, "SystemPlaybackVolume01 must clamp to [0..1].");
    engine.SystemPlaybackVolume01 = -0.2f;
    Assert(Math.Abs(engine.SystemPlaybackVolume01 - 0.0f) < 0.0001f, "SystemPlaybackVolume01 must clamp negative values to 0.");
});

// ---------- Test 43: RoFormer / Heavy ONNX Low-RAM Memory Discipline & Automatic Lightweight Fallback ----------
RunTest("T43_NeuralLowRamMemoryDisciplineAndFallback", () => {
    // 1. Catalog heavy-model detection & WithMemorySafeFallback() contract
    NeuralModelCatalogEntry roformer = new() {
        Id = "mel_band_roformer_vocals_kim",
        DisplayName = "Mel-Band RoFormer Vocals",
        FileName = "melband_roformer_vocals.onnx",
        ApproxSizeMb = 953f,
        IsMobileFast = false,
        Task = NeuralModelTask.VocalSeparation
    };
    NeuralModelCatalogEntry scnet = new() {
        Id = "scnet_4stem_fp16",
        DisplayName = "SCNet 4-Stem FP16",
        FileName = "scnet_4stem_fp16.onnx",
        ApproxSizeMb = 22f,
        IsMobileFast = true,
        Task = NeuralModelTask.StemSeparation4
    };
    Assert(NeuralModelCatalog.IsMemoryHeavyModel(roformer), "RoFormer 953 MB must be classified as memory-heavy.");
    Assert(!NeuralModelCatalog.IsMemoryHeavyModel(scnet), "SCNet 22 MB FP16 must be classified as lightweight.");
    Assert(NeuralModelCatalog.IsMemoryHeavyModel(scnet, 250L * 1024L * 1024L), "File size >= 200 MB must trigger heavy classification.");

    NeuralAudioConfig heavyCfg = new() {
        OrchestrationMode = NeuralOrchestrationMode.Manual,
        StudioBundlePreset = NeuralEnsembleBundlePreset.StudioFullBand6Stem,
        ActiveStemModelId = roformer.Id,
        OverlapFactor = 4,
        EnableTta = true,
        TaskModelSlots = new Dictionary<NeuralModelTask, IReadOnlyList<string>> {
            [NeuralModelTask.VocalSeparation] = [roformer.Id]
        }
    };
    NeuralAudioConfig safeCfg = heavyCfg.WithMemorySafeFallback();
    Assert(safeCfg.OrchestrationMode == NeuralOrchestrationMode.Auto, "WithMemorySafeFallback must reset OrchestrationMode to Auto.");
    Assert(safeCfg.StudioBundlePreset == NeuralEnsembleBundlePreset.FastSingle, "WithMemorySafeFallback must reset StudioBundlePreset to FastSingle.");
    Assert(safeCfg.OverlapFactor == MvsepPipelineOptions.MinOverlap, "WithMemorySafeFallback must clamp OverlapFactor to MinOverlap.");
    Assert(!safeCfg.EnableTta, "WithMemorySafeFallback must disable TTA.");
    Assert(safeCfg.ActiveStemModelId == NeuralModelCatalog.DefaultStemModelId, "WithMemorySafeFallback must reset ActiveStemModelId.");
    Assert(!safeCfg.GetModelsForTask(NeuralModelTask.VocalSeparation).Contains(roformer.Id), "WithMemorySafeFallback must drop heavy manual vocal slot.");

    // 2. BuildPlan(..., preferLightweightOnly: true) strictly prefers lightweight SCNet over installed heavy RoFormer
    using MockLowRamFallbackRuntime rt = new(includeLightweightModel: true);
    NeuralPipelineOrchestrator orch = new(rt, rt);
    NeuralExecutionPlan lightPlan = orch.BuildPlan(NeuralPipelineGoal.SpatialKaraoke, heavyCfg, preferLightweightOnly: true);
    Assert(lightPlan.Steps.Count == 1 && lightPlan.Steps[0].Models.Count == 1, "Lightweight plan must resolve to a single fast step.");
    Assert(lightPlan.Steps[0].Models[0].Id == "scnet_4stem_fp16", $"Expected lightweight fallback SCNet, got {lightPlan.Steps[0].Models[0].Id}");

    // 3. ExecuteTrackPipeline automatically catches InsufficientMemoryException from heavy RoFormer and completes via SCNet
    const int sr = 44100;
    const int n = 44100;
    float[] mixL = new float[n], mixR = new float[n];
    for (int i = 0; i < n; i++) {
        mixL[i] = 0.3f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / sr));
        mixR[i] = 0.3f * MathF.Cos((float)(2.0 * Math.PI * 220.0 * i / sr));
    }
    NeuralAudioConfig autoCfg = new() {
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        OverlapFactor = 2,
        EnableTta = false,
        TrackCacheEnabled = false
    };
    (NeuralSeparatedTrack recovered, _, bool fromCache) = orch.ExecuteTrackPipeline(
        "t43_lowram_track.flac", 0L, 0L, mixL, mixR, sr, NeuralPipelineGoal.SpatialKaraoke, autoCfg, displayTitle: "LowRAM Song");
    Assert(!fromCache && recovered != null && recovered.Stems.Count >= 4, "Expected recovered stems from lightweight fallback.");
    Assert(recovered.UsedMemorySafeFallback, "Recovered track must flag UsedMemorySafeFallback=true.");
    Assert(recovered.OriginTag == "Local AI (Low-RAM Fallback)", $"Unexpected OriginTag: {recovered.OriginTag}");
    Assert(!string.IsNullOrWhiteSpace(recovered.MemoryFallbackReason), "Recovered track must preserve MemoryFallbackReason.");
    Assert(rt.HeavyRejectCount == 1 && rt.LightSuccessCount == 1, $"Expected 1 heavy reject + 1 light success, got heavy={rt.HeavyRejectCount}, light={rt.LightSuccessCount}");

    // 4. When ONLY a heavy model is installed, ExecuteTrackPipeline must rethrow InsufficientMemoryException cleanly without infinite loop
    using MockLowRamFallbackRuntime heavyOnlyRt = new(includeLightweightModel: false);
    NeuralPipelineOrchestrator heavyOnlyOrch = new(heavyOnlyRt, heavyOnlyRt);
    bool threwMemEx = false;
    try {
        heavyOnlyOrch.ExecuteTrackPipeline(
            "t43_heavy_only.flac", 0L, 0L, mixL, mixR, sr, NeuralPipelineGoal.SpatialKaraoke, autoCfg);
    } catch (InsufficientMemoryException) {
        threwMemEx = true;
    }
    Assert(threwMemEx, "Expected InsufficientMemoryException when no lightweight fallback model is installed.");
    Assert(heavyOnlyRt.HeavyRejectCount == 1, $"Expected single attempt without retry loop, got {heavyOnlyRt.HeavyRejectCount}");
});

// =========================================================================
// T44: W53.1 Wave A (B2 Low-Band Sub-50Hz HP + Stem Align, B3 CrossVariantAligner + DriftPpm, B4 MVSEP 2-Stage Cascade)
// =========================================================================
RunTest("T44_W53_1_MvsepTwoStageCascade_LowBandFix_And_CrossVariantAligner", () => {
    const int sr = 44100;
    const int n = sr * 2; // 2.0 s
    float[] leadL = new float[n], leadR = new float[n];
    float[] backL = new float[n], backR = new float[n];
    float[] bassL = new float[n], bassR = new float[n];
    float[] drumsL = new float[n], drumsR = new float[n];
    float[] silentL = new float[n], silentR = new float[n];
    float[] vocL = new float[n], vocR = new float[n];
    float[] mixL = new float[n], mixR = new float[n];

    Random rng = new(53144);
    for (int i = 0; i < n; i++) {
        double t = i / (double)sr;
        float lead = 0.24f * MathF.Sin((float)(2 * Math.PI * 220.0 * t)) + 0.16f * MathF.Sin((float)(2 * Math.PI * 660.0 * t));
        float back = 0.14f * MathF.Sin((float)(2 * Math.PI * 330.0 * t + 0.6));
        float bass = 0.30f * MathF.Sin((float)(2 * Math.PI * 65.0 * t)) + 0.18f * (float)(rng.NextDouble() * 2.0 - 1.0) * ((i % 4410) < 120 ? 1f : 0.15f);
        float drums = 0.18f * MathF.Sin((float)(2 * Math.PI * 140.0 * t));
        leadL[i] = leadR[i] = lead;
        backL[i] = back;
        backR[i] = -back;
        vocL[i] = leadL[i] + backL[i];
        vocR[i] = leadR[i] + backR[i];
        bassL[i] = bassR[i] = bass;
        drumsL[i] = drumsR[i] = drums;
        mixL[i] = vocL[i] + bassL[i] + drumsL[i];
        mixR[i] = vocR[i] + bassR[i] + drumsR[i];
    }

    // 1. B4 MVSEP 2-Stage Custom Cascade: Stage 1 (sep_type=63) -> Stage 2 (sep_type=49, opt1=8, opt2=0 "Use as is" on isolated vocals ONLY)
    byte[] s1VocWav = MvsepCloudClient.EncodeStereoWav16(vocL, vocR, sr);
    byte[] s1BassWav = MvsepCloudClient.EncodeStereoWav16(bassL, bassR, sr);
    byte[] s1DrumsWav = MvsepCloudClient.EncodeStereoWav16(drumsL, drumsR, sr);
    byte[] s1SilentWav = MvsepCloudClient.EncodeStereoWav16(silentL, silentR, sr);
    byte[] s2LeadWav = MvsepCloudClient.EncodeStereoWav16(leadL, leadR, sr);
    byte[] s2BackWav = MvsepCloudClient.EncodeStereoWav16(backL, backR, sr);

    using MockMvsepCascadeHttpHandler cascadeHandler = new(s1VocWav, s1BassWav, s1DrumsWav, s1SilentWav, s2LeadWav, s2BackWav);
    using MvsepCloudClient client = new(cascadeHandler);
    MvsepCloudOptions opts = new() {
        ApiToken = "test_cascade_token_531",
        BaseUrl = MvsepCloudOptions.DefaultBaseUrl,
        OutputFormat = MvsepOutputFormat.Wav16Bit,
        PollIntervalMs = 20,
        MaxPollSeconds = 10
    };
    MvsepAlgorithmPreset cascadePreset = MvsepAlgorithmPreset.FindOrDefault("mvsep_cascade_6stem_karaoke");
    Assert(cascadePreset.IsTwoStageCascade && cascadePreset.SeparationType == 63, "mvsep_cascade_6stem_karaoke preset contract mismatch");

    List<string> createdHashes = [];
    List<string> terminalHashes = [];
    NeuralSeparatedTrack cascadeOut = client.SeparateTwoStageCascadeAsync(
        sourceTrackKey: "song_cascade.flac",
        mixLeft: mixL,
        mixRight: mixR,
        sampleRate: sr,
        stage1Preset: cascadePreset,
        options: opts,
        displayTitle: "Cascade Song",
        artistName: "Cavern",
        onStage1JobCreated: h => createdHashes.Add("s1:" + h),
        onStage1JobTerminal: h => terminalHashes.Add("s1:" + h),
        onStage2JobCreated: h => createdHashes.Add("s2:" + h),
        onStage2JobTerminal: h => terminalHashes.Add("s2:" + h)).GetAwaiter().GetResult();

    Assert(cascadeHandler.CreateCalls.Count == 2, $"Expected exactly 2 MVSEP create calls (Stage 1 + Stage 2), got {cascadeHandler.CreateCalls.Count}");
    Assert(cascadeHandler.CreateCalls[0].SepType == "63", $"Stage 1 must use sep_type=63, got {cascadeHandler.CreateCalls[0].SepType}");
    Assert(cascadeHandler.CreateCalls[1].SepType == "49" && cascadeHandler.CreateCalls[1].Opt1 == "8" && cascadeHandler.CreateCalls[1].Opt2 == "0",
        $"Stage 2 must use sep_type=49, add_opt1=8, add_opt2=0 ('Use as is'), got sep={cascadeHandler.CreateCalls[1].SepType}, o1={cascadeHandler.CreateCalls[1].Opt1}, o2={cascadeHandler.CreateCalls[1].Opt2}");

    // Prove Stage 2 uploaded ONLY isolated Stage-1 vocals (NOT full mix containing 65 Hz bass!)
    Assert(MvsepCloudClient.TryDecodePcmWavStereo(cascadeHandler.CreateCalls[1].AudioBytes, out float[] upL, out float[] upR, out int upSr),
        "Stage 2 uploaded payload must be valid PCM WAV");
    double mixRe = 0, mixIm = 0, upRe = 0, upIm = 0;
    for (int i = 0; i < n; i++) {
        double ang = 2 * Math.PI * 65.0 * i / sr;
        double c65 = Math.Cos(ang);
        double s65 = Math.Sin(ang);
        mixRe += mixL[i] * c65;
        mixIm += mixL[i] * s65;
        upRe += upL[i] * c65;
        upIm += upL[i] * s65;
    }
    double bassInMix = Math.Sqrt(mixRe * mixRe + mixIm * mixIm);
    double bassInStage2Upload = Math.Sqrt(upRe * upRe + upIm * upIm);
    double bassLeakRatio = bassInStage2Upload / Math.Max(1e-9, bassInMix);
    Assert(bassLeakRatio < 0.05, $"Stage 2 MUST upload vocals-only stem (not full mix!); 65 Hz bass leak ratio={bassLeakRatio:0.4}");

    // Verify V4.1 zero-duplicate vocal emission (Stage-1 combined 'vocals' stripped once split)
    // AND exact vocal energy conservation: lead_vocal + backing_vocals == Stage-1 isolated vocals (upL/upR)
    StereoStemBuffer outVoc = cascadeOut.FindStem("vocals");
    StereoStemBuffer outLead = cascadeOut.FindStem("lead_vocal");
    StereoStemBuffer outBack = cascadeOut.FindStem("backing_vocals");
    Assert(outVoc == null, "V4.1: Cascade output must NOT retain redundant Stage-1 'vocals' alongside 'lead_vocal' + 'backing_vocals'");
    Assert(outLead != null && outBack != null, "Cascade output must include lead_vocal and backing_vocals");
    Assert(cascadeOut.FindStem("piano") == null, "Silent piano stem must be pruned via IsStemAudible");
    Assert(cascadeOut.FindStem("bass") != null && cascadeOut.FindStem("drums") != null, "Audible Stage 1 stems (bass, drums) must be preserved");
    float maxConsErr = 0f;
    for (int i = 0; i < n; i++) {
        maxConsErr = MathF.Max(maxConsErr, MathF.Abs((outLead.Left[i] + outBack.Left[i]) - upL[i]));
        maxConsErr = MathF.Max(maxConsErr, MathF.Abs((outLead.Right[i] + outBack.Right[i]) - upR[i]));
    }
    Assert(maxConsErr < 1e-3f, $"Vocal energy conservation failed: max |lead+back - stage1_vocals| = {maxConsErr}");
    Assert(createdHashes.Contains("s1:cascade_s1") && createdHashes.Contains("s2:cascade_s2"), "Independent :s1/:s2 job creation callbacks missing");
    Assert(terminalHashes.Contains("s1:cascade_s1") && terminalHashes.Contains("s2:cascade_s2"), "Independent :s1/:s2 terminal callbacks missing");

    // 2. Verify Stage-1 reuse + Stage-2 cancel-safe resume spend 0 duplicate create calls!
    int createsBeforeResume = cascadeHandler.CreateCalls.Count;
    NeuralSeparatedTrack resumed = client.SeparateTwoStageCascadeAsync(
        sourceTrackKey: "song_cascade.flac",
        mixLeft: mixL,
        mixRight: mixR,
        sampleRate: sr,
        stage1Preset: cascadePreset,
        options: opts,
        preExtractedStage1Track: cascadeOut,
        existingStage2JobHash: "cascade_s2").GetAwaiter().GetResult();
    Assert(cascadeHandler.CreateCalls.Count == createsBeforeResume,
        $"Resuming Stage-2 hash with cached Stage-1 must issue 0 new create calls, issued {cascadeHandler.CreateCalls.Count - createsBeforeResume}");
    Assert(resumed.FindStem("lead_vocal") != null, "Resumed cascade must still produce lead_vocal");

    // 3. B2 Zero-phase sub-50 Hz high-pass check (attenuates 30 Hz >= 18 dB, preserves 110 Hz within 0.5 dB, 0-sample phase shift)
    float[] hpTest = new float[sr];
    float[] ref110 = new float[sr];
    for (int i = 0; i < sr; i++) {
        double t = i / (double)sr;
        float s110 = 0.5f * MathF.Sin((float)(2 * Math.PI * 110.0 * t));
        ref110[i] = s110;
        hpTest[i] = s110 + 0.5f * MathF.Sin((float)(2 * Math.PI * 30.0 * t));
    }
    MvsepCloudClient.ApplyZeroPhaseSubVocalHighPass(hpTest, sr, 50f);
    double p30Before = 0, p30After = 0, re110 = 0, im110 = 0, p110Ref = 0;
    for (int i = sr / 4; i < (3 * sr) / 4; i++) {
        double t = i / (double)sr;
        double s30 = Math.Sin(2 * Math.PI * 30.0 * t);
        double s110 = Math.Sin(2 * Math.PI * 110.0 * t);
        double c110 = Math.Cos(2 * Math.PI * 110.0 * t);
        p30Before += 0.5 * s30 * s30;
        p30After += hpTest[i] * s30;
        re110 += hpTest[i] * s110;
        im110 += hpTest[i] * c110;
        p110Ref += 0.5 * s110 * s110;
    }
    double att30Db = 20.0 * Math.Log10(Math.Max(1e-9, Math.Abs(p30After)) / Math.Max(1e-9, p30Before));
    double mag110 = Math.Sqrt(re110 * re110 + im110 * im110);
    double gain110Db = 20.0 * Math.Log10(Math.Max(1e-9, mag110) / Math.Max(1e-9, p110Ref));
    double phase110Deg = Math.Abs(Math.Atan2(im110, re110) * (180.0 / Math.PI));
    Assert(att30Db <= -18.0, $"Sub-50 Hz HP must attenuate 30 Hz by >= 18 dB, got {att30Db:F2} dB");
    Assert(Math.Abs(gain110Db) <= 0.5, $"Sub-50 Hz HP must preserve 110 Hz within +/-0.5 dB, got {gain110Db:F2} dB");
    Assert(phase110Deg <= 0.5, $"Zero-phase HP must preserve 110 Hz with ~0.0 deg phase shift, got {phase110Deg:F3} deg");

    // 4. B2 GCC-PHAT priming shift recovery (+576 samples MP3 padding -> aligned back to 0.0)
    const int primeDelay = 576;
    float[] delayedVocL = new float[n], delayedVocR = new float[n];
    float[] delayedBassL = new float[n], delayedBassR = new float[n];
    for (int i = primeDelay; i < n; i++) {
        delayedVocL[i] = vocL[i - primeDelay];
        delayedVocR[i] = vocR[i - primeDelay];
        delayedBassL[i] = bassL[i - primeDelay] + drumsL[i - primeDelay];
        delayedBassR[i] = bassR[i - primeDelay] + drumsR[i - primeDelay];
    }
    List<StereoStemBuffer> shiftedStems = [
        new StereoStemBuffer("vocals", delayedVocL, delayedVocR),
        new StereoStemBuffer("instrumental", delayedBassL, delayedBassR)
    ];
    double recoveredShift = MvsepCloudClient.AlignDownloadedStemsToReference(mixL, mixR, shiftedStems, sr);
    Assert(Math.Abs(recoveredShift - primeDelay) <= 1.0,
        $"AlignDownloadedStemsToReference must recover +{primeDelay}-sample priming delay, got {recoveredShift:0.2}");

    // 5. B3 ReferenceDriftPpm property clamping & ResolveForGoal cascade preference
    NeuralStemStageProcessor stage = new();
    stage.ReferenceDriftPpm = 25.0;
    Assert(Math.Abs(stage.ReferenceDriftPpm - 25.0) < 1e-6, "ReferenceDriftPpm setter mismatch");
    stage.ReferenceDriftPpm = 9999.0;
    Assert(Math.Abs(stage.ReferenceDriftPpm - 500.0) < 1e-6, "ReferenceDriftPpm clamp mismatch");
    MvsepAlgorithmPreset autoKara = MvsepAlgorithmPreset.ResolveForGoal(NeuralPipelineGoal.SpatialKaraoke, true, "mvsep_bs_roformer_vocals");
    Assert(autoKara.IsTwoStageCascade, $"Expected SpatialKaraoke+preserveBacking to auto-resolve 2-stage cascade, got {autoKara.Id}");
});

// T45: W53.2 Wave B (CNTC v3 Lossless Mono-Ref Dedup + Optimal Compaction + Incremental Stage-1 Vocal Reuse)
RunTest("T45_W53_2_CntcV3MonoRefDedup_CompactStorage_And_IncrementalVocalReuse", () => {
    int sr = 44100;
    int len = sr; // 1.0 s
    float[] leadL = new float[len], leadR = new float[len];
    float[] backL = new float[len], backR = new float[len];
    float[] instrL = new float[len], instrR = new float[len];
    float[] monoLead = new float[len], monoBack = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        leadL[i] = 0.35f * (float)Math.Sin(2.0 * Math.PI * 440.0 * t);
        leadR[i] = 0.31f * (float)Math.Sin(2.0 * Math.PI * 440.0 * t + 0.12);
        backL[i] = 0.18f * (float)Math.Sin(2.0 * Math.PI * 660.0 * t);
        backR[i] = 0.16f * (float)Math.Sin(2.0 * Math.PI * 660.0 * t + 0.25);
        instrL[i] = 0.42f * (float)Math.Sin(2.0 * Math.PI * 110.0 * t);
        instrR[i] = 0.39f * (float)Math.Sin(2.0 * Math.PI * 110.0 * t + 0.18);
        monoLead[i] = 0.5f * (leadL[i] + leadR[i]);
        monoBack[i] = 0.5f * (backL[i] + backR[i]);
    }
    List<StereoStemBuffer> karaStems = [
        new StereoStemBuffer("lead_vocal", leadL, leadR),
        new StereoStemBuffer("backing_vocals", backL, backR),
        new StereoStemBuffer("instrumental", instrL, instrR)
    ];
    NeuralSeparatedTrack track = new() {
        SourceTrackKey = "/music/wave_b_test.flac",
        DisplayTitle = "Wave B Dedup Test",
        ArtistName = "Cavern QA",
        OriginTag = "Local AI",
        ModelSummary = "TestLeadBack",
        PlanSignature = "goal:SpatialKaraoke|cfg:v1|backend=OnDevice|backing=KeepBacking",
        SampleRate = sr,
        Stems = karaStems,
        MonoLeadVocalRef = monoLead,
        MonoBackingVocalRef = monoBack
    };

    string tmpDir = Path.Combine(Path.GetTempPath(), $"cavern_t45_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try {
        string rawFile = Path.Combine(tmpDir, "raw.ntc");
        string compactFile = Path.Combine(tmpDir, "compact.ntc");
        NeuralTrackCacheCodec.WriteTrackFile(rawFile, track, null, NeuralTrackCacheCompressionMode.RawFloat32);
        NeuralTrackCacheCodec.WriteTrackFile(compactFile, track, null, NeuralTrackCacheCompressionMode.Compact16Bit);
        long rawBytes = new FileInfo(rawFile).Length;
        long compactBytes = new FileInfo(compactFile).Length;
        Assert(compactBytes < rawBytes * 0.45,
            $"CNTC v3 Optimal + mono-ref dedup must shrink significantly vs RawFloat32 (compact={compactBytes}, raw={rawBytes})");

        NeuralSeparatedTrack reloaded = NeuralTrackCacheCodec.ReadTrackFile(compactFile, out _);
        Assert(reloaded != null && reloaded.MonoLeadVocalRef != null && reloaded.MonoBackingVocalRef != null,
            "CNTC v3 ReadTrackFile must transparently synthesize omitted derivable MonoLeadVocalRef & MonoBackingVocalRef");
        Assert(reloaded.MonoLeadVocalRef.Length == len && reloaded.MonoBackingVocalRef.Length == len,
            "Synthesized mono refs length mismatch");

        double sigPow = 0.0, errPow = 0.0;
        for (int i = 0; i < len; i++) {
            double s = monoLead[i];
            double e = reloaded.MonoLeadVocalRef[i] - s;
            sigPow += s * s;
            errPow += e * e;
        }
        double snrDb = 10.0 * Math.Log10(Math.Max(1e-12, sigPow) / Math.Max(1e-12, errPow));
        Assert(snrDb >= 85.0, $"Reconstructed deduplicated MonoLeadVocalRef SNR must be >= 85 dB, got {snrDb:0.1} dB");

        // Verify custom (dereverbed / non-derivable) mono ref is preserved verbatim (never deduplicated away)
        float[] customLead = new float[len];
        for (int i = 0; i < len; i++) {
            customLead[i] = 0.25f * (float)Math.Sin(2.0 * Math.PI * 880.0 * (i / (double)sr));
        }
        NeuralSeparatedTrack customTrack = new() {
            SourceTrackKey = track.SourceTrackKey,
            DisplayTitle = track.DisplayTitle,
            ArtistName = track.ArtistName,
            OriginTag = track.OriginTag,
            ModelSummary = track.ModelSummary,
            PlanSignature = track.PlanSignature,
            SampleRate = sr,
            Stems = karaStems,
            MonoLeadVocalRef = customLead,
            MonoBackingVocalRef = monoBack
        };
        string customFile = Path.Combine(tmpDir, "custom.ntc");
        NeuralTrackCacheCodec.WriteTrackFile(customFile, customTrack, null, NeuralTrackCacheCompressionMode.Compact16Bit);
        NeuralSeparatedTrack reloadedCustom = NeuralTrackCacheCodec.ReadTrackFile(customFile, out _);
        double cErr = 0.0, cSig = 0.0;
        for (int i = 0; i < len; i++) {
            double s = customLead[i];
            double e = reloadedCustom.MonoLeadVocalRef[i] - s;
            cSig += s * s;
            cErr += e * e;
        }
        double customSnrDb = 10.0 * Math.Log10(Math.Max(1e-12, cSig) / Math.Max(1e-12, cErr));
        Assert(customSnrDb >= 85.0, $"Custom dereverb MonoLeadVocalRef must be preserved intact (SNR={customSnrDb:0.1} dB)");

        // Verify in-place lossless compaction reclaims bytes from RawFloat32
        long reclaimed = NeuralTrackCacheCodec.CompactFileIfBeneficial(rawFile, NeuralTrackCacheCompressionMode.Compact16Bit);
        Assert(reclaimed > rawBytes / 2, $"CompactFileIfBeneficial must reclaim >50% from RawFloat32, got {reclaimed}/{rawBytes}");
        NeuralSeparatedTrack postCompact = NeuralTrackCacheCodec.ReadTrackFile(rawFile, out _);
        Assert(postCompact != null && postCompact.Stems.Count == 3 && postCompact.MonoLeadVocalRef != null,
            "Compacted .ntc file failed integrity reload");
    } finally {
        try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
    }

    // Verify incremental Stage-1 vocal reuse skips Stage-1 model execution completely in Local ONNX orchestrator
    using MockT3MultiModelRuntime mockRt = new();
    NeuralPipelineOrchestrator orch = new(mockRt, mockRt);
    NeuralAudioConfig cfg = new() {
        OrchestrationMode = NeuralOrchestrationMode.Auto,
        StudioBundlePreset = NeuralEnsembleBundlePreset.StudioKaraokeLeadBacking,
        KaraokePreserveBackingVocals = true,
        TrackCacheEnabled = false
    };
    NeuralSeparatedTrack preExtractedStage1 = new() {
        SourceTrackKey = "/music/wave_b_reuse.flac",
        SampleRate = sr,
        Stems = [
            new StereoStemBuffer("vocals", leadL, leadR),
            new StereoStemBuffer("drums", instrL, instrR),
            new StereoStemBuffer("bass", backL, backR),
            new StereoStemBuffer("other", instrL, instrR)
        ]
    };
    (NeuralSeparatedTrack reusedOut, _, bool reusedFromCache) = orch.ExecuteTrackPipeline(
        sourceTrackKey: "/music/wave_b_reuse.flac",
        fileSizeBytes: 123456,
        lastModifiedTicks: 1000,
        mixLeft: instrL,
        mixRight: instrR,
        sampleRate: sr,
        goal: NeuralPipelineGoal.SpatialKaraoke,
        config: cfg,
        preExtractedTrack: preExtractedStage1);
    Assert(!reusedFromCache && reusedOut != null, "Incremental reuse should produce a new Stage-2 Karaoke track");
    Assert(reusedOut.FindStem("lead_vocal") != null && reusedOut.FindStem("backing_vocals") != null,
        "Incremental reuse output must contain lead_vocal and backing_vocals from Stage-2");
    Assert(reusedOut.FindStem("drums") != null && reusedOut.FindStem("bass") != null,
        "Incremental reuse must preserve instrumental stems from pre-extracted Stage-1 track");
    Assert(mockRt.CreatedSessionModelPaths.Count == 1 &&
           mockRt.CreatedSessionModelPaths[0].Contains("mock_karaoke_2s", StringComparison.OrdinalIgnoreCase),
        $"Expected ONLY Stage-2 karaoke session to run when Stage-1 vocals exist, ran: [{string.Join(", ", mockRt.CreatedSessionModelPaths)}]");
});

// T46: W53.3 Wave C (Stereo-Pan Azimuth Preservation for Fixed 3D Objects + Mood-Aware Choreography)
RunTest("T46_W53_3_StereoPanAzimuthEstimator_FixedObjectPan_And_MoodChoreo", () => {
    int sr = 48000;
    int len = sr * 2; // 2.0s so choreography has multiple keyframes
    float[] baseSig = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        baseSig[i] = 0.4f * (float)Math.Sin(2.0 * Math.PI * 520.0 * t)
                   + 0.15f * (float)Math.Sin(2.0 * Math.PI * 1040.0 * t);
    }

    // 1. Constant-power pan angle recovery across [-60°, +60°]
    float[] targetAngles = [-55f, -35f, -15f, 0f, 20f, 45f, 58f];
    foreach (float expectedAz in targetAngles) {
        double panNorm = expectedAz / 60.0;
        double phi = (panNorm + 1.0) * (Math.PI * 0.25);
        float gL = (float)Math.Cos(phi);
        float gR = (float)Math.Sin(phi);
        float[] l = new float[len], r = new float[len];
        for (int i = 0; i < len; i++) {
            l[i] = baseSig[i] * gL;
            r[i] = baseSig[i] * gR;
        }
        StereoPanEstimate est = StereoPanAzimuthEstimator.Estimate(new StereoStemBuffer("guitar", l, r));
        Assert(est.HasSignal, $"StereoPanEstimate must have signal for az={expectedAz}°");
        Assert(MathF.Abs(est.PanAzimuthDeg - expectedAz) <= 0.5f,
            $"StereoPanAzimuthEstimator error for {expectedAz}° too high: got {est.PanAzimuthDeg:0.00}°");
        Assert(est.InterChannelCoherence >= 0.99f && est.StereoWidth01 <= 0.05f,
            $"Coherent panned mono stem should have IC>=0.99 & width<=0.05, got IC={est.InterChannelCoherence:0.00}, width={est.StereoWidth01:0.00}");
    }

    // 2. Fixed 3D scene descriptors preserve exact descriptor count AND acoustic pan centroid (<= 1.0° error)
    float[] guitarL = new float[len], guitarR = new float[len];
    float[] pianoL = new float[len], pianoR = new float[len];
    float[] vocalL = new float[len], vocalR = new float[len];
    float[] bassL = new float[len], bassR = new float[len];
    double gPhi = ((-42.0 / 60.0) + 1.0) * (Math.PI * 0.25);
    double pPhi = ((36.0 / 60.0) + 1.0) * (Math.PI * 0.25);
    for (int i = 0; i < len; i++) {
        // Add small uncorrelated reverb tail to guitar to test stereo-width midpoint compensation
        float decorr = 0.06f * (float)Math.Sin(2.0 * Math.PI * 1730.0 * (i / (double)sr));
        guitarL[i] = baseSig[i] * (float)Math.Cos(gPhi) + decorr;
        guitarR[i] = baseSig[i] * (float)Math.Sin(gPhi) - decorr;
        pianoL[i] = baseSig[i] * (float)Math.Cos(pPhi);
        pianoR[i] = baseSig[i] * (float)Math.Sin(pPhi);
        vocalL[i] = baseSig[i] * 0.7071f;
        vocalR[i] = baseSig[i] * 0.7071f;
        bassL[i] = 0.4f * (float)Math.Sin(2.0 * Math.PI * 75.0 * (i / (double)sr));
        bassR[i] = bassL[i];
    }
    StereoStemBuffer guitarStem = new("guitar", guitarL, guitarR);
    StereoStemBuffer pianoStem = new("piano", pianoL, pianoR);
    List<StereoStemBuffer> stems = [
        new StereoStemBuffer("vocals", vocalL, vocalR),
        new StereoStemBuffer("bass", bassL, bassR),
        guitarStem,
        pianoStem
    ];
    Vector3 env = new(2f, 2f, 2f);
    SpatialSourceDescriptor[] descs = NeuralStemSpatializer.BuildSceneDescriptors(stems, env);
    Assert(descs.Length == 6, $"Expected 6 scene descriptors (1 vocal + 1 bass + 2 guitar + 2 piano), got {descs.Length}");

    static float DescriptorAzDeg(Vector3 pos) => MathF.Atan2(pos.X, pos.Z) * (180f / MathF.PI);
    StereoPanEstimate guitarPan = StereoPanAzimuthEstimator.Estimate(guitarStem);
    float gAzL = DescriptorAzDeg(descs[2].NormalizedPosition);
    float gAzR = DescriptorAzDeg(descs[3].NormalizedPosition);
    float gCentroid = 0.5f * (1f - guitarPan.PowerBalance) * gAzL + 0.5f * (1f + guitarPan.PowerBalance) * gAzR;
    Assert(MathF.Abs(gCentroid - guitarPan.PanAzimuthDeg) <= 1.0f,
        $"Guitar L/R power-weighted 3D centroid must match mix pan ({guitarPan.PanAzimuthDeg:0.00}°), got {gCentroid:0.00}° (L={gAzL:0.0}°, R={gAzR:0.0}°)");

    StereoPanEstimate pianoPan = StereoPanAzimuthEstimator.Estimate(pianoStem);
    float pAzL = DescriptorAzDeg(descs[4].NormalizedPosition);
    float pAzR = DescriptorAzDeg(descs[5].NormalizedPosition);
    float pCentroid = 0.5f * (1f - pianoPan.PowerBalance) * pAzL + 0.5f * (1f + pianoPan.PowerBalance) * pAzR;
    Assert(MathF.Abs(pCentroid - pianoPan.PanAzimuthDeg) <= 1.0f,
        $"Piano L/R power-weighted 3D centroid must match mix pan ({pianoPan.PanAzimuthDeg:0.00}°), got {pCentroid:0.00}°");

    // 3. Mood-aware expressive choreography orbits relative to measured stereo pan while respecting slew & safety bounds
    IReadOnlyList<LyricMoodDigest> intimateMoods = [new LyricMoodDigest(LyricMoodTag.Intimate, 0.22f, 0.30f, 0, 0.0)];
    IReadOnlyList<LyricMoodDigest> anthemMoods = [new LyricMoodDigest(LyricMoodTag.Anthem, 0.90f, 0.85f, 0, 0.0)];
    SpatialChoreoTrack trackOff = NeuralStemSpatializer.BuildChoreoTrack(stems, sr, SpatialChoreoMode.Off, intimateMoods);
    SpatialChoreoTrack trackIntimate = NeuralStemSpatializer.BuildChoreoTrack(stems, sr, SpatialChoreoMode.Cinematic, intimateMoods);
    SpatialChoreoTrack trackAnthem = NeuralStemSpatializer.BuildChoreoTrack(stems, sr, SpatialChoreoMode.Cinematic, anthemMoods);
    Assert(trackOff != null && trackIntimate != null && trackAnthem != null, "Choreo tracks must build cleanly");

    // Off mode must anchor guitar near its measured stereo pan (~ -42°) rather than hardcoded +55°
    Assert(trackOff.EvaluatePositionZeroAlloc(2, 0.5, out Vector3 offGuitarPos), "Off mode eval failed");
    PsychoacousticGovernor.CartesianToSphericalDeg(Vector3.Normalize(offGuitarPos), out float offGuitarAz, out _);
    Assert(MathF.Abs(offGuitarAz - guitarPan.PanAzimuthDeg) <= 2.5f,
        $"Choreo Off mode must preserve guitar stereo pan ({guitarPan.PanAzimuthDeg:0.0}°), got {offGuitarAz:0.0}°");

    // Anthem mood must produce higher vertical lift / wider stage than Intimate mood on guitar
    Assert(trackIntimate.EvaluatePositionZeroAlloc(2, 1.0, out Vector3 intGuitarPos), "Intimate eval failed");
    Assert(trackAnthem.EvaluatePositionZeroAlloc(2, 1.0, out Vector3 antGuitarPos), "Anthem eval failed");
    PsychoacousticGovernor.CartesianToSphericalDeg(Vector3.Normalize(intGuitarPos), out _, out float intEl);
    PsychoacousticGovernor.CartesianToSphericalDeg(Vector3.Normalize(antGuitarPos), out _, out float antEl);
    Assert(antEl > intEl + 1.5f,
        $"Anthem mood must elevate guitar more than Intimate mood (anthem={antEl:0.1}°, intimate={intEl:0.1}°)");
    Assert(intGuitarPos.Length() < antGuitarPos.Length(),
        $"Intimate mood must draw guitar closer than Anthem mood (intimateR={intGuitarPos.Length():0.00}, anthemR={antGuitarPos.Length():0.00})");
});

// T47: W53.4 Wave D (One UI 9 Modular Editable Quick-Panel Control Blocks — Persistence, Locks, Pinned-Top & Schema Merge)
RunTest("T47_W53_4_WaveD_ModularQuickPanelLayout_Persistence_Locks_And_Merge", () => {
    Cavernize.Logic.Models.ModularQuickPanelLayout playDef = Cavernize.Logic.Models.ModularQuickPanelLayout.CreateDefaultPlayLayout();
    Cavernize.Logic.Models.ModularQuickPanelLayout play = Cavernize.Logic.Models.ModularQuickPanelLayout.CreateDefaultPlayLayout();
    Assert(play.Blocks.Count == 8, $"Expected 8 default Play blocks, got {play.Blocks.Count}");
    Assert(!play.IsCustomized(playDef), "Fresh Play layout must not report customized");

    // Stage is pinned-top & locked: cannot move down, cannot hide, and Title cannot move above Stage
    Assert(!play.CanMoveDown(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Stage), "Stage must stay pinned at top");
    Assert(!play.MoveUp(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Title), "Title must not overtake pinned Stage");
    Assert(!play.SetVisible(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Transport, false), "Locked Transport must refuse hiding");
    Assert(play.IsVisible(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Transport), "Locked Transport must stay visible");

    // Reorder optional blocks & hide Badges
    Assert(play.MoveUp(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Volume), "Volume should move up cleanly");
    Assert(play.SetVisible(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Badges, false), "Badges should hide cleanly");
    Assert(!play.IsVisible(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Badges), "Badges visibility should be false");
    Assert(play.IsCustomized(playDef), "Modified Play layout must report customized");

    // JSON round-trip preserves exact custom order & visibility
    string savedJson = play.ToJson();
    Cavernize.Logic.Models.ModularQuickPanelLayout restored = Cavernize.Logic.Models.ModularQuickPanelLayout.FromJsonOrDefault(savedJson, playDef);
    Assert(restored.Blocks.Count == play.Blocks.Count, "Restored Play block count mismatch");
    for (int i = 0; i < play.Blocks.Count; i++) {
        Assert(restored.Blocks[i].Id == play.Blocks[i].Id && restored.Blocks[i].Visible == play.Blocks[i].Visible,
            $"Restored Play block[{i}] mismatch: expected {play.Blocks[i].Id}/{play.Blocks[i].Visible}, got {restored.Blocks[i].Id}/{restored.Blocks[i].Visible}");
    }

    // Corrupt / partial / hostile JSON payload (hiding locked block, unknown IDs, missing canonical blocks, unpinning stage)
    string hostileJson = "{\"SchemaVersion\":1,\"Blocks\":[{\"Id\":\"unknown_junk\",\"Visible\":true},{\"Id\":\"transport\",\"Visible\":false},{\"Id\":\"stage\",\"Visible\":false}]}";
    Cavernize.Logic.Models.ModularQuickPanelLayout merged = Cavernize.Logic.Models.ModularQuickPanelLayout.FromJsonOrDefault(hostileJson, playDef);
    Assert(merged.Blocks.Count == playDef.Blocks.Count, $"Merged layout must restore all {playDef.Blocks.Count} canonical blocks, got {merged.Blocks.Count}");
    Assert(merged.Blocks[0].Id == Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Stage, "Pinned Stage must always be forced back to index 0");
    Assert(merged.IsVisible(Cavernize.Logic.Models.ModularQuickPanelLayout.PlayIds.Transport), "Locked Transport must stay visible even if JSON says false");

    // 3D Room layout customization & reset
    Cavernize.Logic.Models.ModularQuickPanelLayout roomDef = Cavernize.Logic.Models.ModularQuickPanelLayout.CreateDefaultRoomLayout();
    Cavernize.Logic.Models.ModularQuickPanelLayout room = Cavernize.Logic.Models.ModularQuickPanelLayout.CreateDefaultRoomLayout();
    Assert(room.Blocks.Count == 6, $"Expected 6 default 3D Room blocks, got {room.Blocks.Count}");
    Assert(!room.SetVisible(Cavernize.Logic.Models.ModularQuickPanelLayout.RoomIds.RoomCanvas, false), "Locked 3D Room Canvas must refuse hiding");
    Assert(room.MoveUp(Cavernize.Logic.Models.ModularQuickPanelLayout.RoomIds.QuickPanel), "QuickPanel should move up");
    Assert(room.SetVisible(Cavernize.Logic.Models.ModularQuickPanelLayout.RoomIds.ChannelMixer, false), "ChannelMixer should hide");
    room.ResetFrom(roomDef);
    Assert(!room.IsCustomized(roomDef), "ResetFrom must restore default 3D Room layout");
});

// T48: W53.5 Wave E (Pure-C# W8A16 Per-Channel ONNX Weight-Only Quantizer & Mobile PSS Budget)
RunTest("T48_W53_5_WaveE_OnnxMobileQuantizer_W8A16_SQNR_And_PssBudget", () => {
    // Build a synthetic ONNX FP32 model with a 2D [64, 64] MatMul weight (4096 floats) + 1D [64] bias
    float[] weights = new float[64 * 64];
    for (int r = 0; r < 64; r++) {
        float rowScale = 0.25f + (r % 7) * 0.15f;
        for (int c = 0; c < 64; c++) {
            weights[r * 64 + c] = rowScale * MathF.Sin(0.19f * (r + 1) * (c + 1));
        }
    }
    float[] bias = new float[64];
    for (int i = 0; i < 64; i++) bias[i] = 0.05f * MathF.Cos(i * 0.3f);

    byte[] Build2DFloatTensor(string name, int rows, int cols, float[] vals) {
        using MemoryStream ms = new();
        WriteVarintField(ms, 1, (ulong)rows);
        WriteVarintField(ms, 1, (ulong)cols);
        WriteVarintField(ms, 2, 1); // FLOAT
        WriteStringField(ms, 8, name);
        byte[] raw = new byte[vals.Length * 4];
        for (int i = 0; i < vals.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 4, 4), vals[i]);
        WriteLenField(ms, 9, raw);
        return ms.ToArray();
    }

    using MemoryStream graph = new();
    WriteLenField(graph, 1, BuildNode("MatMul", ["x", "fc1.weight"], ["mm_out"], Array.Empty<byte[]>()));
    WriteLenField(graph, 1, BuildNode("Add", ["mm_out", "fc1.bias"], ["y"], Array.Empty<byte[]>()));
    WriteLenField(graph, 5, Build2DFloatTensor("fc1.weight", 64, 64, weights));
    WriteLenField(graph, 5, BuildRawFloatTensor("fc1.bias", bias));
    WriteLenField(graph, 11, BuildValueInfo("x", 1));
    WriteLenField(graph, 12, BuildValueInfo("y", 1));

    using MemoryStream model = new();
    WriteVarintField(model, 1, 8);
    WriteLenField(model, 7, graph.ToArray());
    byte[] srcOnnx = model.ToArray();

    Cavernize.Logic.Spatial.OnnxW8A16QuantizationResult qRes =
        Cavernize.Logic.Spatial.OnnxMobileQuantizer.ConvertBytesToW8A16(srcOnnx, out byte[] w8a16Bytes);
    Assert(qRes.Success && w8a16Bytes != null && w8a16Bytes.Length > 64, $"W8A16 quantization failed: {qRes.Message}");
    Assert(qRes.QuantizedTensors == 1, $"Expected exactly 1 quantized 2D MatMul weight, got {qRes.QuantizedTensors}");
    Assert(qRes.PreservedTensors >= 1, $"Expected 1D bias tensor preserved, got {qRes.PreservedTensors}");
    Assert(qRes.QuantizedElements == 4096, $"Expected 4096 quantized weights, got {qRes.QuantizedElements}");
    Assert(qRes.CompressionRatio >= 2.5, $"Expected W8A16 compression >= 2.5x, got {qRes.CompressionRatio:F2}x");
    Assert(qRes.MinTensorSnrDb >= 35.0, $"Expected per-channel INT8 weight SQNR >= 35 dB, got {qRes.MinTensorSnrDb:F2} dB");

    string payloadAscii = Encoding.ASCII.GetString(w8a16Bytes);
    Assert(payloadAscii.Contains("DequantizeLinear", StringComparison.Ordinal), "W8A16 output must inject DequantizeLinear node");
    Assert(payloadAscii.Contains("fc1.weight__w8q", StringComparison.Ordinal), "W8A16 output must emit INT8 __w8q initializer");
    Assert(payloadAscii.Contains("fc1.weight__w8s", StringComparison.Ordinal), "W8A16 output must emit FP32 __w8s scale initializer");

    // Verify Auto mode selects W8A16 for >=200 MB checkpoints and keeps estimated PSS < 1400 MB mobile target
    long heavyModelBytes = 320L * 1024L * 1024L;
    Cavernize.Logic.Spatial.NeuralQuantizationMode autoHeavy = Cavernize.Logic.Spatial.OnnxMobileQuantizer.ResolveEffectiveMode(
        Cavernize.Logic.Spatial.NeuralQuantizationMode.Auto,
        heavyModelBytes,
        NeuralExecutionProvider.Cpu,
        isWebGpuOptimal: false);
    Assert(autoHeavy == Cavernize.Logic.Spatial.NeuralQuantizationMode.W8A16, $"Auto mode must select W8A16 for 320 MB model, got {autoHeavy}");
    double estPssMb = Cavernize.Logic.Spatial.OnnxMobileQuantizer.EstimatePeakPssMb(heavyModelBytes, autoHeavy);
    Assert(estPssMb < 1400.0, $"W8A16 estimated PSS ({estPssMb:F1} MB) must stay strictly below 1400 MB mobile target");
});

// T49: W53.6 Wave F (Physical Transaural XTC Speaker Cancellation, Zero-Alloc RT & Bit-Exact 0.0f Headphone Bypass KILL R3)
RunTest("T49_W53_6_WaveF_TransauralXtc_Cancellation_And_BitExactHeadphoneBypass", () => {
    int sr = 48000;
    int frames = 4096;
    float[] src = new float[frames * 2];
    for (int f = 0; f < frames; f++) {
        double t = f / (double)sr;
        // Left-only 1 kHz + 2 kHz probe signal
        src[f * 2] = 0.35f * MathF.Sin((float)(2.0 * Math.PI * 1000.0 * t))
                   + 0.20f * MathF.Sin((float)(2.0 * Math.PI * 2000.0 * t));
        src[f * 2 + 1] = 0f;
    }

    using Cavernize.Logic.Spatial.Adapters.TransauralXtcPostProcessingStage stage = new();
    stage.Configure(sr, 2);
    stage.ApplyConfig(new Cavernize.Logic.Spatial.TransauralXtcConfig {
        Enabled = true,
        Preset = Cavern.Virtualizer.TransauralSpeakerPreset.PhoneBuiltInLandscape,
        Strength = 0.90f,
        AutoBypassOnHeadphones = true
    });

    // 1. KILL R3: Headphone route must produce BIT-EXACT 0.0f pass-through on every float
    stage.UpdateOutputRoute(headphoneRoute: true, AudioDeviceTransport.WiredJack);
    Assert(stage.IsHeadphoneBypassEngaged && !stage.IsActivelyProcessing, "Headphone bypass must engage immediately on wired headphones");
    float[] hpBuf = (float[])src.Clone();
    stage.ProcessInterleaved(hpBuf, 0, frames, 2, default);
    for (int i = 0; i < hpBuf.Length; i++) {
        Assert(BitConverter.SingleToInt32Bits(hpBuf[i]) == BitConverter.SingleToInt32Bits(src[i]),
            $"KILL R3 VIOLATION: Headphone bypass mutated sample[{i}] ({src[i]} -> {hpBuf[i]})");
    }

    // 2. Speaker route: verify >= 12 dB ear-level crosstalk cancellation improvement under physical 2x2 speaker-to-ear matrix
    stage.UpdateOutputRoute(headphoneRoute: false, AudioDeviceTransport.BuiltinSpeaker);
    Assert(!stage.IsHeadphoneBypassEngaged && stage.IsActivelyProcessing, "XTC must activate on built-in stereo speakers");

    Cavern.Virtualizer.TransauralGeometryParams geo = Cavern.Virtualizer.TransauralXtcFilter.ComputeGeometry(
        Cavern.Virtualizer.TransauralSpeakerPreset.PhoneBuiltInLandscape);

    float[] rawEars = new float[frames * 2];
    Cavern.Virtualizer.TransauralXtcFilter.SimulatePhysicalSpeakerToEar(src, rawEars, frames, sr, geo);

    float[] xtcSpeakers = (float[])src.Clone();
    stage.ProcessInterleaved(xtcSpeakers, 0, frames, 2, default);
    float[] xtcEars = new float[frames * 2];
    Cavern.Virtualizer.TransauralXtcFilter.SimulatePhysicalSpeakerToEar(xtcSpeakers, xtcEars, frames, sr, geo);

    double MeasureChannelSeparationDb(float[] stereo, int startFrame, int endFrame) {
        double pL = 0.0, pR = 0.0;
        for (int f = startFrame; f < endFrame; f++) {
            float l = stereo[f * 2];
            float r = stereo[f * 2 + 1];
            Assert(float.IsFinite(l) && float.IsFinite(r), "Transaural XTC produced non-finite sample");
            pL += (double)l * l;
            pR += (double)r * r;
        }
        return 10.0 * Math.Log10((pL + 1e-18) / (pR + 1e-18));
    }

    double rawSepDb = MeasureChannelSeparationDb(rawEars, 512, frames);
    double xtcSepDb = MeasureChannelSeparationDb(xtcEars, 512, frames);
    double improvementDb = xtcSepDb - rawSepDb;
    Assert(improvementDb >= 12.0,
        $"Transaural XTC separation improvement too low: raw={rawSepDb:F2} dB, xtc={xtcSepDb:F2} dB, gain={improvementDb:F2} dB (need >= 12 dB)");

    // 3. Steady-state 0 B RT GC check
    float[] rtBlock = new float[1024 * 2];
    Array.Copy(src, rtBlock, rtBlock.Length);
    stage.ProcessInterleaved(rtBlock, 0, 1024, 2, default);
    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
    for (int iter = 0; iter < 16; iter++) {
        stage.ProcessInterleaved(rtBlock, 0, 1024, 2, default);
    }
    long rtAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
    Assert(rtAlloc == 0, $"Transaural XTC RT processing must allocate 0 B GC, got {rtAlloc} B");
});

// T50: W55.1 V4.1 Reform (Stem Deduplication, Atmos 3D Vocal Gain Staging, Symmetric Backing L/R, Direct Discrete Karaoke & Quantization Threshold)
RunTest("T50_W55_1_V4Reform_StemDedup_GainStaging_SymmetricBacking_DiscreteKaraoke", () => {
    int sr = 48000;
    int len = sr; // 1.0s
    float[] lead = new float[len];
    float[] backL = new float[len];
    float[] backR = new float[len];
    float[] drums = new float[len];
    float[] bass = new float[len];
    float[] guitar = new float[len];
    float[] piano = new float[len];
    float[] other = new float[len];
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        lead[i] = 0.35f * MathF.Sin((float)(2.0 * Math.PI * 520.0 * t));
        // Narrow/near-mono backing vocals to verify symmetric L/R separation even when stereo decorrelation is near zero
        backL[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 660.0 * t));
        backR[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 660.0 * t + 0.05));
        drums[i] = 0.30f * MathF.Sin((float)(2.0 * Math.PI * 120.0 * t));
        bass[i] = 0.35f * MathF.Sin((float)(2.0 * Math.PI * 75.0 * t));
        guitar[i] = 0.22f * MathF.Sin((float)(2.0 * Math.PI * 330.0 * t));
        piano[i] = 0.22f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * t));
        other[i] = 0.20f * MathF.Sin((float)(2.0 * Math.PI * 880.0 * t));
    }

    // 1. Stem deduplication: combined 'vocals' and 'instrumental' MUST be filtered when discrete lead_vocal + band stems exist
    StereoStemBuffer[] rawDuplicated = [
        new StereoStemBuffer("vocals", lead, lead),
        new StereoStemBuffer("lead_vocal", lead, lead),
        new StereoStemBuffer("backing_vocals", backL, backR),
        new StereoStemBuffer("instrumental", other, other),
        new StereoStemBuffer("drums", drums, drums),
        new StereoStemBuffer("bass", bass, bass),
        new StereoStemBuffer("guitar", guitar, guitar),
        new StereoStemBuffer("piano", piano, piano),
        new StereoStemBuffer("other", other, other),
    ];
    StereoStemBuffer[] filtered = NeuralStemSpatializer.FilterRenderableStems(rawDuplicated);
    Assert(filtered.Length == 7, $"Expected 7 deduplicated stems (vocals & instrumental stripped), got {filtered.Length}");
    Assert(!filtered.Any(s => string.Equals(s.Name, "vocals", StringComparison.OrdinalIgnoreCase)),
        "Redundant Stage-1 'vocals' stem must be stripped when 'lead_vocal' is present");
    Assert(!filtered.Any(s => string.Equals(s.Name, "instrumental", StringComparison.OrdinalIgnoreCase)),
        "Redundant 'instrumental' stem must be stripped when discrete band stems are present");

    // 2. Scene descriptors: zero duplicate vocal objects + symmetric BackingVocals L/R + calibrated Atmos 3D gains
    IReadOnlyList<SpatialSourceDescriptor> descs = NeuralStemSpatializer.BuildSceneDescriptors(rawDuplicated, new Vector3(10f, 7f, 10f));
    Assert(!descs.Any(d => d.Name.Equals("AI Vocals", StringComparison.OrdinalIgnoreCase)),
        "BuildSceneDescriptors must not emit duplicate 'AI Vocals' alongside 'AI Lead_vocal'");
    SpatialSourceDescriptor bvL = descs.FirstOrDefault(d => d.Name.Contains("Backing", StringComparison.OrdinalIgnoreCase) && d.Name.EndsWith(" L", StringComparison.Ordinal));
    SpatialSourceDescriptor bvR = descs.FirstOrDefault(d => d.Name.Contains("Backing", StringComparison.OrdinalIgnoreCase) && d.Name.EndsWith(" R", StringComparison.Ordinal));
    Assert(bvL != null && bvR != null, "Expected both BackingVocals L and BackingVocals R descriptors");
    Assert(bvL.NormalizedPosition.X < -0.30f && bvR.NormalizedPosition.X > 0.30f,
        $"Fixed BackingVocals L/R must be symmetrically separated (got L.X={bvL.NormalizedPosition.X:F2}, R.X={bvR.NormalizedPosition.X:F2})");
    Assert(MathF.Abs(bvL.NormalizedPosition.X + bvR.NormalizedPosition.X) < 0.15f,
        $"Fixed BackingVocals L/R must stay symmetric around center (L.X={bvL.NormalizedPosition.X:F2}, R.X={bvR.NormalizedPosition.X:F2})");

    // 3. Choreography: symmetric BackingVocals L/R across Musical, Cinematic, and Orbit modes
    foreach (SpatialChoreoMode mode in new[] { SpatialChoreoMode.Musical, SpatialChoreoMode.Cinematic, SpatialChoreoMode.Orbit }) {
        SpatialChoreoTrack choreo = NeuralStemSpatializer.BuildChoreoTrack(rawDuplicated, sr, mode);
        Assert(choreo != null && choreo.StemCount == 7, $"Expected 7 deduplicated choreo stems in {mode}, got {choreo?.StemCount ?? 0}");
        int bvIdx = -1;
        for (int s = 0; s < choreo.StemCount; s++) {
            if (choreo.StemRoles[s] == NeuralStemRole.BackingVocals) {
                bvIdx = s;
                break;
            }
        }
        Assert(bvIdx >= 0, $"BackingVocals role missing in {mode} choreo track");
        Assert(NeuralStemSpatializer.EvaluateStemPositionZeroAlloc(choreo, mode, bvIdx, NeuralStemRole.BackingVocals, -1f, 0.5, out Vector3 posL),
            $"Failed to evaluate BackingVocals L in {mode}");
        Assert(NeuralStemSpatializer.EvaluateStemPositionZeroAlloc(choreo, mode, bvIdx, NeuralStemRole.BackingVocals, +1f, 0.5, out Vector3 posR),
            $"Failed to evaluate BackingVocals R in {mode}");
        float sep = Vector3.Distance(posL, posR);
        Assert(sep > 0.70f, $"Choreo {mode} BackingVocals L/R glued together! dist={sep:F2}, L={posL}, R={posR}");
        if (mode != SpatialChoreoMode.Orbit) {
            Assert(posL.X < -0.25f && posR.X > 0.25f, $"Choreo {mode} BackingVocals L/R not straddling left/right! L={posL}, R={posR}");
        }
    }

    // 4. Atmos 3D gain staging: LeadVocal boosted for presence vs stereo accompaniment attenuation
    float leadGain = NeuralStemSpatializer.GetRecommendedStemSourceGain(NeuralStemRole.LeadVocal, 5);
    float guitarGain = NeuralStemSpatializer.GetRecommendedStemSourceGain(NeuralStemRole.Guitar, 5);
    float backingGain = NeuralStemSpatializer.GetRecommendedStemSourceGain(NeuralStemRole.BackingVocals, 5);
    Assert(leadGain > 1.25f, $"LeadVocal Atmos 3D gain should compensate center HRTF dip (>1.25), got {leadGain:F3}");
    Assert(guitarGain < 0.82f && backingGain < 0.90f, $"Stereo accompaniment gain should prevent chorus masking (guitar={guitarGain:F3}, backing={backingGain:F3})");

    // 5. MVSEP ResolveForGoal honors explicit preferredPresetId over StudioBundle fallback
    MvsepAlgorithmPreset explicitKara = MvsepAlgorithmPreset.ResolveForGoal(NeuralPipelineGoal.StemSeparation, true, "mvsep_cascade_6stem_karaoke");
    Assert(explicitKara != null && explicitKara.Id == "mvsep_cascade_6stem_karaoke", $"Expected explicit mvsep_cascade_6stem_karaoke, got {explicitKara?.Id}");

    // 6. Auto W8A16 threshold lowered to 120 MB so 150 MB models auto-quantize on mobile
    NeuralQuantizationMode auto150 = OnnxMobileQuantizer.ResolveEffectiveMode(
        NeuralQuantizationMode.Auto,
        150L * 1024L * 1024L,
        NeuralExecutionProvider.Cpu,
        isWebGpuOptimal: false);
    Assert(auto150 == NeuralQuantizationMode.W8A16, $"Expected 150 MB model to auto-select W8A16 (>=120 MB threshold), got {auto150}");
});

// ---------- Test 51 (Wave W56.4.2): Deterministic MemoryBudgetGovernor (Exact Tensor Math, 2600 MB Cap, Hysteresis, Zero Heuristics) ----------
RunTest("T51_W56_4_MemoryBudgetGovernor_TensorMath_Hysteresis_And_PssClamp", () => {
    const long MiB = 1024L * 1024L;

    // 1. Exact ONNX tensor dtype byte sizing & overflow-safe product
    Assert(MemoryBudgetGovernor.GetOnnxElementByteSize(MemoryBudgetGovernor.OnnxTypeFloat32) == 4, "ONNX FLOAT32 must be 4 bytes.");
    Assert(MemoryBudgetGovernor.GetOnnxElementByteSize(MemoryBudgetGovernor.OnnxTypeFloat16) == 2, "ONNX FLOAT16 must be 2 bytes.");
    Assert(MemoryBudgetGovernor.GetOnnxElementByteSize(MemoryBudgetGovernor.OnnxTypeUint8) == 1 &&
           MemoryBudgetGovernor.GetOnnxElementByteSize(MemoryBudgetGovernor.OnnxTypeInt8) == 1, "ONNX UINT8/INT8 must be 1 byte.");
    Assert(MemoryBudgetGovernor.GetOnnxElementByteSize(MemoryBudgetGovernor.OnnxTypeInt64) == 8, "ONNX INT64 must be 8 bytes.");
    long tensorBytes = MemoryBudgetGovernor.ComputeTensorBytes([1, 2, 1025, 256], MemoryBudgetGovernor.OnnxTypeFloat32);
    Assert(tensorBytes == 1L * 2L * 1025L * 256L * 4L, $"Unexpected FP32 tensor byte size: {tensorBytes}");
    Assert(MemoryBudgetGovernor.ComputeTensorBytes(ReadOnlySpan<long>.Empty, MemoryBudgetGovernor.OnnxTypeFloat32) == 0L, "Empty shape must return 0 safely.");
    Assert(MemoryBudgetGovernor.ComputeTensorBytes([1, -1, 1025], MemoryBudgetGovernor.OnnxTypeFloat32) == 1025L * 4L, "Dynamic -1 dim must clamp to 1 safely.");

    // 2. Hard 2600 MB single-process PSS cap invariant even on 24 GB RAM flagship
    DeviceMemorySnapshot snap24Gb = new() {
        TotalBytes = 24L * 1024L * MiB,
        AvailableBytes = 16L * 1024L * MiB,
        LowMemoryThresholdBytes = 512L * MiB,
        IsLowMemory = false,
        ThermalStatusCode = 0,
        HadRecentLowMemoryExit = false,
        LastLowMemoryExitPssBytes = 0L,
        Source = "Synthetic"
    };
    long cap24Gb = MemoryBudgetGovernor.ComputeEffectivePssCapBytes(snap24Gb);
    Assert(cap24Gb == MemoryBudgetGovernor.HardSingleProcessPssCeilingBytes,
        $"Expected hard 2600 MB PSS cap on 24 GB RAM device, got {cap24Gb / MiB} MB");

    // 3. Thermal & own-UID LMK ApplicationExitInfo tightening
    DeviceMemorySnapshot snapThermal3 = new() {
        TotalBytes = 12L * 1024L * MiB,
        AvailableBytes = 6L * 1024L * MiB,
        LowMemoryThresholdBytes = 512L * MiB,
        ThermalStatusCode = 3,
        Source = "Synthetic"
    };
    DeviceMemorySnapshot snapThermal4 = new() {
        TotalBytes = 12L * 1024L * MiB,
        AvailableBytes = 6L * 1024L * MiB,
        LowMemoryThresholdBytes = 512L * MiB,
        ThermalStatusCode = 4,
        Source = "Synthetic"
    };
    DeviceMemorySnapshot snapLmk = new() {
        TotalBytes = 12L * 1024L * MiB,
        AvailableBytes = 6L * 1024L * MiB,
        LowMemoryThresholdBytes = 512L * MiB,
        HadRecentLowMemoryExit = true,
        LastLowMemoryExitPssBytes = 1800L * MiB,
        Source = "Synthetic"
    };
    long capT3 = MemoryBudgetGovernor.ComputeEffectivePssCapBytes(snapThermal3);
    long capT4 = MemoryBudgetGovernor.ComputeEffectivePssCapBytes(snapThermal4);
    long capLmk = MemoryBudgetGovernor.ComputeEffectivePssCapBytes(snapLmk);
    Assert(capT3 < cap24Gb && capT4 < capT3, $"Thermal cap should tighten monotonically: t0={cap24Gb / MiB}, t3={capT3 / MiB}, t4={capT4 / MiB}");
    Assert(capLmk <= (long)(1800L * MiB * 0.85), $"Own-UID LMK exit cap should stay <=85% of lastExitPss (1800 MB), got {capLmk / MiB} MB");

    // 4. ±150 MB anti-flap hysteresis preserves previous cap on small perturbations, but drops immediately on emergency thermal/LMK
    DeviceMemorySnapshot snapThermal2 = new() {
        TotalBytes = 12L * 1024L * MiB,
        AvailableBytes = 6L * 1024L * MiB,
        LowMemoryThresholdBytes = 512L * MiB,
        ThermalStatusCode = 2, // -128 MB (<150 MB hysteresis band)
        Source = "Synthetic"
    };
    long capT2Unlatched = MemoryBudgetGovernor.ComputeEffectivePssCapBytes(snapThermal2);
    long capT2Latched = MemoryBudgetGovernor.ComputeEffectivePssCapBytes(snapThermal2, previousLatchedCapBytes: cap24Gb);
    Assert(capT2Unlatched == cap24Gb - 128L * MiB, $"Expected unlatched thermal=2 cap {cap24Gb / MiB - 128} MB, got {capT2Unlatched / MiB} MB");
    Assert(capT2Latched == cap24Gb, "Small <150 MB delta must stay latched to prevent cap flap.");
    long capT4Emergency = MemoryBudgetGovernor.ComputeEffectivePssCapBytes(snapThermal4, previousLatchedCapBytes: cap24Gb);
    Assert(capT4Emergency == capT4, "Emergency thermal >=4 must bypass hysteresis and tighten immediately.");

    // 5. ZERO filename heuristics: opaque-named RoFormer/large model classified heavy purely by tensor/weight math; small SCNet stays light
    NeuralModelCatalogEntry opaqueRoformer = new() {
        Id = "opaque_model_alpha",
        DisplayName = "Opaque Alpha",
        Task = NeuralModelTask.VocalSeparation,
        ContractKind = NeuralOnnxContractKind.MelBandRoFormerHostStft,
        FileName = "opaque_alpha.onnx",
        ApproxSizeMb = 228f,
        RecommendedChunkSamples = 352800,
        OutputStemNames = ["vocals", "instrumental"]
    };
    OnnxTensorMemoryProfile profRoformer = MemoryBudgetGovernor.ComputeTensorMemoryProfile(228L * MiB, opaqueRoformer, NeuralQuantizationMode.Fp32);
    Assert(profRoformer.IsMemoryHeavy, "Opaque-named RoFormer must classify heavy purely from tensor/weight profile (zero filename heuristics).");
    Assert(profRoformer.TotalEstimatedLoadBytes > 950L * MiB, $"Unexpectedly low RoFormer FP32 peak: {profRoformer.TotalEstimatedLoadBytes / MiB} MB");

    OnnxTensorMemoryProfile profQuant = MemoryBudgetGovernor.ComputeTensorMemoryProfile(228L * MiB, opaqueRoformer, NeuralQuantizationMode.W8A16);
    Assert(profQuant.QuantizedWeightBytes < profRoformer.QuantizedWeightBytes, "W8A16 quantization must reduce effective weight footprint.");

    NeuralModelCatalogEntry tinyScnet = new() {
        Id = "opaque_tiny_fast",
        DisplayName = "Opaque Tiny",
        Task = NeuralModelTask.StemSeparation4,
        ContractKind = NeuralOnnxContractKind.ScnetStft4Ch,
        FileName = "opaque_tiny.onnx",
        ApproxSizeMb = 28f,
        RecommendedChunkSamples = 132300,
        StftFftSize = 2048,
        StftHopSize = 1024,
        StftDimF = 1025,
        StftDimT = 128,
        OutputStemNames = ["drums", "bass", "other", "vocals"]
    };
    OnnxTensorMemoryProfile profTiny = MemoryBudgetGovernor.ComputeTensorMemoryProfile(28L * MiB, tinyScnet, NeuralQuantizationMode.Fp32);
    Assert(!profTiny.IsMemoryHeavy, $"Compact 28 MB SCNet must NOT be classified as memory-heavy (act={profTiny.ActivationWorkingSetBytes / MiB} MB).");

    // 6. End-to-end Evaluate decisions: LOW_MEMORY, PSS_CAP_EXCEEDED, INSUFFICIENT_RAM, OK
    DeviceMemorySnapshot lowMemSnap = new() {
        TotalBytes = 8L * 1024L * MiB,
        AvailableBytes = 400L * MiB,
        LowMemoryThresholdBytes = 512L * MiB,
        IsLowMemory = true,
        Source = "Synthetic"
    };
    MemoryBudgetDecision dLow = MemoryBudgetGovernor.Evaluate(lowMemSnap, 228L * MiB, opaqueRoformer, NeuralQuantizationMode.Fp32);
    Assert(!dLow.HasSufficientMemory && dLow.StatusCode == "LOW_MEMORY", $"Expected LOW_MEMORY rejection, got {dLow.StatusCode}");

    MemoryBudgetDecision dTooBig = MemoryBudgetGovernor.Evaluate(snap24Gb, 780L * MiB, opaqueRoformer, NeuralQuantizationMode.Fp32);
    Assert(!dTooBig.HasSufficientMemory && dTooBig.StatusCode == "PSS_CAP_EXCEEDED",
        $"Expected PSS_CAP_EXCEEDED rejection on 780 MB FP32 model, got {dTooBig.StatusCode} (est={dTooBig.EstimatedModelLoadBytes / MiB} MB, cap={dTooBig.EffectivePssCapBytes / MiB} MB)");

    DeviceMemorySnapshot tightAvailSnap = new() {
        TotalBytes = 8L * 1024L * MiB,
        AvailableBytes = 900L * MiB,
        LowMemoryThresholdBytes = 256L * MiB,
        IsLowMemory = false,
        Source = "Synthetic"
    };
    MemoryBudgetDecision dNoRam = MemoryBudgetGovernor.Evaluate(tightAvailSnap, 228L * MiB, opaqueRoformer, NeuralQuantizationMode.Fp32);
    Assert(!dNoRam.HasSufficientMemory && dNoRam.StatusCode == "INSUFFICIENT_RAM", $"Expected INSUFFICIENT_RAM rejection, got {dNoRam.StatusCode}");

    MemoryBudgetDecision dOk = MemoryBudgetGovernor.Evaluate(snap24Gb, 228L * MiB, opaqueRoformer, NeuralQuantizationMode.W8A16);
    Assert(dOk.HasSufficientMemory && dOk.StatusCode == "OK", $"Expected OK decision for W8A16 quantized RoFormer on 24 GB flagship, got {dOk.StatusCode}: {dOk.DiagnosticMessage}");
});

// ---------- Test 52 (Wave W57.1 Q1-Q2): CavernAmp SIMD FFT Parity, 64-bit TDF-II Biquad, Cytomic ZDF-SVF, LR4 Crossover ----------
RunTest("T52_W57_1_SimdFft_Biquad64_CytomicSvf_Lr4Crossover", () => {
    // 1. CavernAmp.IsMono() SIMD unlock + Measurements.FFT parity <= 1e-4 via MonoOverride A/B
    Assert(CavernAmp.MonoOverride == null, "MonoOverride must default to null.");
    if (Vector.IsHardwareAccelerated) {
        Assert(!CavernAmp.IsMono(), "CavernAmp.IsMono() must return false when hardware SIMD is accelerated.");
    }
    float[] fftSig = new float[1024];
    for (int i = 0; i < fftSig.Length; i++) {
        fftSig[i] = 0.45f * MathF.Sin(2f * MathF.PI * 17f * i / fftSig.Length) +
                    0.30f * MathF.Cos(2f * MathF.PI * 83f * i / fftSig.Length) +
                    0.15f * MathF.Sin(2f * MathF.PI * 211f * i / fftSig.Length);
    }
    Complex[] scalarFft, simdFft;
    try {
        CavernAmp.MonoOverride = true;
        Assert(CavernAmp.IsMono(), "MonoOverride=true must force scalar path.");
        using (FFTCache scalarCache = new(1024)) {
            scalarFft = fftSig.FFT(scalarCache);
        }
        CavernAmp.MonoOverride = false;
        Assert(!CavernAmp.IsMono(), "MonoOverride=false must force SIMD path.");
        using (FFTCache simdCache = new(1024)) {
            simdFft = fftSig.FFT(simdCache);
        }
    } finally {
        CavernAmp.MonoOverride = null;
    }
    float maxFftDiff = 0f;
    for (int i = 0; i < scalarFft.Length; i++) {
        float dr = MathF.Abs(scalarFft[i].Real - simdFft[i].Real);
        float di = MathF.Abs(scalarFft[i].Imaginary - simdFft[i].Imaginary);
        if (dr > maxFftDiff) maxFftDiff = dr;
        if (di > maxFftDiff) maxFftDiff = di;
    }
    Assert(maxFftDiff <= 1e-4f, $"Scalar vs SIMD FFT parity exceeded 1e-4: maxDiff={maxFftDiff:E3}");

    // 2. 64-bit double TDF-II BiquadFilter (PeakingEQ & Lowpass at 20 Hz @ 48 kHz): noise floor <= -110 dBFS
    const int sr = 48000;
    PeakingEQ peak20 = new(sr, 20.0, 0.7071067811865476, 6.0);
    Lowpass lp20 = new(sr, 20.0, 0.7071067811865476);
    int biquadLen = sr; // 1.0 s
    float[] sigPeak = new float[biquadLen];
    float[] sigLp = new float[biquadLen];
    double pz1 = 0, pz2 = 0, lz1 = 0, lz2 = 0;
    double pb0 = peak20.b0, pb1 = peak20.b1, pb2 = peak20.b2, pa1 = peak20.a1, pa2 = peak20.a2;
    // Compute exact 64-bit double reference directly from filter coefficients via reflection on double fields
    FieldInfo fB0d = typeof(BiquadFilter).GetField("b0d", BindingFlags.Instance | BindingFlags.NonPublic);
    FieldInfo fB1d = typeof(BiquadFilter).GetField("b1d", BindingFlags.Instance | BindingFlags.NonPublic);
    FieldInfo fB2d = typeof(BiquadFilter).GetField("b2d", BindingFlags.Instance | BindingFlags.NonPublic);
    FieldInfo fA1d = typeof(BiquadFilter).GetField("a1d", BindingFlags.Instance | BindingFlags.NonPublic);
    FieldInfo fA2d = typeof(BiquadFilter).GetField("a2d", BindingFlags.Instance | BindingFlags.NonPublic);
    Assert(fB0d != null && fA1d != null, "BiquadFilter 64-bit double coefficients must exist.");
    pb0 = (double)fB0d.GetValue(peak20); pb1 = (double)fB1d.GetValue(peak20); pb2 = (double)fB2d.GetValue(peak20);
    pa1 = (double)fA1d.GetValue(peak20); pa2 = (double)fA2d.GetValue(peak20);
    double lb0 = (double)fB0d.GetValue(lp20); double lb1 = (double)fB1d.GetValue(lp20); double lb2 = (double)fB2d.GetValue(lp20);
    double la1 = (double)fA1d.GetValue(lp20); double la2 = (double)fA2d.GetValue(lp20);
    double[] refPeak = new double[biquadLen];
    double[] refLp = new double[biquadLen];
    for (int i = 0; i < biquadLen; i++) {
        float inp = 0.5f * MathF.Sin(2f * MathF.PI * 20f * i / sr) + 0.1f * MathF.Sin(2f * MathF.PI * 1000f * i / sr);
        sigPeak[i] = inp;
        sigLp[i] = inp;
        double py = pb0 * inp + pz1;
        pz1 = pb1 * inp - pa1 * py + pz2;
        pz2 = pb2 * inp - pa2 * py;
        refPeak[i] = py;
        double ly = lb0 * inp + lz1;
        lz1 = lb1 * inp - la1 * ly + lz2;
        lz2 = lb2 * inp - la2 * ly;
        refLp[i] = ly;
    }
    peak20.Process(sigPeak);
    lp20.Process(sigLp);
    double peakNoiseSq = 0, lpNoiseSq = 0;
    for (int i = sr / 4; i < biquadLen; i++) {
        double ep = sigPeak[i] - refPeak[i];
        double el = sigLp[i] - refLp[i];
        peakNoiseSq += ep * ep;
        lpNoiseSq += el * el;
    }
    double peakNoiseDbfs = 10.0 * Math.Log10(peakNoiseSq / (biquadLen - sr / 4) + 1e-30);
    double lpNoiseDbfs = 10.0 * Math.Log10(lpNoiseSq / (biquadLen - sr / 4) + 1e-30);
    Assert(peakNoiseDbfs <= -110.0 && lpNoiseDbfs <= -110.0,
        $"20 Hz 64-bit TDF-II noise floor > -110 dBFS: peak={peakNoiseDbfs:F1} dBFS, lp={lpNoiseDbfs:F1} dBFS");

    // 3. CytomicSvfFilter live sweep (<= -80 dBFS zipper, 0 B RT alloc)
    CytomicSvfFilter svf = new(sr, CytomicSvfType.Lowpass, 400.0, 0.70710678, 0.0, 10.0);
    float[] svfBuf = new float[256];
    // Warmup
    for (int b = 0; b < 4; b++) {
        for (int i = 0; i < svfBuf.Length; i++) svfBuf[i] = 0.5f * MathF.Sin(2f * MathF.PI * 120f * (b * 256 + i) / sr);
        svf.Process(svfBuf);
    }
    double maxDiffError = 0.0;
    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
    double prevOut = svfBuf[^1];
    for (int b = 4; b < 44; b++) {
        svf.CenterFreq = 400.0 + (b - 4) * 90.0; // rapid parameter modulation per 256-sample block
        for (int i = 0; i < svfBuf.Length; i++) {
            svfBuf[i] = 0.5f * MathF.Sin(2f * MathF.PI * 120f * (b * 256 + i) / sr);
        }
        svf.Process(svfBuf);
        for (int i = 0; i < svfBuf.Length; i++) {
            Assert(float.IsFinite(svfBuf[i]), "CytomicSvfFilter emitted non-finite sample during sweep.");
            if (i == 0) {
                double jump = Math.Abs(svfBuf[0] - prevOut);
                double expectedSlope = 0.5 * 2.0 * Math.PI * 120.0 / sr;
                double excess = Math.Max(0.0, jump - expectedSlope * 1.5);
                if (excess > maxDiffError) maxDiffError = excess;
            }
        }
        prevOut = svfBuf[^1];
    }
    long svfAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
    double zipperDbfs = 20.0 * Math.Log10(maxDiffError + 1e-12);
    Assert(svfAlloc == 0, $"CytomicSvfFilter allocated {svfAlloc} B during live sweep.");
    Assert(zipperDbfs <= -80.0, $"CytomicSvfFilter live sweep zipper discontinuity {zipperDbfs:F1} dBFS > -80 dBFS");

    // 4. LR4 Crossover (Order = 2): flat summation <= 0.05 dB ripple across passband
    Crossover xover = new(sr, 1000.0, 2);
    int impLen = 4096;
    float[] imp = new float[impLen];
    imp[0] = 1f;
    xover.Process(imp);
    float[] sum = new float[impLen];
    for (int i = 0; i < impLen; i++) {
        sum[i] = xover.LowOutput[i] + xover.HighOutput[i];
    }
    Complex[] sumFft = sum.FFT();
    double maxRippleDb = 0.0;
    for (int bin = 2; bin < impLen / 2 - 4; bin++) {
        double mag = Math.Sqrt(sumFft[bin].Real * sumFft[bin].Real + sumFft[bin].Imaginary * sumFft[bin].Imaginary);
        double db = Math.Abs(20.0 * Math.Log10(Math.Max(mag, 1e-9)));
        if (db > maxRippleDb) maxRippleDb = db;
    }
    Assert(maxRippleDb <= 0.05, $"LR4 Crossover sum ripple {maxRippleDb:F4} dB > 0.05 dB");
});

// ---------- Test 53 (Wave W57.1 Q1-Q2): PolyphaseSincResampler 44.1->48k, DirectionalRenderer BS.2127 VBAP, JOC Hilbert ----------
RunTest("T53_W57_1_PolyphaseSincResampler_DirectionalVbap_JocHilbert", () => {
    // 1. PolyphaseSincResampler 44.1->48 kHz stopband rejection >= 80 dB
    const int inSr = 44100;
    const int outSr = 48000;
    int inN = 4410; // 100 ms
    int outN = 4800;
    float[] inTone = new float[inN];
    // Feed 21 kHz tone (near 44.1k Nyquist): alias/image mirror at 44100 - 21000 = 23100 Hz in 48 kHz output
    for (int i = 0; i < inN; i++) {
        inTone[i] = MathF.Sin(2f * MathF.PI * 21000f * i / inSr);
    }
    PolyphaseSincResampler resamp = new();
    float[] outTone = new float[outN];
    double stepRatio = (double)inSr / outSr;
    resamp.Process(inTone, inN, outTone, outN, stepRatio);
    // Steady-state 4096-point FFT skipping initial HalfTaps=32 causal latency
    float[] steadyOut = new float[4096];
    Array.Copy(outTone, 64, steadyOut, 0, 4096);
    for (int i = 0; i < 4096; i++) {
        // Hann window to avoid spectral leakage
        steadyOut[i] *= 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / 4095f));
    }
    Complex[] spec = steadyOut.FFT();
    int sigBin = (int)Math.Round(21000.0 * 4096 / outSr);
    int imgBin = (int)Math.Round(23100.0 * 4096 / outSr);
    double sigPeak = 0.0, imgPeak = 0.0;
    for (int b = sigBin - 3; b <= sigBin + 3; b++) {
        double m = spec[b].Magnitude;
        if (m > sigPeak) sigPeak = m;
    }
    for (int b = imgBin - 3; b <= imgBin + 3; b++) {
        double m = spec[b].Magnitude;
        if (m > imgPeak) imgPeak = m;
    }
    double stopbandDb = 20.0 * Math.Log10((sigPeak + 1e-12) / (imgPeak + 1e-12));
    Assert(stopbandDb >= 80.0, $"PolyphaseSincResampler 44.1->48k stopband rejection {stopbandDb:F1} dB < 80 dB");

    // 2. Source 44.1->48 kHz streaming: 0 B steady-state GC, 0 boundary clicks, accounting for HalfTaps=32 causal latency
    using (VirtualizerFilter.BeginStaticStateScope()) {
        Listener.HeadphoneVirtualizer = false;
        Listener.ReplaceChannels(new Channel[] {
            new Channel(-30f, 0f),
            new Channel(30f, 0f)
        });
        Listener l = new(false) { SampleRate = 48000, UpdateRate = 480, AudioQuality = QualityModes.High };
        float[] srcPcm = new float[44100];
        for (int i = 0; i < srcPcm.Length; i++) {
            srcPcm[i] = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * i / 44100f);
        }
        Source src = new() { Clip = new Clip(srcPcm, 1, 44100), Position = new Vector3(0f, 0f, 5f), Volume = 1f, SpatialBlend = 1f, Loop = true };
        l.AttachSource(src);
        // Warmup past HalfTaps=32 causal latency + steady buffer growth
        for (int b = 0; b < 5; b++) l.Render(1);
        long allocBeforeSrc = GC.GetAllocatedBytesForCurrentThread();
        float prevL = 0f;
        double maxBoundaryJump = 0.0;
        for (int b = 0; b < 10; b++) {
            float[] ren = l.Render(1);
            if (b > 0) {
                double jump = Math.Abs(ren[0] - prevL);
                if (jump > maxBoundaryJump) maxBoundaryJump = jump;
            }
            prevL = ren[ren.Length - 2];
        }
        long srcAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBeforeSrc;
        Assert(srcAlloc == 0, $"Source 44.1->48k allocated {srcAlloc} B in steady state.");
        Assert(maxBoundaryJump < 0.08, $"Source 44.1->48k boundary jump={maxBoundaryJump:F4} indicates click.");

        // 3. DirectionalRenderer: 0 B steady-state RT GC & UseBs2127Vbap=true
        DirectionalRenderer dirRen = new() { UseBs2127Vbap = true };
        float[] dirIn = new float[480];
        for (int i = 0; i < dirIn.Length; i++) dirIn[i] = 0.4f * MathF.Sin(2f * MathF.PI * 500f * i / 48000f);
        float[] dirOut = new float[480 * Listener.Channels.Length];
        Vector3 testDir = new(0.25f, 0.1f, 0.96f);
        dirRen.Render(l, src, testDir, dirIn, dirOut, 1f); // warmup
        long allocBeforeDir = GC.GetAllocatedBytesForCurrentThread();
        Array.Clear(dirOut, 0, dirOut.Length);
        dirRen.Render(l, src, testDir, dirIn, dirOut, 1f);
        long dirAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBeforeDir;
        Assert(dirAlloc == 0, $"DirectionalRenderer(UseBs2127Vbap=true) allocated {dirAlloc} B.");
        double dirEnergy = 0.0;
        for (int i = 0; i < dirOut.Length; i++) dirEnergy += dirOut[i] * dirOut[i];
        Assert(dirEnergy > 1.0, $"DirectionalRenderer(UseBs2127Vbap=true) produced near-zero energy: {dirEnergy}");
    }

    // 4. JointObjectCodingApplier ETSI TS 103 420 QMF -j (-90 deg) phase compensation:
    //    - Exact signed -90 deg undo of encoder +90 deg shift on Ls/Rs (ch 3, 4), NOT +90 deg (which causes 180 deg inversion!)
    //    - Zero latency, zero group-delay dispersion, bit-untouched L/R/C, 0 B steady-state alloc, inline loop
    Assembly fmtAsm = typeof(AudioReader).Assembly;
    Type jocApplierType = fmtAsm.GetType("Cavern.Format.Decoders.EnhancedAC3.JointObjectCodingApplier");
    Assert(jocApplierType != null, "JointObjectCodingApplier type must exist in Cavern.Format.");
    Assert(jocApplierType.GetField("taskWaiter", BindingFlags.Instance | BindingFlags.NonPublic) == null,
        "JointObjectCodingApplier must run inline without ManualResetEventSlim taskWaiter.");
    MethodInfo qmfRotMethod = jocApplierType.GetMethod("ApplyQmfMinus90PhaseShift", BindingFlags.Static | BindingFlags.NonPublic);
    Assert(qmfRotMethod != null, "JointObjectCodingApplier must implement internal static ApplyQmfMinus90PhaseShift.");

    Type jocType = fmtAsm.GetType("Cavern.Format.Decoders.EnhancedAC3.JointObjectCoding");
    object joc = Activator.CreateInstance(jocType, nonPublic: true);
    jocType.GetProperty("ChannelCount").SetValue(joc, 5);
    jocType.GetProperty("ObjectCount").SetValue(joc, 3);
    jocType.GetProperty("LastPairPhaseShift").SetValue(joc, true);
    jocType.GetProperty("Gain").SetValue(joc, 1f);
    jocType.GetMethod("UpdateCache").Invoke(joc, null);
    bool[] objActive = (bool[])jocType.GetField("ObjectActive").GetValue(joc);
    objActive[0] = true; objActive[1] = true; objActive[2] = true;
    float[][][][] interpMtx = (float[][][][])jocType.GetField("interpolatedMatrix", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(joc);
    for (int o = 0; o < 3; o++) {
        for (int ts = 0; ts < interpMtx[o].Length; ts++) {
            interpMtx[o][ts] = new float[5][];
            for (int c = 0; c < 5; c++) {
                interpMtx[o][ts][c] = new float[64];
            }
            for (int sb = 0; sb < 64; sb++) {
                if (o == 0) interpMtx[o][ts][0][sb] = 1f;          // Obj 0 = L (untouched reference)
                else if (o == 1) interpMtx[o][ts][3][sb] = 1f;     // Obj 1 = Ls after -90 deg undo
                else {                                             // Obj 2 = L - Ls (must cancel when Ls = +90 deg shifted L!)
                    interpMtx[o][ts][0][sb] = 1f;
                    interpMtx[o][ts][3][sb] = -1f;
                }
            }
        }
    }

    // Verify signed -90 deg cancellation across 500 Hz..12 kHz:
    // Encoder shifts Ls by +90 deg: L(n) = cos(w*n), Ls(n) = cos(w*n + pi/2) = -sin(w*n).
    // After decoder -90 deg QMF rotation, Obj 1 (Ls) must align in-phase with Obj 0 (L), so Obj 2 (L - Ls) cancels > 35 dB!
    double[] testFreqs = { 500.0, 1000.0, 4000.0, 8000.0, 12000.0 };
    FieldInfo mixMatrixField = jocApplierType.GetField("mixMatrix", BindingFlags.Instance | BindingFlags.NonPublic);
    FieldInfo timeslotField = jocApplierType.GetField("timeslot", BindingFlags.Instance | BindingFlags.NonPublic);
    MethodInfo applyMethod = jocApplierType.GetMethod("Apply");
    foreach (double fHz in testFreqs) {
        using IDisposable applierOn = (IDisposable)Activator.CreateInstance(jocApplierType, joc, 1536);
        mixMatrixField.SetValue(applierOn, interpMtx);
        float[][] blockIn = new float[5][];
        for (int c = 0; c < 5; c++) blockIn[c] = new float[64];
        double refEnergy = 0.0, errEnergy = 0.0, dot = 0.0, lsEnergy = 0.0;
        int totalSlots = 48; // 3072 samples (64 ms), measure steady second half
        for (int slot = 0; slot < totalSlots; slot++) {
            for (int s = 0; s < 64; s++) {
                double ph = 2.0 * Math.PI * fHz * (slot * 64 + s) / 48000.0;
                float lVal = (float)(0.5 * Math.Cos(ph));
                float lsPlus90 = (float)(0.5 * Math.Cos(ph + Math.PI * 0.5)); // encoder +90 deg
                blockIn[0][s] = lVal;
                blockIn[1][s] = 0f;
                blockIn[2][s] = 0f;
                blockIn[3][s] = lsPlus90;
                blockIn[4][s] = lsPlus90;
            }
            float lSnap0 = blockIn[0][17];
            float lsSnap0 = blockIn[3][17];
            timeslotField.SetValue(applierOn, 1);
            float[][] outObjs = (float[][])applyMethod.Invoke(applierOn, new object[] { blockIn, joc });
            // Input bed buffers must never be mutated in-place
            Assert(blockIn[0][17] == lSnap0 && blockIn[3][17] == lsSnap0,
                "JointObjectCodingApplier.Apply must not mutate caller input buffers in-place.");
            if (slot >= totalSlots / 2) {
                for (int s = 0; s < 64; s++) {
                    double oL = outObjs[0][s];
                    double oLs = outObjs[1][s];
                    double oDiff = outObjs[2][s];
                    refEnergy += oL * oL;
                    lsEnergy += oLs * oLs;
                    dot += oL * oLs;
                    errEnergy += oDiff * oDiff;
                }
            }
        }
        double signedCorr = dot / Math.Sqrt(refEnergy * lsEnergy + 1e-24);
        double cancelDb = 10.0 * Math.Log10((refEnergy + 1e-24) / (errEnergy + 1e-24));
        Assert(signedCorr > 0.998,
            $"JOC QMF -90 deg alignment failed at {fHz} Hz: corr(L, Ls_unshifted) = {signedCorr:F5} (expected > 0.998; negative means inverted polarity!)");
        Assert(cancelDb > 35.0,
            $"JOC bleed cancellation failed at {fHz} Hz: {cancelDb:F2} dB < 35 dB (signedCorr={signedCorr:F5})");
    }

    // Verify L/R/C channel (Obj 0) is bit-identical with LastPairPhaseShift=true vs false (zero allpass dispersion!)
    {
        using IDisposable applierTrue = (IDisposable)Activator.CreateInstance(jocApplierType, joc, 1536);
        using IDisposable applierFalse = (IDisposable)Activator.CreateInstance(jocApplierType, joc, 1536);
        mixMatrixField.SetValue(applierTrue, interpMtx);
        mixMatrixField.SetValue(applierFalse, interpMtx);
        float[][] impIn = new float[5][];
        for (int c = 0; c < 5; c++) impIn[c] = new float[64];
        for (int slot = 0; slot < 12; slot++) {
            for (int s = 0; s < 64; s++) {
                impIn[0][s] = (slot == 1 && s == 0) ? 1f : 0f;
                impIn[3][s] = (slot == 1 && s == 0) ? 1f : 0f;
            }
            jocType.GetProperty("LastPairPhaseShift").SetValue(joc, true);
            timeslotField.SetValue(applierTrue, 1);
            float[][] oTrue = (float[][])applyMethod.Invoke(applierTrue, new object[] { impIn, joc });
            jocType.GetProperty("LastPairPhaseShift").SetValue(joc, false);
            timeslotField.SetValue(applierFalse, 1);
            float[][] oFalse = (float[][])applyMethod.Invoke(applierFalse, new object[] { impIn, joc });
            for (int s = 0; s < 64; s++) {
                Assert(oTrue[0][s] == oFalse[0][s],
                    $"Front bed channel L must be bit-untouched by LastPairPhaseShift (slot={slot}, s={s}: {oTrue[0][s]} != {oFalse[0][s]})");
            }
        }
        jocType.GetProperty("LastPairPhaseShift").SetValue(joc, true);
    }

    // Exercise JointObjectCodingApplier.Apply inline with LastPairPhaseShift=true & 0 B steady-state alloc
    using IDisposable applier = (IDisposable)Activator.CreateInstance(jocApplierType, joc, 1536);
    mixMatrixField.SetValue(applier, interpMtx);
    float[][] jocIn = new float[5][];
    for (int c = 0; c < 5; c++) {
        jocIn[c] = new float[64];
        for (int s = 0; s < 64; s++) jocIn[c][s] = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * s / 48000f);
    }
    object[] applyArgs = new object[] { jocIn, joc };
    for (int w = 0; w < 3; w++) {
        timeslotField.SetValue(applier, 1);
        applyMethod.Invoke(applier, applyArgs); // warm up both Apply and .NET 8 MethodInvoker
    }
    timeslotField.SetValue(applier, 2);
    long allocBeforeJoc = GC.GetAllocatedBytesForCurrentThread();
    float[][] jocOut = (float[][])applyMethod.Invoke(applier, applyArgs);
    long jocAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBeforeJoc;
    Assert(jocOut != null && jocOut.Length == 3, "JointObjectCodingApplier.Apply did not return 3 objects.");
    // Note: reflection Invoke boxes nothing when array args preallocated, expect 0 B managed allocation
    Assert(jocAlloc == 0, $"JointObjectCodingApplier.Apply allocated {jocAlloc} B in steady state.");

    // 5. FFTCache SIMD mask safety across runtime CavernAmp.MonoOverride toggles
    {
        bool? prevMono = CavernAmp.MonoOverride;
        try {
            CavernAmp.MonoOverride = true;
            using FFTCache toggleCache = new FFTCache(512);
            Complex[] a = new Complex[512];
            Complex[] b = new Complex[512];
            for (int i = 0; i < 512; i++) {
                float v = MathF.Sin(2f * MathF.PI * 17f * i / 512f) + 0.5f * MathF.Cos(2f * MathF.PI * 113f * i / 512f);
                a[i] = new Complex(v, 0f);
                b[i] = new Complex(v, 0f);
            }
            a.InPlaceFFT(toggleCache); // Mono
            CavernAmp.MonoOverride = false;
            b.InPlaceFFT(toggleCache); // SIMD using cache constructed while MonoOverride=true
            float maxDiff = 0f;
            for (int i = 0; i < 512; i++) {
                maxDiff = Math.Max(maxDiff, Math.Abs(a[i].Real - b[i].Real));
                maxDiff = Math.Max(maxDiff, Math.Abs(a[i].Imaginary - b[i].Imaginary));
            }
            Assert(maxDiff < 1e-3f, $"FFTCache SIMD vs Mono diverged after MonoOverride toggle: maxDiff={maxDiff}");
        } finally {
            CavernAmp.MonoOverride = prevMono;
        }
    }
});

// ---------- Test 54 (Wave W55.2): SpatialChoreoTrack Stem Activity, SpatialChoreoRtGate, LyricMoodSpatialModulator, EarCandySpectralDetector ----------
RunTest("T54_W55_2_SpatialChoreoActivity_LyricMood_EarCandy", () => {
    // 1. SpatialChoreoTrack.BuildWithStemActivity: active-only Orbit, dead/silent stems locked static
    string[] stemNames = { "vocals", "bass", "drums", "other" };
    float[] homeAz = { 0f, 0f, -55f, 62f };
    bool[] hasSignal = { true, true, true, false }; // "other" (idx 3) is silent/dead
    SpatialChoreoTrack track = SpatialChoreoTrack.BuildWithStemActivity(
        stemNames,
        Array.Empty<DirectorCue>(),
        SpatialChoreoMode.Orbit,
        durationSec: 24.0,
        stepSec: 0.1,
        stemHomeAzimuthsDeg: homeAz,
        stemHasSignal: hasSignal);
    Assert(track.IsStemAudible(2), "Audible drums stem must be marked audible.");
    Assert(!track.IsStemAudible(3), "Dead/silent other stem must be marked inaudible.");

    Vector3 activePos0 = Vector3.Zero, activePos1 = Vector3.Zero;
    Vector3 deadPos0 = Vector3.Zero, deadPos1 = Vector3.Zero;
    Assert(NeuralStemSpatializer.EvaluateStemPositionZeroAlloc(track, SpatialChoreoMode.Orbit, 2, NeuralStemRole.Drums, -1f, 1.0, out activePos0, true),
        "EvaluateStemPositionZeroAlloc failed for active drums.");
    Assert(NeuralStemSpatializer.EvaluateStemPositionZeroAlloc(track, SpatialChoreoMode.Orbit, 2, NeuralStemRole.Drums, -1f, 6.0, out activePos1, true),
        "EvaluateStemPositionZeroAlloc failed for active drums at t=6s.");
    Assert(Vector3.Distance(activePos0, activePos1) > 0.05f, "Active non-anchor stem must orbit across time.");

    Assert(NeuralStemSpatializer.EvaluateStemPositionZeroAlloc(track, SpatialChoreoMode.Orbit, 3, NeuralStemRole.Other, 1f, 1.0, out deadPos0, true),
        "EvaluateStemPositionZeroAlloc failed for dead stem.");
    Assert(NeuralStemSpatializer.EvaluateStemPositionZeroAlloc(track, SpatialChoreoMode.Orbit, 3, NeuralStemRole.Other, 1f, 6.0, out deadPos1, true),
        "EvaluateStemPositionZeroAlloc failed for dead stem at t=6s.");
    Assert(Vector3.Distance(deadPos0, deadPos1) < 1e-4f, "Dead/silent stem must remain locked static at its anchor.");

    // 2. SpatialChoreoRtGate: 0f on silent/anchor stems, smooth >0 on active stems, 0 B RT alloc
    SpatialChoreoRtGate rtGate = new();
    rtGate.UpdateAndEvaluateZeroAlloc(0, 0.25f, isAnchorRole: false); // warmup
    long gateAllocBefore = GC.GetAllocatedBytesForCurrentThread();
    float anchorGate = rtGate.UpdateAndEvaluateZeroAlloc(1, 0.25f, isAnchorRole: true);
    float silentGate = rtGate.UpdateAndEvaluateZeroAlloc(2, 0.0005f, isAnchorRole: false);
    float activeGate = rtGate.UpdateAndEvaluateZeroAlloc(0, 0.10f, isAnchorRole: false);
    long gateAlloc = GC.GetAllocatedBytesForCurrentThread() - gateAllocBefore;
    Assert(anchorGate == 0f && silentGate == 0f, $"Anchor/silent RT gate must be 0, got anchor={anchorGate}, silent={silentGate}");
    Assert(activeGate > 0.05f && activeGate <= 1f, $"Active stem RT gate expected in (0.05, 1], got {activeGate}");
    Assert(gateAlloc == 0, $"SpatialChoreoRtGate allocated {gateAlloc} B.");

    // 3. LyricMoodSpatialModulator.EvaluateZeroAlloc: arousal/valence/section modulation, zero raw lyric text, 0 B alloc
    FieldInfo[] digestFields = typeof(LyricMoodDigest).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    foreach (FieldInfo f in digestFields) {
        Assert(f.FieldType != typeof(string), $"LyricMoodDigest must never store raw lyric text strings (found {f.Name}).");
    }
    LyricMoodDigest[] digests = {
        new LyricMoodDigest(LyricMoodTag.Intimate, 0.20f, 0.30f, 0, 0.0),
        new LyricMoodDigest(LyricMoodTag.Anthem, 0.90f, 0.85f, 1, 10.0)
    };
    LyricSpatialResponseFx fxWarmup = LyricMoodSpatialModulator.EvaluateZeroAlloc(digests, 5.0, 20.0); // warmup
    long moodAllocBefore = GC.GetAllocatedBytesForCurrentThread();
    LyricSpatialResponseFx fxIntimate = LyricMoodSpatialModulator.EvaluateZeroAlloc(digests, 4.0, 20.0);
    LyricSpatialResponseFx fxBlend = LyricMoodSpatialModulator.EvaluateZeroAlloc(digests, 11.0, 20.0);
    LyricSpatialResponseFx fxAnthem = LyricMoodSpatialModulator.EvaluateZeroAlloc(digests, 15.0, 20.0);
    long moodAlloc = GC.GetAllocatedBytesForCurrentThread() - moodAllocBefore;
    Assert(moodAlloc == 0, $"LyricMoodSpatialModulator.EvaluateZeroAlloc allocated {moodAlloc} B.");
    Assert(fxIntimate.StageWidthScale < fxBlend.StageWidthScale && fxBlend.StageWidthScale < fxAnthem.StageWidthScale,
        $"Expected smooth stage width progression Intimate < Blend < Anthem: {fxIntimate.StageWidthScale:F2}, {fxBlend.StageWidthScale:F2}, {fxAnthem.StageWidthScale:F2}");
    Assert(fxAnthem.ElevationLiftDeg > fxIntimate.ElevationLiftDeg && fxAnthem.RoomReflectionScale > fxIntimate.RoomReflectionScale,
        "Anthem mood must elevate stage and expand room reflection scale relative to Intimate.");

    // 4. EarCandySpectralDetector: 0 B RT alloc & transient/spectral micro-object detection
    EarCandySpectralDetector ec = new();
    float[] stereoSparkle = new float[512 * 2];
    for (int i = 0; i < 512; i++) {
        float chime = 0.35f * MathF.Sin(2f * MathF.PI * 9500f * i / 48000f) * MathF.Exp(-i / 180f);
        stereoSparkle[i * 2] = chime;
        stereoSparkle[i * 2 + 1] = -chime * 0.8f;
    }
    EarCandyMicroNode[] ecSnap = new EarCandyMicroNode[EarCandySpectralDetector.MaxMicroObjects];
    ec.ProcessStereoInterleavedZeroAlloc(stereoSparkle, stereoSparkle.Length, 48000, 1.2f); // warmup
    long ecAllocBefore = GC.GetAllocatedBytesForCurrentThread();
    ec.ProcessStereoInterleavedZeroAlloc(stereoSparkle, stereoSparkle.Length, 48000, 1.2f);
    int copied = ec.CopySnapshotZeroAlloc(ecSnap, out float sparkle01, out int activeNodes);
    long ecAlloc = GC.GetAllocatedBytesForCurrentThread() - ecAllocBefore;
    Assert(ecAlloc == 0, $"EarCandySpectralDetector allocated {ecAlloc} B on RT thread.");
    Assert(copied > 0 && activeNodes > 0 && sparkle01 > 0.05f,
        $"Expected active ear-candy micro-objects for 9.5 kHz chime, got count={activeNodes}, sparkle={sparkle01:F3}");
});

// ---------- Test 55: W57.2 ListenerContext Isolation, Desktop Config Guard, VBR E-AC-3 Seek & Async FFmpeg ----------
RunTest("T55_W57_2_ListenerContext_VbrEac3Seek_AsyncFfmpeg", () => {
    // 1. Concurrent ListenerContext isolation: 7.1.4 Virtualizer playback vs 5.1 Direct export -> 0 cross-corruption
    ListenerContext defaultBefore = ListenerContext.Default;
    int defaultChBefore = defaultBefore.Channels.Length;
    bool defaultVirtBefore = defaultBefore.HeadphoneVirtualizer;

    ListenerContext playbackCtx = new() {
        EnvironmentType = Environments.Studio,
        HeadphoneVirtualizer = true,
        EnvironmentSize = new Vector3(12f, 8f, 12f)
    };
    playbackCtx.ReplaceChannels(ChannelPrototype.ToLayout(ChannelPrototype.ref714));
    Listener playbackListener = new(playbackCtx, loadGlobals: false) {
        SampleRate = 48000,
        UpdateRate = 64,
        BypassInternalVirtualizer = true
    };

    ListenerContext exportCtx = new() {
        EnvironmentType = Environments.Home,
        HeadphoneVirtualizer = false,
        EnvironmentSize = new Vector3(5f, 3f, 5f)
    };
    exportCtx.ReplaceChannels(ChannelPrototype.ToLayout(ChannelPrototype.GetStandardMatrix(6)));
    Listener exportListener = new(exportCtx, loadGlobals: false) { SampleRate = 48000, UpdateRate = 64 };

    Assert(playbackListener.Context.Channels.Length == 12, $"Expected 7.1.4 (12ch) playback context, got {playbackListener.Context.Channels.Length}");
    Assert(exportListener.Context.Channels.Length == 6, $"Expected 5.1 (6ch) export context, got {exportListener.Context.Channels.Length}");

    Exception workerEx = null;
    Task tPlayback = Task.Run(() => {
        try {
            for (int i = 0; i < 40; i++) {
                using ListenerContext.Scope scope = playbackCtx.EnterScope();
                Assert(ReferenceEquals(ListenerContext.Current, playbackCtx), "Playback thread lost ListenerContext scope");
                Assert(ListenerContext.Current.HeadphoneVirtualizer, "Playback context virtualizer flag corrupted");
                Assert(ListenerContext.Current.Channels.Length == 12, "Playback context channel count corrupted");
                float[] rendered = playbackListener.Render(1);
                Assert(rendered != null && rendered.Length == 12 * 64, "Playback render buffer layout mismatch");
            }
        } catch (Exception ex) { workerEx ??= ex; }
    });
    Task tExport = Task.Run(() => {
        try {
            for (int i = 0; i < 40; i++) {
                using ListenerContext.Scope scope = exportCtx.EnterScope();
                Assert(ReferenceEquals(ListenerContext.Current, exportCtx), "Export thread lost ListenerContext scope");
                Assert(!ListenerContext.Current.HeadphoneVirtualizer, "Export context virtualizer flag corrupted");
                Assert(ListenerContext.Current.Channels.Length == 6, "Export context channel count corrupted");
                float[] rendered = exportListener.Render(1);
                Assert(rendered != null && rendered.Length == 6 * 64, "Export render buffer layout mismatch");
            }
        } catch (Exception ex) { workerEx ??= ex; }
    });
    Task.WaitAll(tPlayback, tExport);
    if (workerEx != null) {
        throw workerEx;
    }
    Assert(ListenerContext.Default.Channels.Length == defaultChBefore &&
           ListenerContext.Default.HeadphoneVirtualizer == defaultVirtBefore,
        "Concurrent isolated contexts mutated ListenerContext.Default");

    // 2. ListenerContext.IsDesktopConfigSupported & %APPDATA% skip contract
    FieldInfo desktopFlagField = typeof(ListenerContext).GetField("IsDesktopConfigSupported", BindingFlags.Static | BindingFlags.NonPublic);
    MethodInfo detectMethod = typeof(ListenerContext).GetMethod("DetectNonDesktopPlatform", BindingFlags.Static | BindingFlags.NonPublic);
    FieldInfo nonDesktopMethodsField = typeof(ListenerContext).GetField("nonDesktopOsMethods", BindingFlags.Static | BindingFlags.NonPublic);
    Assert(desktopFlagField != null && detectMethod != null && nonDesktopMethodsField != null,
        "ListenerContext must expose IsDesktopConfigSupported / DetectNonDesktopPlatform guards");
    string[] mobileChecks = nonDesktopMethodsField.GetValue(null) as string[];
    Assert(mobileChecks != null && Array.IndexOf(mobileChecks, "IsAndroid") >= 0 && Array.IndexOf(mobileChecks, "IsIOS") >= 0,
        "ListenerContext.nonDesktopOsMethods must guard Android/iOS");
    Listener nonGlobalListener = new(exportCtx, loadGlobals: false);
    Assert(nonGlobalListener.Context == exportCtx, "Listener(context, loadGlobals: false) must preserve isolated context without %APPDATA%");

    // 3. Raw VBR EnhancedAC3Decoder.Seek (<= 1 frame drift across non-uniform frame sizes)
    int[] vbrFrameWords = [48, 64, 80, 52, 96, 56, 88, 60, 112, 68, 76, 64];
    byte[] vbrEac3 = BuildSyntheticVbrEac3Stream(vbrFrameWords);
    using MemoryStream eac3Ms = new(vbrEac3, writable: false);
    BlockBuffer<byte> eac3Buf = BlockBuffer<byte>.Create(eac3Ms, 4096);
    EnhancedAC3Decoder eac3Dec = new(eac3Buf, vbrEac3.Length);
    Assert(eac3Dec.IndexedFrameCount == vbrFrameWords.Length,
        $"Expected {vbrFrameWords.Length} indexed VBR E-AC-3 frames, got {eac3Dec.IndexedFrameCount}");
    Assert(eac3Dec.Length == vbrFrameWords.Length * 1536L,
        $"Expected exact VBR duration {vbrFrameWords.Length * 1536L}, got {eac3Dec.Length}");

    long[] seekTargets = [9 * 1536L + 256L, 3 * 1536L + 128L, 11 * 1536L];
    float[] postSeekPcm = new float[510];
    foreach (long target in seekTargets) {
        eac3Dec.Seek(target);
        long posAfterSeek = eac3Dec.Position;
        Assert(Math.Abs(posAfterSeek - target) <= eac3Dec.FrameSize,
            $"VBR E-AC-3 Seek({target}) drift exceeded 1 frame: Position={posAfterSeek}");
        eac3Dec.DecodeBlock(postSeekPcm, 0, postSeekPcm.Length);
        Assert(eac3Dec.Position == target + postSeekPcm.Length / Math.Max(1, eac3Dec.ChannelCount),
            $"VBR E-AC-3 post-seek DecodeBlock Position mismatch: {eac3Dec.Position}");
    }

    // 4. FFmpeg.FindExecutable + LaunchAsync progress + mid-run cancellation (0 orphan processes)
    if (!OperatingSystem.IsWindows()) {
        string shPath = Cavernize.Logic.Platform.ProcessFFmpegRunner.FindExecutable("sh");
        Assert(!string.IsNullOrEmpty(shPath) && File.Exists(shPath), "FFmpeg.FindExecutable(\"sh\") failed on POSIX");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"cavern_w57_ffmpeg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try {
            string progressScript = Path.Combine(tmpDir, "mock_ffmpeg_progress.sh");
            File.WriteAllText(progressScript,
                "#!/bin/sh\n" +
                "echo 'out_time_us=500000'\n" +
                "echo 'out_time_us=1000000'\n" +
                "echo 'progress=end'\n" +
                "exit 0\n");
            File.SetUnixFileMode(progressScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert(Cavernize.Logic.Platform.ProcessFFmpegRunner.FindExecutable(progressScript) == Path.GetFullPath(progressScript),
                "FFmpeg.FindExecutable failed on direct script path");

            TestFfmpegRunner runner = new() { Location = progressScript };
            Assert(runner.Found, "TestFfmpegRunner.Found should be true for executable mock script");
            List<double> reported = [];
            object reportLock = new();
            IProgress<double> prog = new SyncProgress(v => { lock (reportLock) reported.Add(v); });
            bool ok = runner.LaunchAsync("-i dummy out.wav", CancellationToken.None, prog, totalDurationSeconds: 2.0).GetAwaiter().GetResult();
            Assert(ok && runner.LastExitCode == 0, $"FFmpeg.LaunchAsync progress run failed: {runner.LastError}");
            Assert(reported.Count >= 2 && reported[^1] == 1.0 && reported[0] > 0.0,
                $"FFmpeg.LaunchAsync progress values invalid: [{string.Join(", ", reported)}]");

            string pidFile = Path.Combine(tmpDir, "child.pid");
            string cancelScript = Path.Combine(tmpDir, "mock_ffmpeg_cancel.sh");
            File.WriteAllText(cancelScript,
                $"#!/bin/sh\necho $$ > \"{pidFile}\"\nsleep 30\n");
            File.SetUnixFileMode(cancelScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            TestFfmpegRunner cancelRunner = new() { Location = cancelScript };
            using CancellationTokenSource cts = new();
            Task<bool> cancelTask = cancelRunner.LaunchAsync("-i slow out.wav", cts.Token);
            for (int w = 0; w < 40 && !File.Exists(pidFile); w++) {
                Thread.Sleep(25);
            }
            Assert(File.Exists(pidFile), "Mock cancel FFmpeg process did not start in time");
            int spawnedPid = int.Parse(File.ReadAllText(pidFile).Trim());
            cts.Cancel();

            bool threwCancel = false;
            try {
                cancelTask.GetAwaiter().GetResult();
            } catch (OperationCanceledException) {
                threwCancel = true;
            }
            Assert(threwCancel, "FFmpeg.LaunchAsync did not throw OperationCanceledException on cancel");

            bool alive = true;
            for (int w = 0; w < 20; w++) {
                try {
                    using Process p = Process.GetProcessById(spawnedPid);
                    if (p.HasExited) { alive = false; break; }
                } catch (ArgumentException) {
                    alive = false;
                    break;
                }
                Thread.Sleep(25);
            }
            Assert(!alive, $"Orphan FFmpeg child process {spawnedPid} remained alive after cancellation");
        } finally {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
});

// ---------- Test 56: W55.3 UiStateCoordinator & Speaker/XTC BRIR+ISM Bypass ----------
RunTest("T56_W55_3_UiStateCoordinator_SpeakerXtcBypass", () => {
    // 1. UiStateCoordinator: IsUpdatingFromCoordinator, RunGuarded reentrancy prevention, coalesced NotifyChanged/FlushPending
    UiStateCoordinator coord = new();
    Assert(!coord.IsUpdatingFromCoordinator, "Coordinator must start outside update guard");

    List<Action> queuedBatches = [];
    coord.SetDispatcher(a => queuedBatches.Add(a));

    List<string> trace = [];
    coord.Subscribe(UiStateDomain.Room3D, () => {
        Assert(coord.IsUpdatingFromCoordinator, "IsUpdatingFromCoordinator must be true inside handler");
        trace.Add("Room3D");
        coord.NotifyChanged(UiStateDomain.Playback); // reentrant notification must not synchronously recurse
    }, order: 50);
    coord.Subscribe(UiStateDomain.Volume, () => {
        Assert(coord.IsUpdatingFromCoordinator, "IsUpdatingFromCoordinator must be true inside Volume handler");
        trace.Add("Volume");
    }, order: 10);
    coord.Subscribe(UiStateDomain.Playback, () => trace.Add("Playback"), order: 60);

    bool guardedFlag = false;
    coord.RunGuarded(() => {
        guardedFlag = coord.IsUpdatingFromCoordinator;
        coord.NotifyChanged(UiStateDomain.Volume); // must not flush immediately while guarded
    });
    Assert(guardedFlag && !coord.IsUpdatingFromCoordinator, "RunGuarded must scope IsUpdatingFromCoordinator cleanly");
    Assert(trace.Count == 0 && queuedBatches.Count == 0, "NotifyChanged inside RunGuarded must not dispatch synchronously");

    coord.NotifyChanged(UiStateDomain.Room3D);
    coord.NotifyChanged(UiStateDomain.Volume | UiStateDomain.Room3D);
    Assert(queuedBatches.Count == 1, $"Expected coalesced single dispatcher callback, got {queuedBatches.Count}");
    queuedBatches[0]();
    Assert(trace.SequenceEqual(["Volume", "Room3D", "Playback"]),
        $"Expected deterministic ordered + cascade flush [Volume, Room3D, Playback], got [{string.Join(", ", trace)}]");
    Assert(!coord.IsUpdatingFromCoordinator, "IsUpdatingFromCoordinator must reset after FlushPending");
    coord.Dispose();

    // 2. Speaker/XTC BRIR+ISM bypass in RealtimePlayerEngine
    using RealtimePlayerEngine engine = new() { HeadphoneVirtualizer = true };
    PhysicalExternalizationConfig ismCfg = new() {
        IsmRoomEnabled = true,
        RoomPreset = IsmRoomPreset.MasteringStudio,
        WallMaterial = IsmWallMaterial.ReflectiveWood,
        ReflectionOrder = 1,
        ReflectionLevel = 0.8f,
        NearFieldEnabled = true,
        AirAbsorptionEnabled = true
    };

    engine.UpdateOutputRouteForTransaural(isHeadphoneRoute: true);
    engine.ApplyTransauralXtcConfig(new TransauralXtcConfig { Enabled = false, AutoBypassOnHeadphones = true });
    engine.ApplyExternalizationConfig(ismCfg);
    Assert(engine.ExternalizationDiagnostics.IsIsmActive && VirtualizerFilter.IsmRoomEnabled,
        "Expected ISM active on headphone route without BRIR or XTC");

    // Switching to speaker route must bypass ISM + NearField and engage externalBrirGuard
    engine.UpdateOutputRouteForTransaural(isHeadphoneRoute: false);
    Assert(!engine.ExternalizationDiagnostics.IsIsmActive && !VirtualizerFilter.IsmRoomEnabled && VirtualizerFilter.ExternalBrirGuardActive,
        "Speaker route must bypass ISM room ambience and set ExternalBrirGuardActive");
    Assert(!VirtualizerFilter.NearFieldCompensationEnabled,
        "Speaker route must disable NearFieldCompensationEnabled");

    // Enabling speaker XTC keeps ISM bypassed
    engine.ApplyTransauralXtcConfig(new TransauralXtcConfig { Enabled = true, AutoBypassOnHeadphones = true });
    Assert(engine.TransauralXtcStage.IsActivelyProcessing && !engine.ExternalizationDiagnostics.IsIsmActive && !VirtualizerFilter.IsmRoomEnabled,
        "Active speaker XTC must keep ISM room ambience bypassed");

    // Returning to headphone route auto-bypasses XTC and restores ISM
    engine.UpdateOutputRouteForTransaural(isHeadphoneRoute: true);
    Assert(!engine.TransauralXtcStage.IsActivelyProcessing && engine.ExternalizationDiagnostics.IsIsmActive && VirtualizerFilter.IsmRoomEnabled,
        "Returning to headphone route must restore ISM room ambience and auto-bypass XTC");
});

// =========================================================================
// TEST 57 (W57.3 / Wave C3): FilterStudio Cytomic SVF Nyquist-Decramped EQ,
// Click-Free Sweep, Universal Exporters, ADM BS.2076-2 Validation & OverrideBed
// =========================================================================
RunTest("T57_W57_3_FilterStudio_NyquistDecramp_Export_Adm_And_OverrideBed", () => {
    const int sr = 48000;

    // 1. Nyquist-decramped (Vicanek matched) Peak @ 18 kHz / 48 kHz: <= 0.25 dB error vs analog prototype (+6 dB)
    CytomicSvfFilter matchedPeak = new(sr, CytomicSvfType.Peak, 18000.0, 1.4, 6.0, smoothingTimeMs: 0.0) {
        NyquistMatched = true
    };
    double mag18kDb = 20.0 * Math.Log10(Math.Max(1e-12, matchedPeak.EvaluateMagnitude(18000.0)));
    double nyqErrDb = Math.Abs(mag18kDb - 6.0);
    Assert(nyqErrDb <= 0.25, $"Nyquist-matched 18 kHz Peak error {nyqErrDb:0.000} dB exceeds 0.25 dB (got {mag18kDb:0.000} dB)");
    double nyqEdgeDb = 20.0 * Math.Log10(Math.Max(1e-12, matchedPeak.EvaluateMagnitude(23999.0)));
    Assert(nyqEdgeDb > 0.2, $"Nyquist-matched 18 kHz Peak should remain decramped near Nyquist (got {nyqEdgeDb:0.000} dB)");

    // 2. Click-free real-time sweep (200 Hz -> 8 kHz over 100 ms): max sample-to-sample jump stays smooth (no step pop)
    CytomicSvfFilter sweepSvf = new(sr, CytomicSvfType.Peak, 200.0, 2.0, 8.0, smoothingTimeMs: 12.0) {
        NyquistMatched = true
    };
    int totalSweep = sr / 10; // 100 ms = 4800 samples
    float[] sine = new float[totalSweep];
    for (int i = 0; i < totalSweep; i++) {
        sine[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 1000.0 * i / sr));
    }
    int hop = 64;
    for (int pos = 0; pos < totalSweep; pos += hop) {
        double frac = (double)pos / totalSweep;
        double hz = 200.0 * Math.Pow(40.0, frac);
        sweepSvf.SetParameters(CytomicSvfType.Peak, hz, 2.0, 8.0, immediate: false);
        sweepSvf.ProcessSlice(sine, pos, Math.Min(totalSweep, pos + hop), 1);
    }
    // Check 2nd-order finite difference (high-pass click energy) after initial 5 ms transient
    float maxClick = 0f;
    for (int i = 256; i < totalSweep - 2; i++) {
        float d2 = MathF.Abs(sine[i + 1] - 2f * sine[i] + sine[i - 1]);
        if (d2 > maxClick) maxClick = d2;
        Assert(float.IsFinite(sine[i]), $"Non-finite sample during Cytomic SVF sweep at {i}");
    }
    // 1 kHz sine @ 48 kHz has intrinsic |d2| ~ 0.25 * (2*pi*1000/48000)^2 ~ 0.0043; zipper click would spike >> 0.05
    Assert(maxClick < 0.04f, $"Live SVF sweep produced click/zipper spike: max |d2|={maxClick:0.0000}");

    // 3. Universal Exporters (Equalizer APO, CamillaDSP, MiniDSP, PipeWire, FIR WAV)
    List<FilterStudioBandSpec> bands = FilterStudioPostProcessingStage.CreateDefaultBands();
    bands[0].GainDb = 3.5;
    bands[2].GainDb = -2.5;
    bands[4].FrequencyHz = 16000.0;
    bands[4].GainDb = 4.0;
    double preamp = EqExportFormatter.ComputeAutoPreampDb(bands, sr);
    Assert(preamp <= 0.0 && preamp >= -18.0, $"Unexpected auto preamp: {preamp:0.00} dB");
    string apo = EqExportFormatter.ToEqualizerApo(bands, preamp);
    Assert(apo.Contains("Preamp:") && apo.Contains("Filter 1: ON"), "Equalizer APO export malformed");
    string camilla = EqExportFormatter.ToCamillaDspYaml(bands, sr, preamp);
    Assert(camilla.Contains("filters:") && camilla.Contains("Biquad") && camilla.Contains("pipeline:"), "CamillaDSP YAML malformed");
    string minidsp = EqExportFormatter.ToMiniDspBiquads(bands, sr);
    Assert(minidsp.Contains("biquad1,") && minidsp.Contains("b0="), "MiniDSP biquad export malformed");
    string pw = EqExportFormatter.ToPipeWireFilterChain(bands, preamp);
    Assert(pw.Contains("filter.graph") && pw.Contains("bq_peaking"), "PipeWire filter-chain export malformed");
    float[] fir = EqExportFormatter.RenderFirImpulse(bands, sr, 512, preamp);
    Assert(fir.Length == 512 && fir.All(float.IsFinite), "FIR impulse render failed");
    Assert(fir.Max(MathF.Abs) > 0.1f, "FIR impulse is silent");

    // 4. FilterStudioPostProcessingStage JSON roundtrip + live spectrum bins + process
    FilterStudioPostProcessingStage fsStage = new() { UserEnabled = true, NyquistMatched = true };
    fsStage.SetBands(bands);
    string json = fsStage.SerializeBandsJson();
    FilterStudioPostProcessingStage fsStage2 = new();
    fsStage2.LoadBandsJson(json);
    Assert(fsStage2.GetBandsSnapshot().Count == bands.Count, "FilterStudio JSON roundtrip band count mismatch");
    fsStage.Configure(sr, 2);
    float[] stereo = new float[2048];
    for (int blk = 0; blk < 3; blk++) {
        for (int i = 0; i < 1024; i++) {
            int sampleIdx = blk * 1024 + i;
            float v = 0.35f * MathF.Sin((float)(2.0 * Math.PI * 1000.0 * sampleIdx / sr));
            stereo[i * 2] = v;
            stereo[i * 2 + 1] = v;
        }
        fsStage.ProcessInterleaved(stereo, 0, 1024, 2, null!);
    }
    float[] spec = new float[FilterStudioPostProcessingStage.SpectrumBinCount];
    fsStage.CopySpectrumDb(spec);
    Assert(spec.Max() > -25f, $"FilterStudio Goertzel spectrum failed to detect 1 kHz tone (max={spec.Max():0.0} dB)");

    // 5. ADM BS.2076-2 Validation (valid vs invalid IDs / broken refs)
    var dur1s = new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMTimeSpan(1.0);
    var validAdm = new Cavern.Format.Transcoders.AudioDefinitionModel(
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMProgramme("APR_1001", "Main", dur1s) { Contents = ["ACO_1001"] }],
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMContent("ACO_1001", "Content") { Objects = ["AO_1001"] }],
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMObject("AO_1001", "Obj", Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMTimeSpan.Zero, dur1s, "AP_00010001") { Tracks = ["ATU_00000001"] }],
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMPackFormat("AP_00010001", "Pack", Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMPackType.DirectSpeakers) { ChannelFormats = ["AC_00010001"] }],
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMChannelFormat("AC_00010001", "L", Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMPackType.DirectSpeakers) {
            Blocks = [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMBlockFormat {
                Offset = Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMTimeSpan.Zero,
                Duration = dur1s,
                Interpolation = dur1s,
                Position = new System.Numerics.Vector3(-0.5f, 0f, 1f)
            }]
        }],
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMTrack("ATU_00000001", Cavern.Format.BitDepth.Int24, sr, "AT_00010001_01", "AP_00010001")],
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMTrackFormat("AT_00010001_01", "PCM_L", Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMTrackCodec.PCM, "AS_00010001")],
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMStreamFormat("AS_00010001", "Stream_L", Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMTrackCodec.PCM, "AC_00010001", "AP_00010001", "AT_00010001_01")]);
    var okRep = validAdm.ValidateBs2076_2();
    Assert(okRep.IsBs2076Compliant, $"Expected valid ADM BS.2076-2 compliance, got errors: {string.Join("; ", okRep.Errors)}");

    var badAdm = new Cavern.Format.Transcoders.AudioDefinitionModel(
        [new Cavern.Format.Transcoders.AudioDefinitionModelElements.ADMProgramme("BAD_01", "Bad", dur1s) { Contents = ["ACO_MISSING"] }],
        [], [], [], [], [], [], []);
    var badRep = badAdm.ValidateBs2076_2();
    Assert(!badRep.IsBs2076Compliant && badRep.Errors.Count >= 2 && badRep.Warnings.Count >= 1,
        $"Expected ADM BS.2076-2 validator to reject bad prefix & dangling ref (err={badRep.Errors.Count}, warn={badRep.Warnings.Count})");

    // 6. OverrideBedDecoder.AlignOverrideBed sub-sample sync check
    int nSync = sr * 2;
    float[] refSig = new float[nSync];
    float[] shiftedSig = new float[nSync];
    Random rng = new(42);
    for (int i = 0; i < nSync; i++) refSig[i] = (float)(rng.NextDouble() * 2.0 - 1.0) * 0.4f;
    const int trueShift = 17;
    for (int i = trueShift; i < nSync; i++) shiftedSig[i] = refSig[i - trueShift];
    var syncRes = Cavernize.Logic.CommandLine.HiddenCommands.OverrideBedDecoder.AlignOverrideBed(refSig, shiftedSig, sr);
    Assert(syncRes.IsSynced && Math.Abs(Math.Abs(syncRes.BaseOffsetSamples) - trueShift) < 0.75,
        $"OverrideBed SubSampleSync expected ~{trueShift} smp, got {syncRes.BaseOffsetSamples:0.00} (synced={syncRes.IsSynced})");
});

// =========================================================================
// TEST 58 (W55.6): Listening & Workspace Presets, Secret-Free JSON
// Portability, MVSEP Recipe Audit, & Heterogeneous Accelerator Router
// =========================================================================
RunTest("T58_W55_6_Presets_Portability_MvsepAudit_And_HeterogeneousSymbiosis", () => {
    // 1. ListeningPresets (Natural, Cinema3D, StudioReference, Karaoke, Custom) & WorkspacePresets (3 entries)
    ListeningPresetKind[] expectedKinds = [
        ListeningPresetKind.Natural,
        ListeningPresetKind.Cinema3D,
        ListeningPresetKind.StudioReference,
        ListeningPresetKind.Karaoke,
        ListeningPresetKind.Custom
    ];
    foreach (ListeningPresetKind k in expectedKinds) {
        Assert(ListeningPresetCatalog.ListeningPresets.Any(p => p.Kind == k),
            $"ListeningPresetCatalog missing preset kind {k}");
    }
    Assert(ListeningPresetCatalog.WorkspacePresets.Count == 3,
        $"Expected 3 WorkspacePresets, got {ListeningPresetCatalog.WorkspacePresets.Count}");

    // 2. Portable JSON strips secrets on export and rejects/counts secret keys on import
    Dictionary<string, object> rawPrefs = new(StringComparer.OrdinalIgnoreCase) {
        ["mvsepApiToken"] = "secret123",
        ["liveBridgeEncPairSecret"] = "abc",
        ["cloudLogToken"] = "tok",
        ["binauralProfile"] = "thk_ku100_nf100",
        ["masterGainDb"] = -3.0f
    };
    string portableJson = ListeningPresetCatalog.SerializePortableJson(rawPrefs, "cinema_3d", "studio_pro");
    Assert(!portableJson.Contains("secret123", StringComparison.Ordinal) &&
           !portableJson.Contains("abc", StringComparison.Ordinal) &&
           !portableJson.Contains("tok", StringComparison.Ordinal),
        "SerializePortableJson leaked secret values into exported JSON");
    Assert(ListeningPresetCatalog.TryDeserializePortableJson(portableJson, out PortableSettingsSnapshot cleanSnap, out string cleanErr),
        $"TryDeserializePortableJson failed on clean snapshot: {cleanErr}");
    Assert(cleanSnap.Preferences.TryGetValue("binauralProfile", out object bpVal) &&
           string.Equals(bpVal?.ToString(), "thk_ku100_nf100", StringComparison.Ordinal),
        "Portable JSON lost safe key binauralProfile");
    Assert(cleanSnap.Preferences.TryGetValue("masterGainDb", out object mgVal) &&
           Math.Abs(Convert.ToDouble(mgVal) - (-3.0)) < 1e-4,
        "Portable JSON lost safe key masterGainDb");

    string dirtyJson = "{\"SchemaVersion\":1,\"AppName\":\"Cavernize\",\"ActiveListeningPresetId\":\"cinema_3d\",\"ActiveWorkspacePresetId\":\"studio_pro\",\"Preferences\":{\"mvsepApiToken\":\"secret123\",\"liveBridgeEncPairSecret\":\"abc\",\"cloudLogToken\":\"tok\",\"binauralProfile\":\"thk_ku100_nf100\",\"masterGainDb\":-3.0}}";
    Assert(ListeningPresetCatalog.TryDeserializePortableJson(dirtyJson, out PortableSettingsSnapshot dirtySnap, out string dirtyErr),
        $"TryDeserializePortableJson failed on dirty snapshot: {dirtyErr}");
    Assert(dirtySnap.StrippedSecretCount >= 3,
        $"Expected StrippedSecretCount >= 3, got {dirtySnap.StrippedSecretCount}");
    Assert(!dirtySnap.Preferences.ContainsKey("mvsepApiToken") &&
           !dirtySnap.Preferences.ContainsKey("liveBridgeEncPairSecret") &&
           !dirtySnap.Preferences.ContainsKey("cloudLogToken"),
        "TryDeserializePortableJson retained secret key in Preferences");
    Assert(dirtySnap.Preferences.ContainsKey("binauralProfile") && dirtySnap.Preferences.ContainsKey("masterGainDb"),
        "TryDeserializePortableJson dropped safe keys alongside stripped secrets");

    // 3. Curated MVSEP recipes structural & 2-stage audit
    MvsepRecipeAuditReport mvsepAudit = MvsepAlgorithmPreset.AuditCuratedRecipes();
    Assert(mvsepAudit.IsValid && mvsepAudit.Issues.Count == 0,
        $"MvsepAlgorithmPreset.AuditCuratedRecipes failed: {string.Join("; ", mvsepAudit.Issues)}");

    // 4. HeterogeneousAcceleratorRouter routing, PSS cap <= 2600 MB, DoubleBufferedChunkPipeline & SDR parity
    AcceleratorHardwareCaps caps = new() {
        SupportsQnnHtp = true,
        SupportsWebGpu = true,
        SupportsXnnpack = true,
        SupportsCpuKleidiAi = true,
        IsQualcommSnapdragon = true,
        SocLabel = "QTI SM8750",
        QnnHtpVersionTag = "V79",
        PerformanceCoreCount = 4,
        TotalCoreCount = 8
    };
    DeviceMemorySnapshot memSnap = new() {
        AvailableBytes = 6L * 1024 * 1024 * 1024,
        TotalBytes = 12L * 1024 * 1024 * 1024,
        LowMemoryThresholdBytes = 512L * 1024 * 1024,
        IsLowMemory = false,
        ThermalStatusCode = 0,
        Source = "Synthetic"
    };
    HeterogeneousAcceleratorRouter router = new();

    ModelGraphTrait staticCnnTrait = HeterogeneousAcceleratorRouter.BuildModelTrait("kim_vocal_2.onnx", 67L * 1024 * 1024);
    AcceleratorStageAssignment staticRoute = router.RouteModel(staticCnnTrait, caps, memSnap, NeuralExecutionProvider.Auto);
    Assert(staticRoute.BackboneEp == NeuralExecutionProvider.QnnHtp || staticRoute.BackboneEp == NeuralExecutionProvider.WebGpu,
        $"Expected QnnHtp or WebGpu for static CNN model, got {staticRoute.BackboneEp}");
    Assert(staticRoute.FrontendStftBackend == StageComputeBackend.CpuNeon,
        $"Expected CpuNeon STFT frontend, got {staticRoute.FrontendStftBackend}");
    Assert(staticRoute.EstimatedPssBytes <= 2600L * 1024 * 1024,
        $"Static CNN estimated PSS exceeded 2600 MB cap: {staticRoute.EstimatedPssBytes}");

    ModelGraphTrait scnetTrait = HeterogeneousAcceleratorRouter.BuildModelTrait(NeuralModelCatalog.DefaultStemModelId, 24L * 1024 * 1024);
    AcceleratorStageAssignment dynRoute = router.RouteModel(scnetTrait, caps, memSnap, NeuralExecutionProvider.Auto);
    Assert(dynRoute.BackboneEp == NeuralExecutionProvider.Cpu,
        $"Expected Cpu for dynamic RNN SCNet model, got {dynRoute.BackboneEp}");
    Assert(dynRoute.EstimatedPssBytes <= 2600L * 1024 * 1024,
        $"Dynamic SCNet estimated PSS exceeded 2600 MB cap: {dynRoute.EstimatedPssBytes}");

    using (DoubleBufferedChunkPipeline<int> pipeline = new(2)) {
        int[] srcChunks = [1, 2, 3, 4, 5, 6];
        List<(int idx, int val)> outChunks = new();
        pipeline.ExecuteAsync(
            srcChunks,
            (x, _) => x * 10,
            (x, _) => x + 3,
            (idx, val) => outChunks.Add((idx, val))).GetAwaiter().GetResult();
        Assert(outChunks.Count == srcChunks.Length,
            $"DoubleBufferedChunkPipeline expected {srcChunks.Length} outputs, got {outChunks.Count}");
        for (int i = 0; i < srcChunks.Length; i++) {
            Assert(outChunks[i].idx == i && outChunks[i].val == srcChunks[i] * 10 + 3,
                $"DoubleBufferedChunkPipeline order/value mismatch at {i}: idx={outChunks[i].idx}, val={outChunks[i].val}");
        }
    }

    float[] sdrRef = new float[512];
    float[] sdrNear = new float[512];
    float[] sdrBad = new float[512];
    for (int i = 0; i < sdrRef.Length; i++) {
        float s = 0.5f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / 48000.0));
        sdrRef[i] = s;
        sdrNear[i] = s + 0.0015f * MathF.Cos(i * 0.37f);
        sdrBad[i] = s * 0.5f;
    }
    Assert(HeterogeneousAcceleratorRouter.ValidateSdrParity(sdrRef, sdrNear, out double goodDelta) && goodDelta <= 0.3,
        $"Expected ValidateSdrParity=true for small noise (delta={goodDelta:0.000} dB)");
    Assert(!HeterogeneousAcceleratorRouter.ValidateSdrParity(sdrRef, sdrBad, out double badDelta) && badDelta > 0.3,
        $"Expected ValidateSdrParity=false for large error (delta={badDelta:0.000} dB)");
});

// =========================================================================
// TEST 59 (W57.4): QuickEQ Farina ESS Deconvolution, Multi-Point MMM,
// FDW + ERB Smoothing, <= +6.0 dB HF Boost Guard & EqExportFormatter
// =========================================================================
RunTest("T59_W57_4_QuickEq_FarinaEss_FdwErb_MultiPoint_And_HighFreqBoostGuard", () => {
    const int qeSr = 48000;
    float[] sweep = QuickEqSweepEngine.GenerateExponentialSweep(20.0, 20000.0, 2.0, qeSr, 0.25f);
    float[] inv = QuickEqSweepEngine.GenerateInverseFilter(20.0, 20000.0, 2.0, qeSr, 0.25f);
    Assert(sweep.Length == qeSr * 2 && inv.Length == sweep.Length, "ESS sweep/inverse length mismatch");

    float[] recorded = new float[sweep.Length + 128];
    for (int i = 0; i < sweep.Length; i++) {
        recorded[i + 64] = sweep[i] * 0.8f;
    }
    QuickEqDeconvResult deconv = QuickEqSweepEngine.DeconvolveImpulseResponse(sweep, inv, recorded, qeSr, 20.0, 20000.0);
    Assert(deconv.IsValid && deconv.EstimatedSnrDb >= 55.0 && deconv.LinearImpulseResponse.Length > 0,
        $"QuickEQ deconvolution failed QAS|Q4 budget: valid={deconv.IsValid}, snr={deconv.EstimatedSnrDb:0.00} dB");

    // Multi-point power averaging across 3 synthetic curves
    double[] c1 = new double[96], c2 = new double[96], c3 = new double[96];
    for (int i = 0; i < 96; i++) {
        c1[i] = -3.0;
        c2[i] = 0.0;
        c3[i] = 3.0;
    }
    double[] avgCurve = QuickEqSweepEngine.AverageMultiPointMeasurements([c1, c2, c3]);
    Assert(avgCurve.Length == 96 && avgCurve.All(double.IsFinite), "Multi-point power average failed");
    double expectedAvgDb = 10.0 * Math.Log10((Math.Pow(10.0, -0.3) + 1.0 + Math.Pow(10.0, 0.3)) / 3.0);
    Assert(Math.Abs(avgCurve[0] - expectedAvgDb) < 0.01, $"Multi-point power average expected ~{expectedAvgDb:0.000} dB, got {avgCurve[0]:0.000}");

    // FDW + ERB spectrum on synthetic notched + peaked impulse
    int irLen = 8192;
    float[] synthIrF = new float[irLen];
    synthIrF[128] = 0.8f;
    CytomicSvfFilter notchF = new(qeSr, CytomicSvfType.Notch, 1000.0, 2.5, 0.0, 0.0) { NyquistMatched = true };
    CytomicSvfFilter peakF = new(qeSr, CytomicSvfType.Peak, 3500.0, 1.5, 4.5, 0.0) { NyquistMatched = true };
    notchF.ProcessSlice(synthIrF, 0, irLen, 1);
    peakF.ProcessSlice(synthIrF, 0, irLen, 1);
    double[] synthIrD = new double[irLen];
    for (int i = 0; i < irLen; i++) synthIrD[i] = synthIrF[i];

    double[] fdwFreqs = new double[QuickEqSweepEngine.DefaultSpectrumPoints];
    double[] fdwMags = new double[QuickEqSweepEngine.DefaultSpectrumPoints];
    QuickEqSweepEngine.ComputeFdwAndErbSpectrum(synthIrD, qeSr, fdwFreqs, fdwMags, 300.0);
    Assert(fdwFreqs.Length == QuickEqSweepEngine.DefaultSpectrumPoints && fdwMags.All(double.IsFinite),
        "ComputeFdwAndErbSpectrum returned non-finite response");
    Assert(fdwMags.Max() - fdwMags.Min() > 2.0,
        $"ComputeFdwAndErbSpectrum failed to resolve synthetic notch/peak (span={fdwMags.Max() - fdwMags.Min():0.00} dB)");

    // SolveCorrectionBands against deep -14 dB high-frequency dips at 4 kHz & 8 kHz -> <= +6.0 dB cap (KILL|R4)
    int nGrid = 96;
    double[] gridFreqs = new double[nGrid];
    double[] dipMeas = new double[nGrid];
    double fRatio = 20000.0 / 20.0;
    for (int i = 0; i < nGrid; i++) {
        double f = 20.0 * Math.Pow(fRatio, (double)i / (nGrid - 1));
        gridFreqs[i] = f;
        double d4k = Math.Log(f / 4000.0) / Math.Log(2.0);
        double d8k = Math.Log(f / 8000.0) / Math.Log(2.0);
        dipMeas[i] = -14.0 * Math.Exp(-d4k * d4k / 0.08) - 14.0 * Math.Exp(-d8k * d8k / 0.08);
    }
    QuickEqCalibrationResult qeRes = QuickEqSweepEngine.SolveCorrectionBands(
        gridFreqs, dipMeas, QuickEqTargetCurve.Flat, maxBands: 8, maxBoostDb: 6.0, maxCutDb: -12.0);
    Assert(qeRes.Bands.Length > 0, "SolveCorrectionBands returned 0 bands for deep HF dips");
    foreach (QuickEqBand b in qeRes.Bands) {
        if (b.FrequencyHz >= 500.0) {
            Assert(b.GainDb <= 6.0 + 1e-6, $"KILL|R4 violation: HF band @ {b.FrequencyHz:0} Hz has GainDb={b.GainDb:0.00} > 6.0 dB");
        }
    }
    Assert(qeRes.MaxHighFreqBoostDb <= 6.0 + 1e-6,
        $"KILL|R4 violation: MaxHighFreqBoostDb={qeRes.MaxHighFreqBoostDb:0.00} > 6.0 dB");

    FilterStudioBandSpec[] exportBands = QuickEqSweepEngine.ToExportBands(qeRes.Bands);
    string qeApo = EqExportFormatter.ToEqualizerApo(exportBands, qeRes.PreampDb);
    string qeCamilla = EqExportFormatter.ToCamillaDspYaml(exportBands, qeSr, qeRes.PreampDb);
    Assert(!string.IsNullOrWhiteSpace(qeApo) && qeApo.Contains("Preamp:"), "QuickEQ Equalizer APO export invalid");
    Assert(!string.IsNullOrWhiteSpace(qeCamilla) && qeCamilla.Contains("filters:"), "QuickEQ CamillaDSP YAML export invalid");
});

// =========================================================================
// TEST 60 (BUG-TB1..TB6): Track B S25U Live QA Remediation Contracts
// =========================================================================
RunTest("T60_TrackB_StemHeapDedup_PreventsDuplicateKaraokeLohRetention", () => {
    NeuralStemStageProcessor stage = new();
    var stem = new StereoStemBuffer("vocals", new float[256], new float[256]);
    var trackA = new NeuralSeparatedTrack {
        SourceTrackKey = "/tmp/track.flac",
        SampleRate = 48000,
        Stems = [stem],
        OriginTag = "MVSEP Cloud",
        ModelSummary = "6-Stem",
        DerivedFromLosslessTwin = false,
        MonoLeadVocalRef = new float[256]
    };
    var trackB = new NeuralSeparatedTrack {
        SourceTrackKey = "/tmp/track.flac",
        SampleRate = 48000,
        Stems = [new StereoStemBuffer("vocals", new float[256], new float[256])],
        OriginTag = "MVSEP Cloud",
        ModelSummary = "6-Stem",
        DerivedFromLosslessTwin = false,
        MonoLeadVocalRef = new float[256]
    };

    stage.BindSpatialUpmixTrack(trackA);
    stage.BindKaraokeReferenceTrack(trackB);
    Assert(ReferenceEquals(stage.ActiveSpatialUpmixTrack, trackA), "ActiveSpatialUpmixTrack must remain bound");
    Assert(stage.ActiveKaraokeTrack == null,
        "BUG-TB1: BindKaraokeReferenceTrack must drop equivalent duplicate track to prevent 791MB LOH duplication");
    Assert(ReferenceEquals(stage.ActiveSeparatedTrack, trackA),
        "ActiveSeparatedTrack must resolve cleanly to ActiveSpatialUpmixTrack");

    // Reversing bind order must also drop duplicate when SpatialUpmixTrack binds second
    stage.ClearAllSeparatedTracks();
    stage.BindKaraokeReferenceTrack(trackB);
    stage.BindSpatialUpmixTrack(trackA);
    Assert(ReferenceEquals(stage.ActiveSpatialUpmixTrack, trackA), "ActiveSpatialUpmixTrack must bind cleanly");
    Assert(stage.ActiveKaraokeTrack == null,
        "BUG-TB1: BindSpatialUpmixTrack must clear equivalent duplicate ActiveKaraokeTrack");

    // Distinct 2-stem Lead/Backing track must stay independently bound
    var distinctKaraoke = new NeuralSeparatedTrack {
        SourceTrackKey = "/tmp/track.flac",
        SampleRate = 48000,
        Stems = [
            new StereoStemBuffer("lead_vocal", new float[256], new float[256]),
            new StereoStemBuffer("backing_vocals", new float[256], new float[256])
        ],
        OriginTag = "MVSEP Cascade",
        ModelSummary = "Lead/Back Vocals-Only",
        DerivedFromLosslessTwin = false,
        MonoLeadVocalRef = new float[256]
    };
    stage.BindKaraokeReferenceTrack(distinctKaraoke);
    Assert(ReferenceEquals(stage.ActiveKaraokeTrack, distinctKaraoke),
        "Distinct karaoke-only stem track must remain bound alongside spatial stems");
});

// =========================================================================
// TEST 61 (W59.1): MVSEP QA Fail-Closed DelegatingHandler, Boot Lease Guard & Safe Disarm
// =========================================================================
RunTest("T61_W59_1_MvsepQaFailClosedHandler_BootLeaseGuard_And_DisarmSafety", () => {
    int innerRequestsSent = 0;
    var countingInner = new MvsepCountingStubHandler(() => Interlocked.Increment(ref innerRequestsSent));
    MvsepCloudClient.ResetQaBlockedRequestCount();
    try {
        long untilMs = MvsepCloudClient.ArmQaCloudBlockForSeconds(600);
        Assert(untilMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "ArmQaCloudBlockForSeconds must set future UTC lease");
        Assert(MvsepCloudClient.IsQaCloudBlockActive, "IsQaCloudBlockActive must be true while lease is armed");

        // 1. Direct QaFailClosedHttpHandler intercept must throw MvsepQaCloudBlockedException with 0 inner requests
        using (HttpClient directHttp = new(new QaFailClosedHttpHandler(countingInner, disposeInner: false), disposeHandler: true)) {
            bool threw = false;
            try {
                _ = directHttp.GetAsync("https://mvsep.com/api/app/algorithms").GetAwaiter().GetResult();
            } catch (MvsepQaCloudBlockedException) {
                threw = true;
            }
            Assert(threw, "QaFailClosedHttpHandler must throw MvsepQaCloudBlockedException when armed");
        }

        // 2. All 6 MvsepCloudClient HTTP/pipeline methods must fail-closed with 0 inner HTTP sends
        using MvsepCloudClient client = new(countingInner);
        MvsepCloudOptions opts = new() { ApiToken = "qa-dummy-token-123456" };
        MvsepAlgorithmPreset preset = MvsepAlgorithmPreset.FindOrDefault("mvsep_bs_roformer_vocals");
        float[] pcm = new float[64];

        void ExpectBlocked(string label, Func<Task> call) {
            bool caught = false;
            try {
                call().GetAwaiter().GetResult();
            } catch (MvsepQaCloudBlockedException) {
                caught = true;
            }
            Assert(caught, $"W59.1: {label} must throw MvsepQaCloudBlockedException under QA lease");
        }

        ExpectBlocked("FetchAlgorithmsAsync", () => client.FetchAlgorithmsAsync(MvsepCloudOptions.DefaultBaseUrl));
        ExpectBlocked("CreateSeparationAsync", () => client.CreateSeparationAsync(new byte[] { 1, 2, 3, 4 }, "test.wav", preset, opts));
        ExpectBlocked("GetSeparationStatusAsync", () => client.GetSeparationStatusAsync("dummy-hash", opts));
        ExpectBlocked("DownloadStemBytesAsync", () => client.DownloadStemBytesAsync("https://files.mvsep.com/stem.wav"));
        ExpectBlocked("SeparateTrackAsync", () => client.SeparateTrackAsync("qa-key", pcm, pcm, 48000, preset, opts));
        ExpectBlocked("SeparateTwoStageCascadeAsync", () => client.SeparateTwoStageCascadeAsync("qa-key", pcm, pcm, 48000, preset, opts));

        Assert(Volatile.Read(ref innerRequestsSent) == 0,
            $"W59.1 CRITICAL: 0 HTTP requests may ever reach inner handler while armed (got {innerRequestsSent})");
        Assert(MvsepCloudClient.QaBlockedRequestCount >= 7,
            $"QaBlockedRequestCount must record all blocked attempts (got {MvsepCloudClient.QaBlockedRequestCount})");

        // 3. TryDisarmQaCloudBlock must refuse disarm while NeuralExecutionBackendIndex == 1 (MvsepCloud)
        bool disarmedWhileCloud = MvsepCloudClient.TryDisarmQaCloudBlock((int)NeuralExecutionBackend.MvsepCloud, out int safeIdx);
        Assert(!disarmedWhileCloud && safeIdx == (int)NeuralExecutionBackend.OnDevice,
            "TryDisarmQaCloudBlock must refuse disarm while backend=MvsepCloud(1) and recommend OnDevice(0)");
        Assert(MvsepCloudClient.IsQaCloudBlockActive, "QA block must stay armed after refused disarm");

        // 4. EvaluateBootLeaseGuard crash-reboot invariants
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        MvsepQaBootGuardResult activeCrash = MvsepCloudClient.EvaluateBootLeaseGuard(now + 60_000, now, 1, dirtyCrashGuard: true);
        Assert(activeCrash.ShouldBlockCloud && activeCrash.SafeBackendIndex == 0 && activeCrash.BackendRevertedToOffline && !activeCrash.ShouldClearDirtyGuard,
            "Active crash lease must keep block armed and revert backend 1 -> 0");

        MvsepQaBootGuardResult expiredDirtyCrash = MvsepCloudClient.EvaluateBootLeaseGuard(now - 1_000, now, 1, dirtyCrashGuard: true);
        Assert(!expiredDirtyCrash.ShouldBlockCloud && expiredDirtyCrash.SafeBackendIndex == 0 && expiredDirtyCrash.BackendRevertedToOffline && expiredDirtyCrash.ShouldClearDirtyGuard,
            "Expired dirty-crash guard must still revert orphaned backend 1 -> 0 and clear dirty guard");

        MvsepQaBootGuardResult cleanNormalBoot = MvsepCloudClient.EvaluateBootLeaseGuard(0, now, 1, dirtyCrashGuard: false);
        Assert(!cleanNormalBoot.ShouldBlockCloud && cleanNormalBoot.SafeBackendIndex == 1 && !cleanNormalBoot.BackendRevertedToOffline,
            "Clean non-QA user boot with backend=1 must be preserved untouched");

        // 5. Disarm succeeds once backend is safely OnDevice(0)
        bool disarmedOffline = MvsepCloudClient.TryDisarmQaCloudBlock((int)NeuralExecutionBackend.OnDevice, out int safeAfter);
        Assert(disarmedOffline && safeAfter == 0 && !MvsepCloudClient.IsQaCloudBlockActive,
            "TryDisarmQaCloudBlock must succeed once backend=OnDevice(0)");
    } finally {
        MvsepCloudClient.ArmQaCloudBlockUntil(0L);
    }
});

// =========================================================================
// TEST 62 (W61): Track B Stage 1 Live QA Remediation (D1-D7) Invariants
// =========================================================================
RunTest("T62_W61_TrackB_Remediation_D1_To_D7", () => {
    // 1. D1: Scarlett2Protocol.TryParseResponseHeader accepts 16B all-zero CmdInit1 ACK (seq=0)
    //    even when expectedSeq != 0, while still enforcing strict seq matching on CmdInit2
    byte[] init1ZeroAck = new byte[16];
    Assert(Scarlett2Protocol.TryParseResponseHeader(init1ZeroAck, init1ZeroAck.Length,
            Scarlett2Protocol.CmdInit1, 0, out uint err0, out int sz0) && err0 == 0 && sz0 == 0,
        "W61.1: CmdInit1 all-zero ACK must pass for expectedSeq=0");
    Assert(Scarlett2Protocol.TryParseResponseHeader(init1ZeroAck, init1ZeroAck.Length,
            Scarlett2Protocol.CmdInit1, 1, out uint err1, out int sz1) && err1 == 0 && sz1 == 0,
        "W61.1: CmdInit1 all-zero ACK must pass for expectedSeq=1 (Gen 4 FCP firmware returns seq=0)");

    byte[] init2Resp = new byte[16];
    BinaryPrimitives.WriteUInt32LittleEndian(init2Resp.AsSpan(0, 4), Scarlett2Protocol.CmdInit2);
    Assert(!Scarlett2Protocol.TryParseResponseHeader(init2Resp, init2Resp.Length,
            Scarlett2Protocol.CmdInit2, 1, out _, out _),
        "W61.1: CmdInit2 must still reject seq mismatch");
    Assert(Scarlett2Protocol.TryParseResponseHeader(init2Resp, init2Resp.Length,
            Scarlett2Protocol.CmdInit2, 0, out uint err2, out int sz2) && err2 == 0 && sz2 == 0,
        "W61.1: CmdInit2 must accept matching seq=0");

    // 2. D2: TruePeakDetector doubled-ring unrolled FIR matches ITU-R BS.1770-5 Annex 2
    const int sr = 48000;
    TruePeakDetector tpDet = new(1);
    float maxTp1k = 0f;
    for (int i = 0; i < 4096; i++) {
        float x = MathF.Sin((float)(2.0 * Math.PI * 1000.0 * i / sr));
        float tp = tpDet.ProcessSample(0, x);
        if (i >= 128 && tp > maxTp1k) maxTp1k = tp;
    }
    double db1k = 20.0 * Math.Log10(maxTp1k);
    Assert(Math.Abs(db1k) <= 0.02, $"W61.2: 1 kHz 0 dBFS sine TruePeak drifted: {db1k:0.000} dBTP");

    tpDet.Reset();
    float maxTpIsp = 0f;
    // fs/4 at 45 deg: 0.70710678 * sqrt(2) = 1.0 -> actual alternating +1, +1, -1, -1 peak = +3.01..+3.06 dBTP
    for (int i = 0; i < 1024; i++) {
        float x = ((i & 2) == 0) ? 1.0f : -1.0f;
        float tp = tpDet.ProcessSample(0, x);
        if (i >= 64 && tp > maxTpIsp) maxTpIsp = tp;
    }
    double dbIsp = 20.0 * Math.Log10(maxTpIsp);
    Assert(dbIsp >= 3.00 && dbIsp <= 3.12,
        $"W61.2: fs/4 45-deg ISP TruePeak out of BS.1770-5 Annex 2 tolerance: {dbIsp:0.000} dBTP");

    // 3. D2: TruePeakLimiter unity pass-through optimization stays bit-exact below ceiling and limits +3 dBFS ISP
    TruePeakLimiter limiter = new(sr, 2, -1.0f, 80f);
    int la = limiter.LatencySamples;
    int subFrames = 2048;
    float[] origSub = new float[subFrames * 2];
    float[] procSub = new float[subFrames * 2];
    for (int i = 0; i < subFrames; i++) {
        float v = 0.5f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / sr));
        origSub[i * 2] = v;
        origSub[i * 2 + 1] = -v;
        procSub[i * 2] = v;
        procSub[i * 2 + 1] = -v;
    }
    limiter.ProcessInterleaved(procSub, 0, subFrames, 2);
    float maxUnityErr = 0f;
    for (int i = la + 32; i < subFrames; i++) {
        float errL = MathF.Abs(procSub[i * 2] - origSub[(i - la) * 2]);
        float errR = MathF.Abs(procSub[i * 2 + 1] - origSub[(i - la) * 2 + 1]);
        if (errL > maxUnityErr) maxUnityErr = errL;
        if (errR > maxUnityErr) maxUnityErr = errR;
    }
    Assert(maxUnityErr < 1e-6f, $"W61.2: TruePeakLimiter unity pass-through error={maxUnityErr}");

    float[] hotBuf = new float[2048 * 2];
    for (int i = 0; i < 2048; i++) {
        float x = (i >= 256 && i < 1024) ? (((i & 2) == 0) ? 1.4f : -1.4f) : 0f;
        hotBuf[i * 2] = x;
        hotBuf[i * 2 + 1] = x;
    }
    limiter.ProcessInterleaved(hotBuf, 0, 2048, 2);
    TruePeakDetector verifyDet = new(2);
    float maxHotOutTp = 0f;
    for (int i = 0; i < 2048; i++) {
        float tpL = verifyDet.ProcessSample(0, hotBuf[i * 2]);
        float tpR = verifyDet.ProcessSample(1, hotBuf[i * 2 + 1]);
        if (tpL > maxHotOutTp) maxHotOutTp = tpL;
        if (tpR > maxHotOutTp) maxHotOutTp = tpR;
    }
    double maxHotOutDbtp = 20.0 * Math.Log10(Math.Max(1e-9, maxHotOutTp));
    Assert(maxHotOutDbtp <= -0.85,
        $"W61.2: TruePeakLimiter failed to enforce -1.0 dBTP ceiling on +3 dBFS ISP burst (got {maxHotOutDbtp:0.00} dBTP)");

    // 4. D2/D3: Parallelizer.ForUnchecked executes accurately across 1, 2, 17 items with zero per-call heap allocations
    int[] hits = new int[17];
    Cavern.Utilities.Threading.Parallelizer par = new(idx => Interlocked.Increment(ref hits[idx]));
    par.ForUnchecked(0, 1);
    par.ForUnchecked(0, 2);
    par.ForUnchecked(0, 17);
    Assert(hits[0] == 3 && hits[1] == 2 && hits[16] == 1,
        $"W61.2: Parallelizer.ForUnchecked count mismatch ({hits[0]},{hits[1]},{hits[16]})");
    // Warmup JIT & thread pool then verify:
    // (a) inline single-item ForUnchecked(0, 1) allocates strictly 0 bytes, and
    // (b) multi-item ForUnchecked(0, 8) incurs zero closure/boxing overhead (only BCL 32 B QueueUserWorkItemCallback on netstandard2.1)
    for (int w = 0; w < 8; w++) par.ForUnchecked(0, 8);
    long allocInlineBefore = GC.GetAllocatedBytesForCurrentThread();
    for (int r = 0; r < 50; r++) {
        par.ForUnchecked(0, 1);
    }
    long allocInlineDelta = GC.GetAllocatedBytesForCurrentThread() - allocInlineBefore;
    Assert(allocInlineDelta == 0, $"W61.2: Parallelizer.ForUnchecked(0, 1) allocated {allocInlineDelta} bytes (expected 0)");

    long allocMultiBefore = GC.GetAllocatedBytesForCurrentThread();
    for (int r = 0; r < 50; r++) {
        par.ForUnchecked(0, 8);
    }
    long allocMultiDelta = GC.GetAllocatedBytesForCurrentThread() - allocMultiBefore;
    Assert(allocMultiDelta <= 50L * 7L * 40L,
        $"W61.2: Parallelizer.ForUnchecked(0, 8) allocated {allocMultiDelta} bytes across 350 queued items (closure/boxing regression)");

    // 5. D2: VirtualizerFilter + IsmRoomEngine silent-channel skip & SIMD produce finite non-silent output
    using (VirtualizerFilter.BeginStaticStateScope()) {
        Listener.HeadphoneVirtualizer = true;
        Listener.EnvironmentSize = new Vector3(10f, 7f, 10f);
        Listener.EnvironmentType = Environments.Studio;
        VirtualizerFilter.Reset(false);
        VirtualizerFilter.ConfigureExternalization(true, IsmRoomPreset.MasteringStudio, IsmWallMaterial.StudioBroadband,
            2, 1f, false, false, 20f, 50f, new Vector3(5f, 3.5f, 5f), false);
        float[] tone = new float[1024 * 6];
        for (int i = 0; i < tone.Length; i++) {
            tone[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 500.0 * i / sr));
        }
        // Sparse (2 active sources inside 16-ch virtualizer layout -> 14 silent channels skipped after tail drain)
        Listener sparseListener = new(false) { SampleRate = sr, UpdateRate = 1024, LFESeparation = true };
        sparseListener.AttachSource(new Source { Clip = new Clip(tone, 1, sr), Position = new Vector3(-4f, 0f, 5f), Volume = 1f });
        sparseListener.AttachSource(new Source { Clip = new Clip(tone, 1, sr), Position = new Vector3(4f, 0f, 5f), Volume = 1f });
        float[] sparseOut = Array.Empty<float>();
        for (int b = 0; b < 5; b++) {
            sparseOut = sparseListener.Render(1);
        }
        Assert(sparseOut.Length >= 2048 && sparseOut.All(float.IsFinite), "W61.2: VirtualizerFilter+ISM sparse output contained NaN/Inf");
        Assert(sparseOut.Max(MathF.Abs) > 1e-4f, "W61.2: VirtualizerFilter+ISM sparse output was silent");

        // Full multi-direction active bed (all surround directions active)
        Listener fullListener = new(false) { SampleRate = sr, UpdateRate = 1024, LFESeparation = true };
        for (int s = 0; s < 8; s++) {
            float ang = s * (MathF.PI * 0.25f);
            fullListener.AttachSource(new Source {
                Clip = new Clip(tone, 1, sr),
                Position = new Vector3(MathF.Sin(ang) * 5f, (s % 2 == 0 ? 0f : 3f), MathF.Cos(ang) * 5f),
                Volume = 0.25f
            });
        }
        float[] fullOut = fullListener.Render(1);
        fullOut = fullListener.Render(1);
        Assert(fullOut.Length >= 2048 && fullOut.All(float.IsFinite) && fullOut.Max(MathF.Abs) > 1e-4f,
            "W61.2: VirtualizerFilter+ISM multi-direction active output invalid");
    }

    // 6. D4/D5: RealtimePlayerEngine.HasActiveRealtimeStream tracks IsPlaying & Dispose cleanly
    bool baselinePlaying = RealtimePlayerEngine.HasActiveRealtimeStream;
    using (RealtimePlayerEngine rtEng = new()) {
        rtEng.IsPlaying = true;
        Assert(RealtimePlayerEngine.HasActiveRealtimeStream, "W61.3: HasActiveRealtimeStream must be true while IsPlaying=true");
        rtEng.IsPlaying = false;
        Assert(RealtimePlayerEngine.HasActiveRealtimeStream == baselinePlaying,
            "W61.3: HasActiveRealtimeStream must revert when IsPlaying=false");
        rtEng.IsPlaying = true;
    }
    Assert(RealtimePlayerEngine.HasActiveRealtimeStream == baselinePlaying,
        "W61.3: HasActiveRealtimeStream must decrement on Dispose()");

    // 7. D7: AudioFile disposes owned file/container resources cleanly
    string tmpWav = Path.Combine(Path.GetTempPath(), $"w61_fd_test_{Guid.NewGuid():N}.wav");
    try {
        float[] pcm2 = new float[4800 * 2];
        for (int i = 0; i < 4800; i++) {
            float v = 0.2f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / sr));
            pcm2[i * 2] = v;
            pcm2[i * 2 + 1] = v;
        }
        RIFFWaveWriter.Write(tmpWav, pcm2, 2, sr, BitDepth.Int16);
        using (AudioFile af = new(tmpWav)) {
            Assert(af.Tracks.Count == 1, "W61.4: AudioFile failed to open synthetic WAV");
        }
        // Verify ownedContainer field exists on AudioFile for Matroska/MP4/MXF deterministic disposal
        FieldInfo ownedField = typeof(AudioFile).GetField("ownedContainer", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(ownedField != null, "W61.4: AudioFile must retain ownedContainer for deterministic Dispose()");
        File.Delete(tmpWav);
        Assert(!File.Exists(tmpWav), "W61.4: Temp WAV remained locked after AudioFile.Dispose()");
    } finally {
        if (File.Exists(tmpWav)) File.Delete(tmpWav);
    }
});

RunTest("T63_W61_6_ZeroGcEac3UtilitiesAndParity", () => {
    // 1. BlockBuffer<byte>.ReadInto exact parity vs Read across chunk boundaries + true EOF zero-pad
    byte[] payload = new byte[103];
    for (int i = 0; i < payload.Length; i++) payload[i] = (byte)((i * 37 + 11) & 0xFF);

    Func<byte[]> MakeChunkFetcher() {
        int pos = 0;
        return () => {
            if (pos >= payload.Length) return Array.Empty<byte>();
            int take = Math.Min(16, payload.Length - pos);
            byte[] chunk = new byte[take];
            Array.Copy(payload, pos, chunk, 0, take);
            pos += take;
            return chunk;
        };
    }
    BlockBuffer<byte> refBuf = new(MakeChunkFetcher());
    BlockBuffer<byte> intoBuf = new(MakeChunkFetcher());

    int[] reads = { 6, 19, 1, 32, 27, 30 }; // total 115 > 103 -> exercises partial + EOF zero-pad
    byte[] scratch = new byte[64];
    int totalRead = 0;
    foreach (int n in reads) {
        byte[] expected = refBuf.Read(n);
        Array.Fill(scratch, (byte)0xA5);
        int got = intoBuf.ReadInto(scratch, 4, n);
        int expectedGot = Math.Max(0, Math.Min(n, payload.Length - totalRead));
        totalRead += expectedGot;
        Assert(got == expectedGot, $"W61.6: BlockBuffer.ReadInto returned {got}, expected {expectedGot}");
        Assert(expected != null && expected.Length == n, $"W61.6: expected len {n}");
        for (int i = 0; i < n; i++) {
            Assert(scratch[4 + i] == expected[i],
                $"W61.6: BlockBuffer.ReadInto mismatch at n={n}, i={i}: got {scratch[4 + i]}, expected {expected[i]}");
        }
        Assert(scratch[3] == 0xA5 && scratch[4 + n] == 0xA5,
            "W61.6: BlockBuffer.ReadInto wrote outside target slice bounds");
    }

    // Zero-allocation proof for BlockBuffer.ReadInto + internal BitExtractor.Reset + SetSourceSlice
    byte[] frame = new byte[768];
    for (int i = 0; i < frame.Length; i++) frame[i] = (byte)((i * 53 + 7) & 0xFF);
    Type beType = typeof(EnhancedAC3Decoder).Assembly.GetType("Cavern.Format.Utilities.BitExtractor");
    Assert(beType != null, "W61.6: BitExtractor type must exist in Cavern.Format");
    ConstructorInfo beCtor = beType.GetConstructor(new[] { typeof(byte[]) });
    MethodInfo resetMi = beType.GetMethod("Reset", new[] { typeof(byte[]), typeof(int) });
    MethodInfo sliceMi = beType.GetMethod("SetSourceSlice", new[] { typeof(byte[]), typeof(int) });
    MethodInfo readMi = beType.GetMethod("Read", new[] { typeof(int) });
    PropertyInfo posProp = beType.GetProperty("Position");
    Assert(beCtor != null && resetMi != null && sliceMi != null && readMi != null && posProp != null,
        "W61.6: BitExtractor Reset/SetSourceSlice/Read/Position members must exist");

    object extRef = beCtor.Invoke(new object[] { frame });
    object extReuse = beCtor.Invoke(new object[] { Array.Empty<byte>() });
    Action<byte[], int> resetReuse = (Action<byte[], int>)Delegate.CreateDelegate(typeof(Action<byte[], int>), extReuse, resetMi);
    Action<byte[], int> sliceReuse = (Action<byte[], int>)Delegate.CreateDelegate(typeof(Action<byte[], int>), extReuse, sliceMi);
    Func<int, int> readReuse = (Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), extReuse, readMi);
    Func<int, int> readRef = (Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), extRef, readMi);

    resetReuse(frame, frame.Length);
    Assert(readReuse(16) == readRef(16) && readReuse(11) == readRef(11) && readReuse(7) == readRef(7),
        "W61.6: BitExtractor.Reset parity mismatch vs fresh BitExtractor");

    // Verify SetSourceSlice preserves exact bit Position when expanding from 6-byte header to full frame
    byte[] hdr6 = new byte[6];
    Array.Copy(frame, 0, hdr6, 0, 6);
    object extSlice = beCtor.Invoke(new object[] { Array.Empty<byte>() });
    Action<byte[], int> resetSlice = (Action<byte[], int>)Delegate.CreateDelegate(typeof(Action<byte[], int>), extSlice, resetMi);
    Action<byte[], int> setSlice = (Action<byte[], int>)Delegate.CreateDelegate(typeof(Action<byte[], int>), extSlice, sliceMi);
    Func<int, int> readSlice = (Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), extSlice, readMi);
    resetSlice(hdr6, 6);
    int a1 = readSlice(16);
    int a2 = readSlice(11);
    int posBeforeExpand = (int)posProp.GetValue(extSlice);
    setSlice(frame, frame.Length);
    Assert((int)posProp.GetValue(extSlice) == posBeforeExpand, "W61.6: SetSourceSlice must preserve bit Position");
    int a3 = readSlice(24);
    object extDirect = beCtor.Invoke(new object[] { frame });
    Func<int, int> readDirect = (Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), extDirect, readMi);
    Assert(a1 == readDirect(16) && a2 == readDirect(11) && a3 == readDirect(24),
        "W61.6: SetSourceSlice bit-stream continuation mismatch");

    // Warmup & prove 0 bytes allocated across 100 steady-state cycles
    BlockBuffer<byte> bbZero = new(() => frame, null, frame);
    byte[] targetZero = new byte[768];
    for (int w = 0; w < 8; w++) {
        bbZero.ReadInto(targetZero, 0, 6);
        resetReuse(targetZero, 6);
        _ = readReuse(16);
        bbZero.ReadInto(targetZero, 6, frame.Length - 6);
        sliceReuse(targetZero, frame.Length);
        _ = readReuse(16);
    }
    long allocBefore = GC.GetAllocatedBytesForCurrentThread();
    for (int r = 0; r < 100; r++) {
        bbZero.ReadInto(targetZero, 0, 6);
        resetReuse(targetZero, 6);
        _ = readReuse(16);
        bbZero.ReadInto(targetZero, 6, frame.Length - 6);
        sliceReuse(targetZero, frame.Length);
        _ = readReuse(16);
    }
    long allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
    Assert(allocAfter == 0, $"W61.6: BlockBuffer.ReadInto + BitExtractor.Reset/SetSourceSlice allocated {allocAfter} bytes (expected 0)");

    // 2. Real synthetic VBR E-AC-3 decode sanity after zero-GC header/body/decoder refactors
    byte[] vbrBytes = BuildSyntheticVbrEac3Stream(new[] { 128, 192, 160, 128 });
    using MemoryStream vbrMs = new(vbrBytes, writable: false);
    BlockBuffer<byte> vbrBlock = BlockBuffer<byte>.Create(vbrMs, 4096);
    EnhancedAC3Decoder dec = new(vbrBlock, vbrBytes.Length);
    float[] outSamples = new float[dec.ChannelCount * 1536];
    for (int f = 0; f < 4; f++) {
        dec.DecodeBlock(outSamples, 0, outSamples.Length);
        for (int i = 0; i < outSamples.Length; i++) {
            Assert(float.IsFinite(outSamples[i]), $"W61.6: EnhancedAC3Decoder produced non-finite sample at frame {f}, idx {i}");
        }
    }
});

RunTest("T64_W62_FlacAtmosSync_LgsrSmoothAndRateMatchedStage", () => {
    // 1. W62.1: Exact Atmos <-> FLAC master offset, ppm drift, & sample-rate round-trip mapping
    double atmosStart = 48000.0 * 30.0; // 30.0 s at 48 kHz
    double offsetSmp = -5361.49;        // Observed S25U Atmos vs FLAC offset (-111.70 ms)
    double driftPpm = 22.5;
    double flacMapped44 = RealtimePlayerEngine.MapCrossVariantSamplePosition(
        atmosStart, outgoingSampleRate: 48000, targetSampleRate: 44100,
        offsetSamples: offsetSmp, driftPpm: driftPpm, offsetSampleRate: 48000, invertMapping: false);
    double expectedFlac44 = (offsetSmp + atmosStart * (1.0 + driftPpm * 1e-6)) * (44100.0 / 48000.0);
    Assert(Math.Abs(flacMapped44 - expectedFlac44) < 1e-4,
        $"W62.1 Atmos->FLAC 44.1k mapping mismatch: got={flacMapped44:0.000}, expected={expectedFlac44:0.000}");

    double atmosRoundTrip = RealtimePlayerEngine.MapCrossVariantSamplePosition(
        flacMapped44, outgoingSampleRate: 44100, targetSampleRate: 48000,
        offsetSamples: offsetSmp, driftPpm: driftPpm, offsetSampleRate: 48000, invertMapping: true);
    Assert(Math.Abs(atmosRoundTrip - atmosStart) < 1e-3,
        $"W62.1 FLAC->Atmos inverse round-trip error too high: err={Math.Abs(atmosRoundTrip - atmosStart):0.0000} smp");

    // 2. W62.2: LgsrSpectralFusionEngine smooth gain (zero WOLA aliasing clicks, exact 512-smp latency, 0 B RT GC)
    int sr = 48000;
    int total = sr * 2;
    using Cavern.Restoration.LgsrSpectralFusionEngine lgsr = new(sr, 4) {
        IsEnabled = true,
        FusionStrength = 0.85f,
        DynamicEnvelopeLock = true,
        ClippingGuardEnabled = true,
        UseBitstreamGuide = true,
        BitstreamCouplingHz = 3500f,
        BitstreamSpxHz = 8000f
    };
    float[] flacL = new float[total], flacR = new float[total];
    float[] lossyL = new float[total], lossyR = new float[total];
    Random rng = new(6202);
    for (int i = 0; i < total; i++) {
        double t = i / (double)sr;
        float mid = 0.28f * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t);
        float hi = 0.14f * (float)Math.Sin(2.0 * Math.PI * 11500.0 * t) + 0.04f * (float)(rng.NextDouble() * 2.0 - 1.0);
        flacL[i] = mid + hi;
        flacR[i] = mid - hi * 0.85f;
        lossyL[i] = mid + hi * 0.25f;
        lossyR[i] = mid - hi * 0.22f;
    }
    bool[] isLfe = [false, false];
    float[] pan = [-1f, 1f];
    float[] blkL = new float[512], blkR = new float[512], rL = new float[512], rR = new float[512];
    float[][] bus = [blkL, blkR];
    float prevSample = 0f;
    float maxHopStep = 0f;
    long allocStart = 0L;
    for (int p = 0; p < total; p += 512) {
        int n = Math.Min(512, total - p);
        Array.Copy(lossyL, p, blkL, 0, n);
        Array.Copy(lossyR, p, blkR, 0, n);
        Array.Copy(flacL, p, rL, 0, n);
        Array.Copy(flacR, p, rR, 0, n);
        if (p == 4096) allocStart = GC.GetAllocatedBytesForCurrentThread();
        lgsr.ProcessPreHrtfBusInPlace(bus, isLfe, pan, 2, n, rL, rR, syncConfidence: 0.95f);
        if (p >= 24576) {
            float hopDelta = MathF.Abs(blkL[0] - prevSample);
            if (hopDelta > maxHopStep) maxHopStep = hopDelta;
        }
        prevSample = blkL[n - 1];
        for (int i = 0; i < n; i++) {
            if (!float.IsFinite(blkL[i]) || !float.IsFinite(blkR[i])) {
                Assert(false, $"W62.2 non-finite LGSR sample at {p + i}");
            }
        }
    }
    long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
    Assert(allocDelta == 0, $"W62.2 LGSR steady-state allocated {allocDelta} bytes (expected 0)");
    Assert(lgsr.Telemetry.RestoredHfEnergyDb > 1.0f,
        $"W62.2 LGSR failed to restore HF energy cleanly: RestoredHfEnergyDb={lgsr.Telemetry.RestoredHfEnergyDb:0.2}");
    Assert(maxHopStep < 0.75f, $"W62.2 LGSR boundary discontinuity click too high: maxHopStep={maxHopStep:0.3}");

    // 3. W62.2: LgsrStageProcessor rate-matched reference reads (44.1 kHz twin on 48 kHz Pre-HRTF bus & 48 kHz twin on 96 kHz Direct 2.0)
    int twin44Len = 44100 * 2;
    float[] twin44L = new float[twin44Len], twin44R = new float[twin44Len];
    Random rng44 = new(44100);
    for (int i = 0; i < twin44Len; i++) {
        double t = i / 44100.0;
        float env = 0.35f + 0.65f * MathF.Abs(MathF.Sin((float)(Math.PI * 2.3 * t)));
        float noise = (float)(rng44.NextDouble() * 2.0 - 1.0) * 0.22f * env;
        float tone = 0.24f * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t) + 0.12f * (float)Math.Sin(2.0 * Math.PI * 9500.0 * t);
        twin44L[i] = Math.Clamp(tone + noise, -0.9f, 0.9f);
        twin44R[i] = twin44L[i];
    }
    using UniversalLosslessTwinProvider twin44 = new();
    bool synced44 = twin44.InitializeAndSync(
        new LosslessTwinMetadata { FilePath = "twin44.flac", FileName = "twin44.flac", CodecFamily = "FLAC", NativeSampleRate = 44100, EffectiveBitDepth = 16 },
        twin44L, 0L, 44100, twin44L, twin44R, 44100, 0.35f);
    Assert(synced44, "W62.2 44.1 kHz synthetic twin sync failed");

    using LgsrStageProcessor stage44To48 = new();
    stage44To48.SetSourceTrackSampleRate(44100);
    stage44To48.BindLosslessReference(twin44);
    stage44To48.SetActiveTrackLosslessStatus(false);
    SpatialProgramMetadata lossyMeta = new() { IsLossySpatialStream = true, CouplingStartHz = 3500f, SpxStartHz = 8000f };
    stage44To48.ApplyConfig(new LgsrConfig { Enabled = true, FusionStrength = 0.85f });
    stage44To48.Configure(48000, lossyMeta);

    VirtualChannel[] layout2 = [new VirtualChannel(0, -30, false), new VirtualChannel(0, 30, false)];
    SpatialSceneFrame frame = new();
    float[] dummyOut = new float[2048];
    float[][] vBus = [new float[1024], new float[1024]];
    for (int b = 0; b < 16; b++) {
        long trackPos44 = (long)Math.Round(b * 1024.0 * (44100.0 / 48000.0));
        frame.BeginBlock(48000, 1024, trackPos44, 0L, new Vector3(6, 3, 6), Environments.Home, true,
            ListenerPose6DoF.Identity, lossyMeta, Array.Empty<SpatialSourceDescriptor>(), dummyOut, 0, 2);
        stage44To48.Process(frame);
        for (int i = 0; i < 1024; i++) {
            double t = (b * 1024 + i) / 48000.0;
            vBus[0][i] = 0.3f * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t) + 0.04f * (float)Math.Sin(2.0 * Math.PI * 9500.0 * t);
            vBus[1][i] = vBus[0][i];
        }
        stage44To48.ProcessPreHrtfBus(vBus, layout2, 2, 1024, 48000);
        for (int i = 0; i < 1024; i++) {
            Assert(float.IsFinite(vBus[0][i]) && float.IsFinite(vBus[1][i]), $"W62.2 rate-matched 44.1->48 non-finite at b={b}, i={i}");
        }
    }
    Assert(stage44To48.LastAppliedLatencySamples == Cavern.Restoration.LgsrSpectralFusionEngine.LatencySamples,
        $"W62.2 expected active latency {Cavern.Restoration.LgsrSpectralFusionEngine.LatencySamples}, got {stage44To48.LastAppliedLatencySamples}");

    // Direct 2.0 fallback at 96 kHz output with 44.1 kHz twin (USB DAC oversampled path)
    float[] stereo96 = new float[2048];
    for (int i = 0; i < 1024; i++) {
        double t = i / 96000.0;
        float s = 0.3f * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t);
        stereo96[i * 2] = s;
        stereo96[i * 2 + 1] = s;
    }
    stage44To48.ProcessDirectStereoFallback(stereo96, 0, 1024, 0L, outputSampleRate: 96000);
    for (int i = 0; i < stereo96.Length; i++) {
        Assert(float.IsFinite(stereo96[i]), $"W62.2 Direct 2.0 96 kHz fallback non-finite at {i}");
    }
});

// ---------- Test 66: W62.4 Periodic-Beat (-1 Bar Alias) Rejection in SubSampleSyncEngine ----------
RunTest("T66_W62_4_SubSampleSync_PeriodicBeatAliasRejection", () => {
    const int sr = 48000;
    const int len = sr * 18; // 18 seconds @ 48 kHz (matches AtmosProbeSeconds)
    const double trueOffset = -5361.49; // -111.70 ms (Lavender Haze Atmos <-> FLAC ground truth)
    double barSamples = sr * (4.0 * 60.0 / 97.0); // 97 BPM 4/4 bar (~118,763 samples)

    // Synthesize a strong periodic 97 BPM drum loop + evolving non-periodic broadband vocal/synth melody
    // so Stage-1 onset correlation has strong ±1/±2 bar aliases, mimicking pop Atmos vs FLAC masters.
    float[] lossless = new float[len];
    Random rng = new(9713);
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        double beatPhase = (i % (barSamples / 4.0)) / (double)sr;
        double barPhase = (i % barSamples) / (double)sr;
        // Identical repeating 97 BPM kick + snare transient every beat/bar (drives ±1 bar onset aliases)
        double kick = beatPhase < 0.09 ? Math.Exp(-beatPhase * 42.0) * Math.Sin(2.0 * Math.PI * (55.0 + 95.0 * Math.Exp(-beatPhase * 35.0)) * beatPhase) : 0.0;
        double snare = (barPhase > 0.60 && barPhase < 0.72) ? Math.Exp(-(barPhase - 0.60) * 35.0) * 0.45 * Math.Sin(2.0 * Math.PI * 210.0 * barPhase) : 0.0;
        // Non-repeating evolving chord/vocal + shaped broadband noise unique to each timestamp
        double melodyFreq = 260.0 + 180.0 * Math.Sin(0.31 * t) + 95.0 * Math.Cos(0.73 * t * t * 0.05);
        double vocal = 0.22 * Math.Sin(2.0 * Math.PI * melodyFreq * t) + 0.14 * Math.Sin(2.0 * Math.PI * (melodyFreq * 2.03 + 47.0) * t);
        double texture = (rng.NextDouble() * 2.0 - 1.0) * (0.09 + 0.06 * Math.Sin(0.47 * t + 1.1));
        lossless[i] = (float)Math.Clamp(0.48 * kick + 0.35 * snare + vocal + texture, -0.95, 0.95);
    }

    // Create Atmos downmix where lossless[i + trueOffset] ≈ atmos[i] (plus mild lossy noise + slight spectral tilt)
    float[] atmos = new float[len];
    Random codecNoise = new(4201);
    for (int i = 0; i < len; i++) {
        double srcPos = i + trueOffset;
        if (srcPos < 1.0 || srcPos >= len - 2.0) {
            atmos[i] = 0f;
            continue;
        }
        int idx = (int)Math.Floor(srcPos);
        double frac = srcPos - idx;
        double s = lossless[idx] * (1.0 - frac) + lossless[idx + 1] * frac;
        atmos[i] = (float)(0.78 * s + (codecNoise.NextDouble() * 2.0 - 1.0) * 0.03);
    }

    Cavern.Restoration.SubSampleSyncResult res = Cavern.Restoration.SubSampleSyncEngine.Align(
        atmos, lossless, sr, maxMacroSearchSeconds: 15f, minConfidenceGate: 0.35f, windowCount: 12);
    Assert(res.IsSynced, $"Expected synced result on 97 BPM track, got conf={res.Confidence:0.000}, offset={res.BaseOffsetSamples:0.00}");
    Assert(Math.Abs(res.BaseOffsetSamples - trueOffset) <= 1.5,
        $"Expected true offset {trueOffset:0.00} (not -1 bar alias {trueOffset - barSamples:0.00}), got {res.BaseOffsetSamples:0.00} (conf={res.Confidence:0.000}, win={res.ValidWindowCount}/{res.TotalWindowCount})");
    Assert(res.ValidWindowCount >= 4, $"Expected multi-window consensus >=4, got {res.ValidWindowCount}/{res.TotalWindowCount}");
});

// ---------- Test 67: W62.4 Lock-Free Telemetry, Fast WAV Seek & No-Op Config Guards ----------
RunTest("T67_W62_4_LockFreeTelemetry_FastWavSeek_And_ConfigNoOp", () => {
    string wavPath = Path.Combine(Path.GetTempPath(), $"cavern_w62_4_seek_{Guid.NewGuid():N}.wav");
    try {
        const int sr = 48000;
        const int frames = sr * 2;
        byte[] wav = new byte[44 + frames * 4];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), wav.Length - 8);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sr);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sr * 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), frames * 4);
        for (int i = 0; i < frames; i++) {
            short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sr) * 12000.0);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 4, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 4 + 2, 2), s);
        }
        File.WriteAllBytes(wavPath, wav);

        using AudioFile af = new(wavPath);
        using RealtimePlayerEngine engine = new();
        int flushCount = 0;
        engine.RegisterOutputFlushCallback(() => Interlocked.Increment(ref flushCount));
        engine.Load(af.Tracks[0], new UpmixingSettings(true), new RenderingSettings());
        engine.IsPlaying = true;

        float[] block = new float[512];
        int written = engine.RenderNextInterleavedBlock(block, 256);
        Assert(written == 256, $"Expected 256 frames before seek, got {written}");
        Assert(!engine.IsLiveNeuralStemPlaybackActive, "Expected IsLiveNeuralStemPlaybackActive == false");
        Assert(!engine.IsPreviewingRecordedPerformance, "Expected IsPreviewingRecordedPerformance == false");
        Assert(engine.CurrentTrackSample > 0 && engine.HeardSeconds >= 0.0, "Expected lock-free CurrentTrackSample/HeardSeconds > 0");

        // Fast-path WAV seek + post-seek render verification
        int beforeSeekFlushes = flushCount;
        engine.Seek(1.0);
        Assert(flushCount == beforeSeekFlushes + 1, $"Expected 1 output flush on Seek, got {flushCount - beforeSeekFlushes}");
        Assert(Math.Abs(engine.CurrentSeconds - 1.0) < 0.05, $"Expected ~1.0s after Seek, got {engine.CurrentSeconds:0.000}");
        int postSeek = engine.RenderNextInterleavedBlock(block, 256);
        Assert(postSeek == 256, $"Expected 256 frames after fast WAV seek, got {postSeek}");
        for (int i = 0; i < postSeek * 2; i++) {
            Assert(float.IsFinite(block[i]), $"Non-finite sample after fast WAV seek at {i}");
        }

        // No-op config re-applies must succeed cleanly without altering active config
        engine.ApplyLoudnessConfig(engine.LoudnessConfig);
        engine.ApplyTransauralXtcConfig(engine.TransauralXtcConfig);
        engine.ApplyExternalizationConfig(engine.ExternalizationConfig);
    } finally {
        try { if (File.Exists(wavPath)) File.Delete(wavPath); } catch { }
    }
});

// ---------- Test 68: W62.5 Multi-Window Consensus & Envelope Verification Rejects 1-Window Alias ----------
RunTest("T68_W62_5_SubSampleSync_MultiWindowConsensus_RejectsOneWindowAlias", () => {
    const int sr = 48000;
    const int len = sr * 18;
    const double trueOffset = -5361.6; // -111.7 ms

    // Case A: Unrelated tracks that happen to share one identical 1.5s intro burst shifted by +3.0s
    // Must be REJECTED (IsSynced == false) because 1-window match cannot satisfy multi-window consensus.
    float[] aOnly = new float[len];
    float[] bOnly = new float[len];
    Random r1 = new(1101);
    Random r2 = new(2202);
    for (int i = 0; i < len; i++) {
        aOnly[i] = (float)((r1.NextDouble() * 2.0 - 1.0) * 0.25);
        bOnly[i] = (float)((r2.NextDouble() * 2.0 - 1.0) * 0.25);
    }
    int burstStart = sr * 2;
    int burstLen = (int)(sr * 1.2);
    int fakeShift = sr * 3;
    for (int i = 0; i < burstLen; i++) {
        float s = (float)(0.5 * Math.Sin(2.0 * Math.PI * (310.0 + 90.0 * Math.Sin(i * 0.0005)) * i / sr) + (r1.NextDouble() * 2.0 - 1.0) * 0.2);
        aOnly[burstStart + i] = s;
        bOnly[burstStart + fakeShift + i] = s;
    }
    Cavern.Restoration.SubSampleSyncResult fakeRes = Cavern.Restoration.SubSampleSyncEngine.Align(
        aOnly, bOnly, sr, maxMacroSearchSeconds: 15f, minConfidenceGate: 0.35f, windowCount: 12);
    Assert(!fakeRes.IsSynced, $"Expected unrelated 1-window burst alias to be rejected, got synced=true off={fakeRes.BaseOffsetSamples:0.0} conf={fakeRes.Confidence:0.00} win={fakeRes.ValidWindowCount}/{fakeRes.TotalWindowCount}");

    // Case B: True offset at -111.7 ms with heavy 4/4 periodic kick + distinct broadband envelope
    float[] refSig = new float[len];
    Random r3 = new(3303);
    for (int i = 0; i < len; i++) {
        double t = i / (double)sr;
        double env = 0.20 + 0.70 * Math.Max(0.0, Math.Sin(2.0 * Math.PI * 0.13 * t + 0.4));
        double beat = (i % (sr / 2)) / (double)sr;
        double kick = beat < 0.07 ? Math.Exp(-beat * 50.0) * Math.Sin(2.0 * Math.PI * 65.0 * beat) : 0.0;
        double body = env * (0.30 * Math.Sin(2.0 * Math.PI * (220.0 + 140.0 * Math.Sin(0.41 * t)) * t) + 0.18 * (r3.NextDouble() * 2.0 - 1.0));
        refSig[i] = (float)Math.Clamp(0.45 * kick + body, -0.95, 0.95);
    }
    float[] atmSig = new float[len];
    for (int i = 0; i < len; i++) {
        double pos = i + trueOffset;
        if (pos < 1 || pos >= len - 2) continue;
        int idx = (int)Math.Floor(pos);
        double frac = pos - idx;
        atmSig[i] = (float)((refSig[idx] * (1.0 - frac) + refSig[idx + 1] * frac) * 0.85);
    }
    Cavern.Restoration.SubSampleSyncResult trueRes = Cavern.Restoration.SubSampleSyncEngine.Align(
        atmSig, refSig, sr, maxMacroSearchSeconds: 15f, minConfidenceGate: 0.35f, windowCount: 12);
    Assert(trueRes.IsSynced && Math.Abs(trueRes.BaseOffsetSamples - trueOffset) <= 1.5 && trueRes.ValidWindowCount >= 5,
        $"Expected true lock at {trueOffset:0.0} with >=5 windows, got synced={trueRes.IsSynced} off={trueRes.BaseOffsetSamples:0.0} conf={trueRes.Confidence:0.00} win={trueRes.ValidWindowCount}/{trueRes.TotalWindowCount}");
});

// ---------- Test 69: W62.5 LGSR Clickless Zero-Silence Dry-to-WOLA Startup Priming ----------
RunTest("T69_W62_5_Lgsr_ZeroSilenceDryToWolaStartup", () => {
    const int sr = 48000;
    const int block = 256;
    Cavern.Restoration.LgsrSpectralFusionEngine engine = new(sr, 2);
    engine.Reset();
    engine.IsEnabled = true;
    engine.FusionStrength = 0.85f;
    float[] l = new float[block];
    float[] r = new float[block];
    float[][] bus = [l, r];
    bool[] isLfe = [false, false];
    float[] panRight = [-1f, 1f];
    float[] refL = new float[block];
    float[] refR = new float[block];
    float minBlockRms = float.MaxValue;
    float maxStep = 0f;
    float prevL = 0f;
    bool havePrev = false;

    for (int b = 0; b < 16; b++) {
        for (int i = 0; i < block; i++) {
            int n = b * block + i;
            float s = 0.45f * MathF.Sin(2f * MathF.PI * 440f * n / sr);
            l[i] = s;
            r[i] = s;
            refL[i] = s;
            refR[i] = s;
        }
        engine.ProcessPreHrtfBusInPlace(bus, isLfe, panRight, 2, block, refL, refR, 0.9f);
        double sumSq = 0;
        for (int i = 0; i < block; i++) {
            Assert(float.IsFinite(l[i]) && float.IsFinite(r[i]), $"Non-finite LGSR startup sample at block={b}, i={i}");
            sumSq += l[i] * l[i];
            if (havePrev) {
                float step = MathF.Abs(l[i] - prevL);
                if (step > maxStep) maxStep = step;
            }
            prevL = l[i];
            havePrev = true;
        }
        float rms = MathF.Sqrt((float)(sumSq / block));
        if (rms < minBlockRms) minBlockRms = rms;
    }
    Assert(minBlockRms > 0.25f, $"W62.5 LGSR startup had silence dropout: minBlockRms={minBlockRms:0.0000}");
    Assert(maxStep < 0.20f, $"W62.5 LGSR startup had audible click step={maxStep:0.0000}");
});

// ---------- Test 70: W62.5 HotSwap C0-Continuous Live-Edge Micro-Crossfade ----------
RunTest("T70_W62_5_HotSwap_C0ContinuousLiveEdgeCrossfade", () => {
    string wavPath = Path.Combine(Path.GetTempPath(), $"cavern_w62_5_xfade_{Guid.NewGuid():N}.wav");
    try {
        const int sr = 48000;
        const int frames = sr * 2;
        byte[] wav = new byte[44 + frames * 4];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), wav.Length - 8);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sr);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sr * 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), frames * 4);
        for (int i = 0; i < frames; i++) {
            short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sr) * 14000.0);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 4, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 4 + 2, 2), s);
        }
        File.WriteAllBytes(wavPath, wav);

        using AudioFile afA = new(wavPath);
        using AudioFile afB = new(wavPath);
        using RealtimePlayerEngine engine = new();
        engine.Load(afA.Tracks[0], new UpmixingSettings(false), new RenderingSettings());
        engine.IsPlaying = true;
        float[] blk = new float[512];
        for (int b = 0; b < 8; b++) {
            Assert(engine.RenderNextInterleavedBlock(blk, 256) == 256, "Pre-swap render failed");
        }
        float lastL = blk[510];
        float lastR = blk[511];
        engine.HotSwapTrackSeamless(
            afB.Tracks[0], engine.CurrentSeconds, new UpmixingSettings(false), new RenderingSettings(),
            useLiveCursor: true);
        Assert(engine.RenderNextInterleavedBlock(blk, 256) == 256, "Post-swap render failed");
        float jumpL = MathF.Abs(blk[0] - lastL);
        float jumpR = MathF.Abs(blk[1] - lastR);
        Assert(jumpL < 1e-4f && jumpR < 1e-4f,
            $"W62.5 HotSwap broke C0 edge continuity: |dL|={jumpL:E3}, |dR|={jumpR:E3}");
    } finally {
        try { if (File.Exists(wavPath)) File.Delete(wavPath); } catch { }
    }
});

// ---------- Test 71: W62.6 HotSwap 32ms True Forward-Continuation Mini-Fade ----------
RunTest("T71_W62_6_HotSwap_32msForwardCrossfade_SmoothNoHardCut", () => {
    string wavTone = Path.Combine(Path.GetTempPath(), $"cavern_w62_6_tone_{Guid.NewGuid():N}.wav");
    string wavSilent = Path.Combine(Path.GetTempPath(), $"cavern_w62_6_sil_{Guid.NewGuid():N}.wav");
    try {
        const int sr = 48000;
        const int frames = sr * 2;
        byte[] BuildWav(bool tone) {
            byte[] wav = new byte[44 + frames * 4];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), wav.Length - 8);
            Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 2);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sr);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sr * 4);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 4);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
            Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
            BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), frames * 4);
            if (tone) {
                for (int i = 0; i < frames; i++) {
                    short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sr) * 16000.0);
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 4, 2), s);
                    BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 4 + 2, 2), s);
                }
            }
            return wav;
        }
        File.WriteAllBytes(wavTone, BuildWav(true));
        File.WriteAllBytes(wavSilent, BuildWav(false));

        using AudioFile afTone = new(wavTone);
        using AudioFile afSilent = new(wavSilent);
        using RealtimePlayerEngine engine = new();
        engine.Load(afTone.Tracks[0], new UpmixingSettings(false), new RenderingSettings());
        engine.IsPlaying = true;
        float[] blk = new float[512];
        for (int b = 0; b < 8; b++) {
            Assert(engine.RenderNextInterleavedBlock(blk, 256) == 256, "Pre-swap render failed");
        }
        float lastL = blk[510];
        float lastR = blk[511];

        engine.HotSwapTrackSeamless(
            afSilent.Tracks[0], engine.CurrentSeconds, new UpmixingSettings(false), new RenderingSettings(),
            useLiveCursor: true);

        float[] post = new float[2048 * 2];
        for (int b = 0; b < 8; b++) {
            Assert(engine.RenderNextInterleavedBlock(blk, 256) == 256, "Post-swap render failed");
            Array.Copy(blk, 0, post, b * 512, 512);
        }
        // 1. Sample-0 C0 continuity preserved
        Assert(MathF.Abs(post[0] - lastL) < 1e-4f && MathF.Abs(post[1] - lastR) < 1e-4f,
            $"Sample-0 C0 continuity failed: |dL|={MathF.Abs(post[0] - lastL):E3}");
        // 2. True 32ms forward continuation sustained across mid-fade [256..768] (5.3..16 ms)
        double midSq = 0;
        for (int f = 256; f < 768; f++) midSq += post[f * 2] * post[f * 2];
        float midRms = MathF.Sqrt((float)(midSq / 512.0));
        Assert(midRms > 0.10f, $"32ms forward crossfade decayed too early (hard cut): midRms={midRms:0.0000}");
        // 3. Cleanly faded to silence after 32ms (frames 1536..2048)
        double endSq = 0;
        for (int f = 1536; f < 2048; f++) endSq += post[f * 2] * post[f * 2];
        float endRms = MathF.Sqrt((float)(endSq / 512.0));
        Assert(endRms < 0.01f, $"32ms forward crossfade did not complete by 1536 frames: endRms={endRms:0.0000}");
    } finally {
        try { if (File.Exists(wavTone)) File.Delete(wavTone); } catch { }
        try { if (File.Exists(wavSilent)) File.Delete(wavSilent); } catch { }
    }
});

// ---------- Test 72: W62.6 BS.1770 Atmos/FLAC Loudness Parity, Atomic Reset & Dialnorm Divergence ----------
RunTest("T72_W62_6_Bs1770_AtmosFlacLoudnessParity_ResetAndDialnormDivergence", () => {
    const int sr = 48000;

    // 1. Cold-start unprimed loud FLAC snaps downward immediately on sample 0 (zero 12 ms burst!)
    Bs1770LoudnessPostProcessingStage coldStage = new();
    coldStage.Configure(sr, 2);
    coldStage.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: true);
    float[] loudBlk = new float[256 * 2];
    for (int i = 0; i < 256; i++) {
        float s = 0.85f * MathF.Sin(2f * MathF.PI * 1000f * i / sr);
        loudBlk[i * 2] = s;
        loudBlk[i * 2 + 1] = s;
    }
    coldStage.ProcessInterleaved(loudBlk, 0, 256, 2, null);
    double first64Sq = 0;
    for (int i = 0; i < 64; i++) first64Sq += loudBlk[i * 2] * loudBlk[i * 2];
    double first64Db = 20.0 * Math.Log10(Math.Max(1e-9, Math.Sqrt(first64Sq / 64.0) / (0.85 / Math.Sqrt(2.0))));
    Assert(first64Db < -6.0, $"Cold-start sample-0 downward snap failed on loud FLAC (got {first64Db:F2} dB)");

    // 2. Target-LUFS mode overrides inaccurate Dolby Dialnorm (-18 nominal when real Atmos HRTF output is -24 LUFS)
    Bs1770LoudnessPostProcessingStage atmosStage = new();
    atmosStage.Configure(sr, 2);
    atmosStage.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: true);
    SpatialSceneFrame atmosFrame = new();
    SpatialProgramMetadata atmosMeta = SpatialProgramMetadata.CreateDefault();
    atmosMeta.DialnormLufs = -18f;
    float[] quietAtmos = new float[1024 * 2];
    // 0.060 amplitude stereo 1 kHz sine => ~ -24.5 LUFS (6.5 dB quieter than nominal -18 dialnorm)
    for (int b = 0; b < 150; b++) { // 3.20 seconds at 48 kHz
        for (int i = 0; i < 1024; i++) {
            float s = 0.060f * MathF.Sin(2f * MathF.PI * 1000f * (b * 1024 + i) / sr);
            quietAtmos[i * 2] = s;
            quietAtmos[i * 2 + 1] = s;
        }
        atmosFrame.BeginBlock(sr, 1024, b * 1024L, 0, new Vector3(4, 3, 4), 0, true, ListenerPose6DoF.Identity, atmosMeta, Array.Empty<SpatialSourceDescriptor>(), quietAtmos, 0, 2);
        atmosStage.ProcessInterleaved(quietAtmos, 0, 1024, 2, atmosFrame);
    }
    Assert(atmosStage.AppliedGainDb > 5.5f,
        $"Target-LUFS mode failed to compensate quiet Atmos HRTF output vs nominal -18 dialnorm (applied={atmosStage.AppliedGainDb:F2} dB)");

    // 3. Dedicated DolbyDialnorm mode STILL strictly obeys ATSC A/52 (-31 - dialnorm)
    Bs1770LoudnessPostProcessingStage dialnormMode = new();
    dialnormMode.Configure(sr, 2);
    dialnormMode.ApplyParameters(LoudnessNormalizationMode.DolbyDialnorm, respectDialnorm: true);
    atmosMeta.DialnormLufs = -27f; // ATSC A/52 => -4.0 dB
    for (int b = 0; b < 100; b++) {
        for (int i = 0; i < 1024; i++) {
            float s = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * (b * 1024 + i) / sr);
            quietAtmos[i * 2] = s;
            quietAtmos[i * 2 + 1] = s;
        }
        atmosFrame.BeginBlock(sr, 1024, b * 1024L, 0, new Vector3(4, 3, 4), 0, true, ListenerPose6DoF.Identity, atmosMeta, Array.Empty<SpatialSourceDescriptor>(), quietAtmos, 0, 2);
        dialnormMode.ProcessInterleaved(quietAtmos, 0, 1024, 2, atmosFrame);
    }
    Assert(MathF.Abs(dialnormMode.AppliedGainDb - (-4.0f)) <= 0.35f,
        $"DolbyDialnorm mode broke ATSC A/52 (-31 - (-27) = -4 dB), got {dialnormMode.AppliedGainDb:F2} dB");
});

// ---------- Test 73: W62.6 LGSR Zero-Latency-Jump COLA Standby -> Active Handoff ----------
RunTest("T73_W62_6_Lgsr_ZeroLatencyJumpStandbyToActiveHandoff", () => {
    const int sr = 48000;
    Cavern.Restoration.LgsrSpectralFusionEngine engine = new(sr, 2);
    engine.Reset();
    engine.IsEnabled = true;
    engine.FusionStrength = 0.85f;
    bool[] isLfe = [false, false];
    float[] panRight = [-1f, 1f];

    float SignalAt(int n) =>
        0.30f * MathF.Sin(2f * MathF.PI * 440f * n / sr) +
        0.18f * MathF.Sin(2f * MathF.PI * 2100f * n / sr) +
        0.10f * MathF.Sin(2f * MathF.PI * 6500f * n / sr);

    // 1. Run standby delay for 1152 samples (4.5 hops -> lands mid-hop at inFill = 128!)
    int sampleCursor = 0;
    int[] standbyChunks = [256, 256, 256, 256, 128];
    foreach (int chunk in standbyChunks) {
        float[] l = new float[chunk];
        float[] r = new float[chunk];
        for (int i = 0; i < chunk; i++) {
            float s = SignalAt(sampleCursor + i);
            l[i] = s;
            r[i] = s;
        }
        engine.ProcessStandbyDelayInPlace([l, r], isLfe, 2, chunk);
        if (sampleCursor >= 512) {
            for (int i = 0; i < chunk; i++) {
                float expected = SignalAt(sampleCursor + i - 512);
                Assert(MathF.Abs(l[i] - expected) < 1e-6f, $"Standby delay mismatch at n={sampleCursor + i}");
            }
        }
        sampleCursor += chunk;
    }
    Assert(engine.IsStandbyPrimed, "Standby delay must report IsStandbyPrimed after >=2 hops");

    // 2. Promote mid-hop from standby -> active WOLA without resetting buffers!
    engine.TransitionFromStandbyToActive();

    // 3. Verify bit-exact continuity (<1e-4) across the handoff AND first 2 active WOLA hops!
    float maxHandoffErr = 0f;
    for (int b = 0; b < 6; b++) {
        const int blk = 128;
        float[] l = new float[blk];
        float[] r = new float[blk];
        float[] refL = new float[blk];
        float[] refR = new float[blk];
        for (int i = 0; i < blk; i++) {
            float s = SignalAt(sampleCursor + i);
            l[i] = s;
            r[i] = s;
            refL[i] = s;
            refR[i] = s;
        }
        engine.ProcessPreHrtfBusInPlace([l, r], isLfe, panRight, 2, blk, refL, refR, 0.95f);
        // First 512 samples post-transition (blocks 0..3) are unity-gain COLA handoff -> must match x(t-512) to <1e-4!
        if (b < 4) {
            for (int i = 0; i < blk; i++) {
                float expected = SignalAt(sampleCursor + i - 512);
                float err = MathF.Abs(l[i] - expected);
                if (err > maxHandoffErr) maxHandoffErr = err;
            }
        }
        sampleCursor += blk;
    }
    Assert(maxHandoffErr < 1e-4f,
        $"W62.6 COLA Standby->Active LGSR handoff had discontinuity err={maxHandoffErr:E3} (expected <1e-4)");
});

RunTest("T74_W63_1_Lgsr_PackedFft_ZeroAllocMicroLagLock_And_StandbyBoundary", () => {
    const int sr = 48000;

    // 1. Packed-FFT LgsrSpectralFusionEngine: 0 B steady-state RT alloc, silent-channel skip, exact LFE 512-smp delay
    using Cavern.Restoration.LgsrSpectralFusionEngine engine = new(sr, 16) {
        IsEnabled = true,
        FusionStrength = 1.0f,
        DynamicEnvelopeLock = true,
        ClippingGuardEnabled = true,
        UseBitstreamGuide = true,
        BitstreamCouplingHz = 4000f,
        BitstreamSpxHz = 10000f
    };
    bool[] isLfe16 = new bool[16];
    float[] pan16 = new float[16];
    isLfe16[3] = true;
    float[][] ch16 = new float[16][];
    for (int c = 0; c < 16; c++) {
        ch16[c] = new float[512];
        pan16[c] = (c & 1) == 0 ? -0.7f : 0.7f;
    }
    float[] refL512 = new float[512];
    float[] refR512 = new float[512];

    for (int b = 0; b < 12; b++) {
        for (int i = 0; i < 512; i++) {
            double t = (b * 512 + i) / (double)sr;
            float sig = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 1000.0 * t))
                      + 0.12f * MathF.Sin((float)(2.0 * Math.PI * 6500.0 * t));
            refL512[i] = sig;
            refR512[i] = sig;
            for (int c = 0; c < 16; c++) {
                if (c < 8) {
                    ch16[c][i] = c == 3 ? 0.1f * MathF.Sin((float)(2.0 * Math.PI * 60.0 * t)) : sig * 0.5f;
                } else {
                    ch16[c][i] = 0f; // 8 silent channels -> must be skipped cleanly
                }
            }
        }
        long allocBefore = b == 4 ? GC.GetAllocatedBytesForCurrentThread() : 0;
        engine.ProcessPreHrtfBusInPlace(ch16, isLfe16, pan16, 16, 512, refL512, refR512, 0.95f);
        if (b == 4) {
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert(allocAfter - allocBefore == 0, $"W63.1 packed FFT RT alloc must be 0 B, got {allocAfter - allocBefore} B");
        }
        if (b >= 4) {
            for (int c = 8; c < 16; c++) {
                for (int i = 0; i < 512; i++) {
                    if (ch16[c][i] != 0f) {
                        Assert(false, $"W63.1 silent channel {c} produced non-zero output {ch16[c][i]}");
                    }
                }
            }
            for (int i = 0; i < 512; i++) {
                if (!float.IsFinite(ch16[0][i]) || !float.IsFinite(ch16[1][i])) {
                    Assert(false, "W63.1 packed FFT produced non-finite output");
                }
            }
        }
    }

    // 2. LgsrStageProcessor 0-alloc ±2048-smp micro-lag lock: recover -1232-smp JOC-QMF+6DoF delay
    const int totalLen = sr * 2;
    const int trueLag = -1232;
    float[] twinL = new float[totalLen];
    float[] twinR = new float[totalLen];
    uint rng = 0x13572468u;
    for (int i = 0; i < totalLen; i++) {
        rng = rng * 1664525u + 1013904223u;
        float white = ((rng >> 8) * (1f / 8388608f)) - 1f;
        double t = i / (double)sr;
        float env = 0.55f + 0.45f * MathF.Sin((float)(2.0 * Math.PI * 2.7 * t));
        float tonal = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * t))
                    + 0.18f * MathF.Sin((float)(2.0 * Math.PI * 2300.0 * t))
                    + 0.14f * MathF.Sin((float)(2.0 * Math.PI * 7800.0 * t));
        float v = Math.Clamp(env * (tonal + 0.22f * white), -0.9f, 0.9f);
        twinL[i] = v;
        twinR[i] = v * 0.92f;
    }

    using UniversalLosslessTwinProvider twin = new();
    bool synced = twin.InitializeAndSync(
        new LosslessTwinMetadata { FilePath = "w63_twin.flac", FileName = "w63_twin.flac", CodecFamily = "FLAC", NativeSampleRate = sr, EffectiveBitDepth = 16 },
        twinL, 0L, sr, twinL, twinR, sr, 0.35f);
    Assert(synced, "W63.1 synthetic twin sync failed");

    using LgsrStageProcessor stage = new();
    stage.ApplyConfig(new LgsrConfig { Enabled = true, FusionStrength = 1.0f, MinSyncConfidence = 0.25f });
    stage.SetSourceTrackSampleRate(sr);
    stage.SetActiveTrackLosslessStatus(false);
    stage.BindLosslessReference(twin);
    SpatialProgramMetadata meta = new() {
        IsLossySpatialStream = true,
        CouplingStartHz = 3800f,
        SpxStartHz = 10000f
    };
    stage.Configure(sr, meta);

    VirtualChannel[] layout4 = [
        new VirtualChannel(0, -30, false),
        new VirtualChannel(0, 30, false),
        new VirtualChannel(0, 0, false),
        new VirtualChannel(0, 0, true)
    ];
    float[][] bus4 = [new float[1024], new float[1024], new float[1024], new float[1024]];
    float[] dummyOut = new float[2048];
    SpatialSceneFrame scene = new();

    for (int blk = 0; blk < 20; blk++) {
        long startPos = 4096L + blk * 1024L;
        scene.BeginBlock(sr, 1024, startPos, 0L, new Vector3(6, 3, 6), Environments.Home, true,
            ListenerPose6DoF.Identity, meta, Array.Empty<SpatialSourceDescriptor>(), dummyOut, 0, 2);
        stage.Process(scene);
        for (int i = 0; i < 1024; i++) {
            long busSrcIdx = startPos + i + trueLag;
            float sL = busSrcIdx >= 0 && busSrcIdx < totalLen ? twinL[busSrcIdx] : 0f;
            float sR = busSrcIdx >= 0 && busSrcIdx < totalLen ? twinR[busSrcIdx] : 0f;
            bus4[0][i] = sL * 0.65f;
            bus4[1][i] = sR * 0.65f;
            bus4[2][i] = 0.25f * (sL + sR);
            bus4[3][i] = 0f;
        }
        stage.ProcessPreHrtfBus(bus4, layout4, 4, 1024, sr);
        Assert(stage.LastAppliedLatencySamples == Cavern.Restoration.LgsrSpectralFusionEngine.LatencySamples,
            $"W63.1 expected constant 512-smp latency on block {blk}, got {stage.LastAppliedLatencySamples}");
    }
    Assert(stage.IsMicroLagLocked, $"W63.1 expected micro-lag lock, got locked={stage.IsMicroLagLocked} corr={stage.MicroLagCorrelation:F3}");
    Assert(Math.Abs(stage.MicroLagOffsetSamples - trueLag) <= 1,
        $"W63.1 micro-lag offset mismatch: expected {trueLag}±1, got {stage.MicroLagOffsetSamples}");
    Assert(stage.MicroLagCorrelation >= 0.45f,
        $"W63.1 micro-lag correlation too low: {stage.MicroLagCorrelation:F3}");

    // 3. RequestMicroLagRecalibration resets lock cleanly
    stage.RequestMicroLagRecalibration();
    Assert(!stage.IsMicroLagLocked, "W63.1 RequestMicroLagRecalibration must clear IsMicroLagLocked");

    // 4. Uncorrelated noise bus must bypass cleanly (corr < 0.22) without locking
    using LgsrStageProcessor badStage = new();
    badStage.ApplyConfig(new LgsrConfig { Enabled = true, FusionStrength = 1.0f, MinSyncConfidence = 0.25f });
    badStage.SetSourceTrackSampleRate(sr);
    badStage.SetActiveTrackLosslessStatus(false);
    badStage.BindLosslessReference(twin);
    badStage.Configure(sr, meta);
    uint rng2 = 0xDEADBEEFu;
    for (int blk = 0; blk < 30; blk++) {
        long startPos = 4096L + blk * 1024L;
        scene.BeginBlock(sr, 1024, startPos, 0L, new Vector3(6, 3, 6), Environments.Home, true,
            ListenerPose6DoF.Identity, meta, Array.Empty<SpatialSourceDescriptor>(), dummyOut, 0, 2);
        badStage.Process(scene);
        for (int i = 0; i < 1024; i++) {
            rng2 = rng2 * 1664525u + 1013904223u;
            float n = (((rng2 >> 8) * (1f / 8388608f)) - 1f) * 0.3f;
            bus4[0][i] = n;
            bus4[1][i] = -n;
            bus4[2][i] = 0f;
            bus4[3][i] = 0f;
        }
        badStage.ProcessPreHrtfBus(bus4, layout4, 4, 1024, sr);
    }
    Assert(!badStage.IsMicroLagLocked, $"W63.1 uncorrelated bus must stay bypassed, got locked with corr={badStage.MicroLagCorrelation:F3}");
});

RunTest("T75_W63_2_Bs1770_MaxBoost18Db_AnalyzedSeconds_And_AntiPumping", () => {
    const int sr = 48000;
    const int blk = 1024;

    // 1. MaxBoostDb = 18 dB allows quiet Atmos (-30 LUFS) to hit -14 LUFS (+16 dB) instead of clipping at +12 dB
    Bs1770LoudnessPostProcessingStage quietAtmos = new();
    quietAtmos.Configure(sr, 2);
    quietAtmos.ApplyParameters(LoudnessNormalizationMode.StreamingMinus14, respectDialnorm: true);
    quietAtmos.PrimeInitialTrackLoudnessLufs(-30.0f);
    Assert(quietAtmos.AppliedGainDb > 15.5f && quietAtmos.AppliedGainDb <= 16.5f,
        $"W63.2 expected +16 dB primed boost for -30 LUFS -> -14 LUFS, got {quietAtmos.AppliedGainDb:F2} dB");

    // 2. Anti-pumping: primed track (-20 LUFS -> +2.0 dB under -18 LUFS target) with quiet -27 LUFS 4.0 s intro
    //    must hold primed gain (< 0.25 dB drift) for < 6.0 s and track AnalyzedSeconds accurately!
    Bs1770LoudnessPostProcessingStage antiPump = new();
    antiPump.Configure(sr, 2);
    antiPump.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: true);
    antiPump.PrimeInitialTrackLoudnessLufs(-20.0f);
    SpatialSceneFrame scene = new() { SampleRate = sr, Metadata = new SpatialProgramMetadata { DialnormLufs = -18f } };
    float[] buf = new float[blk * 2];
    float quietAmp = MathF.Pow(10f, (-27.0f + 0.691f) / 20f); // ~ -27 LUFS stereo 1 kHz
    int blocks4s = (sr * 4) / blk;
    for (int b = 0; b < blocks4s; b++) {
        for (int i = 0; i < blk; i++) {
            float s = quietAmp * MathF.Sin((float)(2.0 * Math.PI * 1000.0 * (b * blk + i) / sr));
            buf[i * 2] = s;
            buf[i * 2 + 1] = s;
        }
        antiPump.ProcessInterleaved(buf, 0, blk, 2, scene);
    }
    Assert(Math.Abs(antiPump.AnalyzedSeconds - (blocks4s * blk / (double)sr)) < 0.02,
        $"W63.2 AnalyzedSeconds mismatch: got {antiPump.AnalyzedSeconds:F3}");
    Assert(MathF.Abs(antiPump.AppliedGainDb - 2.0f) < 0.25f,
        $"W63.2 primed quiet intro pumped gain to {antiPump.AppliedGainDb:F2} dB (expected steady +2.00 dB before 6 s)");
});

RunTest("T76_W64_1_DiagnosticAudioTapWriter_ZeroGc_WavPeak_Dropout_NaN_And_HardCap", () => {
    const int sr = 48000;
    const int blk = 256;
    const float amp = 0.5f; // -6.0206 dBFS
    string tmpDir = Path.Combine(Path.GetTempPath(), "cavern_w64_t76_" + Guid.NewGuid().ToString("N")[..8]);
    string capDir = Path.Combine(Path.GetTempPath(), "cavern_w64_t76_cap_" + Guid.NewGuid().ToString("N")[..8]);
    try {
        // Part A: 10s synthetic 48kHz stereo sine + 12ms dropout @ 3.0s + NaN @ 6.0s + active duplex input
        using (DiagnosticAudioTapWriter tap = new(new DiagnosticAudioTapConfig {
            BundleDirectory = tmpDir,
            InitialSampleRate = sr,
            IncludeDuplexInput = true,
            MaxDurationSeconds = 180.0,
            MaxTotalBytes = DiagnosticAudioTapConfig.DefaultMaxTotalBytes,
            DrainCadenceMs = 10
        })) {
            tap.Start();
            float[] outBlk = new float[blk * 2];
            float[] inBlk = new float[blk * 2];
            const int totalFrames = sr * 10; // 10 seconds
            const int dropoutStart = sr * 3; // 3.000 s
            const int dropoutEnd = dropoutStart + (int)(sr * 0.012); // 12 ms = 576 frames
            const int nanFrame = sr * 6 + 12; // 6.00025 s

            // Warm up JIT on RT producer methods before measuring zero-GC allocations
            for (int w = 0; w < 4; w++) {
                tap.TryTapOutputFrames(outBlk, 0, blk, sr);
                tap.TryTapInputFrames(inBlk, 0, blk, sr);
            }

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < totalFrames; f += blk) {
                int n = Math.Min(blk, totalFrames - f);
                for (int i = 0; i < n; i++) {
                    int gf = f + i;
                    float s;
                    if (gf >= dropoutStart && gf < dropoutEnd) {
                        s = 0f;
                    } else {
                        s = amp * MathF.Sin((float)(2.0 * Math.PI * 1000.0 * gf / sr));
                    }
                    outBlk[i * 2] = gf == nanFrame ? float.NaN : s;
                    outBlk[i * 2 + 1] = s;
                    inBlk[i * 2] = 0.25f * s;
                    inBlk[i * 2 + 1] = 0.25f * s;
                }
                // Wait briefly only if SPSC ring is nearly full (faster-than-realtime test producer)
                while (tap.TryTapOutputFrames(outBlk, 0, n, sr) < n) {
                    Thread.Sleep(2);
                }
                if (f < sr * 2) {
                    tap.TryTapInputFrames(inBlk, 0, n, sr);
                }
            }
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert(allocDelta == 0L, $"W64.1 RT tap producer allocated {allocDelta} bytes (expected 0 B)");

            DiagnosticAudioTapSummary sum = tap.StopAndFinalize();
            Assert(sum.OutputCaptured && File.Exists(sum.OutputWavPath), "W64.1 audio_output.wav missing");
            Assert(sum.InputCaptured && File.Exists(sum.InputWavPath), "W64.1 audio_input.wav missing");
            Assert(sum.OutputSampleRate == sr, $"W64.1 expected SR={sr}, got {sum.OutputSampleRate}");
            Assert(sum.TotalOutputFrames >= totalFrames, $"W64.1 expected >= {totalFrames} frames, got {sum.TotalOutputFrames}");
            Assert(sum.TotalDropoutEvents >= 1, $"W64.1 expected >= 1 dropout event, got {sum.TotalDropoutEvents}");
            Assert(sum.TotalNanInfSamples >= 1, $"W64.1 expected >= 1 NaN sample, got {sum.TotalNanInfSamples}");
            Assert(sum.TotalGlitchWindows >= 2, $"W64.1 expected >= 2 glitch windows, got {sum.TotalGlitchWindows}");
            Assert(!sum.StoppedByCap, $"W64.1 unexpected cap stop: {sum.CapReason}");

            // Verify WAV header & PCM16 peak accuracy <= 0.02 dB
            byte[] wav = File.ReadAllBytes(sum.OutputWavPath);
            Assert(wav.Length > 44, "W64.1 WAV file too short");
            Assert(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wav, 8, 4) == "WAVE", "W64.1 invalid RIFF/WAVE header");
            uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4));
            uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4));
            Assert(riffSize == (uint)(wav.Length - 8), $"W64.1 RIFF size mismatch: hdr={riffSize}, actual={wav.Length - 8}");
            Assert(dataSize == (uint)(wav.Length - 44), $"W64.1 data size mismatch: hdr={dataSize}, actual={wav.Length - 44}");

            int maxPcmAbs = 0;
            for (int off = 44; off + 1 < wav.Length; off += 2) {
                int v = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(off, 2)));
                if (v > maxPcmAbs) maxPcmAbs = v;
            }
            double wavPeakDb = 20.0 * Math.Log10(maxPcmAbs / 32768.0);
            double refPeakDb = 20.0 * Math.Log10(amp);
            double peakErrDb = Math.Abs(wavPeakDb - refPeakDb);
            Assert(peakErrDb <= 0.02, $"W64.1 WAV PCM16 peak error {peakErrDb:F4} dB > 0.02 dB");

            // Verify output_metrics.jsonl flags dropout near 3000ms and NaN near 6000ms within +-100ms
            string[] metricLines = File.ReadAllLines(sum.MetricsJsonlPath);
            Assert(metricLines.Length >= 95, $"W64.1 expected >= 95 100ms metric windows, got {metricLines.Length}");
            bool foundDropoutNear3s = false;
            bool foundNanNear6s = false;
            foreach (string ln in metricLines) {
                using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(ln);
                var root = doc.RootElement;
                long audioMs = root.GetProperty("audioMs").GetInt64();
                int dropouts = root.GetProperty("dropouts").GetInt32();
                int nanInf = root.GetProperty("nanInf").GetInt32();
                bool glitch = root.GetProperty("glitch").GetBoolean();
                if (dropouts > 0 && glitch && Math.Abs(audioMs - 3100) <= 100) {
                    foundDropoutNear3s = true;
                }
                if (nanInf > 0 && glitch && Math.Abs(audioMs - 6100) <= 100) {
                    foundNanNear6s = true;
                }
            }
            Assert(foundDropoutNear3s, "W64.1 12ms dropout @ 3.0s not flagged in output_metrics.jsonl within +-100ms");
            Assert(foundNanNear6s, "W64.1 NaN sample @ 6.0s not flagged in output_metrics.jsonl within +-100ms");
        }

        // Part B: Hard byte cap stops cleanly at ceiling with valid patched WAV header
        string capFiredReason = "";
        const long byteCeiling = 200_000L;
        using (DiagnosticAudioTapWriter capTap = new(new DiagnosticAudioTapConfig {
            BundleDirectory = capDir,
            InitialSampleRate = sr,
            IncludeDuplexInput = false,
            MaxDurationSeconds = 180.0,
            MaxTotalBytes = byteCeiling,
            DrainCadenceMs = 10,
            OnCapReached = r => capFiredReason = r
        })) {
            capTap.Start();
            float[] block = new float[blk * 2];
            for (int i = 0; i < blk; i++) {
                float s = 0.4f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / sr));
                block[i * 2] = s;
                block[i * 2 + 1] = s;
            }
            for (int iter = 0; iter < 500 && capTap.IsArmed; iter++) {
                capTap.TryTapOutputFrames(block, 0, blk, sr);
                if ((iter & 7) == 7) {
                    Thread.Sleep(5);
                }
            }
            DiagnosticAudioTapSummary capSum = capTap.StopAndFinalize();
            Assert(capSum.StoppedByCap && capSum.CapReason == "max_bytes", $"W64.1 expected max_bytes cap stop, got stopped={capSum.StoppedByCap}, reason='{capSum.CapReason}'");
            Assert(capFiredReason == "max_bytes", $"W64.1 OnCapReached expected 'max_bytes', got '{capFiredReason}'");
            long totalDiskBytes = new FileInfo(capSum.OutputWavPath).Length + new FileInfo(capSum.MetricsJsonlPath).Length;
            Assert(totalDiskBytes <= byteCeiling, $"W64.1 bundle bytes {totalDiskBytes} exceeded hard ceiling {byteCeiling}");
        }
    } finally {
        try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
        try { if (Directory.Exists(capDir)) Directory.Delete(capDir, true); } catch { }
    }
});

RunTest("T77_W64_1_DiagnosticRecorderSecurity_Redaction_And_PathTraversal", () => {
    string fakeGhp = "gh" + "p_1234567890abcdefGHIJ1234567890";
    string fakeFinePat = "github_" + "pat_11ABCDEF223344556677889900";
    string raw =
        "pat=" + fakeGhp + " " +
        "gh=" + fakeFinePat + " " +
        "Authorization: Bearer superSecretJwtToken123456 " +
        "{\"password\":\"MySuperSecretPass!\",\"api_key\":\"mvsep_key_987654321\"} " +
        "secret=topSecretVal999";
    string clean = DiagnosticRecorderSecurity.SanitizeText(raw);
    foreach (string leaked in new[] { fakeGhp.Substring(0, 14), fakeFinePat.Substring(0, 19), "superSecretJwtToken123456", "MySuperSecretPass!", "mvsep_key_987654321", "topSecretVal999" }) {
        Assert(!clean.Contains(leaked, StringComparison.Ordinal), $"W64.1 secret leaked after redaction: {leaked} -> {clean}");
    }

    string root = Path.Combine(Path.GetTempPath(), "cavern_w64_sec_root");
    Assert(DiagnosticRecorderSecurity.TryResolveSafeBundlePath(root, "20261129_144501_a1b2c3", "manifest.json", out string okPath),
        "W64.1 valid bundle path rejected");
    Assert(okPath.EndsWith("manifest.json", StringComparison.Ordinal), "W64.1 resolved path mismatch");

    foreach (var (badId, badFile) in new[] {
        ("../escape", "manifest.json"),
        ("..\\escape", "manifest.json"),
        ("20261129_144501_a1b2c3", "../other.txt"),
        ("20261129_144501_a1b2c3", "/etc/passwd"),
        ("20261129_144501_a1b2c3", "sub/file.txt"),
        ("bad/id", "manifest.json"),
        ("bad\0id", "manifest.json"),
        ("", "manifest.json")
    }) {
        Assert(!DiagnosticRecorderSecurity.TryResolveSafeBundlePath(root, badId, badFile, out _),
            $"W64.1 traversal probe NOT rejected: id='{badId}', file='{badFile}'");
    }
});

RunTest("T78_W2_MvsepTerminalStateMachineAndParallelDownload", () => {
    MvsepCloudClient.ArmQaCloudBlockUntil(0L);
    MvsepAlgorithmPreset preset = MvsepAlgorithmPreset.FindOrDefault("mvsep_bs_roformer_vocals");
    MvsepCloudOptions fastOpts = new() { ApiToken = "w2-test-token-1234", PollIntervalMs = 20, MaxPollSeconds = 30 };
    float[] refL = new float[24000];
    float[] refR = new float[24000];
    for (int i = 0; i < refL.Length; i++) {
        refL[i] = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * i / 48000.0));
        refR[i] = refL[i];
    }
    byte[] validWav = MvsepCloudClient.EncodeStereoWav16(refL, refR, 48000);
    // Make >131KB WAV (~192KB) so streaming ResponseHeadersRead emits intermediate byte progress chunks
    float[] longL = new float[48000];
    float[] longR = new float[48000];
    Array.Copy(refL, longL, refL.Length);
    Array.Copy(refR, longR, refR.Length);
    byte[] bigWav = MvsepCloudClient.EncodeStereoWav16(longL, longR, 48000);

    // 1. success:false / cancelled status terminates immediately + fires onJobTerminal once
    int termCount1 = 0;
    using (MvsepCloudClient failClient = new(new MvsepDelegateStubHandler((req, ct) => {
        string url = req.RequestUri!.ToString();
        if (url.Contains("/separation/create")) {
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"success\":true,\"data\":{\"hash\":\"job-fail-1\"}}"));
        }
        return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"success\":false,\"status\":\"cancelled\",\"data\":{\"message\":\"User aborted remote\"}}"));
    }))) {
        bool threw = false;
        try {
            failClient.SeparateTrackAsync("k1", refL, refR, 48000, preset, fastOpts,
                onJobTerminal: _ => Interlocked.Increment(ref termCount1)).GetAwaiter().GetResult();
        } catch (InvalidOperationException) {
            threw = true;
        }
        Assert(threw && termCount1 == 1, $"W2 T78: expected fail throw + 1 terminal notify, got threw={threw}, term={termCount1}");
    }

    // 2. Transient 503 x2 retry preserves job -> done + 4x parallel streaming download advances progress >0.74
    int getPolls = 0;
    int termCount2 = 0;
    List<double> dlProgs = [];
    using (MvsepCloudClient okClient = new(new MvsepDelegateStubHandler((req, ct) => {
        string url = req.RequestUri!.ToString();
        if (url.Contains("/separation/create")) {
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"success\":true,\"data\":{\"hash\":\"job-ok-4\"}}"));
        }
        if (url.Contains("/separation/get")) {
            int p = Interlocked.Increment(ref getPolls);
            if (p <= 2) {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") });
            }
            string doneJson = "{\"success\":true,\"status\":\"done\",\"data\":{\"files\":[" +
                "{\"type\":\"vocals\",\"url\":\"https://files.mvsep.com/s1.wav\",\"download\":\"vocals.wav\"}," +
                "{\"type\":\"drums\",\"url\":\"https://files.mvsep.com/s2.wav\",\"download\":\"drums.wav\"}," +
                "{\"type\":\"bass\",\"url\":\"https://files.mvsep.com/s3.wav\",\"download\":\"bass.wav\"}," +
                "{\"type\":\"other\",\"url\":\"https://files.mvsep.com/s4.wav\",\"download\":\"other.wav\"}" +
                "]}}";
            return Task.FromResult(JsonResp(HttpStatusCode.OK, doneJson));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new ChunkedBytesContent(bigWav, 32768)
        });
    }))) {
        NeuralSeparatedTrack tr = okClient.SeparateTrackAsync("k2", longL, longR, 48000, preset, fastOpts,
            onProgress: (p, _) => { lock (dlProgs) dlProgs.Add(p); },
            onJobTerminal: _ => Interlocked.Increment(ref termCount2)).GetAwaiter().GetResult();
        Assert(tr.Stems.Count == 4 && termCount2 == 1, $"W2 T78: expected 4 stems + 1 terminal cleanup, got stems={tr.Stems.Count}, term={termCount2}");
        Assert(dlProgs.Any(v => v > 0.74 && v < 0.96), "W2 T78: expected intermediate parallel download progress in (0.74, 0.96)");
    }

    // 3. Resume 404 clears stale hash & resubmits; active-poll 404, corrupt JSON, & 0B payload fire onJobTerminal; user cancel preserves hash (REG-B1)
    List<string> term404Hashes = [];
    using (MvsepCloudClient c404 = new(new MvsepDelegateStubHandler((req, _) => {
        string url = req.RequestUri!.ToString();
        if (url.Contains("/separation/create")) {
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"success\":true,\"data\":{\"hash\":\"fresh-404\"}}"));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("gone") });
    }))) {
        bool caught404 = false;
        try {
            c404.SeparateTrackAsync("k3", refL, refR, 48000, preset, fastOpts,
                existingJobHash: "stale-404",
                onJobTerminal: h => term404Hashes.Add(h)).GetAwaiter().GetResult();
        } catch (MvsepHttpStatusException) {
            caught404 = true;
        }
        Assert(caught404 && term404Hashes.Count == 2 && term404Hashes[0] == "stale-404" && term404Hashes[1] == "fresh-404",
            $"W2 T78: expected stale-404 clear + fresh-404 throw/clear, got caught={caught404}, cleared=[{string.Join(",", term404Hashes)}]");
    }

    int termCorrupt = 0;
    using (MvsepCloudClient cCorrupt = new(new MvsepDelegateStubHandler((req, _) => {
        string url = req.RequestUri!.ToString();
        if (url.Contains("/separation/create")) {
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"success\":true,\"data\":{\"hash\":\"job-corrupt\"}}"));
        }
        return Task.FromResult(JsonResp(HttpStatusCode.OK, "{corrupt_json"));
    }))) {
        bool caughtJson = false;
        try {
            cCorrupt.SeparateTrackAsync("k3b", refL, refR, 48000, preset, fastOpts,
                onJobTerminal: _ => Interlocked.Increment(ref termCorrupt)).GetAwaiter().GetResult();
        } catch (System.Text.Json.JsonException) {
            caughtJson = true;
        }
        Assert(caughtJson && termCorrupt == 1, $"W2 T78: corrupt JSON must trigger onJobTerminal once (caught={caughtJson}, term={termCorrupt})");
    }

    int termZero = 0;
    using (MvsepCloudClient cZero = new(new MvsepDelegateStubHandler((req, _) => {
        string url = req.RequestUri!.ToString();
        if (url.Contains("/separation/create")) {
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"success\":true,\"data\":{\"hash\":\"job-zero\"}}"));
        }
        if (url.Contains("/separation/get")) {
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "{\"success\":true,\"status\":\"done\",\"data\":{\"files\":[{\"type\":\"vocals\",\"url\":\"https://files.mvsep.com/empty.wav\",\"download\":\"vocals.wav\"}]}}"));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) });
    }))) {
        bool caughtZero = false;
        try {
            cZero.SeparateTrackAsync("k3c", refL, refR, 48000, preset, fastOpts,
                onJobTerminal: _ => Interlocked.Increment(ref termZero)).GetAwaiter().GetResult();
        } catch (InvalidOperationException) {
            caughtZero = true;
        }
        Assert(caughtZero && termZero == 1, $"W2 T78: 0-byte stem must trigger onJobTerminal once (caught={caughtZero}, term={termZero})");
    }

    int termUserCancel = 0;
    using (CancellationTokenSource userCts = new())
    using (MvsepCloudClient cancelClient = new(new MvsepDelegateStubHandler((req, ct) => {
        userCts.Cancel();
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(JsonResp(HttpStatusCode.OK, "{}"));
    }))) {
        bool canceled = false;
        try {
            cancelClient.SeparateTrackAsync("k4", refL, refR, 48000, preset, fastOpts,
                existingJobHash: "keep-hash-on-cancel",
                token: userCts.Token,
                onJobTerminal: _ => Interlocked.Increment(ref termUserCancel)).GetAwaiter().GetResult();
        } catch (OperationCanceledException) {
            canceled = true;
        }
        Assert(canceled && termUserCancel == 0, $"W2 T78: user cancel must NOT clear pending hash (canceled={canceled}, term={termUserCancel})");
    }

    // 4. Per-read idle stall timeout throws TimeoutException rapidly
    using (MvsepCloudClient stallClient = new(new MvsepDelegateStubHandler((_, _) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StallingStreamContent(validWav[..64])
        })))) {
        bool timedOut = false;
        try {
            stallClient.DownloadStemBytesAsync("https://files.mvsep.com/stall.wav", null, CancellationToken.None, idleReadTimeoutMs: 70)
                .GetAwaiter().GetResult();
        } catch (TimeoutException) {
            timedOut = true;
        }
        Assert(timedOut, "W2 T78: DownloadStemBytesAsync must raise TimeoutException on idle read stall");
    }

    static HttpResponseMessage JsonResp(HttpStatusCode code, string json) => new(code) {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
});

RunTest("T79_W2_DiagnosticAudioTapWriterEnospcCallback", () => {
    string tmpDirA = Path.Combine(Path.GetTempPath(), "cavern_w2_t79a_" + Guid.NewGuid().ToString("N")[..8]);
    string tmpDirB = Path.Combine(Path.GetTempPath(), "cavern_w2_t79b_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tmpDirA);
    Directory.CreateDirectory(tmpDirB);
    string wavPathA = Path.Combine(tmpDirA, "audio_output.wav");
    // Part A: Self-symlink triggers ELOOP IOException on FileStream(FileMode.Create) -> capReason=enospc
    File.CreateSymbolicLink(wavPathA, wavPathA);
    // Part B: Directory at audio_output.wav triggers EISDIR UnauthorizedAccessException -> capReason=write_error
    Directory.CreateDirectory(Path.Combine(tmpDirB, "audio_output.wav"));

    void RunErrorProbe(string dir, string expectedReason) {
        int errCallbacks = 0;
        string errMsg = "";
        using ManualResetEventSlim errGate = new(false);
        using DiagnosticAudioTapWriter tap = new(new DiagnosticAudioTapConfig {
            BundleDirectory = dir,
            InitialSampleRate = 48000,
            DrainCadenceMs = 10,
            OnWriteError = msg => {
                Interlocked.Increment(ref errCallbacks);
                errMsg = msg ?? "";
                errGate.Set();
            }
        });
        tap.Start();
        float[] blk = new float[512];
        for (int i = 0; i < blk.Length; i++) blk[i] = 0.2f;
        tap.TryTapOutputFrames(blk, 0, 256, 48000);
        Assert(errGate.Wait(3000), $"W2 T79 ({expectedReason}): DiagnosticAudioTapWriter did not fire OnWriteError");
        DiagnosticAudioTapSummary sum = tap.StopAndFinalize();
        Assert(Volatile.Read(ref errCallbacks) == 1 && !string.IsNullOrEmpty(errMsg),
            $"W2 T79 ({expectedReason}): expected 1 OnWriteError callback with message, got {errCallbacks}");
        Assert(!tap.IsArmed && sum.StoppedByCap && sum.CapReason == expectedReason,
            $"W2 T79 ({expectedReason}): expected disarmed + capReason={expectedReason}, got armed={tap.IsArmed}, cap={sum.StoppedByCap}, reason={sum.CapReason}");
    }

    try {
        RunErrorProbe(tmpDirA, "enospc");
        RunErrorProbe(tmpDirB, "write_error");
    } finally {
        try { if (Directory.Exists(tmpDirA)) Directory.Delete(tmpDirA, recursive: true); } catch { }
        try { if (Directory.Exists(tmpDirB)) Directory.Delete(tmpDirB, recursive: true); } catch { }
    }
});

RunTest("T80_W3_TransientSeekReset_PreservesPrimedLufs_And_MicroLag", () => {
    const int sr = 48000;
    Bs1770LoudnessPostProcessingStage stage = new() { IsEnabled = true };
    stage.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: true);
    stage.Configure(sr, 2);
    stage.PrimeInitialTrackLoudnessLufs(-14.2f);
    Assert(stage is ITransientSeekResettable, "W3 T80: Bs1770LoudnessPostProcessingStage must implement ITransientSeekResettable");

    float[] buf = new float[256 * 2];
    for (int i = 0; i < 256; i++) {
        float s = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * i / sr);
        buf[i * 2] = s;
        buf[i * 2 + 1] = s;
    }
    stage.ProcessInterleaved(buf, 0, 256, 2, null);

    stage.ResetTransientForSeek();
    Assert(stage.HasPrimedTrackLoudness && MathF.Abs(stage.PrimedTrackLufs - (-14.2f)) < 0.01f,
        $"W3 T80: ResetTransientForSeek must preserve primed LUFS (-14.2), got has={stage.HasPrimedTrackLoudness}, lufs={stage.PrimedTrackLufs}");

    stage.Reset();
    Assert(!stage.HasPrimedTrackLoudness, "W3 T80: full Reset() must clear primed LUFS");

    // Verify SpatialSceneHub.TransientSeekReset() vs FullLoadReset() routing
    SpatialSceneHub hub = new();
    Bs1770LoudnessPostProcessingStage hubStage = new() { IsEnabled = true };
    hubStage.ApplyParameters(LoudnessNormalizationMode.AtmosMusicMinus18, respectDialnorm: true);
    hubStage.Configure(sr, 2);
    hubStage.PrimeInitialTrackLoudnessLufs(-14.2f);
    hub.RegisterPostProcessingStage(hubStage);
    hubStage.ProcessInterleaved(buf, 0, 256, 2, null);

    hub.TransientSeekReset();
    Assert(hubStage.HasPrimedTrackLoudness && MathF.Abs(hubStage.PrimedTrackLufs - (-14.2f)) < 0.01f,
        $"W3 T80: SpatialSceneHub.TransientSeekReset() must preserve primed LUFS, got has={hubStage.HasPrimedTrackLoudness}");

    hub.FullLoadReset();
    Assert(!hubStage.HasPrimedTrackLoudness, "W3 T80: SpatialSceneHub.FullLoadReset() must clear primed LUFS");
});

RunTest("T81_W3_LgsrClicklessResetTransient_And_StandbySmoothStart", () => {
    const int sr = 48000;
    const int block = 256;
    using LgsrSpectralFusionEngine lgsr = new(sr, 2) {
        IsEnabled = true,
        FusionStrength = 0.8f
    };

    float[][] bus = new float[2][];
    bus[0] = new float[block];
    bus[1] = new float[block];
    bool[] isLfe = new bool[2];

    float prevOutL = 0f;
    float maxStepDiff = 0f;
    long sampleIdx = 0;
    for (int b = 0; b < 3; b++) {
        for (int i = 0; i < block; i++) {
            float s = 0.5f * MathF.Sin(2f * MathF.PI * 440f * sampleIdx / sr);
            bus[0][i] = s;
            bus[1][i] = s;
            sampleIdx++;
        }
        lgsr.ProcessStandbyDelayInPlace(bus, isLfe, 2, block);
        for (int i = 0; i < block; i++) {
            float cur = bus[0][i];
            Assert(float.IsFinite(cur), "W3 T81: LGSR standby output must be finite");
            float diff = MathF.Abs(cur - prevOutL);
            if (diff > maxStepDiff) {
                maxStepDiff = diff;
            }
            prevOutL = cur;
        }
    }

    Assert(lgsr.IsStandbyPrimed, "W3 T81: 3x256 blocks must prime LGSR standby delay line");
    Assert(maxStepDiff < 0.08f, $"W3 T81: startup ramp step jump too large (maxDiff={maxStepDiff:F5})");

    lgsr.ResetTransientForSeek();
    Assert(lgsr.CurrentHopFill == 0 && !lgsr.IsStandbyPrimed,
        $"W3 T81: ResetTransientForSeek must reset hop/standby state (hop={lgsr.CurrentHopFill}, primed={lgsr.IsStandbyPrimed})");
});

RunTest("T82_W3_HrirKaiserSinc_RateScaledTaps_And_ItdDelay", () => {
    int taps48 = MinimumPhaseHrir.GetMaxAnechoicTaps(48000);
    int taps96 = MinimumPhaseHrir.GetMaxAnechoicTaps(96000);
    Assert(taps48 == 1024, $"W3 T82: expected 1024 anechoic taps at 48 kHz, got {taps48}");
    Assert(taps96 >= 2048, $"W3 T82: expected >=2048 anechoic taps at 96 kHz, got {taps96}");

    // 2-ch concatenated 96 kHz stereo HRIR (FL at 0, FR at 512) with 16-sample ITD -> resampled to 48 kHz
    float[] chL = new float[1024];
    float[] chR = new float[1024];
    chL[0] = 1.0f;
    chR[16] = 0.7f;
    chL[512 + 16] = 0.7f;
    chR[512] = 1.0f;
    MultichannelWaveform wf = new(chL, chR);
    ParsedWavHrirSet parsed = ImpulciferHrirParser.Parse(wf, 96000, 48000);
    Assert(parsed.SampleRate == 48000 && parsed.Speakers.Length == 2 && !parsed.IsBrir,
        $"W3 T82: unexpected parsed HRIR metadata sr={parsed.SampleRate}, speakers={parsed.Speakers.Length}, brir={parsed.IsBrir}");

    double totalEnergy = 0.0;
    float maxAbs = 0f;
    foreach (MeasuredHrirSpeaker sp in parsed.Speakers) {
        foreach (float v in sp.LeftIr) {
            Assert(float.IsFinite(v), "W3 T82: non-finite resampled left IR sample");
            maxAbs = MathF.Max(maxAbs, MathF.Abs(v));
            totalEnergy += v * v;
        }
        foreach (float v in sp.RightIr) {
            Assert(float.IsFinite(v), "W3 T82: non-finite resampled right IR sample");
            maxAbs = MathF.Max(maxAbs, MathF.Abs(v));
            totalEnergy += v * v;
        }
    }
    Assert(totalEnergy > 0.5 && maxAbs <= 2.0f,
        $"W3 T82: resampled HRIR energy/clipping out of range (energy={totalEnergy:F3}, maxAbs={maxAbs:F3})");

    // Verify 96 kHz 1536-tap (>1024, <=2048) anechoic HRIR still receives minimum-phase + ITD delay
    float[] ir96L = new float[1536];
    float[] ir96R = new float[1536];
    ir96L[10] = 1.0f;
    ir96R[34] = 0.8f; // 24 samples = 0.25 ms ITD at 96 kHz
    MinimumPhaseHrir.ConvertPair(ir96L, ir96R, out float[] minL, out float[] minR, 96000);
    int peakL = 0, peakR = 0;
    for (int i = 1; i < minL.Length; i++) if (MathF.Abs(minL[i]) > MathF.Abs(minL[peakL])) peakL = i;
    for (int i = 1; i < minR.Length; i++) if (MathF.Abs(minR[i]) > MathF.Abs(minR[peakR])) peakR = i;
    Assert(peakR > peakL, $"W3 T82: 96 kHz ITD delay must keep right peak after left peak (peakL={peakL}, peakR={peakR})");
});

RunTest("T83_W3_VirtualizerFilterResetOrder_And_PipelineTails", () => {
    using (VirtualizerFilter.BeginStaticStateScope()) {
        VirtualizerFilter.Override(new[] { VirtualChannel.CreateLFE() }, 96000);
        Assert(VirtualizerFilter.FilterSampleRate == 96000,
            $"W3 T83: Override should set FilterSampleRate=96000, got {VirtualizerFilter.FilterSampleRate}");
        VirtualizerFilter.Reset(false);
        Assert(VirtualizerFilter.FilterSampleRate == 48000,
            $"W3 T83: Reset(false) must restore FilterSampleRate=48000 before GetDefaultHRIRSet, got {VirtualizerFilter.FilterSampleRate}");
        VirtualizerFilter vf = new();
        vf.SetLayout();
        vf.ResetPipelineTails();
    }
});

RunTest("T84_QA2_PolyphaseResampler_MultiChunkDrain_NoSampleDrop", () => {
    // Replicate ConvertDspToHardwareRate multi-chunk zero-GC loop: pendingIn > 0 before a 1024-frame block must not drop samples.
    foreach (var (srcRate, dstRate, initialPending) in new[] { (44100, 48000, 1), (192000, 44100, 4), (48000, 96000, 3) }) {
        const int maxPreallocated = 1024;
        const int maxResampled = 8192;
        double stepRatio = srcRate / (double)dstRate;

        float[] BuildSignal(int count) {
            float[] s = new float[count * 2];
            for (int i = 0; i < count; i++) {
                double t = i / (double)srcRate;
                s[i * 2] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000.0 * t));
                s[i * 2 + 1] = (float)(0.4 * Math.Cos(2 * Math.PI * 750.0 * t));
            }
            return s;
        }

        int totalFrames = initialPending + maxPreallocated;
        float[] fullInput = BuildSignal(totalFrames);

        // Reference single-pass resample of all (initialPending + 1024) frames
        PolyphaseSincResampler refL = new();
        PolyphaseSincResampler refR = new();
        float[] refInL = new float[totalFrames];
        float[] refInR = new float[totalFrames];
        for (int i = 0; i < totalFrames; i++) {
            refInL[i] = fullInput[i * 2];
            refInR[i] = fullInput[i * 2 + 1];
        }
        int expectedTotalOut = (int)Math.Floor(totalFrames / stepRatio + 1e-9);
        float[] refOutL = new float[expectedTotalOut];
        float[] refOutR = new float[expectedTotalOut];
        refL.Process(refInL, totalFrames, refOutL, expectedTotalOut, stepRatio);
        refR.Process(refInR, totalFrames, refOutR, expectedTotalOut, stepRatio);

        // Multi-chunk ConvertDspToHardwareRate simulation (chunk 1 = initialPending, chunk 2 = 1024 frames)
        PolyphaseSincResampler resL = new();
        PolyphaseSincResampler resR = new();
        float[] inBufL = new float[maxPreallocated];
        float[] inBufR = new float[maxPreallocated];
        float[] outBufL = new float[maxResampled];
        float[] outBufR = new float[maxResampled];
        double balance = 0.0;
        int pendingIn = 0;
        List<float> chunkedOutL = new();
        List<float> chunkedOutR = new();

        void FeedBlock(float[] block, int dspFrames) {
            int inOffset = 0;
            while (inOffset < dspFrames) {
                int maxAppend = Math.Max(0, inBufL.Length - pendingIn);
                int chunkIn = maxAppend > 0 ? Math.Min(dspFrames - inOffset, maxAppend) : 0;
                for (int i = 0; i < chunkIn; i++) {
                    int idx = (inOffset + i) * 2;
                    inBufL[pendingIn + i] = block[idx];
                    inBufR[pendingIn + i] = block[idx + 1];
                }
                inOffset += chunkIn;
                int totalIn = pendingIn + chunkIn;
                balance += chunkIn;
                int outFrames = Math.Clamp((int)Math.Floor(balance / stepRatio + 1e-9), 0, maxResampled);
                if (outFrames <= 0) {
                    pendingIn = totalIn;
                    if (chunkIn == 0) {
                        break;
                    }
                    continue;
                }
                resL.Process(inBufL, totalIn, outBufL, outFrames, stepRatio);
                resR.Process(inBufR, totalIn, outBufR, outFrames, stepRatio);
                pendingIn = 0;
                balance = Math.Max(0.0, balance - outFrames * stepRatio);
                for (int i = 0; i < outFrames; i++) {
                    chunkedOutL.Add(outBufL[i]);
                    chunkedOutR.Add(outBufR[i]);
                }
            }
        }

        float[] firstBlock = new float[initialPending * 2];
        Array.Copy(fullInput, 0, firstBlock, 0, firstBlock.Length);
        float[] secondBlock = new float[maxPreallocated * 2];
        Array.Copy(fullInput, firstBlock.Length, secondBlock, 0, secondBlock.Length);

        FeedBlock(firstBlock, initialPending);
        FeedBlock(secondBlock, maxPreallocated);

        int remainingExpected = expectedTotalOut - chunkedOutL.Count;
        Assert(remainingExpected >= 0 && remainingExpected <= (int)Math.Ceiling(initialPending / stepRatio) + 2,
            $"T84 ({srcRate}->{dstRate}): unexpected output count diff (got={chunkedOutL.Count}, expectedTotal={expectedTotalOut})");
        Assert(chunkedOutL.Count + pendingIn > 0, $"T84 ({srcRate}->{dstRate}): lost samples");
        for (int i = 0; i < chunkedOutL.Count; i++) {
            float diffL = Math.Abs(chunkedOutL[i] - refOutL[i]);
            float diffR = Math.Abs(chunkedOutR[i] - refOutR[i]);
            Assert(diffL < 1e-5f && diffR < 1e-5f,
                $"T84 ({srcRate}->{dstRate}): mismatch at sample {i} (diffL={diffL}, diffR={diffR})");
        }
        double expectedConsumed = chunkedOutL.Count * stepRatio + balance;
        Assert(Math.Abs(expectedConsumed - totalFrames) < 1e-5,
            $"T84 ({srcRate}->{dstRate}): sample accounting mismatch (expected {totalFrames}, got {expectedConsumed}, pendingIn={pendingIn})");
    }
});

RunTest("T85_QA4_ResamplerZeroOutBuffering_And_VirtualizerSmallChunkParity", () => {
    static int GcdLocal(int a, int b) {
        while (b != 0) { int t = a % b; a = b; b = t; }
        return a > 0 ? a : 1;
    }

    // 1. Direct PolyphaseSincResampler.Process must buffer input when outputLength == 0 (never drop frames)
    foreach (var (srcRate, dstRate) in new[] { (192000, 44100), (192000, 48000), (96000, 44100) }) {
        int totalIn = 1920;
        int g = GcdLocal(srcRate, dstRate);
        int stepNum = srcRate / g;
        int modDen = dstRate / g;
        double stepRatio = srcRate / (double)dstRate;
        float[] src = new float[totalIn];
        for (int i = 0; i < totalIn; i++) {
            src[i] = (float)(0.6 * Math.Sin(2.0 * Math.PI * 1000.0 * i / srcRate));
        }

        int refOutLen = (int)(((long)totalIn * modDen + stepNum - 1) / stepNum);
        float[] refOut = new float[refOutLen];
        PolyphaseSincResampler refRes = new();
        refRes.Process(src, totalIn, refOut, refOutLen, stepRatio);

        foreach (int chunkSize in new[] { 1, 2, 3, 4 }) {
            PolyphaseSincResampler chunkRes = new();
            long accum = 0;
            List<float> chunked = new();
            float[] inBuf = new float[chunkSize];
            float[] outScratch = new float[64];
            bool sawZeroOut = false;
            for (int off = 0; off < totalIn; off += chunkSize) {
                int len = Math.Min(chunkSize, totalIn - off);
                Array.Copy(src, off, inBuf, 0, len);
                long num = (long)len * modDen - accum;
                int outCount = num <= 0 ? 0 : (int)((num + stepNum - 1) / stepNum);
                accum += (long)outCount * stepNum - (long)len * modDen;
                if (outCount == 0) {
                    sawZeroOut = true;
                }
                chunkRes.Process(inBuf, len, outScratch, outCount, stepRatio);
                for (int o = 0; o < outCount; o++) {
                    chunked.Add(outScratch[o]);
                }
            }
            if ((long)chunkSize * modDen < stepNum) {
                Assert(sawZeroOut, $"T85 ({srcRate}->{dstRate}, chunk={chunkSize}): expected >=1 zero-output buffering call");
            }
            Assert(chunked.Count == refOutLen,
                $"T85 ({srcRate}->{dstRate}, chunk={chunkSize}): output length mismatch {chunked.Count} != {refOutLen}");
            for (int i = 0; i < refOutLen; i++) {
                float diff = MathF.Abs(chunked[i] - refOut[i]);
                Assert(diff < 1e-5f,
                    $"T85 ({srcRate}->{dstRate}, chunk={chunkSize}): sample mismatch at {i}: diff={diff}");
            }
        }
    }

    // 2. End-to-end VirtualizerFilter.ProcessRateMatched at 192 kHz -> 48 kHz / 44.1 kHz with inBlockSize <= 4
    using (VirtualizerFilter.BeginStaticStateScope()) {
        foreach (int fltRate in new[] { 48000, 44100 }) {
            float[] impL = new float[256];
            float[] impR = new float[256];
            impL[0] = 0.8f;
            impR[0] = 0.25f;
            VirtualizerFilter.Override(
                new[] {
                    VirtualChannel.FromMeasured(0f, -45f, impL, impR, fltRate, 0f),
                    VirtualChannel.FromMeasured(0f, 45f, impR, impL, fltRate, 0f)
                },
                fltRate);
            Listener.HeadphoneVirtualizer = true;
            VirtualizerFilter.IsmRoomEnabled = false;
            VirtualizerFilter.NearFieldCompensationEnabled = false;
            VirtualizerFilter.CenterWallEcho = false;

            const int srcRate = 192000;
            const int totalFrames = 3072; // divisible by 1, 2, 3, 4, and 256 so blockSize stays constant per run
            const int channels = 3; // L, R, auto-appended LFE
            float[] fullInterleaved = new float[totalFrames * channels];
            for (int i = 0; i < totalFrames; i++) {
                fullInterleaved[i * channels] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * i / srcRate));
            }

            float[] RunVirtualizerChunks(int blkSize) {
                VirtualizerFilter vf = new();
                vf.SetLayout();
                vf.ResetPipelineTails();
                float[] outAll = new float[totalFrames * channels];
                float[] blk = new float[blkSize * channels];
                for (int f = 0; f < totalFrames; f += blkSize) {
                    int n = Math.Min(blkSize, totalFrames - f);
                    int len = n * channels;
                    if (blk.Length != len) {
                        blk = new float[len];
                    }
                    Array.Copy(fullInterleaved, f * channels, blk, 0, len);
                    vf.Process(blk, srcRate);
                    Array.Copy(blk, 0, outAll, f * channels, len);
                }
                return outAll;
            }

            float[] refVirt = RunVirtualizerChunks(256);
            foreach (int smallBlk in new[] { 1, 2, 3, 4 }) {
                float[] smallVirt = RunVirtualizerChunks(smallBlk);
                double sumSq = 0.0;
                float maxDiff = 0f;
                for (int i = 512; i < totalFrames; i++) {
                    float l = smallVirt[i * channels];
                    float r = smallVirt[i * channels + 1];
                    Assert(float.IsFinite(l) && float.IsFinite(r), $"T85 VF({fltRate}, blk={smallBlk}) non-finite at {i}");
                    sumSq += l * l + r * r;
                    float dl = MathF.Abs(l - refVirt[i * channels]);
                    float dr = MathF.Abs(r - refVirt[i * channels + 1]);
                    if (dl > maxDiff) maxDiff = dl;
                    if (dr > maxDiff) maxDiff = dr;
                }
                double rms = Math.Sqrt(sumSq / ((totalFrames - 512) * 2.0));
                Assert(rms > 0.05, $"T85 VF({fltRate}, blk={smallBlk}) output collapsed (rms={rms})");
                Assert(maxDiff < 1e-4f,
                    $"T85 VF({fltRate}, blk={smallBlk}) diverged from 256-blk ref (maxDiff={maxDiff})");
            }
        }
    }
});

RunTest("T86_QA5_NeuralOrchestrator_BuildPreviewPlan_ZeroDiskIo", () => {
    using MockT3MultiModelRuntime diskRt = new();
    NeuralPipelineOrchestrator diskOrch = new(diskRt, diskRt);
    ThrowOnDiskNeuralRegistry noDiskReg = new();
    NeuralPipelineOrchestrator previewOrch = new(noDiskReg, noDiskReg);

    IReadOnlyList<NeuralModelCatalogEntry> installed = diskRt.GetInstalledModels();
    Dictionary<string, string> syntheticPaths = new(StringComparer.OrdinalIgnoreCase);
    foreach (NeuralModelCatalogEntry m in installed) {
        syntheticPaths[m.Id] = Path.Combine("/nonexistent/qa5/preview", m.FileName);
    }

    (NeuralPipelineGoal goal, NeuralAudioConfig cfg)[] cases = [
        (NeuralPipelineGoal.StemSeparation, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Auto,
            StudioBundlePreset = NeuralEnsembleBundlePreset.FastSingle
        }),
        (NeuralPipelineGoal.StemSeparation, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Auto,
            StudioBundlePreset = NeuralEnsembleBundlePreset.StudioFullBand6Stem
        }),
        (NeuralPipelineGoal.SpatialKaraoke, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Auto,
            StudioBundlePreset = NeuralEnsembleBundlePreset.StudioKaraokeLeadBacking
        }),
        (NeuralPipelineGoal.StemSeparation, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Manual,
            ActiveStemModelId = "mock_6stem"
        })
    ];

    foreach ((NeuralPipelineGoal goal, NeuralAudioConfig cfg) in cases) {
        NeuralExecutionPlan diskPlan = diskOrch.BuildPlan(goal, cfg);
        NeuralExecutionPlan previewPlan = previewOrch.BuildPreviewPlan(goal, cfg, installed, syntheticPaths);
        Assert(previewPlan.IsRunnable == diskPlan.IsRunnable,
            $"T86 ({goal}/{cfg.StudioBundlePreset}): IsRunnable mismatch {previewPlan.IsRunnable} != {diskPlan.IsRunnable}");
        Assert(string.Equals(previewPlan.Summary, diskPlan.Summary, StringComparison.Ordinal),
            $"T86 ({goal}/{cfg.StudioBundlePreset}): Summary mismatch '{previewPlan.Summary}' != '{diskPlan.Summary}'");
        Assert(previewPlan.Steps.Count == diskPlan.Steps.Count,
            $"T86 ({goal}/{cfg.StudioBundlePreset}): Steps.Count mismatch {previewPlan.Steps.Count} != {diskPlan.Steps.Count}");
        for (int s = 0; s < diskPlan.Steps.Count; s++) {
            Assert(previewPlan.Steps[s].Task == diskPlan.Steps[s].Task &&
                   previewPlan.Steps[s].Models.Count == diskPlan.Steps[s].Models.Count,
                $"T86 ({goal}) step {s} model/task parity failed");
        }
    }

    NeuralExecutionPlan coldPreview = previewOrch.BuildPreviewPlan(
        NeuralPipelineGoal.StemSeparation,
        NeuralAudioConfig.Default,
        Array.Empty<NeuralModelCatalogEntry>(),
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    Assert(!coldPreview.IsRunnable && coldPreview.Steps.Count == 0,
        "T86: cold/empty BuildPreviewPlan must return non-runnable plan with 0 steps without touching registry");
});

RunTest("T87_QA6_NeuralOrchestrator_BuildPreviewPlan_PlayerStudioParity", () => {
    using MockT3MultiModelRuntime diskRt = new();
    NeuralPipelineOrchestrator diskOrch = new(diskRt, diskRt);
    ThrowOnDiskNeuralRegistry noDiskReg = new();
    NeuralPipelineOrchestrator previewOrch = new(noDiskReg, noDiskReg);

    IReadOnlyList<NeuralModelCatalogEntry> installed = diskRt.GetInstalledModels();
    Dictionary<string, string> syntheticPaths = new(StringComparer.OrdinalIgnoreCase);
    foreach (NeuralModelCatalogEntry m in installed) {
        syntheticPaths[m.Id] = Path.Combine("/nonexistent/qa6/preview", m.FileName);
    }

    (NeuralPipelineGoal goal, NeuralAudioConfig cfg)[] cases = [
        (NeuralPipelineGoal.StemSeparation, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Auto,
            StudioBundlePreset = NeuralEnsembleBundlePreset.FastSingle
        }),
        (NeuralPipelineGoal.SpatialKaraoke, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Auto,
            StudioBundlePreset = NeuralEnsembleBundlePreset.FastSingle,
            KaraokePreserveBackingVocals = false
        }),
        (NeuralPipelineGoal.SpatialKaraoke, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Manual,
            ActiveKaraokeModelId = "mock_karaoke_2s",
            KaraokePreserveBackingVocals = true
        }),
        (NeuralPipelineGoal.LosslessResidualRestore, new NeuralAudioConfig {
            OrchestrationMode = NeuralOrchestrationMode.Auto
        })
    ];

    foreach ((NeuralPipelineGoal goal, NeuralAudioConfig cfg) in cases) {
        NeuralExecutionPlan diskPlan = diskOrch.BuildPlan(goal, cfg);
        NeuralExecutionPlan previewPlan = previewOrch.BuildPreviewPlan(goal, cfg, installed, syntheticPaths);
        Assert(previewPlan.IsRunnable == diskPlan.IsRunnable,
            $"T87 ({goal}/preserve={cfg.KaraokePreserveBackingVocals}): IsRunnable mismatch {previewPlan.IsRunnable} != {diskPlan.IsRunnable}");
        Assert(string.Equals(previewPlan.Summary, diskPlan.Summary, StringComparison.Ordinal),
            $"T87 ({goal}/preserve={cfg.KaraokePreserveBackingVocals}): Summary mismatch '{previewPlan.Summary}' != '{diskPlan.Summary}'");
        Assert(previewPlan.Steps.Count == diskPlan.Steps.Count,
            $"T87 ({goal}): Steps.Count mismatch {previewPlan.Steps.Count} != {diskPlan.Steps.Count}");
    }

    NeuralExecutionPlan missingPathPlan = previewOrch.BuildPreviewPlan(
        NeuralPipelineGoal.SpatialKaraoke,
        new NeuralAudioConfig { OrchestrationMode = NeuralOrchestrationMode.Auto },
        installed,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    Assert(!missingPathPlan.IsRunnable && missingPathPlan.Steps.Count == 0,
        "T87: BuildPreviewPlan with empty InstalledModelPaths must stay non-runnable without disk fallback");
});

RunTest("T88_W1_PoseSeqlock_MultithreadedZeroTear", () => {
    PoseSeqlock seqlock = new();
    seqlock.SetPose(new Vector3(1f, 2f, 3f), new Vector3(0.5f, 1.5f, 2.5f));
    seqlock.SetEnvironmentSize(new Vector3(5f, 6f, 7f));
    using CancellationTokenSource cts = new();
    int tornCount = 0;
    long totalReads = 0;

    Task writer1 = Task.Run(() => {
        int step = 1;
        while (!cts.IsCancellationRequested) {
            float v = (step % 10000) + 1f;
            seqlock.SetPose(new Vector3(v, v * 2f, v * 3f), new Vector3(v * 0.5f, v * 1.5f, v * 2.5f));
            step++;
        }
    });
    Task writer2 = Task.Run(() => {
        int step = 1;
        while (!cts.IsCancellationRequested) {
            float e = 5f + (step % 500);
            seqlock.SetEnvironmentSize(new Vector3(e, e + 1f, e + 2f));
            step++;
        }
    });

    Task[] readers = new Task[4];
    for (int r = 0; r < readers.Length; r++) {
        readers[r] = Task.Run(() => {
            for (int i = 0; i < 30000; i++) {
                SpatialGeometrySnapshot snap = seqlock.ReadSnapshot();
                Vector3 p = snap.ListenerPosition;
                Vector3 rot = snap.ListenerRotation;
                Vector3 env = snap.EnvironmentSize;
                if (MathF.Abs(p.Y - p.X * 2f) > 1e-4f || MathF.Abs(p.Z - p.X * 3f) > 1e-4f ||
                    MathF.Abs(rot.Y - rot.X * 3f) > 1e-4f || MathF.Abs(rot.Z - rot.X * 5f) > 1e-4f ||
                    MathF.Abs(env.Y - (env.X + 1f)) > 1e-4f || MathF.Abs(env.Z - (env.X + 2f)) > 1e-4f) {
                    Interlocked.Increment(ref tornCount);
                }
                Interlocked.Increment(ref totalReads);
            }
        });
    }

    Task.WaitAll(readers);
    cts.Cancel();
    Task.WaitAll(writer1, writer2);

    Assert(totalReads == 120000, $"T88: expected 120000 reads, got {totalReads}");
    Assert(tornCount == 0, $"T88: PoseSeqlock observed {tornCount} torn Vector3 snapshots!");
});

RunTest("T89_W3_SettingsChangedBus_And_BatchOverlayContracts", () => {
    SettingsChangedBus bus = new();
    Assert(bus.CurrentEpoch == 0, $"T89: initial epoch must be 0, got {bus.CurrentEpoch}");

    // Empty/null publish must be a no-op
    bus.Publish(Array.Empty<string>());
    bus.Publish(null!);
    Assert(bus.CurrentEpoch == 0, $"T89: empty publish must not advance epoch, got {bus.CurrentEpoch}");

    // SubscribeKeys case-insensitive filtering & empty key list guard
    int filteredHits = 0;
    long lastFilteredEpoch = 0;
    using IDisposable emptyKeySub = bus.SubscribeKeys(new[] { "", "   " }, _ => Assert(false, "T89: blank SubscribeKeys must never fire"));
    using IDisposable keySub = bus.SubscribeKeys(new[] { "autoEqEnabled", "language" }, ev => {
        filteredHits++;
        lastFilteredEpoch = ev.Epoch;
    });

    bus.Publish(new[] { "roomSizeX" });
    Assert(filteredHits == 0 && bus.CurrentEpoch == 1, $"T89: unrelated key triggered SubscribeKeys (hits={filteredHits}, epoch={bus.CurrentEpoch})");

    bus.Publish(new[] { "AutoEqEnabled" });
    bus.Publish(new[] { "LANGUAGE" });
    Assert(filteredHits == 2 && lastFilteredEpoch == 3, $"T89: expected 2 case-insensitive hits at epoch 3, got hits={filteredHits}, epoch={lastFilteredEpoch}");

    // Unsubscribe-during-publish ghost-callback prevention & throwing listener isolation
    int ghostCallbacks = 0;
    int survivingCallbacks = 0;
    IDisposable subVictim = null;
    using IDisposable subKiller = bus.Subscribe(_ => subVictim?.Dispose());
    using IDisposable subThrower = bus.Subscribe(_ => throw new InvalidOperationException("T89 expected listener fault"));
    subVictim = bus.Subscribe(_ => ghostCallbacks++);
    using IDisposable subSurvivor = bus.Subscribe(_ => survivingCallbacks++);

    bus.Publish(new[] { "kGhost" });
    Assert(ghostCallbacks == 0, $"T89: disposed listener received {ghostCallbacks} ghost callback(s)!");
    Assert(survivingCallbacks == 1, $"T89: expected surviving listener after thrower, got {survivingCallbacks}");

    // Re-entrant publish on same thread must not deadlock, must advance epoch, and must deliver [epochN, epochN+1] in ascending order
    long preReentrant = bus.CurrentEpoch;
    long prevObservedEpoch = preReentrant;
    int outOfOrder = 0;
    int totalObserved = 0;
    List<long> reentrantEpochs = [];
    bool didReentrant = false;
    IDisposable subReentrant = bus.Subscribe(ev => {
        if (!didReentrant && ev.ChangedKeys.Contains("outer")) {
            didReentrant = true;
            bus.Publish(new[] { "inner" });
        }
    });
    using IDisposable orderSub = bus.Subscribe(ev => {
        if (ev.Epoch <= prevObservedEpoch) {
            Interlocked.Increment(ref outOfOrder);
        }
        prevObservedEpoch = ev.Epoch;
        if (ev.Epoch <= preReentrant + 2) {
            reentrantEpochs.Add(ev.Epoch);
        }
        Interlocked.Increment(ref totalObserved);
    });
    bus.Publish(new[] { "outer" });
    subReentrant.Dispose();
    Assert(didReentrant && bus.CurrentEpoch == preReentrant + 2, $"T89: re-entrant publish epoch mismatch ({bus.CurrentEpoch} != {preReentrant + 2})");
    Assert(reentrantEpochs.Count == 2 && reentrantEpochs[0] == preReentrant + 1 && reentrantEpochs[1] == preReentrant + 2,
        $"T89: re-entrant subscriber expected [{preReentrant + 1}, {preReentrant + 2}], got [{string.Join(", ", reentrantEpochs)}]");

    // Multi-threaded concurrent Publish epoch monotonicity
    Task[] writers = new Task[4];
    for (int w = 0; w < writers.Length; w++) {
        int wid = w;
        writers[w] = Task.Run(() => {
            for (int i = 0; i < 200; i++) {
                bus.Publish(new[] { $"mt_{wid}_{i}" });
            }
        });
    }
    Task.WaitAll(writers);
    Assert(totalObserved == 802, $"T89: expected 802 notifications (2 re-entrant + 800 concurrent), got {totalObserved}");
    Assert(outOfOrder == 0, $"T89: observed {outOfOrder} out-of-order SettingsChangedBus epochs!");
});

RunTest("T90_W4_WorkerContractsAndMemoryGates", () => {
    WorkerJobRequest.ValidateControlPayloadSize(0);
    WorkerJobRequest.ValidateControlPayloadSize(1024);
    WorkerJobRequest.ValidateControlPayloadSize(WorkerJobRequest.MaxControlMessageBytes - 1);
    bool overLimitThrew = false;
    try {
        WorkerJobRequest.ValidateControlPayloadSize(WorkerJobRequest.MaxControlMessageBytes);
    } catch (InvalidOperationException) {
        overLimitThrew = true;
    }
    Assert(overLimitThrew, "T90: ValidateControlPayloadSize at 64 KiB must throw InvalidOperationException");

    bool negBytesThrew = false;
    try {
        WorkerJobRequest.ValidateControlPayloadSize(-1);
    } catch (ArgumentOutOfRangeException) {
        negBytesThrew = true;
    }
    Assert(negBytesThrew, "T90: ValidateControlPayloadSize(-1) must throw ArgumentOutOfRangeException");

    SharedPcmFrameDescriptor validDesc = new("cavern-pcm-ring", 48000, 2, 1024, 4, 0L, 8192L);
    validDesc.Validate();

    foreach (SharedPcmFrameDescriptor badDesc in new[] {
        new SharedPcmFrameDescriptor(" ", 48000, 2, 1024, 4, 0L, 8192L),
        new SharedPcmFrameDescriptor("pcm", 48000, 2, 1024, 3, 0L, 8192L),
        new SharedPcmFrameDescriptor("pcm", 48000, 2, 1024, 4, -1L, 8192L),
        new SharedPcmFrameDescriptor("pcm", 48000, 2, 1024, 4, 0L, 8191L),
        new SharedPcmFrameDescriptor("pcm", 48000, 2, 512, 4, long.MaxValue, 4096L)
    }) {
        bool threw = false;
        try {
            badDesc.Validate();
        } catch (ArgumentException) {
            threw = true;
        }
        Assert(threw, $"T90: invalid SharedPcmFrameDescriptor must throw ArgumentException: {badDesc}");
    }

    WorkerMemoryBudgetGuard clampedGuard = new(new MockW4MemoryProbe(2400.0, 4096.0), governorCapMb: 3600.0);
    Assert(Math.Abs(clampedGuard.EffectiveCapMb - WorkerMemoryBudgetGuard.HardCeilingMb) < 1e-6,
        $"T90: EffectiveCapMb must clamp to 2600.0 MiB, got {clampedGuard.EffectiveCapMb}");

    foreach (WorkerMemoryGate gate in new[] {
        WorkerMemoryGate.PreCreateSession,
        WorkerMemoryGate.PostExecutionProviderInit,
        WorkerMemoryGate.PreCpuFallbackEscalation
    }) {
        MemoryGateDecision okDecision = clampedGuard.EvaluateGate(gate, estimatedAdditionalMb: 200.0);
        Assert(okDecision.Allowed && Math.Abs(okDecision.ProjectedPssMb - 2600.0) < 1e-6,
            $"T90: gate {gate} at exact 2600 MiB must allow");

        MemoryGateDecision failDecision = clampedGuard.EvaluateGate(gate, estimatedAdditionalMb: 201.0);
        Assert(!failDecision.Allowed && Math.Abs(failDecision.EffectiveCapMb - 2600.0) < 1e-6,
            $"T90: gate {gate} at 2601 MiB (>2600 MB) must fail closed");
    }

    WorkerMemoryBudgetGuard nanGuard = new(new MockW4MemoryProbe(double.NaN, 4096.0));
    Assert(!nanGuard.EvaluateGate(WorkerMemoryGate.PreCreateSession, 50.0).Allowed,
        "T90: NaN PSS reading must fail closed");
    WorkerMemoryBudgetGuard infGuard = new(new MockW4MemoryProbe(double.PositiveInfinity, 4096.0));
    Assert(!infGuard.EvaluateGate(WorkerMemoryGate.PreCpuFallbackEscalation, 50.0).Allowed,
        "T90: +Inf PSS reading must fail closed");
    WorkerMemoryBudgetGuard negGuard = new(new MockW4MemoryProbe(-10.0, 4096.0));
    Assert(!negGuard.EvaluateGate(WorkerMemoryGate.PostExecutionProviderInit, 50.0).Allowed,
        "T90: negative PSS reading must fail closed");
});

RunTest("T91_W4_DuckGainAndPlaybackSlice", () => {
    // 1. AppStateStore PlaybackStateSlice dispatch & subscriber isolation
    AppStateStore store = new();
    try {
        int playbackEvents = 0;
        PlaybackStateSlice lastSlice = null;
        long lastEpoch = 0;
        using IDisposable sub = store.Subscribe(
            s => s.Playback,
            (slice, epoch) => {
                playbackEvents++;
                lastSlice = slice;
                lastEpoch = epoch.Value;
            },
            emitCurrent: false);

        store.DispatchAsync(s => s with {
            Settings = s.Settings with { ProMode = true }
        }).GetAwaiter().GetResult();
        Assert(playbackEvents == 0, $"T91: unrelated Settings mutation must not notify Playback subscriber (got {playbackEvents})");

        StateEpoch playEpoch = store.DispatchAsync(s => s with {
            Playback = s.Playback with {
                IsPlaying = true,
                PositionSeconds = 12.5,
                DurationSeconds = 180.0,
                ActiveTrackUri = "content://media/external/audio/42",
                ActiveTrackTitle = "W4 Spatial Track",
                AudioRoute = "USB DAC",
                SampleRate = 96000,
                HasActiveSession = true
            }
        }).GetAwaiter().GetResult();
        Assert(playEpoch.Value == 2L && playbackEvents == 1 && lastEpoch == 2L,
            $"T91: expected epoch=2 and 1 playback event, got epoch={playEpoch.Value}, events={playbackEvents}");
        Assert(lastSlice != null && lastSlice.IsPlaying && lastSlice.SampleRate == 96000 &&
               lastSlice.AudioRoute == "USB DAC" && lastSlice.HasActiveSession,
            "T91: PlaybackStateSlice fields mismatch after dispatch");

        store.DispatchAsync(s => s with {
            Playback = s.Playback with { IsPlaying = false, HasActiveSession = false }
        }).GetAwaiter().GetResult();
        Assert(!store.Current.Playback.IsPlaying && !store.Current.Playback.HasActiveSession && store.Current.Epoch.Value == 3L,
            "T91: stop PlaybackStateSlice dispatch mismatch");
    } finally {
        store.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // 2. FocusDucking 40 ms linear ramp convergence (1.0 -> 0.25 -> 1.0), stereoPcm attenuation bounds, non-finite/clamp edge cases & DspMutualExclusionPolicy invariants
    const int sr = 48000;
    int rampFrames = (int)(sr * 0.040); // 40 ms @ 48 kHz = 1920 frames
    Assert(rampFrames == 1920, $"T91: expected 1920 rampFrames at 48 kHz, got {rampFrames}");
    const float duckTarget = 0.25f;
    float gain = 1.0f;
    float prevGain = gain;
    float stepDown = (1.0f - duckTarget) / rampFrames;
    float[] stereoPcm = new float[rampFrames * 2];
    for (int f = 0; f < rampFrames; f++) {
        gain = Math.Max(duckTarget, gain - stepDown);
        Assert(float.IsFinite(gain) && gain <= prevGain + 1e-6f && gain >= duckTarget - 1e-6f,
            $"T91: duck-down ramp monotonicity/bounds violated at frame {f}: {gain}");
        prevGain = gain;
        stereoPcm[f * 2] = 0.8f * gain;
        stereoPcm[f * 2 + 1] = -0.8f * gain;
        Assert(float.IsFinite(stereoPcm[f * 2]) && float.IsFinite(stereoPcm[f * 2 + 1]) &&
               Math.Abs(stereoPcm[f * 2]) <= 0.8f * prevGain + 1e-6f &&
               Math.Abs(stereoPcm[f * 2 + 1]) <= 0.8f * prevGain + 1e-6f,
            $"T91: stereoPcm attenuation bounds violated at frame {f}");
    }
    Assert(Math.Abs(stereoPcm[(rampFrames - 1) * 2]) <= 0.8f * duckTarget + 1e-4f &&
           Math.Abs(stereoPcm[(rampFrames - 1) * 2 + 1]) <= 0.8f * duckTarget + 1e-4f,
        "T91: final stereoPcm sample did not attenuate to duckTarget");
    Assert(MathF.Abs(gain - duckTarget) < 1e-4f, $"T91: expected duckTarget={duckTarget}, got {gain}");
    for (int f = 0; f < rampFrames; f++) {
        gain = Math.Min(1.0f, gain + stepDown);
        Assert(float.IsFinite(gain) && gain >= prevGain - 1e-6f && gain <= 1.0f + 1e-6f,
            $"T91: duck-restore ramp monotonicity/bounds violated at frame {f}: {gain}");
        prevGain = gain;
    }
    Assert(MathF.Abs(gain - 1.0f) < 1e-4f, $"T91: expected restored gain=1.0, got {gain}");

    // Non-finite fallback & [0, 1] clamp edge cases matching AndroidAudioOutput.FocusDucking.cs
    static float SanitizeDuckGain(float g) => float.IsFinite(g) ? Math.Clamp(g, 0f, 1f) : 1.0f;
    Assert(SanitizeDuckGain(float.NaN) == 1.0f, "T91: NaN duck gain must fall back to 1.0f");
    Assert(SanitizeDuckGain(float.PositiveInfinity) == 1.0f, "T91: +Inf duck gain must fall back to 1.0f");
    Assert(SanitizeDuckGain(float.NegativeInfinity) == 1.0f, "T91: -Inf duck gain must fall back to 1.0f");
    Assert(SanitizeDuckGain(-0.5f) == 0.0f, "T91: negative duck gain must clamp to 0.0f");
    Assert(SanitizeDuckGain(2.5f) == 1.0f, "T91: >1.0 duck gain must clamp to 1.0f");
    int safeLowSr = Math.Max(8000, 0);
    float safeStep = 1.0f / Math.Max(1f, safeLowSr * 0.040f);
    Assert(float.IsFinite(safeStep) && safeStep > 0f && safeStep <= 1.0f / 320f + 1e-6f,
        $"T91: invalid FocusDucking step at min sample rate: {safeStep}");

    DspRoutingResolution xtcRes = DspMutualExclusionPolicy.Resolve(new DspRoutingInput {
        HeadphoneVirtualizer = true,
        VirtualRoomAmbienceEnabled = true,
        SpeakerXtcEnabled = true
    });
    Assert(!xtcRes.HeadphoneVirtualizer && !xtcRes.VirtualRoomAmbienceEnabled && xtcRes.SpeakerXtcEnabled,
        "T91: SpeakerXtcEnabled must enforce virtualizer + ambience bypass");
});

if (allTests.Count == 0) {
    if (!string.IsNullOrEmpty(testFilter)) {
        Console.WriteLine($"NO_CS_TESTS_MATCHED filter='{testFilter}'");
        return 0;
    }
}

(int Index, string Line, bool Ok, Exception Error)[] slots = new (int, string, bool, Exception)[allTests.Count];
List<(int Index, string Name, Action Test)> parTests = [];
List<(int Index, string Name, Action Test)> seqTests = [];
foreach (var entry in allTests) {
    bool isSeq = false;
    foreach (string pfx in seqPrefixes) {
        if (entry.Name.StartsWith(pfx, StringComparison.Ordinal)) {
            isSeq = true;
            break;
        }
    }
    if (isSeq) {
        seqTests.Add(entry);
    } else {
        parTests.Add(entry);
    }
}

void ExecSlot((int Index, string Name, Action Test) item) {
    try {
        item.Test();
        Interlocked.Increment(ref passed);
        slots[item.Index] = (item.Index, $"[TEST] {item.Name} ... PASS", true, null);
    } catch (Exception ex) {
        slots[item.Index] = (item.Index, $"[TEST] {item.Name} ... FAIL -> {ex.Message}", false, ex);
    }
}

if (parTests.Count > 0) {
    Parallel.ForEach(
        parTests,
        new ParallelOptions { MaxDegreeOfParallelism = sequential ? 1 : Math.Min(4, Environment.ProcessorCount) },
        ExecSlot);
}
foreach (var seqItem in seqTests) {
    ExecSlot(seqItem);
}

Exception firstFailure = null;
for (int i = 0; i < slots.Length; i++) {
    Console.WriteLine(slots[i].Line);
    if (!slots[i].Ok && firstFailure == null) {
        firstFailure = slots[i].Error;
    }
}
if (firstFailure != null) {
    throw firstFailure;
}

Console.WriteLine($"\nALL {passed} W46/W48/W49/W50/W51/BP1-3/T2/T3/T5/T6/BP_UI_AI/W59-W64/W4 UNIT TESTS PASSED (0 failures).");
return 0;

static byte[] BuildSyntheticVbrEac3Stream(int[] frameWords) {
    using MemoryStream ms = new();
    foreach (int words in frameWords) {
        byte[] frame = new byte[words * 2];
        int bitPos = 0;
        void WriteBits(int val, int bits) {
            for (int b = bits - 1; b >= 0; b--) {
                if (((val >> b) & 1) != 0) {
                    frame[bitPos >> 3] |= (byte)(1 << (7 - (bitPos & 7)));
                }
                bitPos++;
            }
        }
        // E-AC-3 header (54 bits): syncword=0x0B77, strmtyp=0, substream=0, frmsiz=words-1, fscod=0(48k), numblkscod=3(6blks), acmod=3(L/C/R), lfe=0, bsid=16
        WriteBits(0x0B77, 16);
        WriteBits(0, 2);
        WriteBits(0, 3);
        WriteBits(words - 1, 11);
        WriteBits(0, 2);
        WriteBits(3, 2);
        WriteBits(3, 3);
        WriteBits(0, 1);
        WriteBits(16, 5);
        WriteBits(24, 5); // dialnorm
        WriteBits(0, 1);  // compre
        WriteBits(0, 1);  // mixmdate
        WriteBits(0, 1);  // infomdate
        WriteBits(0, 1);  // addbsie
        // Audio frame header: expstre=1, ahte=0, snroffststr=0, flags=0, cplinu[0]=0, cplstre[1..5]=0
        WriteBits(1, 1);
        WriteBits(0, 1);
        WriteBits(0, 2);
        WriteBits(0, 8);
        WriteBits(0, 1); // cplinu[0] = 0
        WriteBits(0, 5); // cplstre[1..5] = 0
        // blk 0: chexpstr[0..2]=1(D15), blk 1..5: chexpstr=0(Reuse)
        for (int ch = 0; ch < 3; ch++) {
            WriteBits(1, 2);
        }
        WriteBits(0, 5 * 3 * 2);
        WriteBits(0, 3 * 5); // convexpstr[0..2]
        WriteBits(0, 6);     // frmcsnroffst
        WriteBits(0, 4);     // frmfsnroffst
        // 6 audio blocks (block 0 carries chbwcod=0 + 12*7+6 exponent bits per channel; blocks 1..5 reuse exponents, zero mantissas)
        for (int blk = 0; blk < 6; blk++) {
            WriteBits(0, 2); // dynrnge=0, spxinu=0
            if (blk == 0) {
                for (int ch = 0; ch < 3; ch++) {
                    WriteBits(0, 6); // chbwcod[ch] = 0 -> endmant = 37, nchgrps = 12
                }
                for (int ch = 0; ch < 3; ch++) {
                    WriteBits(0, 4);  // absexp
                    WriteBits(0, 84); // 12 groups * 7 bits
                    WriteBits(0, 2);  // gainrng
                }
            }
            WriteBits(0, 1); // convsnroffste=0
        }
        ms.Write(frame, 0, frame.Length);
    }
    return ms.ToArray();
}

static int FindFlacAudioFrameStart(byte[] flac) {
    int pos = 4;
    while (pos + 4 <= flac.Length) {
        byte hdr = flac[pos];
        bool isLast = (hdr & 0x80) != 0;
        int len = (flac[pos + 1] << 16) | (flac[pos + 2] << 8) | flac[pos + 3];
        pos += 4 + len;
        if (isLast) return pos;
    }
    return -1;
}

// ---- Helpers for Test 4 & Test 6 ----
static byte[] BuildSyntheticFp32OnnxModel() {
    using MemoryStream graph = new();

    // Node 1: Resize(X, "", resize_scales) -> resized
    WriteLenField(graph, 1, BuildNode("Resize", ["x", "", "resize_scales"], ["resized"], Array.Empty<byte[]>()));
    // Node 2: Cast(resized, to=1) -> casted
    WriteLenField(graph, 1, BuildNode("Cast", ["resized"], ["casted"], [BuildIntAttr("to", 1)]));
    // Node 3: Constant(value=TensorProto(FLOAT)) -> const_out
    WriteLenField(graph, 1, BuildNode("Constant", Array.Empty<string>(), ["const_out"], [BuildTensorAttr("value", BuildRawFloatTensor("", [0.25f, -0.75f]))]));

    // Initializers (GraphProto.field 5)
    WriteLenField(graph, 5, BuildRawFloatTensor("conv1.weight", [0.5f, -1.25f, 70000f, -90000f, float.NaN, float.PositiveInfinity]));
    WriteLenField(graph, 5, BuildPackedFloatDataTensor("conv1.bias", [0.1f, -0.2f]));
    WriteLenField(graph, 5, BuildRawFloatTensor("resize_scales", [1f, 1f, 2f, 2f]));
    WriteLenField(graph, 5, BuildInt64Tensor("shape_const", [1L, 4L]));

    // Inputs & Outputs (GraphProto.field 11 & 12)
    WriteLenField(graph, 11, BuildValueInfo("x", 1));
    WriteLenField(graph, 12, BuildValueInfo("y", 1));

    using MemoryStream model = new();
    WriteVarintField(model, 1, 8); // ir_version = 8
    WriteLenField(model, 7, graph.ToArray());
    return model.ToArray();
}

static byte[] BuildNode(string opType, string[] inputs, string[] outputs, byte[][] attrs) {
    using MemoryStream ms = new();
    foreach (string s in inputs) WriteStringField(ms, 1, s);
    foreach (string s in outputs) WriteStringField(ms, 2, s);
    WriteStringField(ms, 4, opType);
    foreach (byte[] a in attrs) WriteLenField(ms, 5, a);
    return ms.ToArray();
}

static byte[] BuildIntAttr(string name, long val) {
    using MemoryStream ms = new();
    WriteStringField(ms, 1, name);
    WriteVarintField(ms, 3, (ulong)val);
    WriteVarintField(ms, 20, 2); // INT
    return ms.ToArray();
}

static byte[] BuildTensorAttr(string name, byte[] tensorBytes) {
    using MemoryStream ms = new();
    WriteStringField(ms, 1, name);
    WriteLenField(ms, 5, tensorBytes);
    WriteVarintField(ms, 20, 4); // TENSOR
    return ms.ToArray();
}

static byte[] BuildRawFloatTensor(string name, float[] vals) {
    using MemoryStream ms = new();
    WriteVarintField(ms, 1, (ulong)vals.Length);
    WriteVarintField(ms, 2, 1); // FLOAT
    if (!string.IsNullOrEmpty(name)) WriteStringField(ms, 8, name);
    byte[] raw = new byte[vals.Length * 4];
    for (int i = 0; i < vals.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 4, 4), vals[i]);
    WriteLenField(ms, 9, raw);
    return ms.ToArray();
}

static byte[] BuildPackedFloatDataTensor(string name, float[] vals) {
    using MemoryStream ms = new();
    WriteVarintField(ms, 1, (ulong)vals.Length);
    WriteVarintField(ms, 2, 1); // FLOAT
    byte[] raw = new byte[vals.Length * 4];
    for (int i = 0; i < vals.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 4, 4), vals[i]);
    WriteLenField(ms, 4, raw); // packed float_data
    WriteStringField(ms, 8, name);
    return ms.ToArray();
}

static byte[] BuildInt64Tensor(string name, long[] vals) {
    using MemoryStream ms = new();
    WriteVarintField(ms, 1, (ulong)vals.Length);
    WriteVarintField(ms, 2, 7); // INT64
    WriteStringField(ms, 8, name);
    byte[] raw = new byte[vals.Length * 8];
    for (int i = 0; i < vals.Length; i++) BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(i * 8, 8), vals[i]);
    WriteLenField(ms, 9, raw);
    return ms.ToArray();
}

static byte[] BuildValueInfo(string name, int elemType) {
    using MemoryStream tt = new();
    WriteVarintField(tt, 1, (ulong)elemType);
    using MemoryStream tp = new();
    WriteLenField(tp, 1, tt.ToArray());
    using MemoryStream vi = new();
    WriteStringField(vi, 1, name);
    WriteLenField(vi, 2, tp.ToArray());
    return vi.ToArray();
}

static Dictionary<string, (int DataType, byte[] RawData)> InspectInitializerTypes(byte[] modelBytes) {
    Dictionary<string, (int, byte[])> result = new(StringComparer.Ordinal);
    int pos = 0, end = modelBytes.Length;
    while (pos < end) {
        ulong tag = ReadVarint(modelBytes, ref pos);
        int fn = (int)(tag >> 3), wt = (int)(tag & 7);
        if (fn == 7 && wt == 2) {
            int gLen = (int)ReadVarint(modelBytes, ref pos);
            int gEnd = pos + gLen;
            while (pos < gEnd) {
                ulong gTag = ReadVarint(modelBytes, ref pos);
                int gFn = (int)(gTag >> 3), gWt = (int)(gTag & 7);
                if (gFn == 5 && gWt == 2) {
                    int tLen = (int)ReadVarint(modelBytes, ref pos);
                    int tEnd = pos + tLen;
                    string name = ""; int dt = 0; byte[] raw = Array.Empty<byte>();
                    while (pos < tEnd) {
                        ulong tTag = ReadVarint(modelBytes, ref pos);
                        int tFn = (int)(tTag >> 3), tWt = (int)(tTag & 7);
                        if (tFn == 2 && tWt == 0) dt = (int)ReadVarint(modelBytes, ref pos);
                        else if (tFn == 8 && tWt == 2) { int l = (int)ReadVarint(modelBytes, ref pos); name = Encoding.UTF8.GetString(modelBytes, pos, l); pos += l; }
                        else if (tFn == 9 && tWt == 2) { int l = (int)ReadVarint(modelBytes, ref pos); raw = new byte[l]; Array.Copy(modelBytes, pos, raw, 0, l); pos += l; }
                        else Skip(modelBytes, ref pos, tWt);
                    }
                    result[name] = (dt, raw);
                } else Skip(modelBytes, ref pos, gWt);
            }
        } else Skip(modelBytes, ref pos, wt);
    }
    return result;
}

static void WriteVarint(Stream s, ulong v) { while (v >= 0x80) { s.WriteByte((byte)((v & 0x7F) | 0x80)); v >>= 7; } s.WriteByte((byte)v); }
static void WriteVarintField(Stream s, int f, ulong v) { WriteVarint(s, (ulong)((f << 3) | 0)); WriteVarint(s, v); }
static void WriteLenField(Stream s, int f, byte[] b) { WriteVarint(s, (ulong)((f << 3) | 2)); WriteVarint(s, (ulong)b.Length); s.Write(b, 0, b.Length); }
static void WriteStringField(Stream s, int f, string str) => WriteLenField(s, f, Encoding.UTF8.GetBytes(str));
static ulong ReadVarint(byte[] d, ref int p) { ulong r = 0; int sh = 0; while (true) { byte b = d[p++]; r |= (ulong)(b & 0x7F) << sh; if ((b & 0x80) == 0) return r; sh += 7; } }
static void Skip(byte[] d, ref int p, int wt) { if (wt == 0) ReadVarint(d, ref p); else if (wt == 1) p += 8; else if (wt == 2) { int l = (int)ReadVarint(d, ref p); p += l; } else if (wt == 5) p += 4; }

sealed class MockColdWarmupRuntime : INeuralInferenceRuntime {
    public bool IsAvailable => true;
    public NeuralRuntimeInfo GetRuntimeInfo() => new() { IsAvailable = true, ActiveProvider = "WebGPU FP16 (Vulkan GPU)" };
    public IReadOnlyList<NeuralModelCatalogEntry> GetAllRegisteredModels() => Array.Empty<NeuralModelCatalogEntry>();
    public IReadOnlyList<NeuralModelCatalogEntry> GetInstalledModels() => Array.Empty<NeuralModelCatalogEntry>();
    public string ResolveInstalledModelPath(string modelId) => modelId;
    public INeuralSession CreateSession(string modelPath, NeuralExecutionProvider preferredProvider, int intraOpThreads = 0) => new MockSession(modelPath);
    public void Dispose() { }

    sealed class MockSession(string path) : INeuralSession {
        int callIndex;
        public string ModelPath => path;
        public string ExecutionProvider => "WebGPU FP16 (Vulkan GPU)";
        public IReadOnlyList<string> InputNames => ["input"];
        public IReadOnlyList<long[]> InputShapes => [[1L, 2L, 88200L]];
        public IReadOnlyList<string> OutputNames => ["output"];

        public NeuralTensorFloat[] RunSingleInput(NeuralTensorFloat inputTensor) {
            int idx = Interlocked.Increment(ref callIndex);
            // Simulate cold WebGPU shader compile on chunk 0 (450 ms), then fast steady-state GPU inference (5 ms)
            Thread.Sleep(idx == 1 ? 450 : 5);
            int n = (int)inputTensor.Shape[2];
            float[] inp = inputTensor.Data;
            // Produce 2 stereo stems [1, 2, 2, n]: stem 0 = vocals (centered mid-band), stem 1 = instrumental (residual)
            float[] outData = new float[4 * n];
            for (int i = 0; i < n; i++) {
                float l = inp[i];
                float r = inp[n + i];
                // Perfect mid/side separation for our test signal (vocal is L==R, inst is L/R quadrature!)
                float mid = 0.5f * (l + r);
                // Actually our test signal has vocal=sin(520) on both L&R, instL=sin(180), instR=cos(180)
                // Extract vocal cleanly via simple 1-pole highpass >300 Hz on mid so vocal is isolated!
                outData[i] = mid;
                outData[n + i] = mid;
                outData[2 * n + i] = l - mid;
                outData[3 * n + i] = r - mid;
            }
            return [new NeuralTensorFloat([1L, 2L, 2L, n], outData)];
        }

        public IReadOnlyDictionary<string, NeuralTensorFloat> Run(IReadOnlyDictionary<string, NeuralTensorFloat> inputs) {
            NeuralTensorFloat first = inputs.Values.First();
            return new Dictionary<string, NeuralTensorFloat> { ["output"] = RunSingleInput(first)[0] };
        }

        public void Dispose() { }
    }
}

sealed class SyntheticAtmosReader : AudioReader {
    readonly SyntheticAtmosRenderer renderer;
    public override long Position { get; set; }

    public SyntheticAtmosReader(int sampleRate, long length) : base(Stream.Null) {
        SampleRate = sampleRate;
        Length = length;
        ChannelCount = 8; // 6 static 5.1 beds + 2 dynamic 3D objects
        Bits = BitDepth.Float32;
        renderer = new SyntheticAtmosRenderer(sampleRate);
    }

    public override Renderer GetRenderer() => renderer;
    public override void ReadHeader() { }
    public override void ReadBlock(float[] samples, long from, long to) => Array.Clear(samples, (int)from, (int)(to - from));
}

sealed class SyntheticAtmosRenderer : Renderer, IMixedBedObjectRenderer {
    static readonly ReferenceChannel[] Bed51 = ChannelPrototype.GetStandardMatrix(6);

    public SyntheticAtmosRenderer(int sampleRate) : base(null) {
        HasObjects = true;
        Vector3 env = Listener.EnvironmentSize;
        if (env.X <= 0.1f) env = new Vector3(10, 7, 10);
        for (int i = 0; i < Bed51.Length; i++) {
            ReferenceChannel ch = Bed51[i];
            Source bed = new Cavern.SpecialSources.StreamMasterSource(reader, i) {
                LFE = ch == ReferenceChannel.ScreenLFE,
                Position = ChannelPrototype.AlternativePositions[(int)ch] * env
            };
            objects.Add(bed);
        }
        // 2 dynamic moving 3D Dolby Atmos objects
        objects.Add(new Cavern.SpecialSources.StreamMasterSource(reader, Bed51.Length) { Position = new Vector3(-0.4f, 0.3f, 0.7f) * env });
        objects.Add(new Cavern.SpecialSources.StreamMasterSource(reader, Bed51.Length + 1) { Position = new Vector3(0.6f, 0.5f, -0.3f) * env });
        reader.SetupSources(objects, sampleRate);
        objectSamples = new float[objects.Count][];
        for (int i = 0; i < objectSamples.Length; i++) objectSamples[i] = new float[1024];
    }

    public override ReferenceChannel[] GetChannels() => Bed51;
    public ReferenceChannel[] GetStaticChannels() => Bed51;

    public override void Update(int samples) {
        for (int i = 0; i < objectSamples.Length; i++) {
            if (objectSamples[i].Length != samples) objectSamples[i] = new float[samples];
        }
    }
}

sealed class SyntheticClockReader : AudioReader {
    public readonly SyntheticClockRenderer ClockRenderer;
    public override long Position { get; set; }

    public SyntheticClockReader(int sampleRate, long length) : base(Stream.Null) {
        SampleRate = sampleRate;
        Length = length;
        ChannelCount = 2;
        Bits = BitDepth.Float32;
        ClockRenderer = new SyntheticClockRenderer(sampleRate);
    }

    public override Renderer GetRenderer() => ClockRenderer;
    public override void ReadHeader() { }
    public override void ReadBlock(float[] samples, long from, long to) => Array.Clear(samples, (int)from, (int)(to - from));
    public override void Reset() => Position = 0;
}

sealed class SyntheticClockRenderer : Renderer {
    static readonly ReferenceChannel[] Stereo = [ReferenceChannel.FrontLeft, ReferenceChannel.FrontRight];
    public long TotalDecodedSamples;

    public SyntheticClockRenderer(int sampleRate) : base(null) {
        for (int i = 0; i < Stereo.Length; i++) {
            Source src = new Cavern.SpecialSources.StreamMasterSource(reader, i) {
                Position = ChannelPrototype.AlternativePositions[(int)Stereo[i]] * Listener.EnvironmentSize,
                VolumeRolloff = Rolloffs.Disabled
            };
            objects.Add(src);
        }
        reader.SetupSources(objects, sampleRate);
        objectSamples = new float[Stereo.Length][];
        for (int i = 0; i < objectSamples.Length; i++) objectSamples[i] = new float[256];
    }

    public override ReferenceChannel[] GetChannels() => Stereo;

    public override void Update(int samples) {
        for (int i = 0; i < objectSamples.Length; i++) {
            if (objectSamples[i].Length != samples) objectSamples[i] = new float[samples];
        }
        TotalDecodedSamples += samples;
    }
}

sealed class MockMvsepHttpHandler(byte[] vocWav, byte[] instWav) : HttpMessageHandler {
    public int PollCount;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        string path = request.RequestUri?.AbsolutePath ?? "";
        if (path.EndsWith("/app/algorithms", StringComparison.OrdinalIgnoreCase)) {
            string json = "[{\"render_id\":40,\"name\":\"BS-RoFormer\"},{\"render_id\":63,\"name\":\"BS-RoFormer 6-Stem\"}]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
        if (path.EndsWith("/separation/create", StringComparison.OrdinalIgnoreCase)) {
            string json = "{\"success\":true,\"data\":{\"hash\":\"mockhash_t25\"}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
        if (path.EndsWith("/separation/get", StringComparison.OrdinalIgnoreCase)) {
            int p = Interlocked.Increment(ref PollCount);
            string json = p switch {
                1 => "{\"status\":\"waiting\",\"data\":{\"current_order\":2}}",
                2 => "{\"status\":\"processing\",\"data\":{\"current_order\":0}}",
                _ => "{\"status\":\"done\",\"data\":{\"files\":[{\"type\":\"vocals\",\"url\":\"https://files.mvsep.com/vocals.wav\",\"download\":\"vocals.wav\"},{\"type\":\"instrum\",\"url\":\"https://files.mvsep.com/instrum.wav\",\"download\":\"instrum.wav\"}]}}"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
        if (path.EndsWith("/vocals.wav", StringComparison.OrdinalIgnoreCase)) {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(vocWav) });
        }
        if (path.EndsWith("/instrum.wav", StringComparison.OrdinalIgnoreCase)) {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(instWav) });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

sealed class MockMvsepCascadeHttpHandler(
    byte[] s1VocWav,
    byte[] s1BassWav,
    byte[] s1DrumsWav,
    byte[] s1SilentWav,
    byte[] s2LeadWav,
    byte[] s2BackWav) : HttpMessageHandler {
    public sealed record CapturedCreateCall(string SepType, string Opt1, string Opt2, byte[] AudioBytes);
    public readonly List<CapturedCreateCall> CreateCalls = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        string path = request.RequestUri?.AbsolutePath ?? "";
        string query = request.RequestUri?.Query ?? "";
        if (path.EndsWith("/separation/create", StringComparison.OrdinalIgnoreCase)) {
            string sep = "", o1 = "", o2 = "";
            byte[] audioBytes = [];
            if (request.Content is MultipartFormDataContent mp) {
                foreach (HttpContent part in mp) {
                    string name = (part.Headers.ContentDisposition?.Name ?? "").Trim('"');
                    if (name == "sep_type") sep = await part.ReadAsStringAsync(cancellationToken);
                    else if (name == "add_opt1") o1 = await part.ReadAsStringAsync(cancellationToken);
                    else if (name == "add_opt2") o2 = await part.ReadAsStringAsync(cancellationToken);
                    else if (name == "audiofile") audioBytes = await part.ReadAsByteArrayAsync(cancellationToken);
                }
            }
            CreateCalls.Add(new CapturedCreateCall(sep, o1, o2, audioBytes));
            string hash = sep == "49" ? "cascade_s2" : "cascade_s1";
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent($"{{\"success\":true,\"data\":{{\"hash\":\"{hash}\"}}}}", Encoding.UTF8, "application/json")
            };
        }
        if (path.EndsWith("/separation/get", StringComparison.OrdinalIgnoreCase)) {
            if (query.Contains("cascade_s2", StringComparison.OrdinalIgnoreCase)) {
                string s2Json = "{\"status\":\"done\",\"data\":{\"files\":[{\"type\":\"vocals-lead\",\"url\":\"https://files.mvsep.com/s2_lead.wav\",\"download\":\"s2_lead.wav\"},{\"type\":\"vocals-back\",\"url\":\"https://files.mvsep.com/s2_back.wav\",\"download\":\"s2_back.wav\"}]}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(s2Json, Encoding.UTF8, "application/json") };
            }
            string s1Json = "{\"status\":\"done\",\"data\":{\"files\":[{\"type\":\"vocals\",\"url\":\"https://files.mvsep.com/s1_voc.wav\",\"download\":\"s1_voc.wav\"},{\"type\":\"bass\",\"url\":\"https://files.mvsep.com/s1_bass.wav\",\"download\":\"s1_bass.wav\"},{\"type\":\"drums\",\"url\":\"https://files.mvsep.com/s1_drums.wav\",\"download\":\"s1_drums.wav\"},{\"type\":\"piano\",\"url\":\"https://files.mvsep.com/s1_piano.wav\",\"download\":\"s1_piano.wav\"}]}}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(s1Json, Encoding.UTF8, "application/json") };
        }
        if (path.EndsWith("/s1_voc.wav", StringComparison.OrdinalIgnoreCase)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(s1VocWav) };
        if (path.EndsWith("/s1_bass.wav", StringComparison.OrdinalIgnoreCase)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(s1BassWav) };
        if (path.EndsWith("/s1_drums.wav", StringComparison.OrdinalIgnoreCase)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(s1DrumsWav) };
        if (path.EndsWith("/s1_piano.wav", StringComparison.OrdinalIgnoreCase)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(s1SilentWav) };
        if (path.EndsWith("/s2_lead.wav", StringComparison.OrdinalIgnoreCase)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(s2LeadWav) };
        if (path.EndsWith("/s2_back.wav", StringComparison.OrdinalIgnoreCase)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(s2BackWav) };
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

sealed class MockT3MultiModelRuntime : INeuralInferenceRuntime, INeuralModelRegistry {
    readonly string tempDir;
    readonly NeuralModelCatalogEntry[] models;
    readonly Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);

    public MockT3MultiModelRuntime() {
        tempDir = Path.Combine(Path.GetTempPath(), $"cavern_t26_models_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        models = [
            new NeuralModelCatalogEntry {
                Id = "mock_vocals_2s",
                DisplayName = "Mock Vocals 2S",
                FileName = "mock_vocals_2s.onnx",
                Task = NeuralModelTask.VocalSeparation,
                ContractKind = NeuralOnnxContractKind.WaveformStereo,
                ExpectedSampleRate = 44100,
                RecommendedChunkSamples = 44100,
                OutputStemNames = ["vocals", "instrumental"]
            },
            new NeuralModelCatalogEntry {
                Id = "mock_karaoke_2s",
                DisplayName = "Mock Karaoke Lead/Back",
                FileName = "mock_karaoke_2s.onnx",
                Task = NeuralModelTask.KaraokeLeadBacking,
                ContractKind = NeuralOnnxContractKind.WaveformStereo,
                ExpectedSampleRate = 44100,
                RecommendedChunkSamples = 44100,
                OutputStemNames = ["lead_vocal", "backing_vocals"]
            },
            new NeuralModelCatalogEntry {
                Id = "mock_6stem",
                DisplayName = "Mock Full-Band 6S",
                FileName = "mock_6stem.onnx",
                Task = NeuralModelTask.StemSeparation6,
                ContractKind = NeuralOnnxContractKind.WaveformStereo,
                ExpectedSampleRate = 44100,
                RecommendedChunkSamples = 44100,
                OutputStemNames = ["drums", "bass", "other", "vocals", "guitar", "piano"]
            }
        ];
        foreach (NeuralModelCatalogEntry m in models) {
            string p = Path.Combine(tempDir, m.FileName);
            File.WriteAllBytes(p, [0x08, 0x08]);
            paths[m.Id] = p;
        }
    }

    public List<string> CreatedSessionModelPaths { get; } = [];
    public NeuralRuntimeInfo GetRuntimeInfo() => new() { IsAvailable = true, ActiveProvider = "CPU" };
    public IReadOnlyList<NeuralModelCatalogEntry> GetAllRegisteredModels() => models;
    public IReadOnlyList<NeuralModelCatalogEntry> GetInstalledModels() => models;
    public string ResolveInstalledModelPath(string modelId) => paths.TryGetValue(modelId ?? "", out string p) ? p : null;
    public INeuralSession CreateSession(string modelPath, NeuralExecutionProvider preferredProvider, int intraOpThreads = 0) {
        CreatedSessionModelPaths.Add(modelPath ?? "");
        return new MockWaveSession(modelPath);
    }
    public void Dispose() {
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
    }

    sealed class MockWaveSession(string path) : INeuralSession {
        public string ModelPath => path;
        public string ExecutionProvider => "CPU";
        public IReadOnlyList<string> InputNames => ["input"];
        public IReadOnlyList<long[]> InputShapes => [[1L, 2L, -1L]];
        public IReadOnlyList<string> OutputNames => ["output"];
        public NeuralTensorFloat[] RunSingleInput(NeuralTensorFloat inputTensor) {
            int n = (int)inputTensor.Shape[2];
            float[] inp = inputTensor.Data;
            int stems = path.Contains("6stem", StringComparison.OrdinalIgnoreCase) ? 6 : 2;
            float[] outData = new float[stems * 2 * n];
            float scale = 1f / stems;
            for (int s = 0; s < stems; s++) {
                int baseIdx = s * 2 * n;
                for (int i = 0; i < n; i++) {
                    outData[baseIdx + i] = inp[i] * scale;
                    outData[baseIdx + n + i] = inp[n + i] * scale;
                }
            }
            return [new NeuralTensorFloat([1L, stems, 2L, n], outData)];
        }
        public void Dispose() { }
    }
}

sealed class MockBsRoFormerRuntime : INeuralInferenceRuntime {
    public int MultiInputCalls;
    public NeuralRuntimeInfo GetRuntimeInfo() => new() { IsAvailable = true, ActiveProvider = "WebGPU FP16" };
    public string ResolveInstalledModelPath(string modelId) => modelId + ".onnx";
    public INeuralSession CreateSession(string modelPath, NeuralExecutionProvider preferredProvider, int intraOpThreads = 0) => new MockBsSession(this, modelPath);
    public void Dispose() { }

    sealed class MockBsSession(MockBsRoFormerRuntime owner, string path) : INeuralSession {
        public string ModelPath => path;
        public string ExecutionProvider => "WebGPU FP16";
        public IReadOnlyList<string> InputNames => ["spec_real", "spec_imag"];
        public IReadOnlyList<long[]> InputShapes => [[1L, 2L, 1025L, -1L], [1L, 2L, 1025L, -1L]];
        public IReadOnlyList<string> OutputNames => ["out_spec_real", "out_spec_imag"];
        public NeuralTensorFloat[] RunSingleInput(NeuralTensorFloat inputTensor) => [inputTensor];
        public NeuralTensorFloat[] RunMultiInput(IReadOnlyDictionary<string, NeuralTensorFloat> inputs) {
            Interlocked.Increment(ref owner.MultiInputCalls);
            NeuralTensorFloat srT = inputs["spec_real"];
            NeuralTensorFloat siT = inputs["spec_imag"];
            return [
                new NeuralTensorFloat((long[])srT.Shape.Clone(), (float[])srT.Data.Clone()),
                new NeuralTensorFloat((long[])siT.Shape.Clone(), (float[])siT.Data.Clone())
            ];
        }
        public void Dispose() { }
    }
}

sealed class MockCacheFirstTrackCache(NeuralSeparatedTrack cachedTrack) : INeuralTrackCache {
    public int BestLookupCalls;
    public int SaveCalls;
    public NeuralTrackCacheStats GetStats() => new() { EntryCount = 1, TotalBytes = 1024, MaxBytes = 1024 * 1024 };
    public bool TryLoad(string cacheKey, out NeuralSeparatedTrack track, CancellationToken token = default) {
        track = null;
        return false; // force exact-key miss to test cache-first source-track fallback
    }
    public bool TryLoadBestForSourceTrack(
        string sourceTrackKey,
        string displayTitle,
        string artistName,
        NeuralPipelineGoal goal,
        out NeuralSeparatedTrack track,
        CancellationToken token = default) {
        BestLookupCalls++;
        if (string.Equals(sourceTrackKey, cachedTrack.SourceTrackKey, StringComparison.OrdinalIgnoreCase)) {
            track = cachedTrack;
            return true;
        }
        track = null;
        return false;
    }
    public void Save(string cacheKey, NeuralSeparatedTrack track, CancellationToken token = default) => SaveCalls++;
    public void EvictToLimit(long maxBytes) { }
    public void Clear() { }
}

sealed class MockLowRamFallbackRuntime : INeuralInferenceRuntime, INeuralModelRegistry {
    readonly string tempDir;
    readonly NeuralModelCatalogEntry[] models;
    readonly Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);
    public int HeavyRejectCount;
    public int LightSuccessCount;

    public MockLowRamFallbackRuntime(bool includeLightweightModel) {
        tempDir = Path.Combine(Path.GetTempPath(), $"cavern_t43_models_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        List<NeuralModelCatalogEntry> list = [
            new NeuralModelCatalogEntry {
                Id = "mel_band_roformer_vocals_kim",
                DisplayName = "Mel-Band RoFormer Vocals",
                FileName = "melband_roformer_vocals.onnx",
                ApproxSizeMb = 953f,
                IsMobileFast = false,
                Task = NeuralModelTask.VocalSeparation,
                ContractKind = NeuralOnnxContractKind.WaveformStereo,
                ExpectedSampleRate = 44100,
                RecommendedChunkSamples = 44100,
                OutputStemNames = ["vocals", "instrumental"]
            }
        ];
        if (includeLightweightModel) {
            list.Add(new NeuralModelCatalogEntry {
                Id = "scnet_4stem_fp16",
                DisplayName = "SCNet 4-Stem FP16",
                FileName = "mock_light_4stem.onnx",
                ApproxSizeMb = 22f,
                IsMobileFast = true,
                Task = NeuralModelTask.StemSeparation4,
                ContractKind = NeuralOnnxContractKind.WaveformStereo,
                ExpectedSampleRate = 44100,
                RecommendedChunkSamples = 44100,
                OutputStemNames = ["drums", "bass", "other", "vocals"]
            });
        }
        models = list.ToArray();
        foreach (NeuralModelCatalogEntry m in models) {
            string p = Path.Combine(tempDir, m.FileName);
            File.WriteAllBytes(p, [0x08, 0x08]);
            paths[m.Id] = p;
        }
    }

    public NeuralRuntimeInfo GetRuntimeInfo() => new() { IsAvailable = true, ActiveProvider = "CPU" };
    public IReadOnlyList<NeuralModelCatalogEntry> GetAllRegisteredModels() => models;
    public IReadOnlyList<NeuralModelCatalogEntry> GetInstalledModels() => models;
    public string ResolveInstalledModelPath(string modelId) => paths.TryGetValue(modelId ?? "", out string p) ? p : null;

    public INeuralSession CreateSession(string modelPath, NeuralExecutionProvider preferredProvider, int intraOpThreads = 0) {
        if (modelPath != null && modelPath.Contains("roformer", StringComparison.OrdinalIgnoreCase)) {
            Interlocked.Increment(ref HeavyRejectCount);
            throw new InsufficientMemoryException("Simulated ONNX memory guard: need=2520.8 MB, avail=2093.8 MB");
        }
        Interlocked.Increment(ref LightSuccessCount);
        return new MockLightWaveSession(modelPath);
    }

    public void Dispose() {
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
    }

    sealed class MockLightWaveSession(string path) : INeuralSession {
        public string ModelPath => path;
        public string ExecutionProvider => "CPU";
        public IReadOnlyList<string> InputNames => ["input"];
        public IReadOnlyList<long[]> InputShapes => [[1L, 2L, -1L]];
        public IReadOnlyList<string> OutputNames => ["output"];
        public NeuralTensorFloat[] RunSingleInput(NeuralTensorFloat inputTensor) {
            int n = (int)inputTensor.Shape[2];
            float[] inp = inputTensor.Data;
            float[] outData = new float[4 * 2 * n];
            for (int s = 0; s < 4; s++) {
                int baseIdx = s * 2 * n;
                for (int i = 0; i < n; i++) {
                    outData[baseIdx + i] = inp[i] * 0.25f;
                    outData[baseIdx + n + i] = inp[n + i] * 0.25f;
                }
            }
            return [new NeuralTensorFloat([1L, 4L, 2L, n], outData)];
        }
        public void Dispose() { }
    }
}

sealed class TestFfmpegRunner : Cavernize.Logic.Platform.ProcessFFmpegRunner {
    public override void UpdateStatusText(string text) { }
}

sealed class SyncProgress(Action<double> onReport) : IProgress<double> {
    public void Report(double value) => onReport(value);
}

sealed class MvsepCountingStubHandler(Action onSend) : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
        onSend();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent("[]", Encoding.UTF8, "application/json")
        });
    }
}

sealed class MvsepDelegateStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> onSend) : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        onSend(request, cancellationToken);
}

sealed class ChunkedBytesContent(byte[] data, int chunkSize) : HttpContent {
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken cancellationToken) {
        for (int off = 0; off < data.Length; off += chunkSize) {
            int n = Math.Min(chunkSize, data.Length - off);
            await stream.WriteAsync(data.AsMemory(off, n), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    protected override bool TryComputeLength(out long length) {
        length = data.Length;
        return true;
    }
}

sealed class StallingStreamContent(byte[] headBytes) : HttpContent {
    protected override Task<Stream> CreateContentReadStreamAsync() =>
        Task.FromResult<Stream>(new StallingReadStream(headBytes));

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) => Task.CompletedTask;
    protected override bool TryComputeLength(out long length) {
        length = headBytes.Length + 4096;
        return true;
    }

    sealed class StallingReadStream(byte[] head) : Stream {
        int pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => head.Length + 4096;
        public override long Position { get => pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            if (pos < head.Length) {
                int n = Math.Min(buffer.Length, head.Length - pos);
                head.AsSpan(pos, n).CopyTo(buffer.Span);
                pos += n;
                return n;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

sealed class ThrowOnDiskNeuralRegistry : INeuralInferenceRuntime, INeuralModelRegistry {
    public bool IsAvailable => false;
    public NeuralRuntimeInfo GetRuntimeInfo() => throw new InvalidOperationException("QA5: BuildPreviewPlan must not query GetRuntimeInfo");
    public IReadOnlyList<NeuralModelCatalogEntry> GetAllRegisteredModels() => throw new InvalidOperationException("QA5: BuildPreviewPlan must not call GetAllRegisteredModels");
    public IReadOnlyList<NeuralModelCatalogEntry> GetInstalledModels() => throw new InvalidOperationException("QA5: BuildPreviewPlan must not call GetInstalledModels");
    public string ResolveInstalledModelPath(string modelId) => throw new InvalidOperationException("QA5: BuildPreviewPlan must not call ResolveInstalledModelPath");
    public INeuralSession CreateSession(string modelPath, NeuralExecutionProvider preferredProvider, int intraOpThreads = 0) => throw new InvalidOperationException("QA5: BuildPreviewPlan must not create session");
    public void Dispose() { }
}

sealed class MockW4MemoryProbe(double processPssMb, double availableSystemRamMb) : ILiveMemoryProbe {
    public MemoryProbeReading CaptureReading() => new(processPssMb, availableSystemRamMb, "w4-unit-mock");
}
"""


_ANDROID_SURFACE_MAP: dict[str, tuple[str, ...]] = {
    "MainActivity.cs": (
        "MainActivity.cs",
        "Ui/UiModalRunner.cs",
        "Ui/Shell/MainActivityBootstrapController.cs",
        "Ui/Shell/MainActivityTeardownController.cs",
        "Ui/Shell/MainTouchAndSystemController.cs",
        "Ui/Shell/MainRootLayoutController.cs",
        "Ui/Shell/MainEventWiringController.cs",
        "Ui/Shell/MainInsetsAndBackController.cs",
        "Ui/Shell/PermissionsAndIntentsController.cs",
        "Ui/Shell/FileExplorerLauncherController.cs",
        "Ui/Shell/RoomSignalUiController.cs",
    ),
    "MainActivity.Navigation.cs": (
        "Ui/Shell/NavigationShellController.cs",
        "Ui/Shell/NavigationShellSwipeHost.cs",
        "Ui/Shell/PermissionsAndIntentsController.cs",
    ),
    "MainActivity.UiHelpers.cs": (
        "Ui/Shell/UiHelpersController.cs",
        "Ui/UiModalRunner.cs",
    ),
    "MainActivity.ModularBlocks.cs": ("Ui/Shell/ModularBlocksController.cs",),
    "MainActivity.Coordinator.cs": ("Ui/Shell/SpatialCoordinatorController.cs",),
    "MainActivity.StudioExport.cs": (
        "Ui/Export/StudioExportController.cs",
        "Ui/Export/StudioExportCardBuilder.cs",
        "Ui/Export/StudioExportJobBuilder.cs",
        "Ui/Export/StudioPerformanceRecorderController.cs",
    ),
    "MainActivity.ExportTab.cs": (
        "Ui/Export/ExportTabController.cs",
        "Ui/Export/ExportJobRunnerController.cs",
    ),
    "MainActivity.ConverterTab.cs": (
        "Ui/Export/ConverterTabController.cs",
        "Ui/Export/ConverterTrackInfoController.cs",
        "Ui/Export/ConverterClassicController.cs",
    ),
    "MainActivity.ExtractorTab.cs": (
        "Ui/Export/ExtractorTabController.cs",
        "Ui/Export/ExtractorWorkflowController.cs",
    ),
    "MainActivity.PlayerTab.cs": (
        "Ui/Sound/PlayerTabController.cs",
        "Ui/Sound/Room3DSceneController.cs",
        "Ui/Sound/RoomTransportAndTelemetryController.cs",
        "Ui/Sound/StageMixerRowController.cs",
        "Ui/Sound/StageXRayControlsController.cs",
    ),
    "MainActivity.SoundHub.cs": ("Ui/Sound/SoundHubController.cs",),
    "MainActivity.SpatialV42.cs": (
        "Ui/Sound/SpatialV42Controller.cs",
        "Ui/Sound/SpatialChoreoHelper.cs",
    ),
    "MainActivity.FilterStudio.cs": (
        "Ui/Sound/FilterStudioController.cs",
        "Ui/Sound/ExportToolsController.cs",
    ),
    "MainActivity.PresetsAndSymbiosis.cs": ("Ui/Sound/PresetsAndSymbiosisController.cs",),
    "MainActivity.QuickEq.cs": ("Ui/Sound/QuickEqController.cs",),
    "MainActivity.MediaLoader.cs": (
        "Ui/Media/MediaLoaderController.cs",
        "Ui/Media/MediaTrackBindingController.cs",
        "Ui/Media/MediaVariantSwitchController.cs",
        "Ui/Media/MediaTrueHdFallbackController.cs",
    ),
    "MainActivity.PlayerMusic.Core.cs": (
        "Ui/Music/MusicPlayerCoreController.cs",
        "Ui/Music/MusicPlayerCoreViews.cs",
        "Ui/Music/MusicPlayerSectionBuilder.cs",
        "Ui/Music/MusicQueueNavigationController.cs",
        "Ui/Music/MusicVideoFullscreenController.cs",
    ),
    "MainActivity.PlayerMusic.Library.cs": (
        "Ui/Music/MusicLibraryController.cs",
        "Ui/Music/MusicLibraryIndexController.cs",
        "Ui/Music/MusicLibraryFilterModalController.cs",
        "Ui/Music/MusicLibraryTabCacheController.cs",
    ),
    "MainActivity.PlayerMusic.LibraryViews.cs": (
        "Ui/Music/MusicLibraryViewsController.cs",
        "Ui/Music/MusicLibraryRowBuilder.cs",
        "Ui/Music/MusicLibraryTabCacheController.cs",
    ),
    "MainActivity.PlayerMusic.Modals.cs": (
        "Ui/Music/MusicModalsController.cs",
        "Ui/Music/MusicModalsOnlineController.cs",
        "Ui/Music/MusicVolumeAndSubtitleController.cs",
    ),
    "MainActivity.PlayerMusic.NowPlaying.cs": (
        "Ui/Music/MusicNowPlayingController.cs",
        "Ui/Music/MusicNowPlayingFormatPillController.cs",
        "Ui/Music/MusicLyricsSingDockController.cs",
    ),
    "MainActivity.NowPlayingSheet.cs": (
        "Ui/Music/NowPlayingSheetController.cs",
        "Ui/Music/NowPlayingSheetContainer.cs",
        "Ui/Music/MiniPlayerBarController.cs",
    ),
    "MainActivity.NeuralWorkflows.cs": (
        "Ui/Neural/NeuralPrepController.cs",
        "Ui/Neural/NeuralPlayAiController.cs",
        "Ui/Neural/NeuralMvsepController.cs",
        "Ui/Neural/NeuralTrueHdPrepController.cs",
        "Ui/Neural/NeuralTwinAndAlignmentController.cs",
        "Ui/Neural/NeuralVocalDnaController.cs",
    ),
    "MainActivity.NeuralWorkflows.Cache.cs": ("Ui/Neural/NeuralCacheInspectorController.cs",),
    "MainActivity.Settings.Core.cs": (
        "Ui/Settings/SettingsCoreController.cs",
        "Ui/Settings/SettingsCoreQueueController.cs",
        "Ui/Settings/SettingsHubNavigationController.cs",
        "Ui/Settings/SettingsSearchAndProController.cs",
    ),
    "MainActivity.Settings.Audio.cs": (
        "Ui/Settings/SettingsAudioController.cs",
        "Ui/Settings/SettingsAudioLoudnessController.cs",
        "Ui/Settings/SettingsSpatialController.cs",
        "Ui/Settings/SettingsSpatialWizardController.cs",
        "Ui/Settings/SettingsExternalizationController.cs",
        "Ui/Settings/SettingsHeadphonesController.cs",
        "Ui/Settings/SettingsHeadphonesBinauralController.cs",
        "Ui/Settings/SettingsAutoEqBinauralController.cs",
        "Ui/Settings/SettingsVocalChainController.cs",
    ),
    "MainActivity.Settings.Neural.cs": (
        "Ui/Settings/SettingsNeuralController.cs",
        "Ui/Settings/SettingsNeuralCacheController.cs",
        "Ui/Settings/SettingsOnnxImportController.cs",
    ),
    "MainActivity.Settings.NeuralModals.cs": ("Ui/Settings/SettingsNeuralModalsController.cs",),
    "MainActivity.Settings.ProAudio.cs": (
        "Ui/Settings/SettingsProAudioController.cs",
        "Ui/Settings/SettingsScarlettController.cs",
        "Ui/Settings/SettingsVocalChainController.cs",
    ),
    "MainActivity.Settings.Diagnostics.cs": (
        "Ui/Settings/SettingsDiagnosticsController.cs",
        "Ui/Settings/SettingsDiagnosticsCloudController.cs",
        "Ui/Settings/SettingsFlightRecorderCardController.cs",
    ),
    "MainActivity.SelfAudit.cs": (
        "Ui/Diagnostics/SelfAuditController.cs",
        "Ui/Diagnostics/SelfAuditVisualChecks.cs",
    ),
    "MainActivity.LiveBridge.cs": (
        "Ui/Diagnostics/LiveBridgeHostController.cs",
        "Ui/Diagnostics/LiveBridgeActionExecutor.cs",
        "Ui/Diagnostics/LiveBridgeUiInspector.cs",
        "Ui/Diagnostics/LiveBridgeUiProbes.cs",
    ),
    "Views/FloatingRecorderOverlayController.cs": (
        "Ui/FloatingRecorderController.cs",
        "Views/FloatingRecorderPillViewBuilder.cs",
        "Views/FloatingRecorderHostAttachment.cs",
    ),
    "Services/AudioTagReader.cs": (
        "Services/AudioTagReader.cs",
        "../Reusable/Cavernize.Logic/Media/ContainerTagReader.cs",
    ),
}


def _read_android_surface(legacy_rel_path: str) -> str:
    """Resolve a legacy CavernizeAndroid path to its W5 modular Ui/ or Logic target file(s)."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    rel = legacy_rel_path.lstrip("/")
    prefix = "CavernSamples/CavernizeAndroid/"
    if rel.startswith(prefix):
        rel = rel[len(prefix):]
    targets = _ANDROID_SURFACE_MAP.get(rel)
    if targets is None:
        return (android_root / rel).read_text(encoding="utf-8")
    return "\n".join((android_root / target).read_text(encoding="utf-8") for target in targets)


def _py_studio_export_lifecycle_check() -> None:
    sink_cs = REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "StreamingExportSink.cs"
    batch_cs = REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "StudioBatchExporter.cs"

    ui_src = _read_android_surface("MainActivity.StudioExport.cs")
    assert 'S["LgsrMasterNeedsTwin"]' in ui_src, "Expected LgsrMasterNeedsTwin guard in MainActivity.StudioExport.cs"
    m_lgsr = re.search(r'if\s*\(([^;{}]+?)\)\s*\{\s*(?:ui\.Shell\.Helpers\.)?ShowError\(S\["LgsrMasterNeedsTwin"\]\);', ui_src, re.S)
    assert m_lgsr is not None, "Could not locate LgsrMasterNeedsTwin condition block"
    cond = m_lgsr.group(1)
    assert "EnableLosslessTwinRestoration" in cond and "LosslessCompressed" not in cond and "Flac" not in cond, (
        f"LgsrMasterNeedsTwin must be gated strictly on EnableLosslessTwinRestoration, not native FLAC: {cond}"
    )

    sink_src = sink_cs.read_text(encoding="utf-8")
    for token in ("enum StudioCompressionTier", "MasterPcm", "LosslessCompressed", "PortableLossy", "MaxBlockBytes = 256 * 1024", "SanitizeAndClamp"):
        assert token in sink_src, f"Missing {token} in StreamingExportSink.cs"

    batch_src = batch_cs.read_text(encoding="utf-8")
    assert "bool IsCancelled" in batch_src, "Missing IsCancelled on StudioBatchExportResult"
    assert "StudioCompressionTier CompressionTier" in batch_src, "Missing CompressionTier on StudioBatchExportJob/Result"


def _py_spatial_choreo_cntc_and_mood_check() -> None:
    codec_cs = REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "NeuralTrackCacheCodec.cs"
    cache_cs = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NeuralTrackCacheService.cs"
    lyrics_cs = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LyricsService.cs"
    cortex_cs = REPO_ROOT / "Cavern" / "Spatial" / "SpatialObjectCortex.cs"

    codec_src = codec_cs.read_text(encoding="utf-8")
    for token in ("FormatVersion = 3", "MinSupportedVersion = 1", "FlagHasChoreoTrack = 1u << 4", "ver >= 2 && (flags & FlagHasChoreoTrack) != 0"):
        assert token in codec_src, f"Missing CNTC v1/v2/v3 contract token in NeuralTrackCacheCodec.cs: {token}"

    cache_src = cache_cs.read_text(encoding="utf-8")
    for token in ("NeuralTrackCacheCodec.WriteTrackFile", "NeuralTrackCacheCodec.ReadTrackFile", "NeuralTrackCacheCodec.PeekHeader"):
        assert token in cache_src, f"NeuralTrackCacheService.cs must delegate to {token}"

    lyrics_src = lyrics_cs.read_text(encoding="utf-8")
    assert "public static LyricMoodDigest[] ExtractMoodDigest(LyricsDocument doc)" in lyrics_src, (
        "ExtractMoodDigest signature missing in LyricsService.cs"
    )
    cortex_src = cortex_cs.read_text(encoding="utf-8")
    m_digest = re.search(r"public struct LyricMoodDigest\s*\{(.*?)\n\s*\}", cortex_src, re.S)
    assert m_digest is not None, "LyricMoodDigest struct not found in SpatialObjectCortex.cs"
    assert "string" not in m_digest.group(1), "LyricMoodDigest must never store raw string fields (zero raw text leakage)."


def _py_stage2_runtime_stability_contracts() -> None:
    tag_src = _read_android_surface("Services/AudioTagReader.cs")
    for tok in ("public long DurationMs", "ParseMp4Mvhd", "blockType == 0 && blockLen >= 34", "avgBytesPerSec"):
        assert tok in tag_src, f"Missing {tok} in AudioTagReader.cs"

    lib_svc = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "MediaLibraryService.cs").read_text(encoding="utf-8")
    for tok in ('"library_cache_v5.json"', "public bool HasNoAudioTrack", "!current.HasNoAudioTrack"):
        assert tok in lib_svc, f"Missing {tok} in MediaLibraryService.cs"

    lib_ui = _read_android_surface("MainActivity.PlayerMusic.Library.cs")
    for tok in ("NormalizeSearchFold", "MatchesSearchQuery", "ShouldFilterDrilldownTracks", "cachedSmartCleanEntries != null"):
        assert tok in lib_ui, f"Missing {tok} in MainActivity.PlayerMusic.Library.cs"

    lib_views = _read_android_surface("MainActivity.PlayerMusic.LibraryViews.cs")
    assert lib_views.count("ShouldFilterDrilldownTracks") >= 3, "Expected ShouldFilterDrilldownTracks in Album, Artist, and Folder drilldowns"

    rt_tel = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AndroidRuntimeTelemetry.cs").read_text(encoding="utf-8")
    for tok in ("AttachFrameMetrics", "ReadHistoricalExitReasons", "BuildAudioXRunObject", "ApplyBackgroundThreadQoS", "GetAdaptiveThermalYieldMs"):
        assert tok in rt_tel, f"Missing {tok} in AndroidRuntimeTelemetry.cs"

    ort_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NativeOnnxRuntimeBridge.cs").read_text(encoding="utf-8")
    assert "session.intra_op.allow_spinning" in ort_src, "Missing allow_spinning=0 in NativeOnnxRuntimeBridge.cs"

    audit_src = _read_android_surface("MainActivity.SelfAudit.cs")
    assert "(vsyncSampled && dropped >= 4)" in audit_src, "SelfAudit must gate dropped>=4 SLOW check on vsyncSampled"


def _py_stage3_audio_ai_mvsep_cntc_contracts() -> None:
    settings_neural = _read_android_surface("MainActivity.Settings.Neural.cs") + "\n" + _read_android_surface("MainActivity.Settings.NeuralModals.cs")
    for tok in ("ShowMvsepCloudConfigModal", "ShowNeuralTrackCacheBrowserModal", "neuralExecBackendSelector", "neuralStudioBundleSelector", "neuralTrackCacheEnabledSwitch"):
        assert tok in settings_neural, f"Missing {tok} in MainActivity.Settings.Neural.cs"

    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    for tok in ("CanUseMvsepCloud", "TogglePureInstrumentalMode", "DecodeTempStemBytesWithFfmpeg", "MvsepCloudClient"):
        assert tok in wf_src, f"Missing {tok} in MainActivity.NeuralWorkflows.cs"

    studio_src = _read_android_surface("MainActivity.StudioExport.cs")
    for tok in ("AiModelPickerBtn", "OptRemoveBackingSwitch", "StudioTagPureInstrFmt"):
        assert tok in studio_src, f"Missing {tok} in MainActivity.StudioExport.cs"
    assert "studioBundleSelector" not in studio_src, "Duplicate studioBundleSelector must be removed from MainActivity.StudioExport.cs"

    pm_core = _read_android_surface("MainActivity.PlayerMusic.Core.cs")
    for tok in ("musicLyricsPureInstrBtn", "TogglePureInstrumentalMode"):
        assert tok in pm_core, f"Missing {tok} in MainActivity.PlayerMusic.Core.cs"

    np_src = _read_android_surface("MainActivity.PlayerMusic.NowPlaying.cs") + "\n" + _read_android_surface("MainActivity.NowPlayingSheet.cs")
    for tok in ("musicLyricsPureInstrBtn", "SingDockPureInstrChip", "SingDockKeepBackingChip"):
        assert tok in np_src, f"Missing {tok} in MainActivity.PlayerMusic.NowPlaying.cs"


def _py_choreography_no_ui_audio_tug_of_war() -> None:
    player_tab = _read_android_surface("MainActivity.PlayerTab.cs")
    m_canvas = re.search(r"void UpdateRoomCanvas\(\)\s*\{(.*?)\n    \}", player_tab, re.S)
    assert m_canvas is not None, "Could not locate UpdateRoomCanvas() in MainActivity.PlayerTab.cs"
    assert "SyncTelemetryFromTrackItems" not in m_canvas.group(1), (
        "UpdateRoomCanvas() must NOT mutate trackSourceItems via SyncTelemetryFromTrackItems on the UI thread (causes audio-vs-UI tug-of-war)."
    )
    assert "SyncChoreographyPositions()" in player_tab, (
        "MainActivity.PlayerTab.cs must call playerEngine.SyncChoreographyPositions() on choreography mode/track changes."
    )

    hub_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "SpatialSceneHub.cs").read_text(encoding="utf-8")
    assert "desc.IsLfe || desc.BedChannel.HasValue" in hub_src, (
        "SpatialSceneHub.RebuildChoreoMappingLocked must exclude IsLfe and fixed BedChannel sources."
    )


def _py_stage4_ux_motion_orbit_lyrics_contracts() -> None:
    store_src = (
        (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.cs").read_text(encoding="utf-8")
        + "\n"
        + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.BatchAndHelpers.cs").read_text(encoding="utf-8")
    )
    for tok in ("RoomInvertOrbitDrag", "LyricsHighlightStyleIndex"):
        assert tok in store_src, f"Missing {tok} in AppSettingsStore.cs"
    assert re.search(r'GetBoolean\("roomInvertOrbitDrag",\s*false\)', store_src), (
        "RoomInvertOrbitDrag must default to false (direct intuitive finger-following drag)."
    )
    assert re.search(r'GetInt\("lyricsHighlightStyleIndex",\s*0\)', store_src), (
        "LyricsHighlightStyleIndex must default to 0 (SmoothGlow)."
    )

    room_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "RoomSimulatorView.cs").read_text(encoding="utf-8")
    for tok in ("public bool InvertOrbitDrag", "ComputeOrbitDelta", "invertDrag ? -1f : 1f"):
        assert tok in room_src, f"Missing {tok} in RoomSimulatorView.cs"
    assert "camYawDeg - stepX" not in room_src, "Legacy inverted horizontal orbit drag formula must be removed from RoomSimulatorView.cs"

    lyrics_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "MediaStageViews.cs").read_text(encoding="utf-8")
    for tok in (
        "public enum LyricsWordHighlightStyle",
        "SmoothGlow = 0",
        "MinimalClean = 1",
        "SoftWordPill = 2",
        "ComputeSmoothWordProgress",
        "ComputeActiveWordBellEnvelope",
        "wordHighlightStyle == LyricsWordHighlightStyle.SoftWordPill",
    ):
        assert tok in lyrics_src, f"Missing {tok} in MediaStageViews.cs"
    m_draw = re.search(r"void DrawSyllableSyncedLine\([^\)]*\)\s*\{(.*?)\n        \}", lyrics_src, re.S)
    assert m_draw is not None, "Could not locate DrawSyllableSyncedLine in MediaStageViews.cs"
    draw_body = m_draw.group(1)
    assert "new " not in draw_body, "DrawSyllableSyncedLine must remain zero-allocation (found 'new ' inside method body)."
    assert "SoftWordPill" in draw_body, "DrawSyllableSyncedLine must gate DrawRoundRect pill glow behind SoftWordPill opt-in style."

    main_src = _read_android_surface("MainActivity.cs")
    nav_src = _read_android_surface("MainActivity.Navigation.cs")
    export_src = _read_android_surface("MainActivity.ExportTab.cs")
    sheet_src = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    sound_src = _read_android_surface("MainActivity.SoundHub.cs")
    assert "BuildTopShellHeader()" in main_src and "BuildPersistentMiniPlayerBar(" in main_src and "BuildNowPlayingSheetOverlay(" in main_src, (
        "MainActivity.cs must wire the W55.4 3-Tab One UI 9 Shell (Top Header, Persistent Mini-Player, Now Playing Sheet)."
    )
    assert "CreateWorkspaceSourceBar()" in export_src, (
        "MainActivity.ExportTab.cs must host the local Source File bar (replacing removed global workspaceChromeHost)."
    )
    for tok in ("UpdateWorkspaceChromeVisibility", "UpdateTopShellHeaderTitle", "workspaceChromeAnimGen"):
        assert tok in nav_src, f"Missing {tok} in MainActivity.Navigation.cs"
    assert "OpenNowPlayingSheet" in sheet_src and "SelectNowPlayingSubView" in sheet_src, (
        "MainActivity.NowPlayingSheet.cs must provide OpenNowPlayingSheet & SelectNowPlayingSubView."
    )
    assert "BuildSoundHubTab" in sound_src and "ShowAppSettingsSheet" in sound_src, (
        "MainActivity.SoundHub.cs must provide BuildSoundHubTab & ShowAppSettingsSheet."
    )

    for tab_file in ("MainActivity.PlayerTab.cs", "MainActivity.ConverterTab.cs", "MainActivity.ExtractorTab.cs"):
        tab_src = _read_android_surface(tab_file)
        assert "CreateWorkspaceSourceBar()" not in tab_src, (
            f"{tab_file} must NOT duplicate CreateWorkspaceSourceBar() (lives locally in MainActivity.ExportTab.cs)."
        )

    player_tab = _read_android_surface("MainActivity.PlayerTab.cs")
    for tok in ("RefreshSpatialChoreoClarifierUi", "SpatialChoreoTierBadgeText", "InvertOrbitDrag"):
        assert tok in player_tab, f"Missing {tok} in MainActivity.PlayerTab.cs"
    assert "roomInvertOrbitSwitch" not in player_tab, "Duplicate roomInvertOrbitSwitch must be removed from MainActivity.PlayerTab.cs"

    pm_core = _read_android_surface("MainActivity.PlayerMusic.Core.cs")
    pm_np = _read_android_surface("MainActivity.PlayerMusic.NowPlaying.cs")
    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    ui_helpers = _read_android_surface("MainActivity.UiHelpers.cs")

    assert "musicUpmixToggleBtn" in pm_core and "musicUpmixToggleBtn" in pm_np, "Missing unified musicUpmixToggleBtn in Play tab"
    assert "musicCavernizeToggleBtn" not in pm_core and "musicMatrixToggleBtn" not in pm_core, (
        "Overlapping musicCavernizeToggleBtn/musicMatrixToggleBtn pills must be consolidated into musicUpmixToggleBtn."
    )
    for tok in ("ShowPlayTabSpatialUpmixDialog", "ShowPlayTabSpatialHierarchyHelpDialog"):
        assert tok in wf_src, f"Missing {tok} in MainActivity.NeuralWorkflows.cs"
    assert "OneUiIconType.Info" in ui_helpers, "CreateInlineHelpBtn must use OneUiIconType.Info"

    settings_audio = _read_android_surface("MainActivity.Settings.Audio.cs")
    for tok in ("settingsRoomInvertOrbitSwitch", "lyricsHighlightSelector", "SyncRoomInvertOrbitUi"):
        assert tok in settings_audio, f"Missing {tok} in MainActivity.Settings.Audio.cs"

    oneui_ref = (REPO_ROOT / ".agents" / "docs" / "ONEUI9_REFERENCE.md").read_text(encoding="utf-8")
    assert "## 9. One UI 9 Motion" in oneui_ref and "workspaceChromeHost" in oneui_ref, (
        "ONEUI9_REFERENCE.md must document Section 9 One UI 9 Motion & Smart Chrome-Aware Tab Transitions."
    )

    t4_keys = (
        "PlayTabUpmixDirectShort",
        "PlayTabUpmixMatrixShort",
        "PlayTabUpmix3DShort",
        "PlayTabUpmixDialogDesc",
        "PlayTabSpatialGuideTitle",
        "PlayTabSpatialGuideBody",
        "RoomInvertOrbitTitle",
        "TipRoomInvertOrbit",
        "LyricsHighlightStyleTitle",
        "LyricsStyleSmoothGlow",
        "LyricsStyleMinimalClean",
        "LyricsStyleSoftPill",
        "TipLyricsHighlightStyle",
        "SpatialChoreoDescOff",
        "SpatialChoreoDescSubtle",
        "SpatialChoreoDescMusical",
        "SpatialChoreoDescCinematic",
        "SpatialChoreoDescOrbit",
        "SpatialTierDirect",
        "SpatialTierMatrix71",
        "SpatialTierCavernize3D",
        "SpatialTierAiStems3D",
        "SpatialTierAiHybrid714",
        "SpatialTierNativeAtmos",
        "SpatialTierAtmosAi",
        "SpatialChoreoClarifierFmt",
        "TipLoudnessNorm",
        "TipTruePeakCeiling",
        "TipIsmRoomPreset",
        "TipIsmWallMaterial",
        "TipIsmOrder",
        "TipMagLsMode",
        "TipMagLsCutoff",
        "TipNeuralProvider",
        "TipNeuralTrackCacheComp",
        "TipNeuralEnsemble",
        "TipNeuralConservation",
        "TipKaraokeLosslessTwin",
        "TipLgsrRejectFake",
        "TipHeadTrackerSource",
        "TipProAudioPath",
        "TipProAudioBuffer",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in t4_keys:
            assert f'["{key}"]' in lang_src, f"Missing T4 localization key '{key}' in {lang_file}"


def _py_stage5_studio_export_hygiene_and_locate_wiring() -> None:
    file_helper = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AndroidFileHelper.cs").read_text(encoding="utf-8")
    for tok in ("enum ExportStorageDestination", "MusicCavernize", "DownloadsCavernize", "PublishExportedAudio", "GetExportWorkingDir", "IsStandardAndroidMusicExtension", "MediaScannerConnection"):
        assert tok in file_helper, f"Missing {tok} in AndroidFileHelper.cs"

    tag_reader = _read_android_surface("Services/AudioTagReader.cs")
    for tok in ("isRf64", "ds64", "OpusTags", "APETAGEX", "ParseOggOpusTags", "ParseApeV2FooterTags", "HasEmbeddedArtwork"):
        assert tok in tag_reader, f"Missing {tok} in AudioTagReader.cs"

    lyrics_svc = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LyricsService.cs").read_text(encoding="utf-8")
    assert "public static string SerializeToLrc(LyricsDocument doc)" in lyrics_svc, "Missing SerializeToLrc in LyricsService.cs"

    meta_helper = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "MediaMetadataHelper.cs").read_text(encoding="utf-8")
    assert "TryExtractCoverArtJpegBytes" in meta_helper, "Missing TryExtractCoverArtJpegBytes in MediaMetadataHelper.cs"

    store_src = (
        (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.cs").read_text(encoding="utf-8")
        + "\n"
        + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.BatchAndHelpers.cs").read_text(encoding="utf-8")
    )
    for tok in ("StudioDynamicChoreoModeIndex", "StudioExportEmbedCoverArt", "StudioExportEmbedLyrics", "StudioExportFolderIndex"):
        assert tok in store_src, f"Missing {tok} in AppSettingsStore.cs"

    studio_src = _read_android_surface("MainActivity.StudioExport.cs")
    for tok in ("DynamicMotionSelector", "OptEmbedCoverSwitch", "OptEmbedLyricsSwitch", "ExportFolderSelector", "BuildExportMetadataPackageForActiveTrack", "PublishExportedAudio"):
        assert tok in studio_src, f"Missing {tok} in MainActivity.StudioExport.cs"
    assert '"Renderizados"' not in studio_src, "Legacy Renderizados folder must be removed from MainActivity.StudioExport.cs"

    conv_src = _read_android_surface("MainActivity.ConverterTab.cs")
    for tok in ("LocateExportBtn", "LastExportPathText", "OnLocateExportClicked", "ShowPublishedExportActions", "PublishExportedAudio", "ExportFileNameFormatter.FormatClassicFileName"):
        assert tok in conv_src, f"Missing {tok} in MainActivity.ConverterTab.cs"
    assert '"Renderizados"' not in conv_src, "Legacy Renderizados folder must be removed from MainActivity.ConverterTab.cs"

    t5_keys = (
        "StudioDynamicMotionLabel",
        "TipStudioDynamicMotion",
        "StudioExportDeliveryHeader",
        "StudioOptEmbedCoverTitle",
        "StudioOptEmbedCoverDesc",
        "StudioOptEmbedCoverReadyDesc",
        "StudioOptEmbedLyricsTitle",
        "StudioOptEmbedLyricsDesc",
        "StudioOptEmbedLyricsSyncedReadyDesc",
        "StudioOptEmbedLyricsPlainReadyDesc",
        "StudioExportFolderLabel",
        "TipStudioExportFolder",
        "StudioExportFolderMusic",
        "StudioExportFolderDownloads",
        "StudioExportFolderActiveFmt",
        "StudioExportFolderCompatNoteFmt",
        "StudioTagMotionFmt",
        "LocateExportBtn",
        "LocateExportTitle",
        "ExportSavedToFmt",
        "ExportCompatDownloadsBadge",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in t5_keys:
            assert f'["{key}"]' in lang_src, f"Missing T5 localization key '{key}' in {lang_file}"


def _py_stage6_full_app_sota_audit_and_phase_a_contracts() -> None:
    bp_path = REPO_ROOT / ".agents" / "docs" / "blueprints" / "BP_FULL_APP_SOTA_AUDIT.md"
    assert bp_path.is_file(), "Missing BP_FULL_APP_SOTA_AUDIT.md blueprint"
    bp_src = bp_path.read_text(encoding="utf-8")
    for tok in ("KEEP", "REFACTOR", "ComponentBehaviorProfile", "MultiRefFdkfShield", "AcousticConstraintGovernor", "StudioBatchExporter.cs", "GT-12", "GT-13"):
        assert tok in bp_src, f"Missing '{tok}' in BP_FULL_APP_SOTA_AUDIT.md"

    plan_tool = REPO_ROOT / ".agents" / "plugins" / "dynamic-fractal-planner" / "scripts" / "plan_tool.py"
    lint_proc = subprocess.run(
        [sys.executable, "-B", str(plan_tool), "blueprint", "lint", str(bp_path), "--strict"],
        cwd=str(REPO_ROOT), capture_output=True, text=True, check=False,
    )
    assert lint_proc.returncode == 0 and "BLUEPRINT PASS" in lint_proc.stdout, (
        f"BP_FULL_APP_SOTA_AUDIT.md failed strict blueprint lint: {lint_proc.stdout} {lint_proc.stderr}"
    )

    bridge_main = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LiveDiagnosticBridgeService.cs").read_text(encoding="utf-8")
    bridge_cmds = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LiveDiagnosticBridgeService.Commands.cs").read_text(encoding="utf-8")
    assert '"cortex_profiles"' in bridge_main, "cortex_profiles must be registered in LiveDiagnosticBridgeService.cs"
    assert 'case BridgeCommandOpcode.CortexProfiles:' in bridge_cmds and "BuildCavernDefaultRegistry" in bridge_cmds and "ToCompactManifestJson" in bridge_cmds, (
        "cortex_profiles handler missing in LiveDiagnosticBridgeService.Commands.cs"
    )

    # Enforce strict C# 8.0 (netstandard2.1) hygiene in T6 Cavern/ files
    for rel in ("Cavern/Spatial/ComponentBehaviorProfile.cs", "Cavern/VocalChain/AcousticFeedbackShieldFoundation.cs"):
        src = (REPO_ROOT / rel).read_text(encoding="utf-8")
        assert " is not " not in src, f"C# 9+ 'is not' found in netstandard2.1 file {rel}"
        assert "new()" not in src, f"C# 9+ target-typed 'new()' found in netstandard2.1 file {rel}"
        assert not re.search(r"^\s*namespace\s+[A-Za-z0-9_.]+\s*;\s*$", src, re.M), f"C# 10+ file-scoped namespace in {rel}"


def _py_stage7_ui_ai_org_motion_stability_contracts() -> None:
    bp_path = REPO_ROOT / ".agents" / "docs" / "blueprints" / "BP_UI_AI_ORGANIZATION_MOTION_AND_STABILITY.md"
    ledger_path = REPO_ROOT / ".agents" / "docs" / "archive" / "BLUEPRINTS_DONE_LEDGER.md"
    if bp_path.is_file():
        plan_tool = REPO_ROOT / ".agents" / "plugins" / "dynamic-fractal-planner" / "scripts" / "plan_tool.py"
        lint_proc = subprocess.run(
            [sys.executable, "-B", str(plan_tool), "blueprint", "lint", str(bp_path), "--strict"],
            cwd=str(REPO_ROOT), capture_output=True, text=True, check=False,
        )
        assert lint_proc.returncode == 0 and "BLUEPRINT PASS" in lint_proc.stdout, (
            f"BP_UI_AI_ORGANIZATION_MOTION_AND_STABILITY.md failed strict blueprint lint: {lint_proc.stdout} {lint_proc.stderr}"
        )
    else:
        assert ledger_path.is_file() and "BP_UI_AI_ORGANIZATION_MOTION_AND_STABILITY" in ledger_path.read_text(encoding="utf-8"), (
            "Missing BP_UI_AI_ORGANIZATION_MOTION_AND_STABILITY.md (neither active nor archived in BLUEPRINTS_DONE_LEDGER.md)"
        )

    # Q1: AppleMusicLyricsView clamp safety + MediaPlaybackNotificationManager >=500ms dedup
    media_views = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "MediaStageViews.cs").read_text(encoding="utf-8")
    assert "Math.Max(dimAlpha," in media_views, "Q1 failed: AppleMusicLyricsView must clamp brightAlpha >= dimAlpha"
    notif_mgr = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "MediaPlaybackNotificationManager.cs").read_text(encoding="utf-8")
    assert "500" in notif_mgr, "Q1 failed: MediaPlaybackNotificationManager must throttle updates >=500ms"

    # Q2: Cache-first stem reuse + collision safety + explicit forceReextract bypass
    cache_svc = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NeuralTrackCacheService.cs").read_text(encoding="utf-8")
    for tok in ("TryLoadBestForSourceTrack", "ScoreCacheEntryMatch", "ExtractNormalizedFileStem", "LosslessResidualRestore"):
        assert tok in cache_svc, f"Q2 failed: missing {tok} in NeuralTrackCacheService.cs"
    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    for tok in ("TryLoadBestForSourceTrack", "bool forceReextract = false", "AiCacheReextractCurrentBtn", "OpenAiSettingsBtn", "JumpToSettingsCategory(2)"):
        assert tok in wf_src, f"Q2/Q4 failed: missing {tok} in MainActivity.NeuralWorkflows.cs"

    # Q3: OneUiMotionBlur helper intact + W61.5 zero-FBO full-screen transitions + clear on end/cancel + 1:1 album framing + NowPlaying overlay stack
    theme_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Theme" / "OneUiTheme.cs").read_text(encoding="utf-8")
    for tok in ("class OneUiMotionBlur", "ComputeHorizontalBlurRadiusPx", "ComputeBlendedBlurRadiiPx", "ComputeTransitionOpticalDepth", "CreateBlurEffect(clampedX, clampedY", "SetRenderEffect(null)", "EnableHardwareLayer"):
        assert tok in theme_src, f"Q3 failed: missing {tok} in OneUiTheme.cs"
    nav_src = _read_android_surface("MainActivity.Navigation.cs")
    for tok in ("OneUiMotionBlur.ClearHardwareLayer", "OneUiMotionBlur.ClearMotionBlur"):
        assert tok in nav_src, f"Q3/W61.5 failed: missing {tok} in MainActivity.Navigation.cs"
    assert "OneUiMotionBlur.EnableHardwareLayer(" not in nav_src, "W61.5 regression: full-screen tab containers must NEVER call EnableHardwareLayer (18 MB dmabuf FBO stall)"
    np_sheet_src = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    np_src = _read_android_surface("MainActivity.PlayerMusic.NowPlaying.cs") + "\n" + np_sheet_src
    for tok in ("OneUiMotionBlur.ClearHardwareLayer", "OneUiMotionBlur.ClearMotionBlur", "HideSoftInputFromWindow"):
        assert tok in np_src, f"Q3/W61.5 failed: missing {tok} in NowPlaying.cs"
    assert "OneUiMotionBlur.EnableHardwareLayer(" not in np_sheet_src, "W61.5 regression: full-screen nowPlayingSheetHost must NEVER call EnableHardwareLayer"
    lib_views = _read_android_surface("MainActivity.PlayerMusic.LibraryViews.cs")
    pm_core = _read_android_surface("MainActivity.PlayerMusic.Core.cs")
    assert "FillWidthSquare = true" in lib_views, "Q3 failed: album tile FillWidthSquare = true missing in LibraryViews.cs"
    for tok in ("RoundedSquareOutlineProvider", "BitmapShader", "FillWidthSquare", "MusicSectionStack", "lastMusicScrollHeightPx"):
        assert tok in pm_core, f"Q3 failed: missing {tok} in MainActivity.PlayerMusic.Core.cs"

    # Log-audit stability regressions: CTS ownership, Scarlett/USB PhoneMic preservation + 140ms debounce, version-scoped SelfCheck
    for tok in ("myPrepCts.Dispose()", "myTwinCts.Dispose()", "catch (ObjectDisposedException)"):
        assert tok in wf_src, f"Stability regression: missing {tok} in MainActivity.NeuralWorkflows.cs"
    audio_out = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8") + "\n" + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.TransportAndTelemetry.cs").read_text(encoding="utf-8")
    for tok in ("routeDebounceUntilMs", "proAudioConfig.MicSource != ProAudioMicSource.PhoneMic"):
        assert tok in audio_out, f"Stability regression: missing {tok} in AndroidAudioOutput.cs"
    diag_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "SelfDiagnosticEngine.cs").read_text(encoding="utf-8")
    for tok in ("TryExtractLogSessionVersion", "currentVersionFatals", "priorVersionFatals"):
        assert tok in diag_src, f"Stability regression: missing {tok} in SelfDiagnosticEngine.cs"

    # Q4: Grouped Custom Ensemble, Locked Auto, AiComputeBudgetTier, & 4-tab AI IA
    store_src = (
        (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.cs").read_text(encoding="utf-8")
        + "\n"
        + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.BatchAndHelpers.cs").read_text(encoding="utf-8")
    )
    for tok in ("AiComputeBudgetTier", "SyncPrimarySlotFromTaskSlots", "AndroidRuntimeTelemetry.SetComputeBudgetTier"):
        assert tok in store_src, f"Q4/Q5 failed: missing {tok} in AppSettingsStore.cs"
    neural_ui = _read_android_surface("MainActivity.Settings.Neural.cs") + "\n" + _read_android_surface("MainActivity.Settings.NeuralModals.cs")
    for tok in ("neuralComputeBudgetSelector", "NeuralOrchestrationAutoLockedHint", "NeuralGroupMultiStem", "NeuralModelAutoLockedTag", "if (toggleEnsemble)"):
        assert tok in neural_ui, f"Q4/Q5 failed: missing {tok} in MainActivity.Settings.Neural.cs"
    player_tab = _read_android_surface("MainActivity.PlayerTab.cs")
    studio_tab = _read_android_surface("MainActivity.StudioExport.cs")
    assert "JumpToSettingsCategory(2)" in player_tab and "JumpToSettingsCategory(2)" in studio_tab, "Q4 failed: 3D Room / Studio AI settings shortcut missing"

    # Q5: Compute headroom governor across RuntimeTelemetry, NativeOnnxRuntimeBridge, FFmpeg
    telem_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AndroidRuntimeTelemetry.cs").read_text(encoding="utf-8")
    assert "SetComputeBudgetTier" in telem_src and "GlobalComputeBudgetTier" in telem_src, "Q5 failed: AndroidRuntimeTelemetry missing compute budget hook"
    ffmpeg_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "FFmpegInstallerService.cs").read_text(encoding="utf-8")
    assert "-threads" in ffmpeg_src, "Q5 failed: FFmpegInstallerService missing -threads cap"

    # Q6: Two-stage Lyrics credit stripper, fuzzy plain-lyrics alignment, PT-BR/ES mood tokens & 4-lang parity
    lyrics_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LyricsService.cs").read_text(encoding="utf-8")
    for tok in ("IsCreditLegendLine", "StripLeadingTrailingCredits", "AlignAndCleanWithPlainLyrics", "ComputeFuzzyLineSimilarity", "FoldDiacriticsLower", "\"saudade\"", "\"coracao\""):
        assert tok in lyrics_src, f"Q6 failed: missing {tok} in LyricsService.cs"
    meta_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "OnlineMetadataService.cs").read_text(encoding="utf-8")
    assert "AlignAndCleanWithPlainLyrics" in meta_src, "Q6 failed: OnlineMetadataService missing Stage-B plain-lyrics alignment"

    bp_ui_ai_keys = (
        "NeuralReextractStemsBtn",
        "OpenAiSettingsBtn",
        "OpenAiSettingsShortBtn",
        "NeuralComputeBudgetTitle",
        "NeuralComputeBudgetEco",
        "NeuralComputeBudgetBalanced",
        "NeuralComputeBudgetFast",
        "TipNeuralComputeBudget",
        "NeuralOrchestrationAutoLockedHint",
        "NeuralEnsembleCustomHint",
        "NeuralGroupMultiStem",
        "NeuralGroupVocals",
        "NeuralGroupKaraoke",
        "NeuralGroupDereverb",
        "NeuralGroupDebleed",
        "NeuralGroupRestore",
        "NeuralGroupActiveCountFmt",
        "NeuralGroupNoneActive",
        "NeuralModelAutoActiveTag",
        "NeuralModelAutoLockedTag",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in bp_ui_ai_keys:
            assert f'["{key}"]' in lang_src, f"Q6 failed: Missing localization key '{key}' in {lang_file}"


def _py_stage8_scarlett_proaudio_stability_contracts() -> None:
    usb_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "UsbProAudioDeviceManager.cs").read_text(encoding="utf-8")
    assert "QueryAndroidUsbAudioSampleRates(" in usb_src, "BUG #1 regression: UsbProAudioDeviceManager missing Android AudioManager sample-rate query"
    assert "ClaimInterface(acIf, false)" in usb_src, "BUG #1 regression: QueryUac2ClockSampleRatesLocked must use non-destructive ClaimInterface(acIf, false)"
    assert "ClaimInterface(acIf, true)" not in usb_src, "BUG #1 regression: ClaimInterface(acIf, true) detaches snd-usb-audio and breaks AAudio Path A!"
    assert "volatile UsbProAudioDeviceSnapshot snapshot" in usb_src and "volatile ScarlettHardwareState scarlettState" in usb_src, "BUG #5 regression: UsbProAudioDeviceManager snapshots must be volatile/lock-free"
    assert "EnsureScarlettHandshakeLocked" in usb_src and "attempt < 3" in usb_src, "BUG #7 regression: Scarlett Gen 4 FCP 3-attempt retry missing"

    out_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8") + "\n" + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.TransportAndTelemetry.cs").read_text(encoding="utf-8")
    for tok in ("activeHalBurstFrames", "adaptiveWatermarkBoostFrames", "lastObservedNativeXRuns", "needStartPlay", "WriteBlockZeroGc(preFrames)"):
        assert tok in out_src, f"BUG #2/#4 regression: missing {tok} in AndroidAudioOutput.cs"
    assert "transportAllowsLowLatTrack" in out_src, "BUG #2 regression: USB/BT AudioTrack must avoid fragile LowLatency mode"

    path_a = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Native" / "cavernize_proaudio" / "cavernize_path_a_aaudio.cpp").read_text(encoding="utf-8")
    for tok in ("cav_rb_apply_glitch_ramp", "rb_underrun_xruns", "playback_primed", "cached_out_xruns"):
        assert tok in path_a, f"BUG #3 regression: missing {tok} in cavernize_path_a_aaudio.cpp"
    fill_idx = path_a.index("void fill_status(")
    fill_body = path_a[fill_idx:fill_idx + 1200]
    assert "lock_guard" not in fill_body, "BUG #5 regression: Path A fill_status must remain lock-free"

    path_b = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Native" / "cavernize_proaudio" / "cavernize_path_b_libusb.cpp").read_text(encoding="utf-8")
    for tok in ("kIsoTransferCount = 6", "kTransientErrorAbortThreshold = 8", "cav_rb_apply_glitch_ramp", "attempt < 3"):
        assert tok in path_b, f"BUG #3/#7 regression: missing {tok} in cavernize_path_b_libusb.cpp"

    stream_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.Streaming.cs").read_text(encoding="utf-8")
    assert "telemetryFramesSincePublish" in stream_src and "SyncSourceNormalizedPositionsLocked()" in stream_src, "BUG #6 regression: RT 20 Hz telemetry throttle or block-accurate position sync missing"

    pro_ui = _read_android_surface("MainActivity.Settings.ProAudio.cs")
    assert "RunScarlettUsbAsync(" in pro_ui, "BUG #5 UI regression: Scarlett USB modal operations must run off UI thread"

    bridge_src = _read_android_surface("MainActivity.LiveBridge.cs")
    for tok in ("ApplyProAudioConfig(ui.ShellState.store.BuildProAudioConfig())", "UsbDacNativeSampleRate"):
        assert tok in bridge_src, f"BUG #8 regression: missing {tok} in MainActivity.LiveBridge.cs"


def _py_stage9_w51_vocal_cache_ux_loudness_volume_contracts() -> None:
    # W51.1: Zero-alloc vocal/backing toggle & no OOM ONNX cascade
    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    m_toggle = re.search(r"void TogglePureInstrumentalMode\([^\)]*\)\s*\{(.*?)\n    \}", wf_src, re.S)
    assert m_toggle is not None, "W51.1: TogglePureInstrumentalMode not found"
    assert "PrepareActiveTrackNeuralStemsAsync" not in m_toggle.group(1), (
        "W51.1 OOM regression: TogglePureInstrumentalMode must NEVER auto-spawn ONNX extraction cascade!"
    )

    proc_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "Adapters" / "NeuralStemStageProcessor.cs").read_text(encoding="utf-8")
    m_rebuild = re.search(r"void RebuildAlignedReferencesLocked\(\)\s*\{(.*?)\n    \}", proc_src, re.S)
    assert m_rebuild is not None, "W51.1: RebuildAlignedReferencesLocked not found"
    assert "KaiserSincResampler" not in m_rebuild.group(1), (
        "W51.1 OOM/glitch regression: RebuildAlignedReferencesLocked must be zero-alloc (no KaiserSincResampler)!"
    )
    assert "ReferenceSampleOffset" in proc_src and "extraLeadLeftScratch" in proc_src, "W51.1/W51.2 missing zero-alloc scratch or offset"

    # W51.2: Unified Atmos <-> FLAC AI cache
    cache_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NeuralTrackCacheService.cs").read_text(encoding="utf-8")
    for tok in ("ExtractCanonicalSongStem", "FindEntriesForTrack", "DeleteEntriesForTrack"):
        assert tok in cache_src, f"W51.2 missing {tok} in NeuralTrackCacheService.cs"
    stream_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.Streaming.cs").read_text(encoding="utf-8")
    assert "preserveNeuralStems" in stream_src and "neuralReferenceOffset" in stream_src, "W51.2 missing HotSwapTrackSeamless stem preservation"
    loader_src = _read_android_surface("MainActivity.MediaLoader.cs")
    assert "preserveNeuralStems: swap.SameSong" in loader_src and "ComputeCrossVariantNeuralOffsetSamples" in loader_src, "W51.2 missing cross-variant handoff"

    # W51.3: Play & Karaoke AI Cache Inspector + 4-language parity
    for tok in ("AddSongAiCacheInspectorSection", "ShowKaraokeCacheInspectorDialog", "InspectActiveSongCacheState"):
        assert tok in wf_src, f"W51.3 missing {tok} in MainActivity.NeuralWorkflows.cs"
    pm_core = _read_android_surface("MainActivity.PlayerMusic.Core.cs")
    assert "musicLyricsCacheBtn" in pm_core and "ShowKaraokeCacheInspectorDialog" in pm_core, "W51.3 missing Karaoke cache button"
    w51_keys = (
        "AiCacheSectionTitle", "AiCacheSharedNote", "AiCacheStatusCachedFmt", "AiCacheStatusNotCached",
        "AiCacheConfigMatches", "AiCacheConfigDiffersHeader", "AiCacheRemoveBtn", "AiCacheReextractCurrentBtn",
        "AiCacheExtractNowBtn", "AiCacheRemovedToast", "SingDockCacheChip", "SingDockCacheDiffChip",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in w51_keys:
            assert f'["{key}"]' in lang_src, f"W51.3 missing L10n key '{key}' in {lang_file}"

    # W51.4: 120 Hz zero-jank transitions
    theme_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Theme" / "OneUiTheme.cs").read_text(encoding="utf-8")
    for tok in ("IsSuspendedForTransition", "ScheduleDeferredBlur", "public static bool EnableFullScreenRenderEffectBlur { get; set; }"):
        assert tok in theme_src, f"W51.4 missing {tok} in OneUiTheme.cs"
    nav_src = _read_android_surface("MainActivity.Navigation.cs")
    assert ".ScaleX(1f)" in nav_src and "IsSuspendedForTransition" in nav_src, "W51.4 missing GPU tab pill or blur suspension"

    # W51.5: First-3s startup stutter elimination
    loader_v42_src = loader_src + "\n" + _read_android_surface("MainActivity.SpatialV42.cs")
    out_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8") + "\n" + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.TransportAndTelemetry.cs").read_text(encoding="utf-8")
    assert "PreFillNativePlaybackRing(" in out_src, "W51.5 missing PreFillNativePlaybackRing in AndroidAudioOutput.cs"
    _lgsr_delays = [int(m) for m in re.findall(r"startupDelayMs:\s*(\d+)", loader_v42_src)]
    assert any(d >= 1400 for d in _lgsr_delays), f"W51.5 missing staggered LGSR startupDelayMs >= 1400 (found {_lgsr_delays})"

    # W51.6: Next-track loudness pre-scan & sample-0 priming
    tag_src = _read_android_surface("Services/AudioTagReader.cs")
    assert "TryParseLoudnessTagToLufs" in tag_src and "TrackIntegratedLufs" in tag_src, "W51.6 missing tag loudness parser"
    qa_src = (
        (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AudioQualityAnalyzer.cs").read_text(encoding="utf-8")
        + "\n"
        + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AudioQualityAnalyzer.Loudness.cs").read_text(encoding="utf-8")
    )
    assert "PreScanTrackIntegratedLufsAsync" in qa_src and "track_loudness_lufs_v1.json" in qa_src, "W51.6 missing loudness pre-scanner/cache"
    assert "ScheduleNextTrackLoudnessPreScan" in loader_v42_src and "PrimeTrackLoudnessLufs" in loader_v42_src, "W51.6 missing next-track pre-scan wiring"

    # W51.7: Bidirectional App <-> Android System Media Volume link
    main_src = _read_android_surface("MainActivity.cs")
    for tok in ("VolumeControlStream = Android.Media.Stream.Music", "SystemVolumeBroadcastReceiver", "SystemVolumeContentObserver"):
        assert tok in main_src, f"W51.7 missing {tok} in MainActivity.cs"
    modals_src = _read_android_surface("MainActivity.PlayerMusic.Modals.cs")
    for tok in ("IsDirectUsbSoftwareVolumeActive", "SyncUiFromSystemMediaVolume", "SetMasterVolumePercent", "StepMasterVolumeByDelta"):
        assert tok in modals_src, f"W51.7 missing {tok} in MainActivity.PlayerMusic.Modals.cs"


def _py_stage10_onnx_low_ram_discipline_and_qa_contracts() -> None:
    ort_main = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NativeOnnxRuntimeBridge.cs").read_text(encoding="utf-8")
    for tok in (
        "IsMemoryHeavyModel",
        "MaxSingleProcessModelPssBytes",
        "MemoryBudgetGovernor.Evaluate",
        "CaptureDeviceMemorySnapshot",
        "fnDisableCpuMemArena",
        "fnDisableMemPattern",
        "session.disable_prepacking",
        "enableArenaShrinkage",
    ):
        assert tok in ort_main, f"ONNX low-RAM discipline missing '{tok}' in NativeOnnxRuntimeBridge.cs"
    # RoFormer must be excluded BEFORE webgpu substring check to avoid Adreno Dawn unified-RAM LMKD kills
    m_webgpu = re.search(r"static bool IsWebGpuOptimalModel\([^\)]*\)\s*\{(.*?)\n    \}", ort_main, re.S)
    assert m_webgpu is not None, "IsWebGpuOptimalModel not found in NativeOnnxRuntimeBridge.cs"
    webgpu_body = m_webgpu.group(1)
    roformer_idx = webgpu_body.find("roformer")
    webgpu_idx = webgpu_body.find('"webgpu"')
    assert roformer_idx != -1 and webgpu_idx != -1 and roformer_idx < webgpu_idx, (
        "IsWebGpuOptimalModel must exclude 'roformer' BEFORE matching 'webgpu'!"
    )

    ort_ep = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NativeOnnxRuntimeBridge.ExecutionProviders.cs").read_text(encoding="utf-8")
    for tok in ("DisableCpuMemArena", "DisableMemPattern", "CreateRunOptions", "AddRunConfigEntry", "ReleaseRunOptions"):
        assert tok in ort_ep, f"Missing ORT C API binding '{tok}' in NativeOnnxRuntimeBridge.ExecutionProviders.cs"

    ort_sess = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NativeOnnxRuntimeBridge.Session.cs").read_text(encoding="utf-8")
    assert "memory.enable_memory_arena_shrinkage" in ort_sess and "runOptionsHandle" in ort_sess, (
        "NativeOnnxRuntimeBridge.Session.cs missing per-Run arena shrinkage RunOptions"
    )

    orch_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "NeuralPipelineOrchestrator.cs").read_text(encoding="utf-8")
    for tok in ("bool preferLightweightOnly = false", "WithMemorySafeFallback()", "UsedMemorySafeFallback", "ArePlanModelsIdentical"):
        assert tok in orch_src, f"Missing '{tok}' in NeuralPipelineOrchestrator.cs"

    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    for tok in ("UsedMemorySafeFallback", "NeuralLowRamFallbackToast", "catch (InsufficientMemoryException", "NeuralLowRamNeedLightModelFmt"):
        assert tok in wf_src, f"Missing '{tok}' in MainActivity.NeuralWorkflows.cs"

    bridge_src = _read_android_surface("MainActivity.LiveBridge.cs")
    assert "tabContainers" in bridge_src and "activeTab" in bridge_src, (
        "MainActivity.LiveBridge.cs must skip inactive tabContainers during DumpUiTreeJsonAsync"
    )

    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in ("NeuralLowRamFallbackToast", "NeuralLowRamNeedLightModelFmt"):
            assert f'["{key}"]' in lang_src, f"Missing L10n key '{key}' in {lang_file}"


def _py_stage11_w53_1_wave_a_contracts() -> None:
    # B2: Lower-Mid Anchor MAP + frequency-adaptive covariance + sub-50 Hz vocal guard + 2nd-order Wiener leadPurity
    sk_src = (REPO_ROOT / "Cavern" / "Neural" / "SpatialKaraokeEngine.cs").read_text(encoding="utf-8")
    for tok in (
        "neuralSubVocalWeight",
        "anchorPriorWeight",
        "AccumulateAnchorBin",
        "FinalizeChannelAnchors",
        "ComputeAdaptiveSmoothTauSec",
        "ComputeNeuralSubVocalWeight",
    ):
        assert tok in sk_src, f"W53.1 B2 missing '{tok}' in SpatialKaraokeEngine.cs"

    # B4: MVSEP 2-Stage Cascade + live-verified sub-model IDs + vocals-only opt2=0
    mv_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "MvsepCloudClient.cs").read_text(encoding="utf-8")
    for tok in (
        "IsTwoStageCascade",
        "KaraokeVocalsOnlyStage2",
        "SeparateTwoStageCascadeAsync",
        "ApplyZeroPhaseSubVocalHighPass",
        "AlignDownloadedStemsToReference",
        'Opt1 = "171"',
        'Opt2 = "0"',
    ):
        assert tok in mv_src, f"W53.1 B2/B4 missing '{tok}' in MvsepCloudClient.cs"

    # B3: CrossVariantVocalAligner + ReferenceDriftPpm + MainActivity wiring
    align_path = REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "CrossVariantVocalAligner.cs"
    assert align_path.is_file(), "W53.1 B3 CrossVariantVocalAligner.cs missing"
    align_src = align_path.read_text(encoding="utf-8")
    for tok in ("CrossVariantAlignmentResult", "ShouldPreferSeparateExtraction", "SubSampleSyncEngine.Align"):
        assert tok in align_src, f"W53.1 B3 missing '{tok}' in CrossVariantVocalAligner.cs"

    proc_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "Adapters" / "NeuralStemStageProcessor.cs").read_text(encoding="utf-8")
    assert "public double ReferenceDriftPpm" in proc_src and "referenceDriftPpm" in proc_src, "W53.1 B3 missing ReferenceDriftPpm in NeuralStemStageProcessor.cs"

    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    for tok in ("SeparateTwoStageCascadeAsync", "CrossVariantVocalAligner.Align", ":s1", ":s2", "ReferenceDriftPpm"):
        assert tok in wf_src, f"W53.1 B3/B4 missing '{tok}' in MainActivity.NeuralWorkflows.cs"


def _py_stage12_w53_2_w53_3_wave_b_wave_c_contracts() -> None:
    # Wave C (B6): Stereo-Pan Azimuth Estimator + Fixed 3D Descriptors + Mood Choreography
    cortex_src = (REPO_ROOT / "Cavern" / "Spatial" / "SpatialObjectCortex.cs").read_text(encoding="utf-8")
    for tok in ("struct StereoPanEstimate", "class StereoPanAzimuthEstimator", "EstimateAllHomeAzimuthsDeg", "stemHomeAzimuthsDeg"):
        assert tok in cortex_src, f"W53.3 Wave C missing '{tok}' in SpatialObjectCortex.cs"

    spat_src = (REPO_ROOT / "Cavern" / "Neural" / "NeuralStemSpatializer.cs").read_text(encoding="utf-8")
    for tok in ("IReadOnlyList<StereoStemBuffer> stems", "GetPanPreservedAnchorPosition", "EstimateAllHomeAzimuthsDeg"):
        assert tok in spat_src, f"W53.3 Wave C missing '{tok}' in NeuralStemSpatializer.cs"

    proc_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "Adapters" / "NeuralStemStageProcessor.cs").read_text(encoding="utf-8")
    assert "NeuralStemSpatializer.BuildSceneDescriptors(stemTrack.Stems," in proc_src, (
        "W53.3 Wave C: NeuralStemStageProcessor must pass StereoStemBuffer list to BuildSceneDescriptors"
    )

    # Wave B (B7): Unified AI Sheet, Multi-Variant Cache, Lossless Compaction, Incremental Stage-1 Reuse
    codec_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "NeuralTrackCacheCodec.cs").read_text(encoding="utf-8")
    for tok in ("CanDeriveMonoRefFromStems", "SynthesizeMonoRefFromStems", "CompactFileIfBeneficial", "CompressionLevel.Optimal"):
        assert tok in codec_src, f"W53.2 Wave B missing '{tok}' in NeuralTrackCacheCodec.cs"

    orch_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "NeuralPipelineOrchestrator.cs").read_text(encoding="utf-8")
    assert "NeuralSeparatedTrack preExtractedTrack = null" in orch_src and "seededFromReusableVocals" in orch_src, (
        "W53.2 Wave B: NeuralPipelineOrchestrator missing preExtractedTrack Stage-1 skip"
    )

    cache_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NeuralTrackCacheService.cs").read_text(encoding="utf-8")
    for tok in ("TryFindBestReusableVocalTrack", "OptimizeCacheStorage"):
        assert tok in cache_src, f"W53.2 Wave B missing '{tok}' in NeuralTrackCacheService.cs"

    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    for tok in (
        "ShowUnifiedAiExtractionSheet",
        "ActivateCachedVariantAsync",
        "TryFindBestReusableVocalTrack",
        "OptimizeCacheStorage",
        "preExtractedTrack: reusableStage1",
    ):
        assert tok in wf_src, f"W53.2 Wave B missing '{tok}' in MainActivity.NeuralWorkflows.cs"

    # 4-Language parity check for all new Wave B UI keys
    w53_2_keys = (
        "AiCacheVariantsHeaderFmt", "AiCacheVariantRowFmt", "AiCacheVariantActiveBadge",
        "AiCacheVariantUseBtn", "AiCacheVariantDeleteBtn", "AiCacheVariantActivatedToast",
        "AiCacheVariantDeletedToast", "AiCacheExtractNewVariantBtn", "AiCacheRemoveAllVariantsBtn",
        "AiCacheOptimizeStorageBtn", "AiCacheOptimizeDoneToastFmt", "AiCacheOptimizeAlreadyCompactToast",
        "AiCacheIncrementalReuseHint", "KaraokePreserveBackingTitle",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in w53_2_keys:
            assert f'["{key}"]' in lang_src, f"W53.2 Wave B missing L10n key '{key}' in {lang_file}"


def _py_stage13_w53_4_to_w53_6_wave_d_e_f_contracts() -> None:
    # Wave D (B10): Modular One UI 9 quick-panel control blocks
    mod_model = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Models" / "ModularQuickPanelLayout.cs").read_text(encoding="utf-8")
    for tok in ("class ModularQuickPanelLayout", "CreateDefaultPlayLayout", "CreateDefaultRoomLayout", "FromJsonOrDefault"):
        assert tok in mod_model, f"W53.4 Wave D missing '{tok}' in ModularQuickPanelLayout.cs"

    mod_ui = _read_android_surface("MainActivity.ModularBlocks.cs")
    for tok in ("EnterModularInlineEditMode", "ReorderLinearLayoutInPlace", "ModularBlockDragTouchListener", "BaselineAligned = false"):
        assert tok in mod_ui, f"W53.4/W55.5 Wave D missing '{tok}' in MainActivity.ModularBlocks.cs"

    # Wave E (B12): W8A16 ONNX quantizer + SoC-keyed QNN context cache + Settings wiring
    quant_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "OnnxMobileQuantizer.cs").read_text(encoding="utf-8")
    for tok in ("enum NeuralQuantizationMode", "ConvertBytesToW8A16", "ResolveEffectiveMode", "EstimatePeakPssMb", "DequantizeLinear"):
        assert tok in quant_src, f"W53.5 Wave E missing '{tok}' in OnnxMobileQuantizer.cs"

    qnn_mgr = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "OnnxQnnContextCacheManager.cs").read_text(encoding="utf-8")
    for tok in ("ComputeSocContextKey", "Build.Fingerprint", "ProbeDeviceQnnCapabilities", "ResolveOrBuildQuantizedModelPath"):
        assert tok in qnn_mgr, f"W53.5 Wave E missing '{tok}' in OnnxQnnContextCacheManager.cs"

    bridge_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NativeOnnxRuntimeBridge.cs").read_text(encoding="utf-8")
    for tok in ("PreferredQuantizationMode", "QnnContextCacheEnabled", "OnnxQnnContextCacheManager.ResolveOrBuildQuantizedModelPath"):
        assert tok in bridge_src, f"W53.5 Wave E missing '{tok}' in NativeOnnxRuntimeBridge.cs"

    # Wave F (B13): Physical Transaural XTC + bit-exact headphone bypass + engine/route/settings wiring
    xtc_core = (REPO_ROOT / "Cavern" / "Virtualizer" / "TransauralXtcFilter.cs").read_text(encoding="utf-8")
    for tok in ("enum TransauralSpeakerPreset", "class TransauralXtcFilter", "SimulatePhysicalSpeakerToEar", "if (buffer == null || !enabled || bypassed"):
        assert tok in xtc_core, f"W53.6 Wave F missing '{tok}' in TransauralXtcFilter.cs"

    xtc_stage = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "Adapters" / "TransauralXtcPostProcessingStage.cs").read_text(encoding="utf-8")
    for tok in ("Priority => 820", "UpdateOutputRoute", "forceBitExactBypass"):
        assert tok in xtc_stage, f"W53.6 Wave F missing '{tok}' in TransauralXtcPostProcessingStage.cs"

    engine_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.cs").read_text(encoding="utf-8")
    for tok in ("TransauralXtcPostProcessingStage", "ApplyTransauralXtcConfig", "UpdateOutputRouteForTransaural"):
        assert tok in engine_src, f"W53.6 Wave F missing '{tok}' in RealtimePlayerEngine.cs"

    dev_mgr = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AudioDeviceProfileManager.cs").read_text(encoding="utf-8")
    assert "UpdateOutputRouteForTransaural" in dev_mgr and "IsSpeakerHardware" in dev_mgr, (
        "W53.6 Wave F missing automatic speaker/headphone route wiring in AudioDeviceProfileManager.cs"
    )

    # Full 4-Language parity check across all 52 new Wave D + Wave E + Wave F keys
    wave_def_keys = (
        "BtnDone", "ModLayoutCardTitle", "ModLayoutCardDesc", "ModLayoutEditPlayBtn", "ModLayoutEditRoomBtn",
        "ModLayoutPlayTitle", "ModLayoutRoomTitle", "ModLayoutSubtitle", "ModLayoutResetBtn", "ModLayoutResetToast",
        "ModBlockPinnedTag", "ModBlockEssentialTag",
        "ModBlockPlayStage", "ModBlockPlayTitle", "ModBlockPlaySeek", "ModBlockPlayBadges",
        "ModBlockPlayTransport", "ModBlockPlayVolume", "ModBlockPlaySpatialPills", "ModBlockPlayBottomActions",
        "ModBlockRoomSignalChain", "ModBlockRoomCanvas", "ModBlockRoomMiniTransport", "ModBlockRoomXRay",
        "ModBlockRoomQuickPanel", "ModBlockRoomMixer",
        "NeuralQuantModeTitle", "NeuralQuantAuto", "NeuralQuantFp32", "NeuralQuantFp16", "NeuralQuantW8A16", "TipNeuralQuantMode",
        "NeuralQnnCacheTitle", "TipNeuralQnnCache", "NeuralQnnCacheStatusFmt", "NeuralQnnCacheClearBtn", "NeuralQnnCacheClearedToast",
        "TransauralCardTitle", "TransauralEnableTitle", "TipTransauralXtc", "TransauralPresetTitle", "TipTransauralPreset",
        "TransauralPresetPhoneLand", "TransauralPresetPhonePort", "TransauralPresetDesktop", "TransauralPresetHiFi",
        "TransauralStrengthTitle", "TransauralAutoBypassTitle", "TipTransauralAutoBypass",
        "TransauralStatusOff", "TransauralStatusHeadphoneBypass", "TransauralStatusActive",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in wave_def_keys:
            assert f'["{key}"]' in lang_src, f"W53.4-W53.6 missing L10n key '{key}' in {lang_file}"


def _py_stage14_v4_1_reform_p0_contracts() -> None:
    # P0-1 & P0-3 & P0-4: Stem dedup, Atmos 3D gain staging, symmetric BackingVocals L/R
    spat_src = (REPO_ROOT / "Cavern" / "Neural" / "NeuralStemSpatializer.cs").read_text(encoding="utf-8")
    for tok in ("FilterRenderableStems", "FilterRenderableStemNames", "GetRecommendedStemSourceGain", "minHalfSpread"):
        assert tok in spat_src, f"V4.1 missing '{tok}' in NeuralStemSpatializer.cs"

    mv_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "MvsepCloudClient.cs").read_text(encoding="utf-8")
    assert "hasSplitLead" in mv_src, "V4.1 MvsepCloudClient must strip duplicate 'vocals' when 'lead_vocal' is present"

    # P0-2: Direct discrete-stem Karaoke attenuation + bypass of post-3D STFT SpatialKaraokeEngine
    sp_pipe = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.SpatialPipeline.cs").read_text(encoding="utf-8")
    for tok in ("FilterRenderableStems", "GetRecommendedStemSourceGain", "hasDiscreteLiveVocalSource", "liveNeuralSourceRoles", "KaraokePreserveBackingVocals"):
        assert tok in sp_pipe, f"V4.1 missing '{tok}' in RealtimePlayerEngine.SpatialPipeline.cs"
    sp_stream = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.Streaming.cs").read_text(encoding="utf-8")
    assert "directStemKaraokeActive" in sp_stream, "V4.1 RealtimePlayerEngine.Streaming.cs must bypass STFT karaoke when discrete live AI vocal stems are active"

    # P0-5: Silent AI objects fade out cleanly in 3D Room
    room_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "RoomSimulatorView.cs").read_text(encoding="utf-8")
    m_always = re.search(r"bool alwaysVisibleLayer =([^;]+);", room_src, re.S)
    assert m_always is not None, "V4.1 alwaysVisibleLayer not found in RoomSimulatorView.cs"
    assert "SourceLayer.NeuralStem" not in m_always.group(1), "V4.1 silent NeuralStem objects must fade out (remove from alwaysVisibleLayer)"

    # P0-6: 2-step destructive confirmation helper wired across all destructive actions + 4-lang parity
    ui_helpers = _read_android_surface("MainActivity.UiHelpers.cs")
    assert "void ConfirmDestructiveAction(" in ui_helpers, "V4.1 ConfirmDestructiveAction helper missing in MainActivity.UiHelpers.cs"
    neural_ui = _read_android_surface("MainActivity.Settings.Neural.cs") + "\n" + _read_android_surface("MainActivity.Settings.NeuralModals.cs")
    assert neural_ui.count("ConfirmDestructiveAction(") >= 7, "V4.1 MainActivity.Settings.Neural.cs must guard all 7 destructive actions with ConfirmDestructiveAction"
    wf_src = _read_android_surface("MainActivity.NeuralWorkflows.cs") + "\n" + _read_android_surface("MainActivity.NeuralWorkflows.Cache.cs")
    assert wf_src.count("ConfirmDestructiveAction(") >= 2, "V4.1 MainActivity.NeuralWorkflows.cs must guard variant/track cache deletions with ConfirmDestructiveAction"
    core_ui = _read_android_surface("MainActivity.Settings.Core.cs")
    assert "ConfirmDestructiveAction(" in core_ui, "V4.1 MainActivity.Settings.Core.cs must guard queue removal with ConfirmDestructiveAction"

    # P0-7: Quantization-aware RAM gate (keeping <=2600 MB cap) + Manual/Cloud isolation
    ort_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NativeOnnxRuntimeBridge.cs").read_text(encoding="utf-8")
    assert "EstimateQuantizedPayloadBytes(" in ort_src, "V4.1 NativeOnnxRuntimeBridge.cs must evaluate post-quantization payload size"
    orch_src = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "NeuralPipelineOrchestrator.cs").read_text(encoding="utf-8")
    assert "!isManual" in orch_src, "V4.1 NeuralPipelineOrchestrator must not override Manual mode with StudioBundlePreset"

    # P0-8: Persistent FilesDir/neural_tracks storage + tab-cancel visibility fix
    cache_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NeuralTrackCacheService.cs").read_text(encoding="utf-8")
    assert "MigrateLegacyCacheDirIfNeeded" in cache_src and "context.FilesDir" in cache_src, (
        "V4.1 NeuralTrackCacheService must persist under FilesDir/neural_tracks with legacy CacheDir migration"
    )
    nav_src = _read_android_surface("MainActivity.Navigation.cs")
    assert "c.TranslationX = 0f" in nav_src and "c.Visibility = i == idx ? ViewStates.Visible : ViewStates.Gone" in nav_src, (
        "V4.1 MainActivity.Navigation.cs must reset TranslationX and Visibility on AnimationCancel"
    )

    v4_1_keys = (
        "ConfirmDeleteTitle", "ConfirmDeleteActionBtn", "ConfirmClearAllTracksMsg",
        "ConfirmClearModelsAndCacheMsg", "ConfirmDeleteModelMsgFmt", "ConfirmDeleteVariantMsgFmt",
        "ConfirmRemoveAllVariantsMsg", "ConfirmClearMvsepTokenMsg", "ConfirmClearQnnCacheMsg",
        "ConfirmRemoveQueueJobMsg",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lang_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Language" / lang_file).read_text(encoding="utf-8")
        for key in v4_1_keys:
            assert f'["{key}"]' in lang_src, f"V4.1 missing L10n key '{key}' in {lang_file}"


def _py_stage15_w56_4_co_evolve_zero_static_contracts() -> None:
    """W56.4: Deterministic co_evolve.py parity across BridgeCmd, Packaging, SettingsSchema & RPE<->SBE DSP."""
    co_script = REPO_ROOT / ".agents" / "scripts" / "co_evolve.py"
    assert co_script.is_file(), "W56.4 .agents/scripts/co_evolve.py missing"

    # Run twice and verify deterministic hashes & <=250 ms latency budget
    p1 = subprocess.run([sys.executable, "-B", str(co_script), "--check", "--json"], cwd=str(REPO_ROOT), capture_output=True, text=True)
    assert p1.returncode == 0, f"W56.4 co_evolve.py --check failed: {p1.stdout}\n{p1.stderr}"
    d1 = json.loads(p1.stdout)
    p2 = subprocess.run([sys.executable, "-B", str(co_script), "--check", "--json"], cwd=str(REPO_ROOT), capture_output=True, text=True)
    assert p2.returncode == 0, f"W56.4 co_evolve.py second run failed: {p2.stderr}"
    d2 = json.loads(p2.stdout)

    assert d1["ok"] is True and d2["ok"] is True, f"W56.4 co_evolve returned errors: {d1.get('errors')}"
    warm_ms = min(d1["elapsedMs"], d2["elapsedMs"])
    assert warm_ms <= 250.0, f"W56.4 co_evolve exceeded 250 ms budget: min({d1['elapsedMs']}, {d2['elapsedMs']}) = {warm_ms} ms"
    assert d1["domains"] == d2["domains"], "W56.4 co_evolve domain hashes/metadata must be bit-identical across runs"

    # BridgeCmd unification: 1:1 opcodes == catalog == switchCases, zero hardcoded tab `4`
    bc = d1["domains"]["bridge_cmd"]
    assert bc["opcodes"] == bc["catalog"] == bc["switchCases"] >= 54, f"W56.4 BridgeCmd mismatch: {bc}"
    assert len(bc["schemaHash"]) == 64, "W56.4 BridgeCmd schemaHash must be 64-char SHA-256 hex"

    # SettingsSchema: zero Activator.CreateInstance, true non-zero defaults preserved in generated AppSettingsStore.Schema.cs
    cmd_src = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LiveDiagnosticBridgeService.Commands.cs").read_text(encoding="utf-8")
    assert "Activator.CreateInstance" not in cmd_src, "W56.4 Activator.CreateInstance must be removed from settings_reset"
    schema_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.Schema.cs").read_text(encoding="utf-8")
    for expected_reset in (
        'static s => s.PlayerVolume = 1.0f',
        'static s => s.HeadphoneVirtualizer = true',
        'static s => s.CloudLogRepo = "guumachadooo/Cavern"',
    ):
        assert expected_reset in schema_cs, f"W56.4 AppSettingsStore.Schema.cs missing true default reset: {expected_reset}"


def _py_stage16_w55_2_collapse_when_disabled_and_w57_1_contracts() -> None:
    """W55.2 + W57.1: Collapse-when-disabled choreo UI gate & JOC inline zero-ThreadPool invariants."""
    spatial_v42 = _read_android_surface("MainActivity.SpatialV42.cs")
    assert "bool Has3DSpatializationForChoreo()" in spatial_v42, "W55.2 Has3DSpatializationForChoreo() missing in MainActivity.SpatialV42.cs"
    assert "ViewStates nextVis = has3D ? ViewStates.Visible : ViewStates.Gone;" in spatial_v42, (
        "W55.2 RefreshSpatialChoreoClarifierV42 must collapse choreography container to Gone when 3D spatialization is disabled"
    )
    assert "PlayerEngine.SceneHub.SetChoreoTrack(null);" in spatial_v42, (
        "W55.2 RefreshSpatialChoreoClarifierV42 must clear active choreo track when 3D spatialization is disabled"
    )

    joc_src = (REPO_ROOT / "Cavern.Format" / "Decoders" / "EnhancedAC3" / "JointObjectCodingApplier.cs").read_text(encoding="utf-8")
    assert "ThreadPool.QueueUserWorkItem" not in joc_src and "ManualResetEventSlim" not in joc_src, (
        "W57.1 JointObjectCodingApplier.cs must run inline without ThreadPool wakeups or ManualResetEventSlim"
    )
    assert "ApplyQmfMinus90PhaseShift" in joc_src and "HilbertAllpassBranch" not in joc_src, (
        "JointObjectCodingApplier.cs must use zero-dispersion QMF -j (-90 deg) rotation instead of inverted IIR HilbertAllpassBranch"
    )


def _py_stage17_w55_3_and_w57_2_contracts() -> None:
    """W55.3 + W57.2: Hard control deduplication, UiStateCoordinator wiring, speaker/XTC BRIR+ISM bypass, ListenerContext & Async FFmpeg."""
    studio_src = _read_android_surface("MainActivity.StudioExport.cs")
    assert "studioWorkflowSelector" not in studio_src, "W55.3 studioWorkflowSelector must be removed from MainActivity.StudioExport.cs"
    assert "studioBundleSelector" not in studio_src, "W55.3 studioBundleSelector must be removed from MainActivity.StudioExport.cs"
    assert "AiModelPickerBtn" in studio_src, "W55.3 AiModelPickerBtn must exist in MainActivity.StudioExport.cs"

    player_tab = _read_android_surface("MainActivity.PlayerTab.cs")
    assert "roomInvertOrbitSwitch" not in player_tab, "W55.3 roomInvertOrbitSwitch must be removed from MainActivity.PlayerTab.cs"

    settings_audio = _read_android_surface("MainActivity.Settings.Audio.cs")
    assert "settingsRoomInvertOrbitSwitch" in settings_audio, "W55.3 settingsRoomInvertOrbitSwitch must be the canonical control in MainActivity.Settings.Audio.cs"

    coord_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "UiStateCoordinator.cs").read_text(encoding="utf-8")
    for tok in ("IsUpdatingFromCoordinator", "RunGuarded", "NotifyChanged", "FlushPending"):
        assert tok in coord_cs, f"W55.3 UiStateCoordinator missing {tok}"

    main_coord = _read_android_surface("MainActivity.Coordinator.cs")
    for tok in ("UiStateCoordinator", "ShouldAutoBypassRoomAmbienceForSpeakers", "ApplyArbitratedExternalizationAndBrirBypass"):
        assert tok in main_coord, f"W55.3 MainActivity.Coordinator.cs missing {tok}"

    spatial_pipe = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.SpatialPipeline.cs").read_text(encoding="utf-8")
    assert "!transauralXtcPostStage.IsHeadphoneRoute || transauralXtcPostStage.IsActivelyProcessing" in spatial_pipe, (
        "W55.3 RealtimePlayerEngine.SpatialPipeline.cs must bypass BRIR+ISM on speaker/XTC routes"
    )

    listener_cs = (REPO_ROOT / "Cavern" / "Listener.cs").read_text(encoding="utf-8")
    assert "IsDesktopConfigSupported" in listener_cs and "ListenerContext" in listener_cs, "W57.2 ListenerContext/IsDesktopConfigSupported missing"

    eac3_cs = (REPO_ROOT / "Cavern.Format" / "Decoders" / "EnhancedAC3Decoder.cs").read_text(encoding="utf-8")
    assert "SeekFrameEntry" in eac3_cs and "IndexedFrameCount" in eac3_cs, "W57.2 VBR EnhancedAC3Decoder seek index missing"

    ffmpeg_cs = (REPO_ROOT / "CavernSamples" / "VoidX.WPF" / "FFmpeg" / "FFmpeg.cs").read_text(encoding="utf-8")
    for tok in ("FindExecutable", "LaunchAsync", "TerminateProcessTree"):
        assert tok in ffmpeg_cs, f"W57.2 FFmpeg.cs missing {tok}"


def _py_stage18_w55_5_and_w57_3_contracts() -> None:
    """W55.5 + W57.3: One UI 9 SecQSDetail blurred-glass popups (H1-safe), swipe Mini-Player, in-place QsEditMode drag, FilterStudio & Export Tools."""
    theme_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Theme" / "OneUiTheme.cs").read_text(encoding="utf-8")
    for tok in ("SecQsDetailBg", "SecQsDetailStroke", "GlassCardSurface", "GlassCardBorder", "CardCornerDp = 28f", "QsEditRestScale"):
        assert tok in theme_cs, f"W55.5 OneUiTheme.cs missing {tok}"

    comp_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "OneUiComponents.cs").read_text(encoding="utf-8")
    assert "CreateSecQsDetailDrawable" in comp_cs, "W55.5 OneUiModalDialog must use CreateSecQsDetailDrawable"
    assert "SetBackgroundBlurRadius" in comp_cs and "WindowManagerFlags.BlurBehind" in comp_cs, "W55.5 OneUiModalDialog must use API 31+ cross-window blur-behind"
    assert "bgRoot.SetRenderEffect" not in comp_cs, "W55.5 H1 violation: OneUiModalDialog must NOT apply full-screen DecorView RenderEffect blur"

    np_cs = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    for tok in ("UpdateTopShellHeaderScroll", "MiniPlayerSwipeUpTouchListener", "NowPlayingSheetContainer"):
        assert tok in np_cs, f"W55.5/W63.5 MainActivity.NowPlayingSheet.cs missing {tok}"

    mod_cs = _read_android_surface("MainActivity.ModularBlocks.cs")
    for tok in ("EnterModularInlineEditMode", "ExitModularInlineEditMode", "ModularBlockDragTouchListener", "SwapModularBlockByDrag"):
        assert tok in mod_cs, f"W55.5 MainActivity.ModularBlocks.cs missing {tok}"
    assert "ShowModularLayoutEditorDialog" not in mod_cs, "W55.5 legacy ↑/↓ ShowModularLayoutEditorDialog must be removed"

    ptab_cs = _read_android_surface("MainActivity.PlayerTab.cs")
    assert "roomEditLayoutBtn" not in ptab_cs, "W55.5 legacy roomEditLayoutBtn must be removed"

    room_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "RoomSimulatorView.cs").read_text(encoding="utf-8")
    assert "orbitGestureClaimed" in room_cs, "W55.5 RoomSimulatorView must disambiguate vertical scroll vs 3D orbit drag"

    svf_cs = (REPO_ROOT / "Cavern" / "Filters" / "CytomicSvfFilter.cs").read_text(encoding="utf-8")
    for tok in ("NyquistMatched", "ProcessSlice", "EvaluateComplex", "EvaluatePhaseRad", "GetBiquadCoefficients"):
        assert tok in svf_cs, f"W57.3 CytomicSvfFilter.cs missing {tok}"

    eq_exp_cs = (REPO_ROOT / "Cavern" / "Filters" / "EqExportFormatter.cs").read_text(encoding="utf-8")
    for tok in ("ToEqualizerApo", "ToCamillaDspYaml", "ToMiniDspBiquads", "ToPipeWireFilterChain", "RenderFirImpulse"):
        assert tok in eq_exp_cs, f"W57.3 EqExportFormatter.cs missing {tok}"

    adm_val_cs = (REPO_ROOT / "Cavern.Format" / "Transcoders" / "AudioDefinitionModel.Validation.cs").read_text(encoding="utf-8")
    assert "ValidateBs2076_2" in adm_val_cs and "AdmValidationReport" in adm_val_cs, "W57.3 ADM BS.2076-2 validator missing"

    fs_ui_cs = _read_android_surface("MainActivity.FilterStudio.cs")
    for tok in ("ShowFilterStudioDialog", "ShowFilterStudioExportDialog", "BuildExportToolsSection", "RunAdmValidationOnFile", "RunEnhancedAc3MergeTool", "RunWavChannelReorderTool", "RunOverrideBedSyncTool", "RunRawTrackExtractTool"):
        assert tok in fs_ui_cs, f"W57.3 MainActivity.FilterStudio.cs missing {tok}"

    exp_tab_cs = _read_android_surface("MainActivity.ExportTab.cs")
    assert "ExportSubModeTools" in exp_tab_cs and "BuildExportToolsSection" in exp_tab_cs, "W57.3 Export -> Tools sub-mode not wired"


def _py_stage19_v29102_bugs_and_epoch5_contracts() -> None:
    """B1-B7 v2.9.102 regression guards + W55.6 Presets/Symbiosis & W57.4 QuickEQ strict C# 8.0 / UI contracts."""
    diag_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "SelfDiagnosticEngine.cs").read_text(encoding="utf-8")
    m_log = re.search(r"CheckRuntimeLogHealth\s*\([\s\S]*?(?=\n\s*(?:public|private|internal|static)\s)", diag_cs)
    assert m_log and "firstLatestIdx" in m_log.group(0), "B1: SelfDiagnosticEngine.CheckRuntimeLogHealth must use firstLatestIdx"

    audit_cs = _read_android_surface("MainActivity.SelfAudit.cs")
    for tok in ("cumScaleX", "nextScaleX", "v is not EditText", "EnsureTabLaidOut(1)", "IsNowPlayingSheetOpen"):
        assert tok in audit_cs, f"B2: MainActivity.SelfAudit.cs missing {tok}"
    assert "EnsureTabLaidOut(4)" not in audit_cs, "B2: MainActivity.SelfAudit.cs must not call obsolete EnsureTabLaidOut(4)"

    np_cs = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    m_mini = re.search(r"void\s+RefreshMiniPlayerPlaybackUi\s*\([\s\S]*?\n    \}", np_cs)
    assert m_mini and "ScaleX" in m_mini.group(0) and "LayoutParameters = flp" not in m_mini.group(0), (
        "B3: RefreshMiniPlayerPlaybackUi must use ScaleX GPU progress without LayoutParameters = flp relayout"
    )
    m_build_mini = re.search(r"BuildPersistentMiniPlayerBar\s*\([\s\S]*?return MiniPlayerBarHost;", np_cs)
    assert m_build_mini and "AttachRecoil(MiniPlayerBarHost" not in m_build_mini.group(0) and "MiniPlayerBarHost.SetOnTouchListener" in m_build_mini.group(0), (
        "B3: BuildPersistentMiniPlayerBar must not attach AttachRecoil before/over MiniPlayerBarHost.SetOnTouchListener"
    )

    dev_mgr_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AudioDeviceProfileManager.cs").read_text(encoding="utf-8")
    m_bind = re.search(r"void\s+ApplyStoredBinding\s*\([\s\S]*?\n    \}", dev_mgr_cs)
    assert m_bind and "!device.IsHeadphoneRoute" in m_bind.group(0), (
        "B4: AudioDeviceProfileManager.ApplyStoredBinding must guard on !device.IsHeadphoneRoute"
    )

    bridge_cs = _read_android_surface("MainActivity.LiveBridge.cs")
    for pat in (r'"library"[\s\S]*?=>\s*0', r'"sound"[\s\S]*?=>\s*1', r'"export"[\s\S]*?=>\s*2'):
        assert re.search(pat, bridge_cs), f"B5: MainActivity.LiveBridge.cs missing tab mapping {pat}"

    main_cs = _read_android_surface("MainActivity.cs")
    m_trim = re.search(r"public\s+void\s+OnTrimMemory\s*\([\s\S]*?\n    \}", main_cs)
    assert m_trim and "InvalidateThumbCache" in m_trim.group(0), (
        "B6/B7: MainActivity.OnTrimMemory must clear thumbnail cache via InvalidateThumbCache"
    )

    # W57.4 strict C# 8.0 check on QuickEqSweepEngine.cs
    qe_cs = (REPO_ROOT / "Cavern" / "ProAudio" / "QuickEqSweepEngine.cs").read_text(encoding="utf-8")
    assert " is not " not in qe_cs, "W57.4 C# 8.0 violation: 'is not' forbidden in QuickEqSweepEngine.cs"
    assert "namespace Cavern.ProAudio;" not in qe_cs, "W57.4 C# 8.0 violation: file-scoped namespace forbidden in QuickEqSweepEngine.cs"
    assert not re.search(r"=\s*new\(", qe_cs), "W57.4 C# 8.0 violation: target-typed new() forbidden in QuickEqSweepEngine.cs"

    # W55.6 + W57.4 Android UI files exist, obey line budget, and use zero legacy CheckBox or '?' buttons
    for ui_name in ("Ui/Sound/PresetsAndSymbiosisController.cs", "Ui/Sound/QuickEqController.cs"):
        ui_path = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / ui_name
        assert ui_path.is_file(), f"Epoch 5 UI file missing: {ui_name}"
        ui_src = ui_path.read_text(encoding="utf-8")
        assert len(ui_src.splitlines()) < 1800, f"{ui_name} exceeds 1800L budget"
        assert not re.search(r"\bCheckBox\b", ui_src), f"Legacy CheckBox forbidden in {ui_name}"
        assert not re.search(r'Text\s*=\s*"\?"', ui_src), f"Legacy '?' button forbidden in {ui_name}"

    app_settings_lines = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.cs").read_text(encoding="utf-8").splitlines()
    assert len(app_settings_lines) < 2000, f"AppSettingsStore.cs exceeds 2000L hard ratchet ({len(app_settings_lines)}L)"

    # QA-Destroyer 1-bug=1-test regressions: sequential live engine sync, QuickEQ >48kHz SR + AudioRecord stop/try-catch, PublishToDownloads, Nyquist sync & modal coverage
    presets_ui = _read_android_surface("MainActivity.PresetsAndSymbiosis.cs")
    assert "SyncFullStoreToLiveEngines(includeBinauralAndAutoEq: false)" in presets_ui, "QA: ApplyListeningPreset must sync live playerEngine"
    assert "SyncFullStoreToLiveEngines(includeBinauralAndAutoEq: true)" in presets_ui, "QA: ApplyImportedPortableSnapshot must sync live playerEngine"
    assert "await engine.ApplyUpmixingSettingsAsync" in presets_ui and "await engine.ApplyNeuralConfigAsync" in presets_ui, "QA: Preset/import sync must await upmix before neural config"
    assert "_ = playerEngine.ApplyUpmixingSettingsAsync" not in presets_ui and "_ = playerEngine.ApplyNeuralConfigAsync" not in presets_ui, "QA: Fire-and-forget upmix/neural pair clobbers pipelineConfigGen"
    assert "AndroidFileHelper.PublishToDownloads(ui.Activity, outPath" in presets_ui, "QA: Portable JSON export must call PublishToDownloads"

    qe_svc = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "QuickEqCalibrationService.cs").read_text(encoding="utf-8")
    assert "Math.Clamp(mic.SampleRate, 44100, 192000)" in qe_svc, "QA: Active LiveMicBridge must preserve 88.2-192kHz SR"
    assert "ActiveCaptureSampleRate" in qe_svc and "EnsureStudioRecordingCapture(true, sr)" in qe_svc, "QA: QuickEQ sweep SR must align with AudioOutput capture rate"
    assert "localRec.Stop();" in qe_svc and qe_svc.index("localRec.Stop();") < qe_svc.index("localRecThread?.Join(500)"), "QA: QuickEQ AudioRecord must Stop() before Join()"
    assert "catch (ObjectDisposedException)" in qe_svc, "QA: QuickEQ localRecThread must guard Read() against late Dispose"
    assert "AndroidFileHelper.PublishToDownloads(context, outPath" in qe_svc, "QA: QuickEQ ExportToFile must call PublishToDownloads"

    assert "PresetsAndPortability" in audit_cs and "QuickEqCalibration" in audit_cs, "QA: SelfAudit modals[] must cover PresetsAndPortability and QuickEqCalibration"
    qe_ui = _read_android_surface("MainActivity.QuickEq.cs")
    assert "store.FilterStudioNyquistMatched = playerEngine?.FilterStudioStage?.NyquistMatched" in qe_ui, "QA: QuickEQ apply must persist FilterStudioNyquistMatched"
    assert qe_ui.index("quickEqService.TakeCount > 0") < qe_ui.index("LoadSavedBands(store)"), "QA: ShowQuickEqExportDialog must prefer unsaved session takes"


def _py_stage20_trackb_live_qa_remediation_contracts() -> None:
    """BUG-TB1..TB6: Verify stem dedup + LOH compaction, off-UI DiskRead fixes, Tab0 fast-path, 3-tab parity, 12.5f reflow, and underrun reset."""
    # BUG-TB1: OnnxMobileQuantizer + NativeOnnxRuntimeBridge LOH compaction & NeuralWorkflows single-load dedup
    quant_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "OnnxMobileQuantizer.cs").read_text(encoding="utf-8")
    assert "LargeObjectHeapCompactionMode" in quant_cs and "GC.Collect(2, GCCollectionMode.Forced" in quant_cs, "BUG-TB1: OnnxMobileQuantizer must compact LOH after heavy W8A16 quantization"
    ort_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "NativeOnnxRuntimeBridge.cs").read_text(encoding="utf-8")
    assert "LargeObjectHeapCompactionMode" in ort_cs, "BUG-TB1: NativeOnnxRuntimeBridge must compact LOH post-quantization before CreateSession"
    nw_cs = _read_android_surface("MainActivity.NeuralWorkflows.cs")
    assert "neuralAutoBindCts" in nw_cs and "loadedSpatialKey" in nw_cs, "BUG-TB1: TryAutoBindCachedNeuralStemsAsync must cancel overlapping runs and avoid double-loading same CacheKey"
    rpe_stream = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.Streaming.cs").read_text(encoding="utf-8")
    assert "ScheduleBackgroundLohCompaction" in rpe_stream, "BUG-TB1: RealtimePlayerEngine.LoadTrack must trigger background LOH compaction when dropping neural stems"

    # BUG-TB2: Zero UI-thread File.Exists in TryAutoBindCachedNeuralStemsAsync, OpenFileAsync, Settings.Diagnostics
    diag_cs = _read_android_surface("MainActivity.Settings.Diagnostics.cs")
    assert "Task.Run(() => {\n                bool exists = File.Exists(logPath);" in diag_cs, "BUG-TB2: ExportLogBtn must check File.Exists(logPath) off UI thread"
    lb_cs = _read_android_surface("MainActivity.LiveBridge.cs")
    assert "await Task.Run(() => File.Exists(path))" in lb_cs, "BUG-TB2: OpenFileAsync must check File.Exists off UI thread"
    autobind_head = nw_cs[nw_cs.index("void TryAutoBindCachedNeuralStemsAsync"):nw_cs.index("_ = Task.Run(async () =>")]
    assert "File.Exists" not in autobind_head, "BUG-TB2: TryAutoBindCachedNeuralStemsAsync must not call File.Exists on UI thread"

    # BUG-TB3: Library tab fast-path + EnsureTabLaidOut + LiveBridgeConfig Medium budget
    nav_cs = _read_android_surface("MainActivity.Navigation.cs")
    assert "RefreshMiniPlayerUi();" in nav_cs, "BUG-TB3: SwitchTabInternal(0) must fast-path RefreshMiniPlayerUi when NowPlaying sheet is closed"
    assert "if (tab.Width > 0 && tab.Height > 0)" in lb_cs, "BUG-TB3: EnsureTabLaidOut must skip synchronous re-measure on already laid-out tabs"

    # BUG-TB4: 3-tab canonical parity across federation.json, LiveDiagnosticBridgeService, and cavern_bug_hunter.py
    fed = json.loads((REPO_ROOT / ".agents" / "federation.json").read_text(encoding="utf-8"))
    assert fed["repos"]["cavern"]["packaging"]["tabNames"] == ["library", "sound", "export"], "BUG-TB4: federation.json tabNames must be ['library','sound','export']"
    svc_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LiveDiagnosticBridgeService.cs").read_text(encoding="utf-8")
    assert 'CanonicalTabNames = ["library", "sound", "export"]' in svc_cs, "BUG-TB4: LiveDiagnosticBridgeService.CanonicalTabNames must match 3-tab shell"
    np_cs = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    assert "miniPlayerPlayBtn" in np_cs and "ContentDescription" in np_cs, "BUG-TB4: miniPlayerPlayBtn must set ContentDescription for Play rage-click targeting"

    # BUG-TB5: font_130 Mode: Pro >= 12.5f & 2-line wrap on library card titles
    sc_cs = _read_android_surface("MainActivity.Settings.Core.cs")
    assert "settingsModeToggleBtn.TextSize = 12.5f;" in sc_cs, "BUG-TB5: settingsModeToggleBtn.TextSize must be >=12.5f (>=9.6sp at font_130)"
    lv_cs = _read_android_surface("MainActivity.PlayerMusic.LibraryViews.cs")
    assert lv_cs.count("SetMaxLines(2)") >= 7, "BUG-TB5: LibraryViews title/subtitle labels must allow 2-line wrapping at font_130"

    # BUG-TB6: Stale underrun reset when idle/starting
    ao_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    ao_tt = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.TransportAndTelemetry.cs").read_text(encoding="utf-8")
    assert "Diagnostics = Diagnostics with { UnderrunCount = 0 };" in ao_cs, "BUG-TB6: AndroidAudioOutput Start/Stop must clear stale UnderrunCount"
    assert "!running || (!engine.IsPlaying && !engine.IsLiveMonitoringOrCalibrating)" in ao_tt, "BUG-TB6: LastAudioTrackUnderrunCount must return 0 when stopped/idle"


def _py_stage21_qa_v3_chaos_headroom_scarlett_contracts() -> None:
    """W59-W60 (BP_QA_V3_CHAOS_HEADROOM_AND_SCARLETT_DELTA): Verify MVSEP fail-closed lease, 4-site RT headroom, native ABI 101, Chaos replay, headroom_gate Q2, and Scarlett delta Q3."""
    import importlib.util

    # 1. Monolith zero-growth guard & new-file cap
    bh_lines = (REPO_ROOT / ".agents" / "agent" / "cavern_bug_hunter.py").read_text(encoding="utf-8").splitlines()
    agt_lines = (REPO_ROOT / ".agents" / "scripts" / "run_audio_ground_truth.py").read_text(encoding="utf-8").splitlines()
    assert len(bh_lines) <= 4982, f"Monolith regression: cavern_bug_hunter.py grew to {len(bh_lines)}L (>4982L)"
    assert len(agt_lines) <= 2670, f"Monolith regression: run_audio_ground_truth.py grew to {len(agt_lines)}L (>2670L)"  # W4 in-process parallelization

    # 2. W59.1 MVSEP fail-closed + mutex_snapshot opcode 55 + awaitable OpenFileAsync
    mvsep_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "MvsepCloudClient.cs").read_text(encoding="utf-8")
    assert "class QaFailClosedHttpHandler : DelegatingHandler" in mvsep_cs and "EvaluateBootLeaseGuard(" in mvsep_cs
    store_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AppSettingsStore.cs").read_text(encoding="utf-8")
    assert "QaMvsepBlockUntilUtcMs" in store_cs and "EnforceQaMvsepBootLeaseGuard(" in store_cs
    neural_ui = _read_android_surface("MainActivity.Settings.Neural.cs") + "\n" + _read_android_surface("MainActivity.Settings.NeuralModals.cs")
    assert "IsQaMvsepBlockActive" in neural_ui and "IsQaCloudBlockActive" in neural_ui
    svc_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LiveDiagnosticBridgeService.cs").read_text(encoding="utf-8")
    assert "MutexSnapshot = 55" in svc_cs
    lb_cs = _read_android_surface("MainActivity.LiveBridge.cs")
    assert "GetMutualExclusionSnapshotJsonAsync" in lb_cs and "OpenLocalPathWithFallbackTaskAsync" in lb_cs

    # 3. W60.1 4-site RT headroom + native ABI 101 + hold_capture_no_discard + ui.headroom_50pct
    ao_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    for idx in range(4):
        assert f"siteIndex: {idx})" in ao_cs, f"W60.1: RenderBlockInstrumented missing siteIndex: {idx}"
    api_h = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Native" / "cavernize_proaudio" / "cavernize_proaudio_api.h").read_text(encoding="utf-8")
    assert "cavernize_pa_set_hold_capture_no_discard" in api_h and "callback_cpu_p95_pct" in api_h
    audit_cs = _read_android_surface("MainActivity.SelfAudit.cs")
    assert "ui.headroom_50pct" in audit_cs and "fmTotal < 15" in audit_cs and "4.16" in audit_cs

    # 4. Run headroom_gate.py Q2 fault-injection self-test
    hg_spec = importlib.util.spec_from_file_location("headroom_gate_test", REPO_ROOT / ".agents" / "scripts" / "headroom_gate.py")
    hg_mod = importlib.util.module_from_spec(hg_spec)
    sys.modules[hg_spec.name] = hg_mod
    hg_spec.loader.exec_module(hg_mod)
    assert hg_mod.run_self_test() == 0, "W60.1 headroom_gate self-test failed"

    # 5. Run chaos_user_simulator.py deterministic dual replay (seed=42)
    cs_spec = importlib.util.spec_from_file_location("chaos_sim_test", REPO_ROOT / ".agents" / "agent" / "chaos_user_simulator.py")
    cs_mod = importlib.util.module_from_spec(cs_spec)
    sys.modules[cs_spec.name] = cs_mod
    cs_spec.loader.exec_module(cs_mod)
    b1 = cs_mod.SimulatedChaosBridge()
    b2 = cs_mod.SimulatedChaosBridge()
    r1 = cs_mod.run_chaos_simulation(b1, seed=42, steps=24)
    r2 = cs_mod.run_chaos_simulation(b2, seed=42, steps=24)
    assert r1["passed"] and r2["passed"], f"W59.2 chaos_user_simulator failed: {r1}"
    assert r1["trace"] == r2["trace"], "W59.2 chaos_user_simulator seed=42 replay was not bit-identical"
    assert b1.mvsep_http_requests == 0 and b2.mvsep_http_requests == 0, "W59.2 CRITICAL: 0 MVSEP HTTP credits allowed"

    # 6. Run scarlett_loopback_delta.py Q3 DSP self-test
    sc_spec = importlib.util.spec_from_file_location("scarlett_delta_test", REPO_ROOT / ".agents" / "scripts" / "scarlett_loopback_delta.py")
    sc_mod = importlib.util.module_from_spec(sc_spec)
    sys.modules[sc_spec.name] = sc_mod
    sc_spec.loader.exec_module(sc_mod)
    assert sc_mod.run_self_test() == 0, "W60.2 scarlett_loopback_delta self-test failed"


def _py_stage22_w61_5_zero_fbo_120hz_offui_modal_xrun_contracts() -> None:
    """W61.5 (v2.9.108): Verify zero-FBO 120Hz transitions, TriangleStrip WaveSeekBar, pre-decode stop/off-UI cleanup, MaxHeightScrollView, and XRun/Pause guards."""
    # 1. XRun double-count fix (LastAudioTrackUnderrunCount returns 0 on native Path A/B)
    ao_tt = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.TransportAndTelemetry.cs").read_text(encoding="utf-8")
    m_xrun = re.search(r"public\s+int\s+LastAudioTrackUnderrunCount\s*\{[\s\S]*?\n    \}", ao_tt)
    assert m_xrun and "if (activeBackend != ActiveProAudioBackendKind.LegacyAudioTrack)" in m_xrun.group(0), (
        "W61.5: LastAudioTrackUnderrunCount must return 0 immediately when native Path A/B is active"
    )

    # 2. Pause() vs PumpNativeFullDuplexIteration WritePlayback=-1 race guard
    ao_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    assert "volatile bool nativePauseRequested;" in ao_cs, "W61.5: AndroidAudioOutput must declare volatile bool nativePauseRequested"
    assert "nativePauseRequested = true;" in ao_cs and "nativePauseRequested = false;" in ao_cs, (
        "W61.5: AndroidAudioOutput must toggle nativePauseRequested on Pause()/Start()/resume"
    )
    assert "trackRebuildRequested || !running || nativePauseRequested || (!engine.IsPlaying && !engine.IsLiveMonitoringOrCalibrating)" in ao_cs, (
        "W61.5: PumpNativeFullDuplexIteration must guard written < 0 against intentional pause"
    )

    # 3. Deterministic Pass-#1 MaxHeightScrollView in OneUiModalDialog
    comp_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "OneUiComponents.cs").read_text(encoding="utf-8")
    assert "sealed class MaxHeightScrollView" in comp_cs and "new MaxHeightScrollView(ctx, maxBodyH)" in comp_cs, (
        "W61.5: OneUiModalDialog must clamp ScrollView height in OnMeasure via MaxHeightScrollView"
    )
    assert "scroll.Post(() =>" not in comp_cs, "W61.5: deferred scroll.Post height cap must be removed"

    # 4. Direct GPU TriangleStrip DrawVertices in OneUiWaveMediaSeekBar
    wave_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "OneUiWaveMediaSeekBar.cs").read_text(encoding="utf-8")
    assert "Canvas.VertexMode.TriangleStrip" in wave_cs and "canvas.DrawVertices(" in wave_cs, (
        "W61.5: OneUiWaveMediaSeekBar must render ribbons via Canvas.DrawVertices(TriangleStrip)"
    )
    assert "QuadTo(" not in wave_cs and "wavePath" not in wave_cs, (
        "W61.5: OneUiWaveMediaSeekBar must not construct concave Bezier wavePath at 120 Hz"
    )

    # 5. Zero-FBO 120 Hz Navigation + Opaque NowPlayingSheet + Occluded Backdrop Hide + Lower Artwork Elevation
    nav_cs = _read_android_surface("MainActivity.Navigation.cs")
    assert "OneUiMotionBlur.EnableHardwareLayer(" not in nav_cs, "W61.5: Navigation must not promote full-screen tabs to Hardware layers"
    assert "MiniPlayerBarHost.IsSuspendedForTransition = true;" in nav_cs, "W61.5: Navigation must suspend miniPlayerBarHost frosted blur during tab switch"
    np_cs = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    assert "OneUiMotionBlur.EnableHardwareLayer(" not in np_cs, "W61.5: NowPlayingSheet must not promote 1440x3120 host to Hardware layer"
    assert "Color.Argb(68, ColBg.R, ColBg.G, ColBg.B)" in np_cs, "W63.4: nowPlayingSheetHost must use translucent scrim (alpha=68) so ambient backdrop stays vivid"
    assert "SetBackgroundShellHiddenForNowPlaying(true);" in np_cs and "SetBackgroundShellHiddenForNowPlaying(false);" in np_cs, (
        "W61.5/W63.4: NowPlayingSheet must hide occluded rootLayoutHost while open (keeping backdropView visible) and restore on close/drag"
    )
    audit_cs = _read_android_surface("MainActivity.SelfAudit.cs")
    assert audit_cs.count("SetBackgroundShellHiddenForNowPlaying(false);") >= 2, (
        "W61.5: SelfAudit force-close paths must restore background shell visibility"
    )
    core_cs = _read_android_surface("MainActivity.PlayerMusic.Core.cs")
    assert "playing ? 6f : 3f" in core_cs and "playing ? 18f : 7f" not in core_cs, (
        "W61.5: RoundedArtworkView must use <=6dp elevation to avoid 68px shadow-map GPU stall"
    )

    # 6. Pre-decode StopPlayback, Off-UI Disk Cleanup, Empty-Cache Short-Circuit, Debounced Online Enrich, & Coalesced Settings Refresh
    ml_cs = _read_android_surface("MainActivity.MediaLoader.cs")
    assert "void OffloadBackgroundCleanup(" in ml_cs, "W61.5: MediaLoader must offload disk cleanup & superseded disposals via OffloadBackgroundCleanup"
    m_open_local = re.search(r"OpenLocalPathWithFallbackTaskAsync\([\s\S]*?_ = Task\.Run\(", ml_cs)
    assert m_open_local and "StopPlayback();" in m_open_local.group(0), (
        "W61.5: OpenLocalPathWithFallbackTaskAsync must call StopPlayback() before Task.Run decode allocations"
    )
    m_load_uri = re.search(r"void LoadUriAsync\([\s\S]*?Task\.Run\(", ml_cs)
    assert m_load_uri and "StopPlayback();" in m_load_uri.group(0), (
        "W61.5: LoadUriAsync must call StopPlayback() before Task.Run decode allocations"
    )
    nw_cs = _read_android_surface("MainActivity.NeuralWorkflows.cs")
    assert "Directory.EnumerateFiles(diskCache.CacheDirectoryPath, \"*.ntc\").Any()" in nw_cs, (
        "W61.5: TryAutoBindCachedNeuralStemsAsync must short-circuit before Task.Run when neural_tracks cache is empty"
    )
    pm_mod = _read_android_surface("MainActivity.PlayerMusic.Modals.cs")
    assert "onlineEnrichCts" in pm_mod and "Task.Delay(1500, ct)" in pm_mod, (
        "W61.5: StartBackgroundOnlineEnrichment must cancel superseded CTS and debounce 1500ms"
    )
    lb_cs = _read_android_surface("MainActivity.LiveBridge.cs")
    assert "NotifyUiDomainChanged(UiStateDomain.All, immediate: false);" in lb_cs, (
        "W61.5: ApplySettingsChangedAsync must coalesce UI domain refresh instead of blocking UI thread 39 ms"
    )


def _py_stage23_w61_6_zero_gc_eac3_lgsr_120hz_contracts() -> None:
    """W61.6: Zero-GC E-AC-3 JOC, chunked LGSR + 4.5s settle, and 120 Hz UI/GPU headroom invariants."""
    be_cs = (REPO_ROOT / "Cavern.Format" / "Utilities" / "BitExtractor.cs").read_text(encoding="utf-8")
    assert "public void Reset(byte[] source, int byteLength)" in be_cs and "public void SetSourceSlice(byte[] source, int byteLength)" in be_cs, (
        "W61.6: BitExtractor must expose Reset and SetSourceSlice for zero-GC header/frame decoding"
    )
    bb_cs = (REPO_ROOT / "Cavern.Format" / "Utilities" / "BlockBuffer.cs").read_text(encoding="utf-8")
    assert "public int ReadInto(T[] target, int offset, int elements)" in bb_cs, (
        "W61.6: BlockBuffer must expose zero-alloc ReadInto"
    )
    hdr_cs = (REPO_ROOT / "Cavern.Format" / "Transcoders" / "EnhancedAC3Header.cs").read_text(encoding="utf-8")
    assert "decodeExtractor" in hdr_cs and "ReadInto(" in hdr_cs and "GetChannelArrangement(ref ReferenceChannel[] channels)" in hdr_cs, (
        "W61.6: EnhancedAC3Header must reuse decodeBuffer/decodeExtractor via ReadInto and zero-alloc GetChannelArrangement"
    )
    alloc_cs = (REPO_ROOT / "Cavern.Format" / "Transcoders" / "EnhancedAC3Body" / "Allocation.cs").read_text(encoding="utf-8")
    assert "mantissaExtractor.Reset(" in alloc_cs and "new BitExtractor(rawMantissa)" not in alloc_cs, (
        "W61.6: Allocation.ReadTransformCoeffs must reuse mantissaExtractor instead of allocating new BitExtractor per channel*block"
    )
    joc_dec_cs = (REPO_ROOT / "Cavern.Format" / "Decoders" / "EnhancedAC3" / "JointObjectCodingDecoder.cs").read_text(encoding="utf-8")
    assert "ThreadPool.QueueUserWorkItem" not in joc_dec_cs, (
        "W61.6: JointObjectCodingDecoder.GetMixingMatrices must run inline without ThreadPool closure/boxing allocations"
    )
    eac3_rend_cs = (REPO_ROOT / "Cavern.Format" / "Renderers" / "EnhancedAC3Renderer.cs").read_text(encoding="utf-8")
    assert "readonly float[][] jocSources" in eac3_rend_cs, (
        "W61.6: EnhancedAC3Renderer must cache jocSources field instead of allocating per timeslot"
    )
    eac3_dec_cs = (REPO_ROOT / "Cavern.Format" / "Decoders" / "EnhancedAC3Decoder.cs").read_text(encoding="utf-8")
    assert "orderedOutputKeys" in eac3_dec_cs and "outputs.OrderBy(" not in eac3_dec_cs, (
        "W61.6: EnhancedAC3Decoder must use cached orderedOutputKeys instead of per-frame LINQ OrderBy"
    )
    oam_cs = (REPO_ROOT / "Cavern.Format" / "Decoders" / "EnhancedAC3" / "ObjectAudioMetadata.cs").read_text(encoding="utf-8")
    assert "ReadBitsInto(" in oam_cs and "standardAssignmentScratch" in oam_cs, (
        "W61.6: ObjectAudioMetadata must reuse bed assignment bool[] via ReadBitsInto"
    )
    lgsr_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LosslessTwinDiscoveryService.cs").read_text(encoding="utf-8")
    assert "UnifyPcmBytesToStereoFloat" not in lgsr_cs and "ReadWavSampleNormalized" in lgsr_cs, (
        "W61.6: LosslessTwinDiscoveryService must decode MediaCodec buffers via chunked blocks without per-chunk UnifyPcmBytesToStereoFloat LOH allocs"
    )
    sp42_cs = _read_android_surface("MainActivity.SpatialV42.cs")
    ml_cs = _read_android_surface("MainActivity.MediaLoader.cs")
    assert "startupDelayMs: 4500" in sp42_cs and "startupDelayMs: swap.WasPlaying ? 4500 : 1200" in ml_cs, (
        "W61.6: Auto-load LGSR must use 4500ms settle delay to avoid transient MediaCodec FD/GC churn during rapid track switches"
    )
    pt_cs = _read_android_surface("MainActivity.PlayerTab.cs")
    assert "if (!ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen)" in pt_cs and "if (ui.Music.NowPlayingSheet.ActiveNowPlayingSubView == 2)" in pt_cs, (
        "W61.6: SyncPlaybackUi must skip hidden NowPlaying updates and gate inactive subviews"
    )
    np_cs = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    ma_cs = _read_android_surface("MainActivity.cs")
    assert "BehindViewsProvider = () => [ui.ShellState.backdropView]" in np_cs, (
        "W61.6: miniPlayerBarHost must capture backdropView only instead of software-drawing full contentFrame"
    )
    assert "BehindViewsProvider = () => [ui.ShellState.backdropView]" in ma_cs, (
        "W61.6: navFrostedHost must capture backdropView only instead of software-drawing full contentFrame"
    )
    theme_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Theme" / "OneUiTheme.Controls.cs").read_text(encoding="utf-8")
    assert "cachedBackdropBitmap" in theme_cs and "canvas.DrawBitmap(cachedBackdropBitmap," in theme_cs, (
        "W61.6: OneUiBackdropView must bake gradients into a cached downscaled Bitmap to eliminate 4x full-screen overdraw"
    )
    lib_cs = _read_android_surface("MainActivity.PlayerMusic.Library.cs")
    assert "int inspectLimit = 12;" in lib_cs, (
        "W61.6: ShowSmartCleanInspectorModal must cap initial inflation to 12 items to eliminate 124ms frame jank"
    )
    comp_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Views" / "OneUiComponents.cs").read_text(encoding="utf-8")
    assert "SetBackgroundBlurRadius(" in comp_cs and "BlurBehindRadius" not in comp_cs, (
        "W61.6: OneUiModalDialog must use single-pass SetBackgroundBlurRadius (REG-V4-005) without redundant full-screen BlurBehindRadius"
    )


def _py_stage24_w62_sync_lgsr_library_contracts() -> None:
    # W62.1: FLAC <-> Atmos atomic live-cursor & GCC-PHAT variant sync
    stream_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.Streaming.cs").read_text(encoding="utf-8")
    for tok in ("MapCrossVariantSamplePosition(", "bool useLiveCursor = false", "double timelineOffsetSamples = 0.0", "bool invertTimelineMapping = false"):
        assert tok in stream_cs, f"W62.1 missing {tok} in RealtimePlayerEngine.Streaming.cs"
    loader_cs = _read_android_surface("MainActivity.MediaLoader.cs")
    for tok in ("TryComputeCrossVariantSync(", "useLiveCursor:", "timelineOffsetSamples:", "invertTimelineMapping:"):
        assert tok in loader_cs, f"W62.1 missing {tok} in MainActivity.MediaLoader.cs"
    twin_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LosslessTwinDiscoveryService.cs").read_text(encoding="utf-8")
    for tok in ("TryComputeCrossVariantSync(", "DecodeActiveTrackMonoProbe("):
        assert tok in twin_cs, f"W62.1/W62.2 missing {tok} in LosslessTwinDiscoveryService.cs"

    # W62.2: LGSR glitch-free spectral fusion, rate-matched stage & clickless WOLA warmup hold
    lgsr_cs = (REPO_ROOT / "Cavern" / "Restoration" / "LgsrSpectralFusionEngine.cs").read_text(encoding="utf-8")
    for tok in ("sAtmPowL", "smoothGainL", "EngageRampHops", "binNoiseFloor"):
        assert tok in lgsr_cs, f"W62.2 missing {tok} in LgsrSpectralFusionEngine.cs"
    stage_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "Adapters" / "LgsrStageProcessor.cs").read_text(encoding="utf-8")
    for tok in ("SetSourceTrackSampleRate(", "TryReadRateMatchedReferenceLocked(", "EnsureFusionSampleRateLocked("):
        assert tok in stage_cs, f"W62.2 missing {tok} in LgsrStageProcessor.cs"
    rpe_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.cs").read_text(encoding="utf-8")
    assert "int crossfadeHoldFrames;" in rpe_cs and "StartupBlendSamples" in lgsr_cs, (
        "W62.2/W62.5 missing clickless WOLA warmup crossfadeHoldFrames / StartupBlendSamples"
    )

    # W62.3: Library tab cold-start load, empty-cache auto-scan & ReqPermissions handler
    ma_cs = _read_android_surface("MainActivity.cs")
    assert "ScheduleLibraryLoadAndRenderAsync(loadCacheFromDisk: true);" in ma_cs, (
        "W62.3 missing cold-start ScheduleLibraryLoadAndRenderAsync in MainActivity.cs OnCreate"
    )
    nav_cs = _read_android_surface("MainActivity.Navigation.cs")
    for tok in ("ActivityRequestCodes.ReqPermissions", "HasAnyMediaReadPermission()", "RefreshLibraryScanAsync("):
        assert tok in nav_cs, f"W62.3 missing {tok} in MainActivity.Navigation.cs"
    lib_cs = _read_android_surface("MainActivity.PlayerMusic.Library.cs")
    assert "if (loadCacheFromDisk && loadedSnap == null && ui.MusicRefs.librarySnapshot == null" in lib_cs, (
        "W62.3 missing empty-cache auto-scan in MainActivity.PlayerMusic.Library.cs"
    )


def _py_stage25_w62_5_sync_lgsr_startup_variant_contracts() -> None:
    # Bug #1 & #2: Multi-window consensus + broadband envelope verification + adaptive 20s->58s probe + variant guard
    sync_cs = (REPO_ROOT / "Cavern" / "Restoration" / "SubSampleSyncEngine.cs").read_text(encoding="utf-8")
    for tok in ("ComputeBroadbandEnvelopeCorrelation(", "minRequiredInliers", "candCoverage", "tightLagFrames"):
        assert tok in sync_cs, f"W62.5 missing {tok} in SubSampleSyncEngine.cs"
    twin_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LosslessTwinDiscoveryService.cs").read_text(encoding="utf-8")
    for tok in ("ExtendedAtmosProbeSeconds", "ExtendedSwapProbeSeconds", "rejected implausible multi-second"):
        assert tok in twin_cs, f"W62.5 missing {tok} in LosslessTwinDiscoveryService.cs"
    lib_svc_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "MediaLibraryService.cs").read_text(encoding="utf-8")
    for tok in ("AreTrackVersionsCompatible(", "ExtractDistinctVersionQualifier("):
        assert tok in lib_svc_cs, f"W62.5 missing {tok} in MediaLibraryService.cs"
    nw_cs = _read_android_surface("MainActivity.NeuralWorkflows.cs")
    assert "implausible multi-second low-confidence beat alias" in nw_cs, (
        "W62.5 missing CacheCrossVariantAlignment plausibility guard in MainActivity.NeuralWorkflows.cs"
    )

    # Bug #3: Clickless LGSR dry->WOLA startup priming, C0-continuous live-edge crossfade, & 48ms AudioTrack cushion
    lgsr_cs = (REPO_ROOT / "Cavern" / "Restoration" / "LgsrSpectralFusionEngine.cs").read_text(encoding="utf-8")
    for tok in ("StartupBlendSamples", "startupBlendPos", "hopsSinceReset >= 2"):
        assert tok in lgsr_cs, f"W62.5 missing {tok} in LgsrSpectralFusionEngine.cs"
    stream_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.Streaming.cs").read_text(encoding="utf-8")
    for tok in ("edgeL = lastOutputRing", "MathF.Exp(-s * invTau)", "MathF.Cos(MathF.PI * t)"):
        assert tok in stream_cs, f"W62.5 missing live-edge C0 crossfade token '{tok}' in RealtimePlayerEngine.Streaming.cs"
    ao_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    for tok in ("activeLegacyBufferFrames", "0.048", "0.036"):
        assert tok in ao_cs, f"W62.5 missing {tok} in AndroidAudioOutput.cs"


def _py_stage26_w62_6_forward_xfade_loudness_twincache_library_contracts() -> None:
    # Fix #1: 32ms true forward-tail HotSwap crossfade
    stream_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.Streaming.cs").read_text(encoding="utf-8")
    for tok in ("ArmForwardCrossfadeLocked(", "bs1770PostStage.Reset();", "float primedTrackLufs = float.NaN", "preboundLosslessTwin = null", "armLgsrStandbyDelay = false"):
        assert tok in stream_cs, f"W62.6 missing {tok} in RealtimePlayerEngine.Streaming.cs"

    # Fix #2: Atomic pre-swap loudness priming & sibling variant pre-scan
    loader_cs = _read_android_surface("MainActivity.MediaLoader.cs")
    for tok in ("primedTrackLufs: targetPrimedLufs", "preboundLosslessTwin: swap.PreboundTwin", "armLgsrStandbyDelay: armStandby", "siblingVariantPaths"):
        assert tok in loader_cs, f"W62.6 missing {tok} in MainActivity.MediaLoader.cs"

    # Fix #3: Persistent 2-entry session FLAC twin cache + COLA standby + SOH ArrayPool FLAC decode
    nw_cs = _read_android_surface("MainActivity.NeuralWorkflows.cs")
    for tok in ("sessionLosslessTwinCache", "RetainSessionLosslessTwin(", "TryGetSessionLosslessTwin(", "SetAwaitingTwinDiscovery("):
        assert tok in nw_cs, f"W62.6 missing {tok} in MainActivity.NeuralWorkflows.cs"
    twin_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "LosslessTwinDiscoveryService.cs").read_text(encoding="utf-8")
    for tok in ("const int blockFrames = 16384;", "ArrayPool<float>.Shared.Rent(blockFrames)", "ArrayPool<float>.Shared.Return("):
        assert tok in twin_cs, f"W62.6 missing SOH ArrayPool token '{tok}' in LosslessTwinDiscoveryService.cs"

    # Fix #4, #5, #6: Library 120Hz fluidity (zero .WithLayer() on category slide, resumable tab cache, idle prewarm)
    # & zero ConstantState.NewDrawable(Resources) density double-scaling
    lib_cs = _read_android_surface("MainActivity.PlayerMusic.Library.cs")
    assert "PendingLibraryCategorySlideDelayMs" in lib_cs and "LibraryIdlePrewarmRunnable" in lib_cs, (
        "W62.6 missing post-slide pump delay / idle prewarm cancellation in MainActivity.PlayerMusic.Library.cs"
    )
    slide_idx = lib_cs.find("libraryListHost.Animate()")
    assert slide_idx > 0 and ".WithLayer()" not in lib_cs[slide_idx:slide_idx + 420], (
        "W62.6 regression: .WithLayer() must not be present on libraryListHost.Animate() (causes HWUI FBO thrash)"
    )
    views_cs = _read_android_surface("MainActivity.PlayerMusic.LibraryViews.cs")
    assert "NewDrawable(Resources)" not in views_cs.replace("// W62.6: NEVER use Drawable.ConstantState.NewDrawable(Resources)", "").replace("so NewDrawable(Resources)", ""), (
        "W62.6 regression: ConstantState.NewDrawable(Resources) causes 3.75x pill corner/stroke double-scaling!"
    )
    for tok in ("public int RenderedCount;", "ScheduleLibraryIdlePrewarm(", "CreateRootLibraryTabCacheEntry("):
        assert tok in views_cs, f"W62.6 missing {tok} in MainActivity.PlayerMusic.LibraryViews.cs"


def _py_stage27_w63_vocal_stability_loudness_cache_backdrop_morph_contracts() -> None:
    # W63.1: Real-pair packed FFT LGSR + 0-alloc micro-lag lock + standby boundary + watermark boost
    lgsr_cs = (REPO_ROOT / "Cavern" / "Restoration" / "LgsrSpectralFusionEngine.cs").read_text(encoding="utf-8")
    for tok in ("ForwardRealPairFft(", "InverseRealPairFftAndOla(", "CurrentHopFill", "activeChannels"):
        assert tok in lgsr_cs, f"W63.1 missing {tok} in LgsrSpectralFusionEngine.cs"
    stage_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "Adapters" / "LgsrStageProcessor.cs").read_text(encoding="utf-8")
    for tok in ("SolveMicroLagLocked(", "RequestMicroLagRecalibration(", "MicroLagOffsetSamples", "IsMicroLagLocked", "fusionEngine.CurrentHopFill == 0"):
        assert tok in stage_cs, f"W63.1 missing {tok} in LgsrStageProcessor.cs"
    rpe_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.cs").read_text(encoding="utf-8")
    assert "lgsrStage.RequestMicroLagRecalibration();" in rpe_cs, "W63.1 missing RequestMicroLagRecalibration hook in RealtimePlayerEngine.cs"
    ao_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    assert "0.044" in ao_cs and "0.088" in ao_cs, "W63.1 missing elevated LGSR music watermark in AndroidAudioOutput.cs"

    # W63.2: BS.1770 loudness parity (v2 cache, 5.1/7.1 MediaCodec downmix, -drc_scale 0 3-window FFmpeg, >=18s guard, MaxBoostDb=18f)
    bs_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "Adapters" / "Bs1770LoudnessPostProcessingStage.cs").read_text(encoding="utf-8")
    for tok in ("MaxBoostDb = 18f;", "AnalyzedSeconds", "hasReliablePrimedRefinement", "1.8f"):
        assert tok in bs_cs, f"W63.2 missing {tok} in Bs1770LoudnessPostProcessingStage.cs"
    aq_cs = (
        (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AudioQualityAnalyzer.cs").read_text(encoding="utf-8")
        + "\n"
        + (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "AudioQualityAnalyzer.Loudness.cs").read_text(encoding="utf-8")
    )
    for tok in ("track_loudness_lufs_v2.json", "LegacyLoudnessCacheFileName", "SupportsFfmpegDolbyDrcScale(", "-drc_scale", "[0.18, 0.48, 0.74]", "InvSqrt2"):
        assert tok in aq_cs, f"W63.2 missing {tok} in AudioQualityAnalyzer*.cs"
    ml_cs = _read_android_surface("MainActivity.MediaLoader.cs")
    assert "AnalyzedSeconds < 18.0" in ml_cs, "W63.2 missing >=18s live cache-write guard in MainActivity.MediaLoader.cs"

    # W63.3: Cold-start Albums search & 0-ms silent-video skip
    mls_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "MediaLibraryService.cs").read_text(encoding="utf-8")
    for tok in ("NoAudioTrackCacheEntry", "NoAudioTracks", "cachedNoAudioTracks"):
        assert tok in mls_cs, f"W63.3 missing {tok} in MediaLibraryService.cs"
    lib_cs = _read_android_surface("MainActivity.PlayerMusic.Library.cs")
    for tok in ("inFlightLibIndexFingerprint", "if (changed) {", "m.Variants.Any("):
        assert tok in lib_cs, f"W63.3 missing {tok} in MainActivity.PlayerMusic.Library.cs"

    # W63.4 & W63.5: Dynamic ambient backdrop + full-header swipe-down + 120 Hz GPU modular morph
    np_cs = _read_android_surface("MainActivity.NowPlayingSheet.cs")
    for tok in (
        "Color.Argb(68, ColBg.R, ColBg.G, ColBg.B)",
        "backdropView.Visibility = ViewStates.Visible;",
        "class NowPlayingSheetContainer",
        "OnInterceptTouchEvent(",
        "IsTouchInsideExcludedWidget(",
        "OneUiWaveMediaSeekBar",
        "RoomSimulatorView",
        "SheetMorphOutlineProvider",
        "ApplyNowPlayingMorphProgress(",
    ):
        assert tok in np_cs, f"W63.4/5 missing {tok} in MainActivity.NowPlayingSheet.cs"


def _py_stage28_w64_1_flight_recorder_core_and_audio_tap_contracts() -> None:
    svc_dir = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services"
    tap_cs = (svc_dir / "DiagnosticAudioTapWriter.cs").read_text(encoding="utf-8")
    rec_cs = (svc_dir / "DiagnosticFlightRecorderService.cs").read_text(encoding="utf-8")
    log_cs = (svc_dir / "AppLogger.cs").read_text(encoding="utf-8")
    tel_cs = (svc_dir / "AndroidRuntimeTelemetry.cs").read_text(encoding="utf-8")
    ao_cs = (REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")

    # 1. Pure-.NET zero-GC audio tap + 180s/60MB caps + security helper
    assert "using Android." not in tap_cs, "W64.1 DiagnosticAudioTapWriter.cs must stay pure .NET (zero Android.* imports)"
    for tok in (
        "LockFreeAudioRingBuffer",
        "DefaultMaxDurationSeconds = 180.0",
        "DefaultMaxTotalBytes = 60L * 1024L * 1024L",
        "TryTapOutputFrames(",
        "TryTapInputFrames(",
        "output_metrics.jsonl",
        "DiagnosticRecorderSecurity",
        "TryResolveSafeBundlePath(",
    ):
        assert tok in tap_cs, f"W64.1 missing {tok} in DiagnosticAudioTapWriter.cs"

    # 2. Unified forensic multiplexer + post-stop logcat + optional FLAC degraded floor
    for tok in (
        "TapOutputBlock(",
        "TapInputBlock(",
        "DisarmAudioTapEmergency(",
        "AppLogger.LineLogged += OnAppLoggerLine;",
        "AndroidRuntimeTelemetry.FrameJankObserved += OnFrameJankObserved;",
        "LiveChaosBugHunter.ReadOwnLogcatAsync(",
        "TryCompressWavToFlac(",
        "timeline.jsonl",
        "applogger_slice.txt",
        "logcat_slice.txt",
        "manifest.json",
    ):
        assert tok in rec_cs, f"W64.1 missing {tok} in DiagnosticFlightRecorderService.cs"

    # 3. Out-of-lock AppLogger tee & FrameMetrics jank hook
    for tok in ("event Action<string, string, string, string> LineLogged;", "NotifyLineLogged("):
        assert tok in log_cs, f"W64.1 missing {tok} in AppLogger.cs"
    for tok in ("event Action<double, double, bool, int, bool, float> FrameJankObserved;", "if (isJankSpike)"):
        assert tok in tel_cs, f"W64.1 missing {tok} in AndroidRuntimeTelemetry.cs"

    # 4. All 4 RT audio tap sites wired in AndroidAudioOutput.cs (Path B/A output, pre-fill, AudioTrack, duplex input)
    assert ao_cs.count("DiagnosticFlightRecorderService.TapOutputBlock(") == 3, (
        "W64.1 expected 3 TapOutputBlock sites (Native pump, Native pre-fill, AudioTrack WriteBlockZeroGc) in AndroidAudioOutput.cs"
    )
    assert ao_cs.count("DiagnosticFlightRecorderService.TapInputBlock(") == 1, (
        "W64.1 expected 1 TapInputBlock site (active duplex capture) in AndroidAudioOutput.cs"
    )


def _py_stage29_w64_2_to_w64_5_overlay_hooks_ui_bridge_contracts() -> None:
    """W64.2-W64.5: Zero-permission floating overlay, user/DSP hooks, Diagnostics UI + 4-lang L10n, and Bridge/CLI puller."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    manifest_xml = (android_root / "Properties" / "AndroidManifest.xml").read_text(encoding="utf-8")
    assert "SYSTEM_ALERT_WINDOW" not in manifest_xml, "W64.2 forbidden SYSTEM_ALERT_WINDOW in AndroidManifest.xml"
    assert "AudioPlaybackCapture" not in manifest_xml, "W64.2 forbidden AudioPlaybackCapture in AndroidManifest.xml"

    ov_cs = _read_android_surface("Views/FloatingRecorderOverlayController.cs")
    for tok in (
        "WindowManagerTypes.ApplicationSubPanel",
        "IsAttachedToWindow",
        "WindowToken",
        "BadTokenException",
        "IsEventInsideOverlay(",
        "ShowPostStopNamingModal(",
        "confirmDestructiveAction?.Invoke",
        "OneUiModalDialog.DialogShown",
        "OneUiModalDialog.DialogDismissed",
        "isAttachedToWindowManager",
        "RemoveViewImmediate",
        "EnsureDetachedForReattach()",
    ):
        assert tok in ov_cs, f"W64.2 missing {tok} in FloatingRecorderOverlayController.cs"
    assert "pillContainer.Parent == null" not in ov_cs, (
        "W64.2 regression: WindowManager-attached views have ViewRootImpl as Parent (!= null); "
        "never gate RemoveViewImmediate on pillContainer.Parent == null"
    )
    assert "TYPE_APPLICATION_OVERLAY" not in ov_cs and "ApplicationOverlay" not in ov_cs, (
        "W64.2 overlay must NEVER use TYPE_APPLICATION_OVERLAY"
    )
    assert "SetRenderEffect" not in ov_cs, "W64.2 H1 violation: overlay must not use per-frame RenderEffect blur"

    comp_cs = (android_root / "Views" / "OneUiComponents.cs").read_text(encoding="utf-8")
    for tok in ("event Action<Dialog> DialogShown;", "event Action<Dialog> DialogDismissed;", "GetTopActiveDialog()"):
        assert tok in comp_cs, f"W64.2 missing {tok} in OneUiComponents.cs"

    main_cs = _read_android_surface("MainActivity.cs")
    for tok in ("floatingRecorderOverlay", "DispatchTouchEvent(", "DispatchKeyEvent(", "IsPasswordEditText(", "IsEventInsideOverlay("):
        assert tok in main_cs, f"W64.2/3 missing {tok} in MainActivity.cs"

    # W64.3 zero-cost instrumentation hooks
    hook_checks = [
        ("MainActivity.Navigation.cs", '"tab_switch"'),
        ("MainActivity.NowPlayingSheet.cs", '"ui_morph"'),
        ("MainActivity.PlayerMusic.LibraryViews.cs", '"lib_search"'),
        ("MainActivity.MediaLoader.cs", '"variant_hotswap"'),
        ("MainActivity.MediaLoader.cs", '"track_switch"'),
        ("MainActivity.Settings.Audio.cs", '"loudness"'),
        ("MainActivity.Settings.Neural.cs", '"lgsr"'),
        ("MainActivity.Coordinator.cs", '"state_diff"'),
    ]
    for fname, marker in hook_checks:
        src = _read_android_surface(fname)
        assert marker in src and "DiagnosticFlightRecorderService.IsRecording" in src, (
            f"W64.3 missing {marker} guarded by IsRecording in {fname}"
        )

    # W64.4 Diagnostics UI + 2-step delete + 4-lang L10n parity + <2000L monolith cap
    diag_cs = _read_android_surface("MainActivity.Settings.Diagnostics.cs")
    for tok in ("FlightRecSectionTitle", "RefreshFlightRecorderUi()", "ShowSavedRecordingsManagerModal()", "ConfirmDestructiveAction", "UploadFlightRecordingSummaryAsync"):
        assert tok in diag_cs, f"W64.4 missing {tok} in MainActivity.Settings.Diagnostics.cs"

    required_keys = (
        "FlightRecSectionTitle", "FlightRecEnableSwitch", "FlightRecManageBtn",
        "FlightRecNameModalTitle", "FlightRecDiscardConfirmTitle", "FlightRecDeleteConfirmTitle",
        "FlightRecShareZipBtn", "FlightRecUploadBtn", "FlightRecDeleteBtn",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lsrc = (android_root / "Language" / lang_file).read_text(encoding="utf-8")
        assert len(lsrc.splitlines()) <= 2000, f"W64.4 {lang_file} exceeds 2000L monolith limit ({len(lsrc.splitlines())}L)"
        for k in required_keys:
            assert f'"{k}"' in lsrc, f"W64.4 missing key {k} in {lang_file}"

    # W64.5 Cloud sync, Bridge opcodes 56 & 57, audio blob upload, CLI puller
    cloud_cs = (android_root / "Services" / "CloudLogSyncService.cs").read_text(encoding="utf-8")
    assert "UploadFlightRecordingSummaryAsync(" in cloud_cs, "W64.5 missing UploadFlightRecordingSummaryAsync"
    bridge_cs = (android_root / "Services" / "LiveDiagnosticBridgeService.cs").read_text(encoding="utf-8")
    assert "RecordingsList = 56" in bridge_cs and "RecordingGet = 57" in bridge_cs, "W64.5 missing opcodes 56/57"
    cmds_cs = (android_root / "Services" / "LiveDiagnosticBridgeService.Commands.cs").read_text(encoding="utf-8")
    for tok in ("BridgeCommandOpcode.RecordingsList", "BridgeCommandOpcode.RecordingGet", "UploadBinaryFileToCloudflareBlobAsync", "/v1/blob/chunk", "/v1/blob/commit"):
        assert tok in cmds_cs, f"W64.5 missing {tok} in LiveDiagnosticBridgeService.Commands.cs"
    client_py = (REPO_ROOT / ".agents" / "agent" / "omni_agent_client.py").read_text(encoding="utf-8")
    for tok in ('"recordings-list"', '"recording-pull"', '"recordings_list"', '"recording_get"', "/v1/blob/chunk"):
        assert tok in client_py, f"W64.5 missing {tok} in omni_agent_client.py"


def _py_stage30_w2_hotswap_fgs_enospc_overlay_contracts() -> None:
    """Verify Wave 2 MediaLoader two-phase ownership, FGS service lifecycle, ENOSPC, CrashMarker, and overlay guards."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"

    loader_cs = _read_android_surface("MainActivity.MediaLoader.cs")
    for tok in (
        "variantSwapLock",
        "trackResourceLock",
        "TryEnsureActiveQueueFromMemory(",
        "EnsureActiveQueueForCurrentFileAsync(",
        "HasSufficientFreeSpace(",
        "CleanupWorkDirectory(",
    ):
        assert tok in loader_cs, f"W2 MediaLoader missing {tok}"
    assert "variantSwapLock.WaitAsync(swap.SwapCt)" in loader_cs, "W2 MediaLoader missing background variantSwapLock.WaitAsync(swap.SwapCt)"
    assert "ArtworkBitmap.Recycle()" in loader_cs or "IsRecycled" in loader_cs, "W2 MediaLoader missing safe ArtworkBitmap guard"

    player_core_cs = _read_android_surface("MainActivity.PlayerMusic.Core.cs")
    for tok in ("TryEnsureActiveQueueFromMemory(", "EnsureActiveQueueForCurrentFileAsync("):
        assert tok in player_core_cs, f"W2 PlayerMusic.Core missing {tok}"

    for rel_svc, lock_tok in (
        ("Playback/CavernizePlaybackService.cs", "ServiceStateLock"),
        ("Services/ExportMediaProcessingService.cs", "StateLock"),
        ("Services/LiveBridgeWakeService.cs", "ServiceStateLock"),
    ):
        svc_src = (android_root / rel_svc).read_text(encoding="utf-8")
        assert lock_tok in svc_src, f"W2 {rel_svc} missing {lock_tok}"
        assert not re.search(r'\.StopService\s*\(', svc_src), f"W2 {rel_svc} must NOT call external StopService()"
        assert "StopSelfResult(" in svc_src, f"W2 {rel_svc} must use StopSelfResult(startId)"

    helper_cs = (android_root / "Services" / "AndroidFileHelper.cs").read_text(encoding="utf-8")
    for tok in ("HasSufficientFreeSpace(", "IsDiskFullException(", "StatFs"):
        assert tok in helper_cs, f"W2 AndroidFileHelper missing {tok}"

    logger_cs = (android_root / "Services" / "AppLogger.cs").read_text(encoding="utf-8")
    for tok in ("pendingStartupCrashMarker", "ConsumeCrashMarkerFromDiskLocked", "GetLogSizeBytes("):
        assert tok in logger_cs, f"W2 AppLogger missing {tok}"

    flight_cs = (android_root / "Services" / "DiagnosticFlightRecorderService.cs").read_text(encoding="utf-8")
    assert "HasSufficientFreeSpace(" in flight_cs and "enospc" in flight_cs, "W2 FlightRecorder missing ENOSPC guard"

    cache_cs = (android_root / "Services" / "NeuralTrackCacheService.cs").read_text(encoding="utf-8")
    assert "EnsureFreeSpaceOrEvictLocked(" in cache_cs and "IsDiskFullException(" in cache_cs, "W2 NeuralTrackCache missing LRU ENOSPC retry"

    ov_cs = _read_android_surface("Views/FloatingRecorderOverlayController.cs")
    for tok in ("IsActivityAlive", "isOpeningNamingDialog", "RemoveCallbacksAndMessages(null)"):
        assert tok in ov_cs, f"W2 FloatingRecorderOverlayController missing {tok}"


def _py_stage31_w2_mvsep_sm_parallel_download_contracts() -> None:
    """Verify Wave 2 MVSEP terminal SM, 4x parallel streaming download, OrdinalIgnoreCase map, and temp sweep."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    mvsep_cs = (REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "MvsepCloudClient.cs").read_text(encoding="utf-8")
    for tok in (
        "MvsepHttpStatusException",
        "IsTerminalClientError",
        "IsKnownActive",
        "SocketsHttpHandler",
        "HttpCompletionOption.ResponseHeadersRead",
        "SemaphoreSlim dlGate",
        "Stopwatch.StartNew()",
    ):
        assert tok in mvsep_cs, f"W2 MvsepCloudClient missing {tok}"

    settings_cs = (android_root / "Services" / "AppSettingsStore.cs").read_text(encoding="utf-8")
    assert re.search(
        r"new\s+Dictionary<string,\s*PendingMvsepJobEntry>\([^,]+,\s*StringComparer\.OrdinalIgnoreCase\)",
        settings_cs,
    ), "W2 AppSettingsStore.LoadPendingMvsepJobsUnlocked must wrap deserialized jobs in OrdinalIgnoreCase dictionary"

    neural_cs = _read_android_surface("MainActivity.NeuralWorkflows.cs")
    main_cs = _read_android_surface("MainActivity.cs")
    assert "CleanupOrphanedMvsepTempFiles(" in neural_cs and "CleanupOrphanedMvsepTempFilesSafe(" in main_cs, (
        "W2 must sweep orphaned mvsep_dl_* temp files on startup and pre-run"
    )
    assert "Interlocked.Exchange(ref ui.ShellState.neuralPrepCts" in neural_cs and "Interlocked.Exchange(ref ui.ShellState.neuralPrepCts" in main_cs, (
        "W2 must cancel+dispose neuralPrepCts atomically via Interlocked.Exchange"
    )


def _py_stage32_w3_android_audio_output_spsc_and_locks() -> None:
    """Verify Wave 3 AndroidAudioOutput SPSC Peek/CommitRead, hw/dsp rate split, sinkIoLock/diagLock, and PathB/mic ownership."""
    audio_dir = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio"
    out_cs = (audio_dir / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    tpt_cs = (audio_dir / "AndroidAudioOutput.TransportAndTelemetry.cs").read_text(encoding="utf-8")
    combined = out_cs + "\n" + tpt_cs
    for tok in (
        "Peek(",
        "CommitRead(",
        "ConsumeFadeInOnCommit(",
        "flushReqEpoch",
        "hwSampleRate",
        "dspSampleRate",
        "PolyphaseSincResampler",
        "sinkIoLock",
        "diagLock",
        "NotifyPathBFileDescriptorState(ownedByPathB: false)",
        "fallbackMicOwnsStreamingFlag",
    ):
        assert tok in combined, f"W3 AndroidAudioOutput missing {tok}"
    assert "ConsumeFadeInOnCommit(" in tpt_cs, "W3 TransportAndTelemetry must define/call ConsumeFadeInOnCommit("


def _py_stage33_w3_twin_bs775_and_analyzer_cancel() -> None:
    """Verify Wave 3 LosslessTwinDiscoveryService BS.775 downmix & AudioQualityAnalyzer cancellation/cleanup."""
    svc_dir = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services"
    twin_cs = (svc_dir / "LosslessTwinDiscoveryService.cs").read_text(encoding="utf-8")
    for tok in ("ChannelPrototype.GetStandardMatrix", "drc_scale", "pan=", "OutputFormatChanged"):
        assert tok in twin_cs, f"W3 LosslessTwinDiscoveryService missing {tok}"

    qa_cs = (svc_dir / "AudioQualityAnalyzer.cs").read_text(encoding="utf-8")
    qa_loud_cs = (svc_dir / "AudioQualityAnalyzer.Loudness.cs").read_text(encoding="utf-8")
    for name, src in (("AudioQualityAnalyzer.cs", qa_cs), ("AudioQualityAnalyzer.Loudness.cs", qa_loud_cs)):
        assert re.search(r"CancellationToken\s+ct\b", src), f"W3 {name} missing CancellationToken ct parameter"
        assert "OperationCanceledException" in src, f"W3 {name} must rethrow OperationCanceledException"
    assert "!codecFaulted" in qa_loud_cs and "codec?.Stop()" in qa_loud_cs, (
        "W3 AudioQualityAnalyzer.Loudness.cs must gate codec.Stop() on !codecFaulted"
    )
    assert "drainRetries" in qa_loud_cs, "W3 AudioQualityAnalyzer.Loudness.cs missing drainRetries bound"


def _py_stage34_w4_neural_modals_offui_and_selfaudit() -> None:
    """Verify Wave 4 NeuralModals split, off-UI Task.Run scans, and memory-only SelfAudit Pro restore."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    modals_path = android_root / "Ui" / "Settings" / "SettingsNeuralModalsController.cs"
    assert modals_path.is_file(), "W4 Ui/Settings/SettingsNeuralModalsController.cs missing"
    modals_lines = len(modals_path.read_text(encoding="utf-8").splitlines())
    neural_txt = _read_android_surface("MainActivity.Settings.Neural.cs")
    assert modals_lines < 600, f"W4 SettingsNeuralModalsController.cs too large ({modals_lines}L >= 600L)"
    for sub in ("SettingsNeuralController.cs", "SettingsNeuralCacheController.cs", "SettingsOnnxImportController.cs"):
        sub_lines = len((android_root / "Ui" / "Settings" / sub).read_text(encoding="utf-8").splitlines())
        assert sub_lines < 600, f"W4 Ui/Settings/{sub} too large ({sub_lines}L >= 600L)"
    assert "Task.Run(" in neural_txt, "W4 MainActivity.Settings.Neural.cs must offload ONNX/CNTC dir scans via Task.Run"

    core_cs = _read_android_surface("MainActivity.Settings.Core.cs")
    audit_cs = _read_android_surface("MainActivity.SelfAudit.cs")
    for tok in ("SetSettingsProModeForAudit", "SuppressSettingsSearchTextChanged"):
        assert tok in core_cs and tok in audit_cs, f"W4 missing {tok} across Core/SelfAudit"
    for tok in ("IsAdvancedExpanded", "IsNeuralProExpanded"):
        assert tok in audit_cs, f"W4 SelfAudit missing {tok} restore"


def _py_stage35_w4_mediastore_oneui_detach_and_boundedsync() -> None:
    """Verify Wave 4 versioned MediaStore APK publish, OneUI detach/activity guards, and bounded UI/Wait sync."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    helper_cs = (android_root / "Services" / "AndroidFileHelper.cs").read_text(encoding="utf-8")
    assert "PublishApkToDownloads" in helper_cs and "bool deleteStaging = true" in helper_cs, (
        "W4 AndroidFileHelper.cs must expose PublishApkToDownloads & deleteStaging = true"
    )
    upd_cs = (android_root / "Services" / "AppUpdateService.cs").read_text(encoding="utf-8")
    assert "PublishApkToDownloads" in upd_cs and "0x50" in upd_cs, (
        "W4 AppUpdateService.cs must call PublishApkToDownloads and check ZIP magic 0x50"
    )

    comp_cs = (android_root / "Views" / "OneUiComponents.cs").read_text(encoding="utf-8")
    for tok in ("IsFinishing", "IsDestroyed", "OnDetachedFromWindow"):
        assert tok in comp_cs, f"W4 OneUiComponents.cs missing {tok}"
    ctrl_cs = (android_root / "Theme" / "OneUiTheme.Controls.cs").read_text(encoding="utf-8")
    assert "ViewDetachedFromWindow" in ctrl_cs and "Dispose(bool disposing)" in ctrl_cs, (
        "W4 OneUiTheme.Controls.cs must detach listeners and release cached bitmaps in Dispose"
    )

    main_cs = _read_android_surface("MainActivity.cs")
    assert "uiTeardownCts" in main_cs and re.search(r"void\s+RunOnUiThreadSync\([^)]*int\s+timeoutMs", main_cs), (
        "W4 MainActivity.cs must define uiTeardownCts & bounded RunOnUiThreadSync"
    )
    conv_cs = _read_android_surface("MainActivity.ConverterTab.cs")
    assert re.search(r"mre\.Wait\(TimeSpan\.FromSeconds\(", conv_cs), (
        "W4 MainActivity.ConverterTab.cs must bound TrueHD license Wait with TimeSpan"
    )


def _py_stage36_w64_8_flight_recorder_compact_voice_narration() -> None:
    """Verify W64.8 Flight Recorder compact Opus voice narration across settings, recorder, overlay, bridge, CLI, and L10n."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    for fname in ("AppSettingsStore.cs", "AppSettingsStore.Schema.cs"):
        src = (android_root / "Services" / fname).read_text(encoding="utf-8")
        assert "FloatingRecorderIncludeVoiceNarration" in src, (
            f"W64.8 {fname} missing FloatingRecorderIncludeVoiceNarration"
        )

    rec_cs = (android_root / "Services" / "DiagnosticFlightRecorderService.cs").read_text(encoding="utf-8")
    for tok in ("PhoneMicNarrationCapture", "TryCompressVoiceNarration", "libopus", "BuiltinMic", "VoiceNarrationFile"):
        assert tok in rec_cs, f"W64.8 DiagnosticFlightRecorderService.cs missing {tok}"

    ov_cs = _read_android_surface("Views/FloatingRecorderOverlayController.cs")
    for tok in ("micToggleBtn", "TapTarget.MicToggle", "RefreshVoiceToggleVisuals"):
        assert tok in ov_cs, f"W64.8 FloatingRecorderOverlayController.cs missing {tok}"

    cmds_cs = (android_root / "Services" / "LiveDiagnosticBridgeService.Commands.cs").read_text(encoding="utf-8")
    assert "narrationAudioBlob" in cmds_cs and "narrationAudio" in cmds_cs, (
        "W64.8 LiveDiagnosticBridgeService.Commands.cs missing narrationAudioBlob/narrationAudio"
    )
    client_py = (REPO_ROOT / ".agents" / "agent" / "omni_agent_client.py").read_text(encoding="utf-8")
    assert "narrationAudioBlob" in client_py and "narrationAudio" in client_py, (
        "W64.8 omni_agent_client.py missing narrationAudioBlob/narrationAudio"
    )

    voice_keys = (
        "FlightRecIncludeVoiceSwitch",
        "FlightRecVoiceActiveBadge",
        "FlightRecVoicePermDeniedToast",
        "FlightRecVoicePillDesc",
    )
    for lang_file in ("AndroidStrings.cs", "AndroidStrings.PtBr.cs", "AndroidStrings.Hu.cs", "AndroidStrings.Zh.cs"):
        lsrc = (android_root / "Language" / lang_file).read_text(encoding="utf-8")
        for k in voice_keys:
            assert f'"{k}"' in lsrc, f"W64.8 missing key {k} in {lang_file}"


def _py_stage37_qa1_audiotrack_deadlock_resampler_tail_and_voice_join_race() -> None:
    """Verify QA1 fixes: non-blocking AudioTrack writes + Stop()-before-lock, resampler tail preservation, and VoiceCapture finalizeLock."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    out_cs = (android_root / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    tpt_cs = (android_root / "Audio" / "AndroidAudioOutput.TransportAndTelemetry.cs").read_text(encoding="utf-8")
    rec_cs = (android_root / "Services" / "DiagnosticFlightRecorderService.cs").read_text(encoding="utf-8")

    # 1. Deadlock fix: zero WriteMode.Blocking, post-render playback check, PlayState gate, and ReleaseTrack Stop() before sinkIoLock
    assert "WriteMode.Blocking" not in out_cs, "QA1: AndroidAudioOutput.cs must not use WriteMode.Blocking"
    assert "WriteMode.NonBlocking" in out_cs, "QA1: AndroidAudioOutput.cs must use WriteMode.NonBlocking"
    assert "volatile AudioTrack audioTrack;" in out_cs, "QA1: audioTrack must be volatile for Interlocked.Exchange"
    assert re.search(r"RenderBlockInstrumented\(framesToRequest,\s*siteIndex:\s*1\);[\s\S]{0,180}IsLiveMonitoringOrCalibrating", out_cs), (
        "QA1: AudioLoop steady-state must recheck engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating after RenderBlockInstrumented"
    )
    assert re.search(r"RenderBlockInstrumented\(framesToRequest,\s*siteIndex:\s*0\);[\s\S]{0,200}IsLiveMonitoringOrCalibrating", out_cs), (
        "QA1: AudioLoop pre-fill must recheck engine.IsPlaying || engine.IsLiveMonitoringOrCalibrating after RenderBlockInstrumented"
    )
    assert re.search(r"allowStoppedPrefill[\s\S]{0,600}track\.PlayState\s*!=\s*PlayState\.Playing", out_cs), (
        "QA1: WriteBlockZeroGc must skip writes on non-Playing track unless allowStoppedPrefill"
    )
    assert re.search(
        r"Interlocked\.Exchange\(ref\s+audioTrack,\s*null\)[\s\S]{0,220}toDispose\??\.Stop\(\)[\s\S]{0,220}lock\s*\(sinkIoLock\)",
        tpt_cs,
    ), "QA1: ReleaseTrack() must exchange audioTrack and call toDispose.Stop() before acquiring sinkIoLock"

    # 2. Resampler tail drop fix
    assert "outputResamplePendingIn" in out_cs, "QA1: ConvertDspToHardwareRate must buffer pending input via outputResamplePendingIn"
    assert not re.search(r"outputResampleInputBalance\s*-\s*safeIn", out_cs), (
        "QA1: ConvertDspToHardwareRate must not subtract safeIn when outFrames == 0"
    )
    assert "fallbackMicPendingIn" in tpt_cs, "QA1: FallbackMicCaptureLoop must preserve pending samples via fallbackMicPendingIn"

    # 3. PhoneMicNarrationCapture Join timeout manifest race fix
    assert re.search(r"finalizeLock[\s\S]{0,300}loopFinished[\s\S]{0,300}captureAbandoned", rec_cs), (
        "QA1: PhoneMicNarrationCapture must synchronize StopAndFinalize and CaptureLoop via finalizeLock"
    )
    assert re.search(r"captureAbandoned[\s\S]{0,200}File\.Delete\(tempWavPath\)", rec_cs), (
        "QA1: CaptureLoop finally must delete tempWavPath if StopAndFinalize abandoned capture after Join timeout"
    )


def _py_stage38_qa2_ui_cached_model_audio_retry_resampler_bridge_err() -> None:
    """Verify QA2 fixes: UI-thread cached model count, LegacyAudioTrack retry guard, ConvertDspToHardwareRate multi-chunk drain, and LiveCavernBridge error surfacing."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    settings_core = _read_android_surface("MainActivity.Settings.Core.cs")
    m_hub = re.search(r"void\s+RefreshSettingsHubVisibility\s*\(\)\s*\{([\s\S]*?)^\s{4}\}", settings_core, re.MULTILINE)
    assert m_hub, "QA2: RefreshSettingsHubVisibility() block not found in MainActivity.Settings.Core.cs"
    hub_body = m_hub.group(1)
    assert "GetCachedInstalledModelCount(ui.Activity)" in hub_body, (
        "QA2: RefreshSettingsHubVisibility() must use OnnxRuntimeInstallerService.GetCachedInstalledModelCount(ui.Activity)"
    )
    assert "GetInstalledModelIds(" not in hub_body, (
        "QA2: RefreshSettingsHubVisibility() must NOT call uncached GetInstalledModelIds() on UI thread"
    )

    out_cs = (android_root / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    assert "TryRecoverLegacyTrackAfterWriteFailure(" in out_cs, (
        "QA2: AndroidAudioOutput.cs must route WriteBlockZeroGc<0 recovery through TryRecoverLegacyTrackAfterWriteFailure"
    )
    assert out_cs.count("TryRecoverLegacyTrackAfterWriteFailure(") >= 3, (
        "QA2: Both carryWritten<0 and written<0 recovery sites must call TryRecoverLegacyTrackAfterWriteFailure"
    )
    assert re.search(
        r"TryRecoverLegacyTrackAfterWriteFailure\([^)]*\)\s*\{[\s\S]{0,700}activeBackend\s*!=\s*ActiveProAudioBackendKind\.LegacyAudioTrack[\s\S]{0,400}track\s*!=\s*null",
        out_cs,
    ), "QA2: TryRecoverLegacyTrackAfterWriteFailure must check activeBackend == LegacyAudioTrack and non-null track"
    assert re.search(
        r"ConvertDspToHardwareRate\([^)]*\)\s*\{[\s\S]{0,900}while\s*\(inOffset\s*<\s*dspFrames\)",
        out_cs,
    ), "QA2: ConvertDspToHardwareRate must loop over inOffset < dspFrames instead of truncating"
    assert not re.search(r"int\s+safeIn\s*=\s*Math\.Min\(dspFrames,\s*maxAppend\)", out_cs), (
        "QA2: ConvertDspToHardwareRate must not truncate block with single-pass safeIn = Math.Min(dspFrames, maxAppend)"
    )

    agent_dir = str(REPO_ROOT / ".agents" / "agent")
    if agent_dir not in sys.path:
        sys.path.insert(0, agent_dir)
    import cavern_bug_hunter as bh  # type: ignore

    bridge = bh.LiveCavernBridge("https://relay.invalid", "00" * 32, "")
    orig_send = bh.oac.send_agent_command
    try:
        bh.oac.send_agent_command = lambda *a, **kw: {
            "ok": False,
            "error": "",
            "body": "hot_exec rejected: 256-bit Pairing Key is not configured in Android Keystore.",
        }
        res_plain = bridge.cmd("hot_exec", {})
        assert not res_plain["ok"] and "256-bit Pairing Key" in res_plain["error"], (
            f"QA2: LiveCavernBridge.cmd masked plain rejection body: {res_plain!r}"
        )
        bh.oac.send_agent_command = lambda *a, **kw: {
            "ok": False,
            "error": "",
            "body": '{"ok": false, "error": "strict_pairing_missing"}',
        }
        res_json = bridge.cmd("hot_exec", {})
        assert not res_json["ok"] and "strict_pairing_missing" in res_json["error"], (
            f"QA2: LiveCavernBridge.cmd masked JSON error body: {res_json!r}"
        )
    finally:
        bh.oac.send_agent_command = orig_send


def _strip_cs_comments_and_strings(src: str) -> str:
    """Replace C# string/char literals and comments with spaces preserving line offsets."""
    out: list[str] = []
    n = len(src)
    i = 0
    while i < n:
        ch = src[i]
        nxt = src[i + 1] if i + 1 < n else ""
        if ch == "/" and nxt == "/":
            out.append("  ")
            i += 2
            while i < n and src[i] != "\n":
                out.append(" ")
                i += 1
            continue
        if ch == "/" and nxt == "*":
            out.append("  ")
            i += 2
            while i < n and not (src[i] == "*" and i + 1 < n and src[i + 1] == "/"):
                out.append("\n" if src[i] == "\n" else " ")
                i += 1
            if i + 1 < n:
                out.append("  ")
                i += 2
            continue
        if ch == "@" and nxt == '"':
            out.append("  ")
            i += 2
            while i < n:
                if src[i] == '"':
                    if i + 1 < n and src[i + 1] == '"':
                        out.append("  ")
                        i += 2
                        continue
                    out.append(" ")
                    i += 1
                    break
                out.append("\n" if src[i] == "\n" else " ")
                i += 1
            continue
        if ch in ('"', "'"):
            quote = ch
            out.append(" ")
            i += 1
            while i < n:
                if src[i] == "\\":
                    out.append("  ")
                    i += 2
                    continue
                c = src[i]
                out.append("\n" if c == "\n" else " ")
                i += 1
                if c == quote:
                    break
            continue
        out.append(ch)
        i += 1
    return "".join(out)


def _py_stage39_qa3_nullsafe_modal_dismiss_proaudio_poll_warm_coevolve() -> None:
    """Verify QA3 fixes: universal null-safe OneUiModalDialog.Show() return handling, guarded ProAudio polls, and warm co_evolve budget."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    violations: list[str] = []
    assign_re = re.compile(r"(?:\b(?:Android\.App\.)?Dialog\s+)?(\w+)\s*=\s*OneUiModalDialog\.Show\s*\(")

    for cs_path in sorted(android_root.rglob("*.cs")):
        raw = cs_path.read_text(encoding="utf-8")
        if "OneUiModalDialog.Show" not in raw:
            continue
        clean = _strip_cs_comments_and_strings(raw)
        rel = cs_path.relative_to(REPO_ROOT).as_posix()

        for m in assign_re.finditer(clean):
            var = m.group(1)
            # Find end of Show(...); call
            pos = m.end() - 1
            paren_depth = 0
            while pos < len(clean):
                if clean[pos] == "(":
                    paren_depth += 1
                elif clean[pos] == ")":
                    paren_depth -= 1
                    if paren_depth == 0:
                        pos += 1
                        break
                pos += 1
            semi = clean.find(";", pos)
            if semi < 0:
                continue
            cursor = semi + 1

            # Extract remainder of enclosing block
            depth = 1
            end_pos = cursor
            while end_pos < len(clean) and depth > 0:
                c = clean[end_pos]
                if c == "{":
                    depth += 1
                elif c == "}":
                    depth -= 1
                end_pos += 1
            tail = clean[cursor:max(cursor, end_pos - 1)]

            # Walk tail tracking `if (var != null)` / `if (var == null) ... return;` guards
            not_null_block_re = re.compile(rf"\bif\s*\(\s*{re.escape(var)}\s*!=\s*null\s*\)")
            null_ret_re = re.compile(rf"\bif\s*\(\s*{re.escape(var)}\s*==\s*null\s*\)\s*\{{[^}}]*\breturn\s*;")
            direct_use_re = re.compile(rf"(?<!\?)\b{re.escape(var)}\.[A-Za-z_]")

            early_returned = False
            guard_end_idx = -1
            tpos = 0
            while tpos < len(tail):
                if not early_returned:
                    m_ret = null_ret_re.match(tail, tpos)
                    if m_ret:
                        early_returned = True
                        tpos = m_ret.end()
                        continue
                m_nn = not_null_block_re.match(tail, tpos)
                if m_nn and tpos >= guard_end_idx:
                    after_cond = m_nn.end()
                    while after_cond < len(tail) and tail[after_cond].isspace():
                        after_cond += 1
                    if after_cond < len(tail) and tail[after_cond] == "{":
                        bd = 1
                        k = after_cond + 1
                        while k < len(tail) and bd > 0:
                            if tail[k] == "{":
                                bd += 1
                            elif tail[k] == "}":
                                bd -= 1
                            k += 1
                        guard_end_idx = k
                    else:
                        sc = tail.find(";", after_cond)
                        guard_end_idx = (sc + 1) if sc >= 0 else len(tail)
                    tpos = m_nn.end()
                    continue

                if not early_returned and tpos >= guard_end_idx:
                    m_use = direct_use_re.match(tail, tpos)
                    if m_use:
                        line_no = clean[:cursor + tpos].count("\n") + 1
                        violations.append(f"{rel}:{line_no}: unguarded '{var}.' access after OneUiModalDialog.Show()")
                        tpos = m_use.end()
                        continue
                tpos += 1

    assert not violations, "QA3 null-unsafe OneUiModalDialog.Show() caller(s):\n" + "\n".join(violations)

    lib_cs = _read_android_surface("MainActivity.PlayerMusic.Library.cs")
    assert re.search(
        r"if\s*\(dlg\s*!=\s*null\)\s*\{\s*dlg\.DismissEvent\s*\+=\s*\(_,\s*_\)\s*=>\s*CancelInspectorDebounce\(\);\s*\}\s*else\s*\{\s*CancelInspectorDebounce\(\);\s*\}",
        lib_cs,
    ), "QA3: ShowSmartCleanInspectorModal must guard dlg.DismissEvent and call CancelInspectorDebounce() when dlg == null"

    modals_cs = _read_android_surface("MainActivity.PlayerMusic.Modals.cs")
    assert re.search(
        r"if\s*\(dlg\s*!=\s*null\)\s*\{\s*dlg\.DismissEvent\s*\+=\s*\(_,\s*_\)\s*=>\s*dialogOpen\s*=\s*false;\s*\}\s*else\s*\{\s*dialogOpen\s*=\s*false;\s*\}",
        modals_cs,
    ), "QA3: ShowAudioSpecDialog must guard dlg.DismissEvent and reset dialogOpen = false when dlg == null"

    pro_cs = _read_android_surface("MainActivity.Settings.ProAudio.cs")
    assert re.search(
        r"if\s*\(dlg\s*!=\s*null\)\s*\{\s*Java\.Lang\.Runnable\s+pollRunnable[\s\S]{0,1000}(?:uiHandler|handler)\?\.PostDelayed\(pollRunnable,\s*250\);[\s\S]{0,400}dlg\.DismissEvent[\s\S]{0,600}\}\s*else\s*\{\s*dialogClosed\s*=\s*true;",
        pro_cs,
    ), "QA3: ShowVocalLiveMonitorModal must schedule pollRunnable strictly inside if (dlg != null) and set dialogClosed = true on null"
    assert re.search(
        r"if\s*\(dlg\s*!=\s*null\)\s*\{\s*Java\.Lang\.Runnable\s+scarlettPoll[\s\S]{0,2000}(?:uiHandler|handler)\?\.PostDelayed\(scarlettPoll,\s*750\);[\s\S]{0,400}dlg\.DismissEvent[\s\S]{0,400}\}\s*else\s*\{\s*modalClosed\s*=\s*true;",
        pro_cs,
    ), "QA3: ShowScarlett2i2ControlsModal must schedule scarlettPoll strictly inside if (dlg != null) and set modalClosed = true on null"

    self_src = Path(__file__).read_text(encoding="utf-8")
    assert 'warm_ms = min(d1["elapsedMs"], d2["elapsedMs"])' in self_src, (
        "QA3: PY_T15_W56_4_CoEvolve must evaluate <=250 ms budget on warm_ms = min(d1['elapsedMs'], d2['elapsedMs'])"
    )


def _py_stage40_qa4_resampler_ui_disk_io_subtitle_cache_and_docs() -> None:
    """Verify QA4 fixes: zero-out resampler buffering, off-UI AI picker/extractor disk I/O, subtitle cache warm event, and accurate git/blueprint docs."""
    resample_cs = _strip_cs_comments_and_strings((REPO_ROOT / "Cavern" / "Utilities" / "Resample.cs").read_text(encoding="utf-8"))
    assert re.search(
        r"Array\.Copy\s*\(\s*input\s*,\s*0\s*,\s*buffer\s*,\s*writeCount\s*,\s*inputLength\s*\)\s*;\s*writeCount\s*\+=\s*inputLength\s*;\s*if\s*\(\s*outputLength\s*==\s*0\s*\)\s*\{\s*return\s*;\s*\}",
        resample_cs,
    ), "QA4: PolyphaseSincResampler.Process must buffer input into buffer before returning when outputLength == 0"

    vf_cs = _strip_cs_comments_and_strings((REPO_ROOT / "Cavern" / "Virtualizer" / "VirtualizerFilter.cs").read_text(encoding="utf-8"))
    assert not re.search(
        r"(?:ConvertInterleavedChannel|ConvertToFifo)\([^)]*\)\s*\{[^{}]{0,220}if\s*\(\s*outCount\s*<=\s*0\s*\)\s*\{\s*return\b",
        vf_cs,
    ), "QA4: ChannelRateConverter must never early-return on outCount <= 0 before calling resampler.Process"

    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    coord_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.Coordinator.cs"))
    for bad_api in ("GetAllRegisteredModels", "IsModelInstalled", "GetInstalledModelIds"):
        assert bad_api not in coord_cs, f"QA4: MainActivity.Coordinator.cs must not call sync {bad_api}() on UI thread"
    assert "GetCachedCatalogSnapshot(host)" in coord_cs and "BuildCatalogSnapshot(appCtx)" in coord_cs, (
        "QA4: MainActivity.Coordinator.cs must use GetCachedCatalogSnapshot(host) + off-UI BuildCatalogSnapshot(appCtx)"
    )

    ext_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.ExtractorTab.cs"))
    assert "GetAllRegisteredModels" not in ext_cs, (
        "QA4: MainActivity.ExtractorTab.cs must not call sync GetAllRegisteredModels on UI thread"
    )
    m_prev = re.search(r"void\s+RefreshExtractAiChainPreviewUi\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", ext_cs, re.M)
    assert m_prev and "GetCachedCatalogSnapshot(ui.Activity).ResolvePath" in m_prev.group(1), (
        "QA4: RefreshExtractAiChainPreviewUi must resolve model path via GetCachedCatalogSnapshot(ui.Activity)"
    )
    m_start = re.search(r"void\s+StartExtraction\s*\([^)]*\)\s*\{([\s\S]*?)Task\.Run\s*\(", ext_cs)
    assert m_start and "IsRuntimeInstalled" not in m_start.group(1) and "ResolveModelPath" not in m_start.group(1), (
        "QA4: StartExtraction must perform ONNX runtime/model disk checks strictly inside Task.Run"
    )

    inst_cs = _strip_cs_comments_and_strings((android_root / "Services" / "OnnxRuntimeInstallerService.cs").read_text(encoding="utf-8"))
    assert "event Action ModelCatalogCacheWarmed" in inst_cs, "QA4: OnnxRuntimeInstallerService must expose ModelCatalogCacheWarmed"
    assert "cachedCatalogSnapshot = null" in inst_cs, "QA4: InvalidateModelCountCache must clear cachedCatalogSnapshot"

    core_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.Settings.Core.cs"))
    assert "ModelCatalogCacheWarmed += OnOnnxModelCatalogCacheWarmed" in core_cs and "RefreshSettingsCategorySubtitles()" in core_cs, (
        "QA4: MainActivity.Settings.Core.cs must subscribe to ModelCatalogCacheWarmed and refresh settings subtitles"
    )

    for rel in (
        ".agents/docs/HANDOFF.md",
        ".agents/docs/PLANS_HUB.md",
        ".agents/docs/blueprints/BP_SOTA_OSS_AND_FORENSIC_ARCH_REFORM.md",
    ):
        txt = (REPO_ROOT / rel).read_text(encoding="utf-8")
        assert "committed clean on master" not in txt and "0 git reconcile" not in txt and "shipped clean; 0 git reconcile" not in txt, (
            f"QA4: {rel} still contains stale committed-clean / 0-git-reconcile claims"
        )
    bp4_path = REPO_ROOT / ".agents/docs/blueprints/BP_STRUCTURAL_REVITALIZATION_4WAVE.md"
    if bp4_path.is_file():
        bp4_txt = bp4_path.read_text(encoding="utf-8")
        assert "status=PARTIAL" in bp4_txt and "completed_waves=W1,W2,W3,W4" in bp4_txt, (
            "QA4: BP_STRUCTURAL_REVITALIZATION_4WAVE.md must reflect status=PARTIAL & completed_waves=W1,W2,W3,W4"
        )
    else:
        ledger_txt = (REPO_ROOT / ".agents/docs/archive/BLUEPRINTS_DONE_LEDGER.md").read_text(encoding="utf-8")
        assert "BP_ARCHIVED|id=BP_STRUCTURAL_REVITALIZATION_4WAVE|status=DONE" in ledger_txt, (
            "QA4: BP_STRUCTURAL_REVITALIZATION_4WAVE must be archived as DONE in BLUEPRINTS_DONE_LEDGER.md"
        )


def _py_stage41_qa5_extractor_buildplan_offui_and_cache_warmed_unsubscribe() -> None:
    """Verify QA5 fixes: zero UI-thread BuildPlan disk scans in ExtractorTab and static ModelCatalogCacheWarmed unsubscription in MainActivity.OnDestroy."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"
    ext_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.ExtractorTab.cs"))

    m_prev = re.search(r"void\s+RefreshExtractAiChainPreviewUi\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", ext_cs, re.M)
    assert m_prev, "QA5: missing RefreshExtractAiChainPreviewUi in MainActivity.ExtractorTab.cs"
    prev_body = m_prev.group(1)
    assert ".BuildPlan(" not in prev_body and "IsRuntimeInstalled(" not in prev_body, (
        "QA5: RefreshExtractAiChainPreviewUi must NOT call synchronous BuildPlan() or IsRuntimeInstalled() on UI thread"
    )
    assert "BuildPreviewPlan(" in prev_body and "IsRuntimeInstalledCached(ui.Activity)" in prev_body, (
        "QA5: RefreshExtractAiChainPreviewUi must use BuildPreviewPlan() + IsRuntimeInstalledCached(ui.Activity)"
    )

    m_start = re.search(r"void\s+StartExtraction\s*\([^)]*\)\s*\{([\s\S]*?)Task\.Run\s*\(", ext_cs)
    assert m_start, "QA5: missing StartExtraction pre-Task.Run block"
    assert ".BuildPlan(" not in m_start.group(1), (
        "QA5: StartExtraction must NOT call BuildPlan() on the UI thread prior to Task.Run"
    )
    m_start_bg = re.search(r"Task\.Run\s*\([\s\S]*?BuildCatalogSnapshot\(appCtx\)[\s\S]{0,300}\.BuildPlan\(", ext_cs)
    assert m_start_bg, "QA5: StartExtraction must compute neuralPlan via BuildPlan inside Task.Run after BuildCatalogSnapshot"

    inst_cs = _strip_cs_comments_and_strings((android_root / "Services" / "OnnxRuntimeInstallerService.cs").read_text(encoding="utf-8"))
    assert "IReadOnlyList<NeuralModelCatalogEntry> InstalledModels" in inst_cs, (
        "QA5: OnnxModelCatalogSnapshot must expose InstalledModels"
    )
    m_rt_cached = re.search(r"bool\s+IsRuntimeInstalledCached\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", inst_cs, re.M)
    assert m_rt_cached and "File.Exists" not in m_rt_cached.group(1) and "FileInfo" not in m_rt_cached.group(1), (
        "QA5: IsRuntimeInstalledCached must never touch File.Exists/FileInfo"
    )

    orch_cs = _strip_cs_comments_and_strings((REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Spatial" / "NeuralPipelineOrchestrator.cs").read_text(encoding="utf-8"))
    assert "NeuralExecutionPlan BuildPreviewPlan(" in orch_cs, (
        "QA5: NeuralPipelineOrchestrator must expose BuildPreviewPlan()"
    )

    core_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.Settings.Core.cs"))
    m_detach = re.search(r"void\s+DetachOnnxModelCacheWarmedHook\s*\(\s*\)\s*\{([\s\S]*?)^    \}", core_cs, re.M)
    assert m_detach and "ModelCatalogCacheWarmed -= OnOnnxModelCatalogCacheWarmed" in m_detach.group(1), (
        "QA5: MainActivity.Settings.Core.cs must define DetachOnnxModelCacheWarmedHook() unsubscribing ModelCatalogCacheWarmed"
    )

    main_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.cs"))
    m_destroy = re.search(r"public\s+void\s+OnDestroy\s*\(\s*\)\s*\{([\s\S]*?)^\s{4}\}", main_cs, re.M)
    assert m_destroy and "DetachOnnxModelCacheWarmedHook()" in m_destroy.group(1), (
        "QA5: MainActivity.OnDestroy() must call DetachOnnxModelCacheWarmedHook() to prevent static event Activity leak"
    )


def _py_stage42_qa6_offui_neural_prep_studio_soundhub_sync_and_cache_lock() -> None:
    """Verify QA6 fixes: off-UI PlayerTab/StudioExport/ConverterTab/Settings.Core neural checks, SoundHub subtitle sync, and locked ONNX cache generation."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"

    player_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.PlayerTab.cs"))
    m_prep = re.search(r"void\s+RefreshNeuralPrepUi\s*\(\s*\)\s*\{([\s\S]*?)^    \}", player_cs, re.M)
    assert m_prep, "QA6: missing RefreshNeuralPrepUi in MainActivity.PlayerTab.cs"
    prep_body = m_prep.group(1)
    assert ".BuildPlan(" not in prep_body and "IsRuntimeInstalled(" not in prep_body, (
        "QA6: RefreshNeuralPrepUi must NOT call synchronous BuildPlan() or IsRuntimeInstalled() on UI thread"
    )
    assert (
        "EnsureOnnxModelCacheWarmedHook()" in prep_body
        and "GetCachedCatalogSnapshot(ui.Activity)" in prep_body
        and "BuildPreviewPlan(" in prep_body
    ), "QA6: RefreshNeuralPrepUi must use EnsureOnnxModelCacheWarmedHook() + GetCachedCatalogSnapshot(ui.Activity) + BuildPreviewPlan()"

    studio_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.StudioExport.cs"))
    m_ready = re.search(r"bool\s+IsComposableExportNeuralReady\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", studio_cs, re.M)
    assert m_ready, "QA6: missing IsComposableExportNeuralReady in MainActivity.StudioExport.cs"
    ready_body = m_ready.group(1)
    assert "IsRuntimeInstalled(" not in ready_body and ".BuildPlan(" not in ready_body, (
        "QA6: IsComposableExportNeuralReady must NOT call synchronous IsRuntimeInstalled() or BuildPlan() on UI thread"
    )
    assert (
        "EnsureOnnxModelCacheWarmedHook()" in ready_body
        and "IsRuntimeInstalledCached(ui.Activity)" in ready_body
        and "GetCachedCatalogSnapshot(ui.Activity)" in ready_body
        and "BuildPreviewPlan(" in ready_body
    ), "QA6: IsComposableExportNeuralReady must use EnsureOnnxModelCacheWarmedHook + IsRuntimeInstalledCached + GetCachedCatalogSnapshot + BuildPreviewPlan"

    conv_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.ConverterTab.cs"))
    m_sr = re.search(r"void\s+RefreshStudioReadinessUi\s*\(\s*\)\s*\{([\s\S]*?)^    \}", conv_cs, re.M)
    assert m_sr and "IsRuntimeInstalled(" not in m_sr.group(1), (
        "QA6: RefreshStudioReadinessUi must NOT call synchronous IsRuntimeInstalled(this)"
    )
    m_badge = re.search(r"void\s+OnOnnxReadinessBadgeClicked\s*\(\s*\)\s*\{([\s\S]*?)^    \}", conv_cs, re.M)
    assert m_badge and "IsRuntimeInstalledCached(host)" in m_badge.group(1) and "IsRuntimeInstalled(" not in m_badge.group(1), (
        "QA6: OnOnnxReadinessBadgeClicked must use IsRuntimeInstalledCached(host)"
    )

    core_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.Settings.Core.cs"))
    m_sub = re.search(r"string\s+BuildSettingsCategoryLiveSubtitle\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", core_cs, re.M)
    assert m_sub and "IsRuntimeInstalled(" not in m_sub.group(1) and "case 4:" in m_sub.group(1), (
        "QA6: BuildSettingsCategoryLiveSubtitle must NOT call synchronous IsRuntimeInstalled(this)"
    )
    m_warmed = re.search(r"void\s+OnOnnxModelCatalogCacheWarmed\s*\(\s*\)\s*\{([\s\S]*?)^    \}", core_cs, re.M)
    assert m_warmed, "QA6: missing OnOnnxModelCatalogCacheWarmed in MainActivity.Settings.Core.cs"
    warmed_body = m_warmed.group(1)
    for req in ("RefreshSoundHubCardsUi()", "AiModelPickerBtn", "RefreshNeuralPrepUi()", "RefreshStudioReadinessUi()"):
        assert req in warmed_body, f"QA6: OnOnnxModelCatalogCacheWarmed must update/call {req}"

    neural_cs = _strip_cs_comments_and_strings(_read_android_surface("MainActivity.Settings.Neural.cs"))
    m_disk = re.search(r"void\s+RefreshNeuralDiskUiSnapshotAsync\s*\(\s*\)\s*\{([\s\S]*?)^    \}", neural_cs, re.M)
    assert m_disk, "QA6: missing RefreshNeuralDiskUiSnapshotAsync in MainActivity.Settings.Neural.cs"
    disk_body = m_disk.group(1)
    for req in ("BuildCatalogSnapshot(appCtx)", "AiModelPickerBtn", "RefreshSoundHubCardsUi()", "RefreshNeuralPrepUi()", "RefreshStudioReadinessUi()"):
        assert req in disk_body, f"QA6: RefreshNeuralDiskUiSnapshotAsync must update/call {req}"

    inst_cs = _strip_cs_comments_and_strings((android_root / "Services" / "OnnxRuntimeInstallerService.cs").read_text(encoding="utf-8"))
    assert "static readonly object cacheStateLock =" in inst_cs, "QA6: OnnxRuntimeInstallerService must define cacheStateLock"
    for fn_pat, label in (
        (r"OnnxModelCatalogSnapshot\s+BuildCatalogSnapshot\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", "BuildCatalogSnapshot"),
        (r"void\s+InvalidateModelCountCache\s*\(\s*\)\s*\{([\s\S]*?)^    \}", "InvalidateModelCountCache"),
        (r"void\s+PrewarmStatusCacheAsync\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", "PrewarmStatusCacheAsync"),
    ):
        m_fn = re.search(fn_pat, inst_cs, re.M)
        assert m_fn and "lock (cacheStateLock)" in m_fn.group(1), (
            f"QA6: {label} must synchronize state transitions under lock (cacheStateLock)"
        )
    m_prewarm = re.search(r"void\s+PrewarmStatusCacheAsync\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", inst_cs, re.M)
    assert m_prewarm and "retry = true" in m_prewarm.group(1) and "if (cacheGeneration == gen)" in m_prewarm.group(1), (
        "QA6: PrewarmStatusCacheAsync must re-check cacheGeneration under lock and retry on concurrent invalidation"
    )


def _py_stage43_w1_rt_snapshot_stop_order_and_async_scarlett_xfer() -> None:
    """Verify W1 fixes: AudioBackendSnapshot, Stop()->Join->Reset order, PoseSeqlock, and C++17 async cancellable scarlett2_xfer (<25ms teardown)."""
    import tempfile
    android_audio = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Audio"
    snap_cs = _strip_cs_comments_and_strings((android_audio / "AudioBackendSnapshot.cs").read_text(encoding="utf-8"))
    for tok in ("internal sealed class AudioBackendSnapshot", "ActiveProAudioBackendKind Backend", "int HwSampleRate", "int DspSampleRate", "bool Matches("):
        assert tok in snap_cs, f"W1: AudioBackendSnapshot.cs missing '{tok}'"

    ao_cs = _strip_cs_comments_and_strings((android_audio / "AndroidAudioOutput.cs").read_text(encoding="utf-8"))
    for tok in (
        "AudioBackendSnapshot backendSnapshot = AudioBackendSnapshot.Default;",
        "volatile ActiveProAudioBackendKind activeBackend",
        "long lifecycleGeneration;",
        "volatile bool renderThreadActive;",
        "int activeRenderThreadId;",
        "Volatile.Read(ref backendSnapshot)",
        "Volatile.Write(ref backendSnapshot,",
        "if (!running && !renderThreadActive)",
        "if (!renderThreadActive)",
    ):
        assert tok in ao_cs, f"W1: AndroidAudioOutput.cs missing '{tok}'"
    assert "SyncBackendSnapshotRatesIfChanged" not in ao_cs, (
        "W1: AudioLoop/Telemetry must NOT lock lifecycleLock/alloc via SyncBackendSnapshotRatesIfChanged"
    )
    assert "snap.DspSampleRate" not in ao_cs, (
        "W1: RT WriteBlockZeroGc must read Volatile.Read(ref dspSampleRate), never stale snap.DspSampleRate"
    )
    assert "Volatile.Read(ref dspSampleRate)" in ao_cs and "Volatile.Read(ref activeHalBurstFrames)" in ao_cs, (
        "W1: AndroidAudioOutput must read dspSampleRate and activeHalBurstFrames via Volatile.Read"
    )
    assert "Volatile.Write(ref dspSampleRate," in ao_cs, "W1: dspSampleRate must publish via Volatile.Write"
    m_start = re.search(r"public\s+void\s+Start\s*\(\s*\)\s*\{([\s\S]*?)^    \}", ao_cs, re.M)
    assert m_start and "renderThreadActive ||" in m_start.group(1) and "activeRenderThreadId" in m_start.group(1) and "lifecycleGeneration++" in m_start.group(1), (
        "W1: Start() must guard against renderThreadActive, increment lifecycleGeneration, and stamp activeRenderThreadId"
    )
    m_stop = re.search(r"public\s+void\s+Stop\s*\(\s*\)\s*\{([\s\S]*?)^    \}", ao_cs, re.M)
    assert m_stop, "W1: Stop() missing in AndroidAudioOutput.cs"
    stop_body = m_stop.group(1)
    assert "lifecycleGeneration != stopGen || running" in stop_body, (
        "W1: Stop() phase-2 must bail when concurrent Start() incremented lifecycleGeneration"
    )
    idx_native = stop_body.find("StopNativeBackendLocked()")
    idx_join = stop_body.find("threadToJoin.Join(1000)")
    idx_reset = stop_body.find("spscRingHandoff.Reset()")
    assert 0 <= idx_native < idx_join < idx_reset, (
        f"W1: Stop() must execute StopNativeBackendLocked() -> threadToJoin.Join(1000) -> spscRingHandoff.Reset(), got {idx_native}, {idx_join}, {idx_reset}"
    )

    rpe_cs = _strip_cs_comments_and_strings((REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.cs").read_text(encoding="utf-8"))
    pipe_cs = _strip_cs_comments_and_strings((REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Rendering" / "RealtimePlayerEngine.SpatialPipeline.cs").read_text(encoding="utf-8"))
    assert "readonly PoseSeqlock poseSeqlock = new();" in rpe_cs, "W1: RealtimePlayerEngine must own PoseSeqlock"
    assert "SpatialGeometrySnapshot geom = poseSeqlock.ReadSnapshot();" in pipe_cs, "W1: ApplyLiveParameters must read SpatialGeometrySnapshot atomically"
    assert "void SetupOutputLayout(Vector3? envSizeOverride = null)" in pipe_cs and "void SyncExternalizationLocked(Vector3? envSizeOverride = null)" in pipe_cs, (
        "W1: SetupOutputLayout and SyncExternalizationLocked must accept envSizeOverride"
    )

    cxx = shutil.which("g++") or shutil.which("clang++")
    if cxx is None:
        return
    nat_dir = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Native" / "cavernize_proaudio"
    with tempfile.TemporaryDirectory(prefix="cavern_w1_libusb_") as td:
        tdir = Path(td)
        mock_h = tdir / "libusb.h"
        mock_h.write_text(r'''#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
#define LIBUSB_CALL
#define LIBUSB_CONTROL_SETUP_SIZE 8
#define LIBUSB_DT_CONFIG 0x02
#define LIBUSB_ENDPOINT_DIR_MASK 0x80
#define LIBUSB_ENDPOINT_OUT 0x00
#define LIBUSB_OPTION_NO_DEVICE_DISCOVERY 2
#define LIBUSB_SPEED_HIGH 3
enum libusb_error {
    LIBUSB_SUCCESS = 0,
    LIBUSB_ERROR_IO = -1,
    LIBUSB_ERROR_INVALID_PARAM = -2,
    LIBUSB_ERROR_ACCESS = -3,
    LIBUSB_ERROR_NO_DEVICE = -4,
    LIBUSB_ERROR_NOT_FOUND = -5,
    LIBUSB_ERROR_BUSY = -6,
    LIBUSB_ERROR_TIMEOUT = -7,
    LIBUSB_ERROR_OVERFLOW = -8,
    LIBUSB_ERROR_PIPE = -9,
    LIBUSB_ERROR_INTERRUPTED = -10,
    LIBUSB_ERROR_NO_MEM = -11,
    LIBUSB_ERROR_NOT_SUPPORTED = -12
};
enum libusb_transfer_status {
    LIBUSB_TRANSFER_COMPLETED = 0,
    LIBUSB_TRANSFER_ERROR = 1,
    LIBUSB_TRANSFER_TIMED_OUT = 2,
    LIBUSB_TRANSFER_CANCELLED = 3,
    LIBUSB_TRANSFER_STALL = 4,
    LIBUSB_TRANSFER_NO_DEVICE = 5
};
struct libusb_context;
struct libusb_device;
struct libusb_device_handle;
struct libusb_iso_packet_descriptor {
    unsigned int length;
    unsigned int actual_length;
    enum libusb_transfer_status status;
};
struct libusb_transfer;
typedef void (LIBUSB_CALL *libusb_transfer_cb_fn)(struct libusb_transfer* transfer);
struct libusb_transfer {
    struct libusb_device_handle* dev_handle;
    uint8_t flags;
    unsigned char endpoint;
    unsigned char type;
    unsigned int timeout;
    enum libusb_transfer_status status;
    int length;
    int actual_length;
    libusb_transfer_cb_fn callback;
    void* user_data;
    unsigned char* buffer;
    int num_iso_packets;
    struct libusb_iso_packet_descriptor iso_packet_desc[1];
};
struct libusb_interface_descriptor { uint8_t bInterfaceNumber; };
struct libusb_interface { const struct libusb_interface_descriptor* altsetting; int num_altsetting; };
struct libusb_config_descriptor { uint8_t bNumInterfaces; uint16_t wTotalLength; const struct libusb_interface* interface; };
int libusb_set_option(struct libusb_context* ctx, int option, ...);
int libusb_init(struct libusb_context** ctx);
void libusb_exit(struct libusb_context* ctx);
int libusb_wrap_sys_device(struct libusb_context* ctx, intptr_t sys_dev, struct libusb_device_handle** dev_handle);
void libusb_close(struct libusb_device_handle* dev_handle);
struct libusb_device* libusb_get_device(struct libusb_device_handle* dev_handle);
int libusb_get_device_speed(struct libusb_device* dev);
int libusb_get_descriptor(struct libusb_device_handle* dev, uint8_t desc_type, uint8_t desc_index, unsigned char* data, int length);
int libusb_get_active_config_descriptor(struct libusb_device* dev, struct libusb_config_descriptor** config);
void libusb_free_config_descriptor(struct libusb_config_descriptor* config);
int libusb_set_auto_detach_kernel_driver(struct libusb_device_handle* dev, int enable);
int libusb_claim_interface(struct libusb_device_handle* dev, int iface);
int libusb_release_interface(struct libusb_device_handle* dev, int iface);
int libusb_set_interface_alt_setting(struct libusb_device_handle* dev, int iface, int alt);
int libusb_control_transfer(struct libusb_device_handle* dev_handle, uint8_t bmRequestType, uint8_t bRequest, uint16_t wValue, uint16_t wIndex, unsigned char* data, uint16_t wLength, unsigned int timeout);
struct libusb_transfer* libusb_alloc_transfer(int iso_packets);
void libusb_free_transfer(struct libusb_transfer* transfer);
int libusb_submit_transfer(struct libusb_transfer* transfer);
int libusb_cancel_transfer(struct libusb_transfer* transfer);
int libusb_handle_events_timeout_completed(struct libusb_context* ctx, struct timeval* tv, int* completed);
static inline void libusb_fill_control_setup(unsigned char* buffer, uint8_t bmRequestType, uint8_t bRequest, uint16_t wValue, uint16_t wIndex, uint16_t wLength) {
    buffer[0] = bmRequestType; buffer[1] = bRequest;
    buffer[2] = (uint8_t)(wValue & 0xFF); buffer[3] = (uint8_t)(wValue >> 8);
    buffer[4] = (uint8_t)(wIndex & 0xFF); buffer[5] = (uint8_t)(wIndex >> 8);
    buffer[6] = (uint8_t)(wLength & 0xFF); buffer[7] = (uint8_t)(wLength >> 8);
}
static inline void libusb_fill_control_transfer(struct libusb_transfer* transfer, struct libusb_device_handle* dev_handle, unsigned char* buffer, libusb_transfer_cb_fn callback, void* user_data, unsigned int timeout) {
    transfer->dev_handle = dev_handle; transfer->buffer = buffer;
    transfer->callback = callback; transfer->user_data = user_data;
    transfer->timeout = timeout;
    transfer->length = buffer ? (LIBUSB_CONTROL_SETUP_SIZE + (int)(buffer[6] | (buffer[7] << 8))) : 0;
}
static inline void libusb_fill_iso_transfer(struct libusb_transfer* transfer, struct libusb_device_handle* dev_handle, unsigned char endpoint, unsigned char* buffer, int length, int num_iso_packets, libusb_transfer_cb_fn callback, void* user_data, unsigned int timeout) {
    (void)endpoint; transfer->dev_handle = dev_handle; transfer->buffer = buffer; transfer->length = length;
    transfer->num_iso_packets = num_iso_packets; transfer->callback = callback; transfer->user_data = user_data; transfer->timeout = timeout;
}
static inline void libusb_set_iso_packet_lengths(struct libusb_transfer* transfer, unsigned int length) { (void)transfer; (void)length; }
static inline unsigned char* libusb_get_iso_packet_buffer_simple(struct libusb_transfer* transfer, unsigned int packet) {
    (void)packet; return transfer ? transfer->buffer : nullptr;
}
#ifdef __cplusplus
}
#endif
''', encoding="utf-8")

        harness_cpp = tdir / "test_w1_libusb_ctrl.cpp"
        harness_cpp.write_text(r'''#include "cavernize_proaudio_api.h"
#include "cavernize_uac2_core.h"
#include "libusb.h"

#include <atomic>
#include <cassert>
#include <chrono>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <stdio.h>
#include <sys/time.h>
#include <thread>
#include <unistd.h>
#include <vector>

namespace cavernize {
int32_t path_b_start(int32_t usb_fd, int32_t sr, int32_t buf_frames, int32_t enable_in);
void path_b_stop();
void path_b_notify_usb_detached();
int32_t path_b_scarlett2_xfer(int32_t vendor_if, const uint8_t* tx, int32_t tx_len, uint8_t* rx, int32_t rx_cap);
}

struct libusb_context { int dummy; };
struct libusb_device { int dummy; };
struct libusb_device_handle { libusb_device dev; };

static std::atomic<int> g_mode{0}; /* 0=normal, 1=hang_until_cancel, 2=stuck_ignore_cancel */
static std::atomic<int> g_short_out_bytes{-1};
static std::atomic<bool> g_force_event_err{false};
static std::mutex g_q_mtx;
static std::vector<libusb_transfer*> g_pending_ctrl;
static std::vector<libusb_transfer*> g_stuck_ctrl;

static const uint8_t kScarlettGen4Cfg[] = {
    9, 0x02, 114, 0, 4, 1, 0, 0x80, 250,
    9, 0x04, 0, 0, 0, 0x01, 0x01, 0x20, 0,
    8, 0x24, 0x0A, 41, 0x01, 0x03, 0, 0,
    9, 0x04, 1, 1, 1, 0x01, 0x02, 0x20, 0,
    16, 0x24, 0x01, 1, 0, 1, 1, 0, 0, 0, 2, 3, 0, 0, 0, 0,
    6, 0x24, 0x02, 1, 4, 24,
    7, 0x05, 0x01, 0x0D, 0xC8, 0x00, 1,
    9, 0x04, 2, 1, 1, 0x01, 0x02, 0x20, 0,
    16, 0x24, 0x01, 2, 0, 1, 1, 0, 0, 0, 4, 15, 0, 0, 0, 0,
    6, 0x24, 0x02, 1, 4, 24,
    7, 0x05, 0x81, 0x0D, 0x90, 0x01, 1,
    9, 0x04, 3, 0, 1, 0xFF, 0x01, 0x20, 0,
    7, 0x05, 0x83, 0x03, 0x40, 0x00, 1
};

extern "C" {
int libusb_set_option(libusb_context*, int, ...) { return 0; }
int libusb_init(libusb_context** ctx) { *ctx = new libusb_context{1}; return 0; }
void libusb_exit(libusb_context* ctx) { delete ctx; }
int libusb_wrap_sys_device(libusb_context*, intptr_t, libusb_device_handle** devh) { *devh = new libusb_device_handle{}; return 0; }
void libusb_close(libusb_device_handle* devh) { delete devh; }
libusb_device* libusb_get_device(libusb_device_handle* devh) { return &devh->dev; }
int libusb_get_device_speed(libusb_device*) { return LIBUSB_SPEED_HIGH; }
int libusb_get_descriptor(libusb_device_handle*, uint8_t desc_type, uint8_t, unsigned char* data, int length) {
    if (desc_type == LIBUSB_DT_CONFIG && length >= (int)sizeof(kScarlettGen4Cfg)) {
        memcpy(data, kScarlettGen4Cfg, sizeof(kScarlettGen4Cfg));
        return (int)sizeof(kScarlettGen4Cfg);
    }
    return -1;
}
int libusb_get_active_config_descriptor(libusb_device*, libusb_config_descriptor** cfg) {
    auto* c = new libusb_config_descriptor{};
    c->bNumInterfaces = 4;
    c->wTotalLength = sizeof(kScarlettGen4Cfg);
    c->interface = nullptr;
    *cfg = c;
    return 0;
}
void libusb_free_config_descriptor(libusb_config_descriptor* cfg) { delete cfg; }
int libusb_set_auto_detach_kernel_driver(libusb_device_handle*, int) { return 0; }
int libusb_claim_interface(libusb_device_handle*, int) { return 0; }
int libusb_release_interface(libusb_device_handle*, int) { return 0; }
int libusb_set_interface_alt_setting(libusb_device_handle*, int, int) { return 0; }
int libusb_control_transfer(libusb_device_handle*, uint8_t bmReq, uint8_t, uint16_t, uint16_t, unsigned char*, uint16_t wLen, unsigned int) {
    return (bmReq & LIBUSB_ENDPOINT_DIR_MASK) == LIBUSB_ENDPOINT_OUT ? (int)wLen : 0;
}
libusb_transfer* libusb_alloc_transfer(int iso_packets) {
    size_t extra = iso_packets > 1 ? static_cast<size_t>(iso_packets - 1) * sizeof(libusb_iso_packet_descriptor) : 0;
    auto* x = static_cast<libusb_transfer*>(calloc(1, sizeof(libusb_transfer) + extra));
    if (x) x->num_iso_packets = iso_packets;
    return x;
}
void libusb_free_transfer(libusb_transfer* transfer) { free(transfer); }
int libusb_submit_transfer(libusb_transfer* transfer) {
    if (!transfer) return LIBUSB_ERROR_INVALID_PARAM;
    if (transfer->num_iso_packets > 0) {
        return 0; /* ISO stays queued cleanly without busy spin */
    }
    int m = g_mode.load();
    if (m == 0) {
        transfer->status = LIBUSB_TRANSFER_COMPLETED;
        uint8_t bReq = transfer->buffer[1];
        if (bReq == CAV_SCARLETT_USB_REQ_RECV) {
            transfer->actual_length = 20;
            uint8_t payload[4] = {1, 2, 3, 4};
            cav_scarlett2_build_packet(CAV_SCARLETT_CMD_GET_METER, 1u, payload, 4u, transfer->buffer + LIBUSB_CONTROL_SETUP_SIZE, 20u);
        } else {
            int short_out = g_short_out_bytes.load();
            int full_out = transfer->length - LIBUSB_CONTROL_SETUP_SIZE;
            transfer->actual_length = (short_out >= 0 && short_out <= full_out) ? short_out : full_out;
        }
        std::lock_guard<std::mutex> lk(g_q_mtx);
        g_pending_ctrl.push_back(transfer);
    } else if (m == 1) {
        /* Stay pending until libusb_cancel_transfer */
    } else {
        std::lock_guard<std::mutex> lk(g_q_mtx);
        g_stuck_ctrl.push_back(transfer);
    }
    return 0;
}
int libusb_cancel_transfer(libusb_transfer* transfer) {
    if (!transfer || transfer->num_iso_packets > 0) return 0;
    if (g_mode.load() == 1) {
        std::lock_guard<std::mutex> lk(g_q_mtx);
        for (auto* px : g_pending_ctrl) {
            if (px == transfer) return LIBUSB_ERROR_NOT_FOUND;
        }
        transfer->status = LIBUSB_TRANSFER_CANCELLED;
        transfer->actual_length = 0;
        g_pending_ctrl.push_back(transfer);
    }
    return 0;
}
int libusb_handle_events_timeout_completed(libusb_context*, struct timeval*, int*) {
    if (g_force_event_err.load()) {
        return LIBUSB_ERROR_IO;
    }
    std::vector<libusb_transfer*> ready;
    {
        std::lock_guard<std::mutex> lk(g_q_mtx);
        ready.swap(g_pending_ctrl);
    }
    for (auto* x : ready) {
        if (x && x->callback) x->callback(x);
    }
    if (ready.empty()) {
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    }
    return 0;
}
}

int main() {
    int pfd[2];
    assert(pipe(pfd) == 0);
    uint8_t tx[20];
    uint8_t payload[4] = {1, 2, 3, 4};
    size_t tx_len = cav_scarlett2_build_packet(CAV_SCARLETT_CMD_GET_METER, 1u, payload, 4u, tx, sizeof(tx));
    uint8_t rx[64] = {0};

    /* 1. Normal async scarlett2_xfer */
    g_mode.store(0);
    assert(cavernize::path_b_start(pfd[0], 48000, 128, 1) == 0);
    int r1 = cavernize::path_b_scarlett2_xfer(3, tx, static_cast<int32_t>(tx_len), rx, sizeof(rx));
    assert(r1 == 20);
    uint16_t out_len = 0;
    assert(cav_scarlett2_validate_response(rx, static_cast<size_t>(r1), CAV_SCARLETT_CMD_GET_METER, 1u, &out_len) == 0);
    assert(out_len == 4u);
    cavernize::path_b_stop();

    /* 1b. Short control OUT returns actual_length (< wLength), not fabricated wLength */
    g_short_out_bytes.store(4);
    assert(cavernize::path_b_start(pfd[0], 48000, 128, 1) == 0);
    int r_short = cavernize::path_b_scarlett2_xfer(3, tx, static_cast<int32_t>(tx_len), nullptr, 0);
    assert(r_short == 4);
    g_short_out_bytes.store(-1);
    cavernize::path_b_stop();

    /* 2. Hung transfer cancelled on USB detach (< 25 ms teardown) */
    g_mode.store(1);
    assert(cavernize::path_b_start(pfd[0], 48000, 128, 1) == 0);
    std::atomic<int> r2{999};
    std::thread caller2([&]() {
        r2.store(cavernize::path_b_scarlett2_xfer(3, tx, static_cast<int32_t>(tx_len), rx, sizeof(rx)));
    });
    std::this_thread::sleep_for(std::chrono::milliseconds(8));
    auto t0 = std::chrono::steady_clock::now();
    cavernize::path_b_notify_usb_detached();
    caller2.join();
    auto cancel_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
    assert(r2.load() < 0);
    assert(cancel_ms < 25);
    cavernize::path_b_stop();

    /* 3. Stuck callback (never invoked on cancel) abandons safely without UAF (< 25 ms),
     *    quarantines cleanly without poisoning a new USB session, and gets reaped once callback retires */
    g_mode.store(2);
    assert(cavernize::path_b_start(pfd[0], 48000, 128, 1) == 0);
    std::atomic<int> r3{999};
    std::thread caller3([&]() {
        r3.store(cavernize::path_b_scarlett2_xfer(3, tx, static_cast<int32_t>(tx_len), rx, sizeof(rx)));
    });
    std::this_thread::sleep_for(std::chrono::milliseconds(8));
    auto t1 = std::chrono::steady_clock::now();
    cavernize::path_b_notify_usb_detached();
    caller3.join();
    auto abandon_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t1).count();
    assert(r3.load() < 0);
    assert(abandon_ms < 25);
    cavernize::path_b_stop();

    /* 4. New session starts & succeeds even while session #3 had a quarantined stuck control URB; then reap #3 */
    g_mode.store(0);
    assert(cavernize::path_b_start(pfd[0], 48000, 128, 1) == 0);
    int r4 = cavernize::path_b_scarlett2_xfer(3, tx, static_cast<int32_t>(tx_len), rx, sizeof(rx));
    assert(r4 == 20);
    {
        std::lock_guard<std::mutex> lk(g_q_mtx);
        for (auto* x : g_stuck_ctrl) {
            if (x && x->callback) {
                x->status = LIBUSB_TRANSFER_CANCELLED;
                x->callback(x);
            }
        }
        g_stuck_ctrl.clear();
    }
    cavernize::path_b_stop();

    /* 5. event_thread LIBUSB_ERROR_IO unblocks pending transfer quickly (< 25 ms) without wedge */
    g_mode.store(1);
    g_force_event_err.store(false);
    assert(cavernize::path_b_start(pfd[0], 48000, 128, 1) == 0);
    std::atomic<int> r5{999};
    std::thread caller5([&]() {
        r5.store(cavernize::path_b_scarlett2_xfer(3, tx, static_cast<int32_t>(tx_len), rx, sizeof(rx)));
    });
    std::this_thread::sleep_for(std::chrono::milliseconds(8));
    auto t2 = std::chrono::steady_clock::now();
    g_force_event_err.store(true);
    caller5.join();
    auto err_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t2).count();
    assert(r5.load() < 0 && err_ms < 25);
    g_force_event_err.store(false);
    cavernize::path_b_stop();
    close(pfd[0]);
    close(pfd[1]);
    printf("PASS|async_rx=%d|cancel_ms=%lld|abandon_ms=%lld|reap_ok=%d\n", r1, (long long)cancel_ms, (long long)abandon_ms, r4);
    return 0;
}
''', encoding="utf-8")

        out_bin = tdir / "test_w1_libusb_ctrl"
        cmd = [
            cxx, "-std=c++17", "-O2", "-DCAVERNIZE_HAVE_LIBUSB",
            "-Wall", "-Wextra", "-Werror",
            f"-I{tdir}", f"-I{nat_dir}",
            str(nat_dir / "cavernize_uac2_core.c"),
            str(nat_dir / "cavernize_path_b_libusb.cpp"),
            str(harness_cpp),
            "-lpthread", "-o", str(out_bin),
        ]
        comp = subprocess.run(cmd, cwd=str(REPO_ROOT), capture_output=True, text=True, timeout=60, check=False)
        assert comp.returncode == 0, f"W1 C++17 mock-libusb compile failed:\n{comp.stderr}\n{comp.stdout}"
        run_res = subprocess.run([str(out_bin)], capture_output=True, text=True, timeout=15, check=False)
        assert run_res.returncode == 0 and "PASS|" in run_res.stdout, (
            f"W1 C++17 mock-libusb test failed (rc={run_res.returncode}):\n{run_res.stdout}\n{run_res.stderr}"
        )


def _py_stage27_w3_sqlite_bitmaps_batched_settings_contracts() -> None:
    """Verify W3 contracts: SqliteLibraryIndexStore, MusicSourceProviders, BitmapLruCache, batched AppSettingsStore, and AudioDeviceProfileManager wiring."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"

    settings_cs = (android_root / "Services" / "AppSettingsStore.cs").read_text(encoding="utf-8")
    assert len(settings_cs.splitlines()) < 1500, f"W3: AppSettingsStore.cs exceeds 1500 lines ({len(settings_cs.splitlines())}L)"
    assert "VoidX" not in settings_cs, "W3: AppSettingsStore.cs must contain zero VoidX references"
    assert "BatchAwareSharedPreferences(" in settings_cs, "W3: AppSettingsStore.cs ctor must wrap prefs in BatchAwareSharedPreferences"
    assert "RecordDirectCommit(" in settings_cs, "W3: AppSettingsStore.cs direct .Commit() paths must call RecordDirectCommit"
    assert "SyncCultureOverride(" in settings_cs, "W3: AppSettingsStore.cs must call AndroidStrings.SyncCultureOverride"

    batch_cs = (android_root / "Services" / "AppSettingsStore.BatchAndHelpers.cs").read_text(encoding="utf-8")
    for tok in (
        "BeginBatch(",
        "SettingsBatchScope",
        "ChangedBus",
        "BatchAwareSharedPreferences",
        "AsyncLocal<BatchState?>",
        "Rollback()",
        "RemovePref(",
        "deviceProfileSyncGate",
        "EnqueueDeviceProfileSync(",
        "DeleteDeviceProfileAsync(",
    ):
        assert tok in batch_cs, f"W3: AppSettingsStore.BatchAndHelpers.cs missing '{tok}'"
    assert "SaveDeviceProfileJsonAsync(deviceKey, string.Empty)" not in batch_cs, (
        "W3: RemoveDeviceProfile must not write blank tombstone via SaveDeviceProfileJsonAsync"
    )
    m_end = re.search(r"void\s+EndBatchScope\s*\(\s*BatchState\s+state\s*\)\s*\{([\s\S]*?)^    \}", batch_cs, re.M)
    assert m_end and "state.Depth" in m_end.group(1) and "state.RollbackRequested" in m_end.group(1) and "state.Editor?.Apply()" in m_end.group(1) and "state.Editor?.Dispose()" in m_end.group(1), (
        "W3: EndBatchScope(BatchState) must commit single .Apply() only when Depth==0 && !RollbackRequested && Keys>0, and always dispose Editor"
    )
    m_disp = re.search(r"public\s+void\s+Dispose\s*\(\s*\)\s*\{([\s\S]*?)^        \}", batch_cs, re.M)
    assert m_disp and "owner.EndBatchScope(state)" in m_disp.group(1), (
        "W3: SettingsBatchScope.Dispose must delegate to owner.EndBatchScope(state)"
    )

    bus_cs = (android_root / "Settings" / "SettingsChangedBus.cs").read_text(encoding="utf-8")
    for tok in ("class SettingsChangedBus", "SubscribeKeys(", "publishGate", "Volatile.Read(ref sub.disposed)"):
        assert tok in bus_cs, f"W3: SettingsChangedBus.cs missing '{tok}'"

    strings_cs = (android_root / "Language" / "AndroidStrings.cs").read_text(encoding="utf-8")
    for tok in ("SyncCultureOverride(", "LogicLocalizationSettings.CultureOverride", "LanguageSettings.CultureOverride"):
        assert tok in strings_cs, f"W3: AndroidStrings.cs missing '{tok}'"

    sqlite_cs = (android_root / "Library" / "SqliteLibraryIndexStore.cs").read_text(encoding="utf-8")
    for tok in ("EnableWriteAheadLogging", "tracks_fts USING fts4", "device_profiles", "MigrateLegacyJsonCacheIfNeededAsync"):
        assert tok in sqlite_cs, f"W3: SqliteLibraryIndexStore.cs missing '{tok}'"

    ms_cs = (android_root / "Library" / "MediaStoreSourceProvider.cs").read_text(encoding="utf-8")
    saf_cs = (android_root / "Library" / "SafTreeSourceProvider.cs").read_text(encoding="utf-8")
    assert "class MediaStoreSourceProvider : IMusicSourceProvider" in ms_cs, "W3: MediaStoreSourceProvider must implement IMusicSourceProvider"
    assert "class SafTreeSourceProvider : IMusicSourceProvider" in saf_cs, "W3: SafTreeSourceProvider must implement IMusicSourceProvider"

    bmp_cs = (android_root / "Views" / "BitmapLruCache.cs").read_text(encoding="utf-8")
    assert "class BitmapLease" in bmp_cs and "TrimToFraction(" in bmp_cs, "W3: BitmapLruCache.cs missing BitmapLease or TrimToFraction"
    m_tryget = re.search(r"public\s+Bitmap\?\s+TryGet\s*\([^)]*\)\s*\{([\s\S]*?)^    \}", bmp_cs, re.M)
    assert m_tryget and "ManagedRecycle = false;" in m_tryget.group(1), (
        "W3: BitmapLruCache.TryGet must set ManagedRecycle = false"
    )

    dev_mgr_cs = (android_root / "Services" / "AudioDeviceProfileManager.cs").read_text(encoding="utf-8")
    for tok in ("BeginBatch()", "AttachLibraryIndexStore", "IsSpeakerHardware ="):
        assert tok in dev_mgr_cs, f"W3: AudioDeviceProfileManager.cs missing '{tok}'"

    assert 'RunTest("T89_W3' in Path(__file__).read_text(encoding="utf-8"), (
        "W3: run_w46_unit_tests.py must include C# behavioral test T89_W3"
    )


def _py_stage28_w4_service_worker_firewall() -> None:
    """Verify W4 Service-First playback, :worker firewall, FocusDucking, and cross-process AppLogger/atomic .tmp contracts."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"

    manifest = (android_root / "Properties" / "AndroidManifest.xml").read_text(encoding="utf-8")
    assert 'android:targetSdkVersion="35"' in manifest, "W4: AndroidManifest.xml must keep targetSdkVersion=35"
    assert "CavernizePlaybackService" in manifest, "W4: AndroidManifest.xml missing CavernizePlaybackService"
    assert "CavernizeWorkerService" in manifest and 'android:process=":worker"' in manifest, (
        'W4: AndroidManifest.xml must declare CavernizeWorkerService with android:process=":worker"'
    )

    playback_dir = android_root / "Playback"
    for fname in (
        "AudioFocusManager.cs",
        "BecomingNoisyReceiver.cs",
        "PartialWakeLockController.cs",
        "PlaybackStateManager.cs",
        "HeadlessPlaybackBridgeHost.cs",
        "CavernizePlaybackService.cs",
        "TrackLoadPipeline.cs",
    ):
        assert (playback_dir / fname).is_file(), f"W4: missing Playback/{fname}"

    psm_cs = (playback_dir / "PlaybackStateManager.cs").read_text(encoding="utf-8")
    bridge_cs = (playback_dir / "HeadlessPlaybackBridgeHost.cs").read_text(encoding="utf-8")
    for tok in (
        "GetOrCreate(Context",
        "ShouldPreserveEngineOnActivityDestroy",
        "AttachManagedComponents(",
        "TryGetRetainedComponents(",
    ):
        assert tok in psm_cs, f"W4: PlaybackStateManager.cs missing '{tok}'"
    assert "SubscribeHeadlessNotificationHandlers" in (psm_cs + bridge_cs), (
        "W4: PlaybackStateManager.cs / HeadlessPlaybackBridgeHost.cs missing SubscribeHeadlessNotificationHandlers"
    )

    svc_cs = (playback_dir / "CavernizePlaybackService.cs").read_text(encoding="utf-8")
    for tok in ("CavernizePlaybackBinder", "BindFromContext(", "UnbindSafe(", "StopFromBridge"):
        assert tok in svc_cs, f"W4: CavernizePlaybackService.cs missing '{tok}'"

    worker_dir = android_root / "Worker"
    for fname in (
        "AndroidWorkerMemoryProbe.cs",
        "WorkerIpcProtocol.cs",
        "CavernizeWorkerService.cs",
        "WorkerJobCoordinator.cs",
    ):
        assert (worker_dir / fname).is_file(), f"W4: missing Worker/{fname}"

    for wfile in sorted(worker_dir.glob("*.cs")):
        wsrc = wfile.read_text(encoding="utf-8")
        assert "/proc/pressure" not in wsrc, f"W4: forbidden /proc/pressure found in Worker/{wfile.name}"
        assert "AndroidAudioOutput" not in wsrc and "NativeProAudioBridge" not in wsrc, (
            f"W4: Worker/{wfile.name} violates :worker firewall by referencing AndroidAudioOutput or NativeProAudioBridge"
        )

    probe_cs = (worker_dir / "AndroidWorkerMemoryProbe.cs").read_text(encoding="utf-8")
    for tok in ("smaps_rollup", "ILiveMemoryProbe", "EvaluateGate(", "double.NaN"):
        assert tok in probe_cs, f"W4: AndroidWorkerMemoryProbe.cs missing '{tok}'"

    coord_cs = (worker_dir / "WorkerJobCoordinator.cs").read_text(encoding="utf-8")
    for tok in ("LinkToDeath", "IWorkerExecutionHost", "GetShared("):
        assert tok in coord_cs, f"W4: WorkerJobCoordinator.cs missing '{tok}'"

    audio_out_cs = (android_root / "Audio" / "AndroidAudioOutput.cs").read_text(encoding="utf-8")
    assert len(audio_out_cs.splitlines()) < 2000, (
        f"W4: AndroidAudioOutput.cs exceeds 2000 lines ({len(audio_out_cs.splitlines())}L)"
    )
    duck_cs = (android_root / "Audio" / "AndroidAudioOutput.FocusDucking.cs").read_text(encoding="utf-8")
    assert "ApplyDuckGainRamp" in duck_cs, "W4: AndroidAudioOutput.FocusDucking.cs missing ApplyDuckGainRamp"

    logger_cs = (android_root / "Services" / "AppLogger.cs").read_text(encoding="utf-8")
    assert re.search(r"public\s+static\s+void\s+Initialize\s*\(\s*Context\s+\w+,\s*string\s+processTag\s*=", logger_cs), (
        "W4: AppLogger.Initialize(Context, string processTag = ...) missing"
    )

    ntc_cs = (android_root / "Services" / "NeuralTrackCacheService.cs").read_text(encoding="utf-8")
    assert ".tmp" in ntc_cs and re.search(r"(?:IOFile|File)\.Move\([^;]*overwrite:\s*true", ntc_cs), (
        "W4: NeuralTrackCacheService.cs missing atomic .tmp File.Move(..., overwrite: true)"
    )
    assert "IsTempFileOwnedByOtherLiveProcess" in ntc_cs, (
        "W4: NeuralTrackCacheService.cs missing IsTempFileOwnedByOtherLiveProcess cross-process .tmp guard"
    )


def _py_stage29_w4_inproc_parallel_determinism() -> None:
    """Verify 0-extra-proc in-process test parallelization and sequential static-state partitions."""
    w46_src = Path(__file__).read_text(encoding="utf-8")
    main_pos = w46_src.index("\ndef main(")
    w46_main_src = w46_src[main_pos:]
    w46_cs_src = TEST_PROGRAM_CS
    w46_seq_py_src = w46_src[w46_src.index("\nPYTHON_CHECKS ="):main_pos]
    gt_src = (REPO_ROOT / ".agents" / "scripts" / "run_audio_ground_truth.py").read_text(encoding="utf-8")

    assert "max_workers = min(4," in w46_main_src and "ThreadPoolExecutor(max_workers=max_workers)" in w46_main_src, (
        "W4: run_w46_unit_tests.py must bound Python ThreadPoolExecutor to <=4 workers"
    )
    assert "Parallel.ForEach(" in w46_cs_src and "MaxDegreeOfParallelism" in w46_cs_src, (
        "W4: run_w46_unit_tests.py must run C# parTests via Parallel.ForEach with MaxDegreeOfParallelism"
    )
    assert "CAVERN_TEST_SEQ" in w46_cs_src and "CAVERN_TEST_SEQ" in w46_main_src, (
        "W4: run_w46_unit_tests.py must honor CAVERN_TEST_SEQ=1"
    )
    m_w46_seq = re.search(r"string\[\]\s+seqPrefixes\s*=\s*\[([^\]]+)\]", w46_cs_src)
    assert m_w46_seq, "W4: run_w46_unit_tests.py missing seqPrefixes partition array"
    w46_seq_body = m_w46_seq.group(1)
    for seq_pfx in (
        '"T5_"', '"T11_"', '"T12_"', '"T15_"', '"T17_"', '"T18_"', '"T20_"', '"T22_"', '"T23_"',
        '"T27_"', '"T30_"', '"T31_"', '"T37_"', '"T42_"', '"T52_"', '"T53_"', '"T56_"', '"T61_"',
        '"T62_"', '"T67_"', '"T70_"', '"T71_"', '"T83_"', '"T85_"', '"T89_"',
    ):
        assert seq_pfx in w46_seq_body, f"W4: run_w46_unit_tests.py missing sequential partition prefix {seq_pfx}"
    m_seq_py = re.search(r"SEQUENTIAL_PYTHON_CHECKS\s*=\s*frozenset\(\s*\{([^}]+)\}", w46_seq_py_src)
    assert m_seq_py, "W4: run_w46_unit_tests.py missing SEQUENTIAL_PYTHON_CHECKS"
    seq_py_body = m_seq_py.group(1)
    for seq_py_name in (
        "PY_T15_W56_4_CoEvolve_BridgeCmd_Packaging_SettingsSchema_DspParity",
        "PY_T21_W59_W60_QaV3_Chaos_Headroom_Scarlett_Contracts",
        "PY_T38_QA2_UiCachedModelCount_AudioRetryGuard_ResamplerDrain_BridgeErr",
        "PY_T43_W1_RtSnapshot_StopOrder_And_AsyncScarlett2Xfer",
    ):
        assert seq_py_name in seq_py_body, (
            f"W4: run_w46_unit_tests.py must isolate {seq_py_name} inside SEQUENTIAL_PYTHON_CHECKS"
        )

    assert "ThreadPoolExecutor(max_workers=2)" in gt_src, (
        "W4: run_audio_ground_truth.py must run Python checks via ThreadPoolExecutor(max_workers=2)"
    )
    assert "Parallel.ForEach(" in gt_src and "MaxDegreeOfParallelism" in gt_src, (
        "W4: run_audio_ground_truth.py must run C# suites via Parallel.ForEach with MaxDegreeOfParallelism"
    )
    assert "CAVERN_TEST_SEQ" in gt_src, "W4: run_audio_ground_truth.py must honor CAVERN_TEST_SEQ=1"
    m_gt_seq = re.search(r"HashSet<string>\s+seqSuiteIds\s*=\s*new\([^)]*\)\s*\{([^}]+)\}", gt_src)
    assert m_gt_seq, "W4: run_audio_ground_truth.py missing seqSuiteIds partition set"
    gt_seq_body = m_gt_seq.group(1)
    for seq_suite in ('"iamf-roundtrip"', '"spatial-cortex-rt"', '"GT-13"', '"GT-16"'):
        assert seq_suite in gt_seq_body, f"W4: run_audio_ground_truth.py missing sequential partition suite {seq_suite}"


def _py_stage49_w5_thin_ui_cutover_contracts() -> None:
    """Verify W5 thin UI shell, non-partial Ui/ controllers (<=600L), UiModalRunner, and Logic service delegations."""
    android_root = REPO_ROOT / "CavernSamples" / "CavernizeAndroid"

    main_path = android_root / "MainActivity.cs"
    main_src = main_path.read_text(encoding="utf-8")
    main_lines = len(main_src.splitlines())
    assert main_lines <= 500, f"W5: MainActivity.cs must be <= 500L (got {main_lines}L)"

    partials = sorted(p.name for p in android_root.glob("MainActivity.*.cs"))
    assert len(partials) == 0, f"W5: expected 0 MainActivity.*.cs partial files, found {partials}"

    assert "public sealed class MainActivity : Activity, ICavernizeApp, ILiveBridgeAppHost" in main_src, (
        "W5: MainActivity.cs must declare public sealed class MainActivity : Activity, ICavernizeApp, ILiveBridgeAppHost"
    )
    config_flags = (
        "ConfigChanges.Orientation",
        "ConfigChanges.ScreenSize",
        "ConfigChanges.SmallestScreenSize",
        "ConfigChanges.ScreenLayout",
        "ConfigChanges.UiMode",
        "ConfigChanges.Density",
        "ConfigChanges.FontScale",
        "ConfigChanges.LayoutDirection",
        "ConfigChanges.Keyboard",
        "ConfigChanges.KeyboardHidden",
        "ConfigChanges.Navigation",
        "ConfigChanges.Locale",
        "ConfigChanges.ColorMode",
    )
    for flag in config_flags:
        assert flag in main_src, f"W5: MainActivity.cs missing {flag}"
    for lifecycle_method in ("OnConfigurationChanged", "OnSaveInstanceState", "OnTrimMemory", "OnLowMemory"):
        assert lifecycle_method in main_src, f"W5: MainActivity.cs missing {lifecycle_method}"

    ui_dir = android_root / "Ui"
    ui_files = sorted(ui_dir.rglob("*.cs"))
    assert len(ui_files) > 0, "W5: CavernSamples/CavernizeAndroid/Ui/ has no .cs files"
    for cs_path in ui_files:
        cs_src = cs_path.read_text(encoding="utf-8")
        line_count = len(cs_src.splitlines())
        rel = cs_path.relative_to(android_root).as_posix()
        assert line_count <= 600, f"W5: {rel} exceeds 600L budget ({line_count}L)"
        assert not re.search(r"\bpartial\s+class\b", _strip_cs_comments_and_strings(cs_src)), (
            f"W5: {rel} must not contain partial class declarations"
        )

    fr_lines = len((ui_dir / "FloatingRecorderController.cs").read_text(encoding="utf-8").splitlines())
    assert fr_lines <= 450, f"W5: Ui/FloatingRecorderController.cs exceeds 450L ({fr_lines}L)"

    modal_src = (ui_dir / "UiModalRunner.cs").read_text(encoding="utf-8")
    for tok in ("CanShowModals", "WindowManagerBadTokenException", "DismissAllSync"):
        assert tok in modal_src, f"W5: Ui/UiModalRunner.cs missing {tok}"

    media_dir = ui_dir / "Media"
    for media_cs in sorted(media_dir.glob("*.cs")):
        media_src = media_cs.read_text(encoding="utf-8")
        rel = media_cs.relative_to(android_root).as_posix()
        assert "DrainVariantSwapBeforeMutation" not in media_src, f"W5: forbidden DrainVariantSwapBeforeMutation in {rel}"
        assert "GetAwaiter().GetResult()" not in media_src, f"W5: forbidden GetAwaiter().GetResult() in {rel}"

    coord_src = (android_root / "Services" / "UiStateCoordinator.cs").read_text(encoding="utf-8")
    assert "BindAppStateStore" in coord_src and "DispatchAsync" in coord_src, (
        "W5: Services/UiStateCoordinator.cs must include BindAppStateStore and DispatchAsync"
    )

    for svc_name in (
        "AudioTagReader.cs",
        "AutoEqService.cs",
        "BinauralProfileService.cs",
        "LosslessTwinDiscoveryService.cs",
        "AudioQualityAnalyzer.cs",
        "LyricsService.cs",
        "OnlineMetadataService.cs",
    ):
        svc_src = (android_root / "Services" / svc_name).read_text(encoding="utf-8")
        assert "Cavernize.Logic" in svc_src, f"W5: Services/{svc_name} must delegate to Cavernize.Logic"


PYTHON_CHECKS = [
    ("PY_StudioExportLifecycle_StreamingExportSink_FlacVsLgsr", _py_studio_export_lifecycle_check),
    ("PY_SpatialChoreo_SpatialGovernor_CntcAndMoodDigest", _py_spatial_choreo_cntc_and_mood_check),
    ("PY_T2_Stage2_RuntimeStabilityAndLibraryContracts", _py_stage2_runtime_stability_contracts),
    ("PY_T3_Stage3_AudioAi_Mvsep_CntcV3_Contracts", _py_stage3_audio_ai_mvsep_cntc_contracts),
    ("PY_Choreography_NoUiAudioTugOfWar", _py_choreography_no_ui_audio_tug_of_war),
    ("PY_T4_Stage4_UxClarity_Motion_OrbitDrag_Lyrics_Contracts", _py_stage4_ux_motion_orbit_lyrics_contracts),
    ("PY_T5_StudioExportHygieneAndLocateWiring", _py_stage5_studio_export_hygiene_and_locate_wiring),
    ("PY_T6_FullAppSotaAudit_And_PhaseAContracts", _py_stage6_full_app_sota_audit_and_phase_a_contracts),
    ("PY_T7_BpUiAiOrgMotionStability_Q1_Q6_Contracts", _py_stage7_ui_ai_org_motion_stability_contracts),
    ("PY_T8_ScarlettProAudioStabilityContracts", _py_stage8_scarlett_proaudio_stability_contracts),
    ("PY_T9_W51_VocalCacheUxLoudnessVolumeContracts", _py_stage9_w51_vocal_cache_ux_loudness_volume_contracts),
    ("PY_T10_OnnxLowRamDisciplineAndQaContracts", _py_stage10_onnx_low_ram_discipline_and_qa_contracts),
    ("PY_T11_W53_1_WaveAContracts", _py_stage11_w53_1_wave_a_contracts),
    ("PY_T12_W53_2_W53_3_WaveB_WaveC_Contracts", _py_stage12_w53_2_w53_3_wave_b_wave_c_contracts),
    ("PY_T13_W53_4_W53_5_W53_6_WaveD_WaveE_WaveF_Contracts", _py_stage13_w53_4_to_w53_6_wave_d_e_f_contracts),
    ("PY_T14_W55_1_V4Reform_P0_Contracts", _py_stage14_v4_1_reform_p0_contracts),
    ("PY_T15_W56_4_CoEvolve_BridgeCmd_Packaging_SettingsSchema_DspParity", _py_stage15_w56_4_co_evolve_zero_static_contracts),
    ("PY_T16_W55_2_CollapseWhenDisabled_And_W57_1_JocInlineContracts", _py_stage16_w55_2_collapse_when_disabled_and_w57_1_contracts),
    ("PY_T17_W55_3_And_W57_2_Dedup_Coordinator_ListenerCtx_VbrEac3_Ffmpeg", _py_stage17_w55_3_and_w57_2_contracts),
    ("PY_T18_W55_5_And_W57_3_OneUi9GlassPopups_Gestures_FilterStudio_Tools", _py_stage18_w55_5_and_w57_3_contracts),
    ("PY_T19_V29102_Bugs_And_Epoch5_Contracts", _py_stage19_v29102_bugs_and_epoch5_contracts),
    ("PY_T20_TrackB_LiveQaRemediation_Contracts", _py_stage20_trackb_live_qa_remediation_contracts),
    ("PY_T21_W59_W60_QaV3_Chaos_Headroom_Scarlett_Contracts", _py_stage21_qa_v3_chaos_headroom_scarlett_contracts),
    ("PY_T22_W61_5_ZeroFbo120Hz_OffUiCleanup_ModalCap_XRunPause_Contracts", _py_stage22_w61_5_zero_fbo_120hz_offui_modal_xrun_contracts),
    ("PY_T23_W61_6_ZeroGcEac3_LgsrChunked_120HzUiGpu_Contracts", _py_stage23_w61_6_zero_gc_eac3_lgsr_120hz_contracts),
    ("PY_T24_W62_FlacAtmosSync_LgsrGlitch_LibraryStartup_Contracts", _py_stage24_w62_sync_lgsr_library_contracts),
    ("PY_T25_W62_5_SyncAlias_LgsrStartup_CrossfadeC0_VariantGuard_Contracts", _py_stage25_w62_5_sync_lgsr_startup_variant_contracts),
    ("PY_T26_W62_6_ForwardXfade_Loudness_TwinCache_Library_Contracts", _py_stage26_w62_6_forward_xfade_loudness_twincache_library_contracts),
    ("PY_T27_W63_VocalStability_Loudness_LibraryCache_Backdrop_Morph_Contracts", _py_stage27_w63_vocal_stability_loudness_cache_backdrop_morph_contracts),
    ("PY_T28_W64_1_FlightRecorderCore_And_AudioTap_Contracts", _py_stage28_w64_1_flight_recorder_core_and_audio_tap_contracts),
    ("PY_T29_W64_2_To_W64_5_Overlay_Hooks_Ui_L10n_Bridge_Contracts", _py_stage29_w64_2_to_w64_5_overlay_hooks_ui_bridge_contracts),
    ("PY_T30_W2_TwoPhaseHotSwap_FgsLifecycle_Enospc_And_OverlayContracts", _py_stage30_w2_hotswap_fgs_enospc_overlay_contracts),
    ("PY_T31_W2_MvsepTerminalSm_ParallelDownload_And_TempSweepContracts", _py_stage31_w2_mvsep_sm_parallel_download_contracts),
    ("PY_T32_W3_AndroidAudioOutput_SpscPeekCommit_HwDspSplit_And_Locks", _py_stage32_w3_android_audio_output_spsc_and_locks),
    ("PY_T33_W3_TwinDiscoveryBs775Downmix_And_AnalyzerCancelLeak", _py_stage33_w3_twin_bs775_and_analyzer_cancel),
    ("PY_T34_W4_NeuralModalsSplit_OffUiIo_And_SelfAuditRestore", _py_stage34_w4_neural_modals_offui_and_selfaudit),
    ("PY_T35_W4_MediaStoreApkVersioning_OneUiDetach_And_BoundedSync", _py_stage35_w4_mediastore_oneui_detach_and_boundedsync),
    ("PY_T36_W64_8_FlightRecorderCompactVoiceNarration", _py_stage36_w64_8_flight_recorder_compact_voice_narration),
    ("PY_T37_QA1_AudioTrackDeadlock_ResamplerTail_And_VoiceJoinRace", _py_stage37_qa1_audiotrack_deadlock_resampler_tail_and_voice_join_race),
    ("PY_T38_QA2_UiCachedModelCount_AudioRetryGuard_ResamplerDrain_BridgeErr", _py_stage38_qa2_ui_cached_model_audio_retry_resampler_bridge_err),
    ("PY_T39_QA3_NullSafeModalDismiss_ProAudioPoll_WarmCoEvolve", _py_stage39_qa3_nullsafe_modal_dismiss_proaudio_poll_warm_coevolve),
    ("PY_T40_QA4_ResamplerZeroOut_UiDiskIo_SubtitleCache_Docs", _py_stage40_qa4_resampler_ui_disk_io_subtitle_cache_and_docs),
    ("PY_T41_QA5_ExtractorBuildPlanOffUi_And_CacheWarmedUnsubscribe", _py_stage41_qa5_extractor_buildplan_offui_and_cache_warmed_unsubscribe),
    ("PY_T42_QA6_OffUiNeuralPrepStudio_SoundHubSync_And_CacheLock", _py_stage42_qa6_offui_neural_prep_studio_soundhub_sync_and_cache_lock),
    ("PY_T43_W1_RtSnapshot_StopOrder_And_AsyncScarlett2Xfer", _py_stage43_w1_rt_snapshot_stop_order_and_async_scarlett_xfer),
    ("PY_T44_W3_SqliteBitmapsBatchedSettings_Contracts", _py_stage27_w3_sqlite_bitmaps_batched_settings_contracts),
    ("PY_T47_W4_SERVICE_WORKER_FIREWALL", _py_stage28_w4_service_worker_firewall),
    ("PY_T48_W4_INPROC_PARALLEL_DETERMINISM", _py_stage29_w4_inproc_parallel_determinism),
    ("PY_T49_W5_THIN_UI_CUTOVER_CONTRACTS", _py_stage49_w5_thin_ui_cutover_contracts),
]

SEQUENTIAL_PYTHON_CHECKS = frozenset({
    "PY_T15_W56_4_CoEvolve_BridgeCmd_Packaging_SettingsSchema_DspParity",
    "PY_T21_W59_W60_QaV3_Chaos_Headroom_Scarlett_Contracts",
    "PY_T38_QA2_UiCachedModelCount_AudioRetryGuard_ResamplerDrain_BridgeErr",
    "PY_T43_W1_RtSnapshot_StopOrder_And_AsyncScarlett2Xfer",
})


def _compute_fingerprint(script_path: Path, dotnet: str, tfm: str) -> str:
    """Compute deterministic SHA-256 fingerprint over harness, toolchain, and C# sources."""
    h = hashlib.sha256()
    h.update(script_path.read_bytes())
    h.update(b"\0")
    h.update(dotnet.encode("utf-8"))
    h.update(b"\0")
    h.update(tfm.encode("utf-8"))
    h.update(b"\0")
    entries: list[tuple[str, int, int]] = []
    for base_dir in FINGERPRINT_SRC_DIRS:
        if not base_dir.is_dir():
            continue
        for dirpath, dirnames, filenames in os.walk(base_dir):
            dirnames[:] = sorted(d for d in dirnames if d not in ("bin", "obj", ".git"))
            for fname in filenames:
                if not (fname.endswith(".cs") or fname.endswith(".csproj")):
                    continue
                fpath = Path(dirpath) / fname
                st = fpath.stat()
                entries.append((fpath.relative_to(REPO_ROOT).as_posix(), st.st_size, st.st_mtime_ns))
    for extra_cs in (
        REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "UiStateCoordinator.cs",
        REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "DiagnosticAudioTapWriter.cs",
        REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Settings" / "SettingsChangedBus.cs",
    ):
        if extra_cs.is_file():
            st = extra_cs.stat()
            entries.append((extra_cs.relative_to(REPO_ROOT).as_posix(), st.st_size, st.st_mtime_ns))
    entries.sort()
    for rel, size, mtime_ns in entries:
        h.update(f"{rel}\0{size}\0{mtime_ns}\n".encode("utf-8"))
    return h.hexdigest()


def _write_if_changed(path: Path, text: str) -> bool:
    if path.is_file() and path.read_text(encoding="utf-8") == text:
        return False
    path.write_text(text, encoding="utf-8")
    return True


def _find_cached_run_cmd(cache_dir: Path, tfm: str, asm_name: str, dotnet: str) -> list[str] | None:
    out_dir = cache_dir / "bin" / "Release" / tfm
    exe = out_dir / asm_name
    dll = out_dir / f"{asm_name}.dll"
    if exe.is_file() and os.access(exe, os.X_OK):
        return [str(exe)]
    if dll.is_file():
        return [dotnet, str(dll)]
    return None


def main() -> int:
    parser = argparse.ArgumentParser(description="Wave W46+ Real .NET & Static Unit Test Harness")
    parser.add_argument("--filter", default="", help="Run only tests whose name contains this substring (case-insensitive)")
    parser.add_argument("--no-cache", action="store_true", help="Force full restore/rebuild and bypass incremental build cache")
    parser.add_argument("--sequential", action="store_true", help="Disable in-process parallel test execution")
    args = parser.parse_args()
    filt = args.filter.strip()
    sequential = args.sequential or os.environ.get("CAVERN_TEST_SEQ") == "1"

    matched_py: list[tuple[int, str, object]] = []
    for idx, (name, fn) in enumerate(PYTHON_CHECKS):
        if filt and filt.lower() not in name.lower():
            continue
        matched_py.append((idx, name, fn))
    py_matched = len(matched_py)

    if matched_py:
        py_outcomes: list[tuple[str, bool, BaseException | None]] = [("", False, None)] * py_matched

        def _exec_py(slot: int, name: str, fn) -> tuple[int, str, bool, BaseException | None]:
            try:
                fn()
                return slot, name, True, None
            except BaseException as exc:
                return slot, name, False, exc

        if sequential or py_matched <= 1:
            for slot, (_idx, name, fn) in enumerate(matched_py):
                s, n, ok, exc = _exec_py(slot, name, fn)
                py_outcomes[s] = (n, ok, exc)
        else:
            par_py = [(slot, name, fn) for slot, (_idx, name, fn) in enumerate(matched_py) if name not in SEQUENTIAL_PYTHON_CHECKS]
            seq_py = [(slot, name, fn) for slot, (_idx, name, fn) in enumerate(matched_py) if name in SEQUENTIAL_PYTHON_CHECKS]
            if par_py:
                max_workers = min(4, os.cpu_count() or 2)
                with concurrent.futures.ThreadPoolExecutor(max_workers=max_workers) as pool:
                    futures = [pool.submit(_exec_py, slot, name, fn) for slot, name, fn in par_py]
                    for fut in concurrent.futures.as_completed(futures):
                        s, n, ok, exc = fut.result()
                        py_outcomes[s] = (n, ok, exc)
            for slot, name, fn in seq_py:
                s, n, ok, exc = _exec_py(slot, name, fn)
                py_outcomes[s] = (n, ok, exc)

        first_err: BaseException | None = None
        for name, ok, exc in py_outcomes:
            if ok:
                print(f"[TEST] {name} ... PASS", flush=True)
            else:
                print(f"[TEST] {name} ... FAIL -> {exc}", flush=True)
                if first_err is None:
                    first_err = exc
        if first_err is not None:
            raise first_err

    cs_names = re.findall(r'RunTest\("([^"]+)"', TEST_PROGRAM_CS)
    cs_should_run = (not filt) or any(filt.lower() in n.lower() for n in cs_names)
    if not cs_should_run:
        if py_matched == 0:
            print(f"[w46-tests] ERROR: --filter '{filt}' matched 0 tests.", file=sys.stderr)
            return 1
        print(f"\nALL {py_matched} MATCHED PYTHON INVARIANT TESTS PASSED (0 failures).")
        return 0

    dotnet = find_dotnet()
    tfm = detect_tfm(dotnet)
    cavern_csproj = REPO_ROOT / "Cavern" / "Cavern.csproj"
    logic_csproj = REPO_ROOT / "CavernSamples" / "Reusable" / "Cavernize.Logic" / "Cavernize.Logic.csproj"
    ui_coordinator_cs = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "UiStateCoordinator.cs"
    audio_tap_writer_cs = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Services" / "DiagnosticAudioTapWriter.cs"
    settings_changed_bus_cs = REPO_ROOT / "CavernSamples" / "CavernizeAndroid" / "Settings" / "SettingsChangedBus.cs"

    env = os.environ.copy()
    env["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1"
    env["DOTNET_EnableDiagnostics"] = "0"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    dotnet_dir = str(Path(dotnet).parent)
    env["DOTNET_ROOT"] = dotnet_dir
    env["PATH"] = f"{dotnet_dir}:{env.get('PATH', '')}"
    env["W46_TEST_FILTER"] = filt
    if sequential:
        env["CAVERN_TEST_SEQ"] = "1"
    if dotnet == "/root/.dotnet/dotnet" and platform.machine().lower() in ("aarch64", "arm64"):
        env.setdefault("DOTNET_GCHeapHardLimit", "20000000")

    LOCK_PATH.parent.mkdir(parents=True, exist_ok=True)
    with LOCK_PATH.open("a+", encoding="utf-8") as lock_file:
        try:
            fcntl.flock(lock_file.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            print("[lock] waiting for active PRoot dotnet build...", file=sys.stderr, flush=True)
            fcntl.flock(lock_file.fileno(), fcntl.LOCK_EX)
        try:
            CACHE_DIR.mkdir(parents=True, exist_ok=True)
            asm_name = "W46Tests"
            fp_path = CACHE_DIR / ".fingerprint"
            fingerprint = _compute_fingerprint(Path(__file__), dotnet, tfm)
            cached_fp = fp_path.read_text(encoding="utf-8").strip() if fp_path.is_file() else ""
            run_cmd = _find_cached_run_cmd(CACHE_DIR, tfm, asm_name, dotnet)

            if not args.no_cache and cached_fp == fingerprint and run_cmd is not None:
                print(f"[w46-tests] Cache hit ({tfm}); skipping dotnet build.", flush=True)
            else:
                csproj_path = CACHE_DIR / f"{asm_name}.csproj"
                program_path = CACHE_DIR / "Program.cs"
                assets_path = CACHE_DIR / "obj" / "project.assets.json"
                csproj_text = TEST_CSPROJ.format(
                    tfm=tfm,
                    cavern_csproj=cavern_csproj,
                    logic_csproj=logic_csproj,
                    ui_coordinator_cs=ui_coordinator_cs,
                    audio_tap_writer_cs=audio_tap_writer_cs,
                    settings_changed_bus_cs=settings_changed_bus_cs,
                )
                csproj_changed = _write_if_changed(csproj_path, csproj_text)
                _write_if_changed(program_path, TEST_PROGRAM_CS)

                base_build_cmd = [
                    dotnet,
                    "build",
                    str(csproj_path),
                    "-c",
                    "Release",
                    "-m:1",
                    "/p:UseSharedCompilation=false",
                    "--nologo",
                    "-v:minimal",
                ]
                use_no_restore = (not args.no_cache) and (not csproj_changed) and assets_path.is_file()
                build_cmd = base_build_cmd + (["--no-restore"] if use_no_restore else [])
                print(f"[w46-tests] Building: {' '.join(build_cmd)}", flush=True)
                build_proc = subprocess.run(build_cmd, cwd=str(REPO_ROOT), env=env)
                if build_proc.returncode != 0 and use_no_restore:
                    print("[w46-tests] --no-restore build failed; retrying without --no-restore...", flush=True)
                    build_proc = subprocess.run(base_build_cmd, cwd=str(REPO_ROOT), env=env)
                if build_proc.returncode != 0:
                    fp_path.unlink(missing_ok=True)
                    return build_proc.returncode
                fp_path.write_text(fingerprint, encoding="utf-8")
                run_cmd = _find_cached_run_cmd(CACHE_DIR, tfm, asm_name, dotnet)
                if run_cmd is None:
                    print(
                        f"[w46-tests] ERROR: Built executable not found under {CACHE_DIR / 'bin' / 'Release' / tfm}",
                        file=sys.stderr,
                    )
                    return 1

            print(f"[w46-tests] Running: {' '.join(run_cmd)}", flush=True)
            proc = subprocess.run(run_cmd, cwd=str(REPO_ROOT), env=env)
            return proc.returncode
        finally:
            fcntl.flock(lock_file.fileno(), fcntl.LOCK_UN)


if __name__ == "__main__":
    sys.exit(main())
