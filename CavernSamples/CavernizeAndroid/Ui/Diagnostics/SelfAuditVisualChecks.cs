using System.Diagnostics;
using System.Text.RegularExpressions;

using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Diagnostics;

internal sealed class UiAuditAccumulator {
    public int ViewsInspected;
    public int ButtonsInspected;
    public int SelectorsInspected;
    public readonly List<string> Failures = [];
    public readonly List<string> Warnings = [];
}

/// <summary>
/// Real Android Choreographer vsync frame sampler measuring inter-frame gaps and dropped frames (&gt; 20 ms)
/// over a bounded observation window on the UI thread.
/// </summary>
sealed class UiFrameJankSampler : Java.Lang.Object, Choreographer.IFrameCallback {
    readonly TaskCompletionSource<(long firstFrameMs, double worstFrameMs, int droppedFrames)> tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly long startTimestamp;
    readonly int targetFrames;
    long prevFrameNanos;
    long firstFrameElapsedMs = -1;
    double worstGapMs;
    int droppedFrames;
    int framesSeen;
    bool finished;

    public UiFrameJankSampler(long startTimestamp, int targetFrames = 3) {
        this.startTimestamp = startTimestamp;
        this.targetFrames = Math.Max(1, targetFrames);
    }

    public Task<(long firstFrameMs, double worstFrameMs, int droppedFrames)> Task => tcs.Task;

    public void StartOnUiThread() {
        Choreographer.Instance?.PostFrameCallback(this);
    }

    public void DoFrame(long frameTimeNanos) {
        if (finished) {
            return;
        }
        framesSeen++;
        if (firstFrameElapsedMs < 0) {
            firstFrameElapsedMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        } else {
            double gapMs = (frameTimeNanos - prevFrameNanos) / 1_000_000.0;
            if (gapMs > worstGapMs) {
                worstGapMs = gapMs;
            }
            if (gapMs > 20.5) { // Missed 60 Hz frame budget (16.67 ms + jitter margin)
                droppedFrames += Math.Max(1, (int)Math.Floor(gapMs / 16.67) - 1);
            }
        }
        prevFrameNanos = frameTimeNanos;

        if (framesSeen >= targetFrames) {
            finished = true;
            tcs.TrySetResult((firstFrameElapsedMs, Math.Round(worstGapMs, 1), droppedFrames));
        } else {
            Choreographer.Instance?.PostFrameCallback(this);
        }
    }
}

/// <summary>
/// Live UI view-tree visual geometry, overflow, clipping, typography/leak checks,
/// and Choreographer transition latency measurement for <see cref="SelfAuditController"/>.
/// </summary>
public sealed class SelfAuditVisualChecks {
    internal static readonly Regex UnformattedPlaceholderRegex = new(@"\{\d+(?::[^}]+)?\}", RegexOptions.Compiled);
    internal static readonly Regex CamelKeyCandidateRegex = new(@"^[A-Z][a-z]+[A-Z][A-Za-z0-9]+$", RegexOptions.Compiled);

    readonly MainUiContext ui;

    public SelfAuditVisualChecks(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal static (string tier, int warnBudgetMs, int stallFailMs) GetUiPerfBudget(string targetName) {
        if (targetName is "NowPlaying:3DStage" or "Modal:AutoEqProfileSelector") {
            return ("Heavy", 350, 800);
        }
        if (targetName is "Tab0:Library" or "Tab1:Sound" or "Tab2:Export" ||
            targetName.StartsWith("NowPlaying:", StringComparison.Ordinal) ||
            targetName.StartsWith("SettingsCat", StringComparison.Ordinal) ||
            targetName is "Modal:BinauralProfileSelector" or "Modal:PerceptualHrtfWizard" or "Modal:NeuralModels"
                or "Modal:AutoVocalMixMatch" or "Modal:Scarlett2i2Controls" or "Modal:StudioBatch"
                or "Modal:OnlineMetadata" or "Modal:TrackSelector" or "Modal:SmartCleanInspector"
                or "Modal:LiveBridgeConfig") {
            return ("Medium", 180, 420);
        }
        return ("Simple", 90, 240);
    }

    internal async Task<(UiPerfSample Sample, bool VsyncSampled)> MeasureUiTransitionAsync(
        string targetName,
        Action uiTransition,
        CancellationToken ct) {
        MainActivity host = ui.Host;
        ct.ThrowIfCancellationRequested();
        long startStamp = Stopwatch.GetTimestamp();
        UiFrameJankSampler sampler = new(startStamp, targetFrames: 3);

        (long uiBlockMs, bool canSampleVsync) = await LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            Stopwatch sw = Stopwatch.StartNew();
            uiTransition();
            sw.Stop();
            bool visible = ui.ShellState.isActivityResumed && !ui.ShellState.uiDestroyed && host.Window?.DecorView?.WindowVisibility == ViewStates.Visible;
            if (visible) {
                sampler.StartOnUiThread();
            }
            return (sw.ElapsedMilliseconds, visible);
        }, 4000).ConfigureAwait(false);

        long firstFrameMs;
        double worstFrameMs;
        int dropped;
        bool vsyncSampled = false;
        if (canSampleVsync) {
            // Wait for 3 real Choreographer vsync frames (bounded timeout if screen turns off mid-audit)
            Task timeoutTask = Task.Delay(350, ct);
            Task completed = await Task.WhenAny(sampler.Task, timeoutTask).ConfigureAwait(false);
            if (completed == sampler.Task) {
                (firstFrameMs, worstFrameMs, dropped) = await sampler.Task.ConfigureAwait(false);
                vsyncSampled = true;
            } else {
                // Screen/vsync paused mid-transition: evaluate using true main-thread block time without adding timeout penalty
                firstFrameMs = uiBlockMs;
                worstFrameMs = uiBlockMs;
                dropped = uiBlockMs > 34 ? (int)(uiBlockMs / 16.67) : 0;
            }
        } else {
            // Headless/background Live Bridge run: Android pauses Choreographer vsync; measure real UI-thread block directly
            firstFrameMs = uiBlockMs;
            worstFrameMs = uiBlockMs;
            dropped = uiBlockMs > 34 ? (int)(uiBlockMs / 16.67) : 0;
        }

        (string tier, int warnBudgetMs, int stallFailMs) = GetUiPerfBudget(targetName);
        string status;
        if (uiBlockMs >= stallFailMs || firstFrameMs >= stallFailMs || (vsyncSampled && worstFrameMs >= 250.0)) {
            status = "STALL";
        } else if (uiBlockMs > warnBudgetMs || firstFrameMs > warnBudgetMs || (vsyncSampled && dropped >= 4)) {
            status = "SLOW";
        } else {
            status = "OK";
        }

        UiPerfSample sample = new() {
            Target = targetName,
            Complexity = tier,
            BudgetMs = warnBudgetMs,
            UiThreadBlockMs = uiBlockMs,
            FirstFrameMs = firstFrameMs,
            WorstFrameMs = worstFrameMs,
            DroppedFrames = dropped,
            Status = status
        };
        return (sample, vsyncSampled);
    }

    internal void AuditViewTree(View root, string scopeName, UiAuditAccumulator acc, bool checkZeroSize) {
        if (root == null) {
            return;
        }
        MainActivity host = ui.Host;
        int minButtonPx = ui.Shell.Helpers.Dp(24);
        int overflowTolPx = Math.Max(2, ui.Shell.Helpers.Dp(2));
        int overlapTolPx = Math.Max(3, ui.Shell.Helpers.Dp(4));
        int alignTolPx = Math.Max(4, ui.Shell.Helpers.Dp(5));
        int hardClipTolPx = Math.Max(4, ui.Shell.Helpers.Dp(4));
        int rootW = root.Width > 0 ? root.Width : (host.Resources?.DisplayMetrics?.WidthPixels ?? 1080);
        int[] rootLoc = new int[2];
        root.GetLocationOnScreen(rootLoc);
        int rootLeft = rootLoc[0];
        int rootRight = rootLeft + rootW;
        int[] loc = new int[2];
        View activeTabContainer = (ui.ShellState.tabContainers != null && ui.ShellState.activeTab >= 0 && ui.ShellState.activeTab < ui.ShellState.tabContainers.Length)
            ? ui.ShellState.tabContainers[ui.ShellState.activeTab]
            : null;

        void Walk(View v, int depth, bool inHScroll, bool inVScroll, int parentLeft, int parentRight, float cumScaleX) {
            if (v == null || depth > 24 || v.Visibility != ViewStates.Visible) {
                return;
            }
            if (activeTabContainer != null && ui.ShellState.tabContainers != null && v != activeTabContainer) {
                for (int ti = 0; ti < ui.ShellState.tabContainers.Length; ti++) {
                    if (ti != ui.ShellState.activeTab && ReferenceEquals(v, ui.ShellState.tabContainers[ti])) {
                        return;
                    }
                }
            }
            acc.ViewsInspected++;

            float nextScaleX = cumScaleX * (float.IsFinite(v.ScaleX) && v.ScaleX > 0.01f ? v.ScaleX : 1f);
            v.GetLocationOnScreen(loc);
            int vx = loc[0];
            int vy = loc[1];
            int vw = v.Width;
            int vh = v.Height;
            int scaledW = vw > 0 ? Math.Max(0, (int)Math.Round(vw * nextScaleX)) : 0;

            if (v is OneUiInlineSelector) {
                acc.SelectorsInspected++;
            }

            // Horizontal overflow outside HorizontalScrollView (catches clipped transport/action buttons)
            if (!inHScroll && vw > 0 && vh > 0 && rootW > 0) {
                int vRight = vx + scaledW;
                if (vRight > rootRight + overflowTolPx || vx < rootLeft - overflowTolPx) {
                    string label = v is TextView tvOv ? TruncateAuditText(tvOv.Text) : v.GetType().Name;
                    acc.Failures.Add($"{scopeName}: horizontal screen overflow on {v.GetType().Name} '{label}' (x={vx}, right={vRight}, rootRight={rootRight})");
                } else if (parentRight > parentLeft && (vRight > parentRight + overflowTolPx || vx < parentLeft - overflowTolPx)) {
                    if (v.Parent is ViewGroup pVg && pVg.ClipChildren) {
                        string label = v is TextView tvOv ? TruncateAuditText(tvOv.Text) : v.GetType().Name;
                        acc.Warnings.Add($"{scopeName}: parent horizontal clip on {v.GetType().Name} '{label}' (right={vRight} > parentRight={parentRight})");
                    }
                }
            }

            if (v is TextView tv) {
                string txt = tv.Text ?? "";
                if (!string.IsNullOrEmpty(txt)) {
                    // Check raw unformatted placeholders like "{0}" or "{1:0.0}"
                    if (UnformattedPlaceholderRegex.IsMatch(txt)) {
                        acc.Failures.Add($"{scopeName}: unformatted placeholder in '{TruncateAuditText(txt)}'");
                    }
                    // Check NaN / Infinity leaks (whole token)
                    if (txt.Contains("NaN", StringComparison.Ordinal) || txt.Contains("Infinity", StringComparison.Ordinal)) {
                        acc.Failures.Add($"{scopeName}: NaN/Infinity text leak in '{TruncateAuditText(txt)}'");
                    }
                    // Check raw leaked AndroidStrings PascalCase key (e.g. "CloudLogUploadBtn")
                    string trimmed = txt.Trim();
                    if (trimmed.Length >= 8 && CamelKeyCandidateRegex.IsMatch(trimmed) && AndroidStrings.IsKnownKey(trimmed)) {
                        acc.Failures.Add($"{scopeName}: untranslated string key '{trimmed}'");
                    }
                    // Check zero-size non-empty TextView on laid-out screens
                    if (checkZeroSize && (vw <= 0 || vh <= 0)) {
                        acc.Warnings.Add($"{scopeName}: zero-size visible TextView '{TruncateAuditText(txt)}'");
                    }
                    // Check hard-clipped single-line TextView without ellipsize (prefer cached Layout.GetLineWidth(0) over HarfBuzz MeasureText)
                    if (vw > 0 && tv.MaxLines == 1 && tv.Ellipsize == null && v is not EditText) {
                        float textWidth = (tv.Layout != null && tv.Layout.LineCount > 0)
                            ? tv.Layout.GetLineWidth(0)
                            : (tv.Paint != null ? tv.Paint.MeasureText(txt) : 0f);
                        float meas = textWidth + tv.CompoundPaddingLeft + tv.CompoundPaddingRight;
                        if (float.IsFinite(meas) && meas > vw + hardClipTolPx) {
                            acc.Warnings.Add($"{scopeName}: hard-clipped text in {v.GetType().Name} '{TruncateAuditText(txt)}' (meas={(int)Math.Ceiling(meas)}px > w={vw}px)");
                        }
                    }
                    // Check ellipsized Button text (action buttons must not truncate labels)
                    if (v is Button && v is not CompoundButton && tv.Layout != null) {
                        int ellSum = 0;
                        int lc = tv.Layout.LineCount;
                        for (int li = 0; li < lc; li++) {
                            ellSum += tv.Layout.GetEllipsisCount(li);
                        }
                        if (ellSum > 0) {
                            acc.Warnings.Add($"{scopeName}: ellipsized Button '{TruncateAuditText(txt)}' (ell={ellSum})");
                        }
                    }
                }
            }

            if (v is Button btn && btn is not CompoundButton) {
                acc.ButtonsInspected++;
                if (vh > 0 && (vh < minButtonPx || vw < minButtonPx)) {
                    acc.Failures.Add($"{scopeName}: crushed button touch target '{TruncateAuditText(btn.Text)}' ({vw}x{vh}px < {minButtonPx}px)");
                }
                if (checkZeroSize && (vw <= 0 || vh <= 0)) {
                    acc.Warnings.Add($"{scopeName}: zero-size visible button '{TruncateAuditText(btn.Text)}'");
                }
                if (btn.Clickable && btn.Enabled && !btn.HasOnClickListeners) {
                    acc.Warnings.Add($"{scopeName}: button without click listener '{TruncateAuditText(btn.Text)}'");
                }
            }

            // Detect horizontal LinearLayouts with >=2 visible Buttons missing BaselineAligned = false (BL-013),
            // sibling overlap, and vertical center-Y alignment drift
            if (v is LinearLayout ll) {
                bool isHoriz = ll.Orientation == Orientation.Horizontal;
                if (isHoriz && ll.BaselineAligned) {
                    int visBtnCount = 0;
                    for (int i = 0; i < ll.ChildCount; i++) {
                        View ch = ll.GetChildAt(i);
                        if (ch is Button b && b is not CompoundButton && b.Visibility == ViewStates.Visible) {
                            visBtnCount++;
                        }
                    }
                    if (visBtnCount >= 2) {
                        acc.Warnings.Add($"{scopeName}: horizontal button row missing BaselineAligned=false ({visBtnCount} btns)");
                    }
                }
                int prevRight = int.MinValue;
                int prevBottom = int.MinValue;
                int firstBtnCenterY = int.MinValue;
                for (int i = 0; i < ll.ChildCount; i++) {
                    View ch = ll.GetChildAt(i);
                    if (ch == null || ch.Visibility != ViewStates.Visible || ch.Width <= 0 || ch.Height <= 0) {
                        continue;
                    }
                    // Use unscaled layout coordinates (Left/Right/Top/Bottom + translation) so ancestor modal
                    // scale-in animations never produce phantom sibling overlaps while real negative-margin overlaps are caught.
                    int chLeft = ch.Left + (int)Math.Round(ch.TranslationX);
                    int chRight = ch.Right + (int)Math.Round(ch.TranslationX);
                    int chTop = ch.Top + (int)Math.Round(ch.TranslationY);
                    int chBottom = ch.Bottom + (int)Math.Round(ch.TranslationY);
                    if (isHoriz) {
                        if (prevRight != int.MinValue && chLeft < prevRight - overlapTolPx) {
                            acc.Failures.Add($"{scopeName}: overlapping horizontal siblings in LinearLayout (overlap={prevRight - chLeft}px)");
                        }
                        prevRight = Math.Max(prevRight, chRight);
                        if (ch is Button && ch is not CompoundButton) {
                            int cy = (chTop + chBottom) / 2;
                            if (firstBtnCenterY == int.MinValue) {
                                firstBtnCenterY = cy;
                            } else if (Math.Abs(cy - firstBtnCenterY) > alignTolPx) {
                                acc.Warnings.Add($"{scopeName}: misaligned horizontal button row (dy={Math.Abs(cy - firstBtnCenterY)}px)");
                            }
                        }
                    } else {
                        if (prevBottom != int.MinValue && chTop < prevBottom - overlapTolPx) {
                            acc.Failures.Add($"{scopeName}: overlapping vertical siblings in LinearLayout (overlap={prevBottom - chTop}px)");
                        }
                        prevBottom = Math.Max(prevBottom, chBottom);
                    }
                }
            }

            if (v is ViewGroup vg) {
                bool nextHScroll = inHScroll || v is HorizontalScrollView;
                bool nextVScroll = inVScroll || v is ScrollView || v is AbsListView;
                int nextPLeft = vw > 0 ? vx : parentLeft;
                int nextPRight = scaledW > 0 ? vx + scaledW : parentRight;
                for (int i = 0; i < vg.ChildCount; i++) {
                    Walk(vg.GetChildAt(i), depth + 1, nextHScroll, nextVScroll, nextPLeft, nextPRight, nextScaleX);
                }
            }
        }

        Walk(root, 0, inHScroll: false, inVScroll: false, parentLeft: rootLeft, parentRight: rootRight, cumScaleX: 1f);
    }

    internal static string TruncateAuditText(string s) {
        if (string.IsNullOrEmpty(s)) {
            return "";
        }
        string oneLine = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return oneLine.Length <= 38 ? oneLine : oneLine[..38] + "...";
    }
}
