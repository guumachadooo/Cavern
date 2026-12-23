using System.Diagnostics;
using System.Text.Json;

using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

using MemoryStream = System.IO.MemoryStream;

namespace CavernizeAndroid.Ui.Diagnostics;

/// <summary>
/// UI tree snapshot, layout enforcement, drawable/visual inspection, animation settling,
/// and downscaled screenshot + BT.709 luma-grid capture for Live Bridge and Self-Audit.
/// </summary>
public sealed class LiveBridgeUiInspector {
    readonly MainUiContext ui;

    public LiveBridgeUiInspector(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    internal List<View> GetInspectableUiRoots(bool includeDialogs = true) {
        MainActivity host = ui.Host;
        List<View> roots = [];
        if (includeDialogs) {
            IReadOnlyList<Dialog> dlgs = OneUiModalDialog.GetActiveDialogs();
            for (int i = dlgs.Count - 1; i >= 0; i--) {
                View dv = dlgs[i]?.Window?.DecorView;
                if (dv != null) {
                    roots.Add(dv);
                }
            }
        }
        View mainRoot = ui.ShellState.rootFrameHost ?? host.Window?.DecorView;
        if (mainRoot != null) {
            roots.Add(mainRoot);
        }
        return roots;
    }

    internal void EnsureRootLaidOut() {
        MainActivity host = ui.Host;
        View root = ui.ShellState.rootFrameHost ?? host.Window?.DecorView;
        if (root == null) {
            return;
        }
        int w = root.Width;
        int h = root.Height;
        if (w <= 0 || h <= 0) {
            return;
        }
        bool needsLayout = root.IsLayoutRequested ||
            (ui.ShellState.rootLayoutHost != null && ui.ShellState.rootLayoutHost.IsLayoutRequested) ||
            (ui.ShellState.workspaceChromeHost != null && ui.ShellState.workspaceChromeHost.Visibility == ViewStates.Visible && ui.ShellState.workspaceChromeHost.Height <= 0);
        if (!needsLayout) {
            return;
        }
        int wSpec = View.MeasureSpec.MakeMeasureSpec(w, MeasureSpecMode.Exactly);
        int hSpec = View.MeasureSpec.MakeMeasureSpec(h, MeasureSpecMode.Exactly);
        root.Measure(wSpec, hSpec);
        root.Layout(root.Left, root.Top, root.Left + w, root.Top + h);
    }

    internal void EnsureTabLaidOut(int tabIdx) {
        MainActivity host = ui.Host;
        EnsureRootLaidOut();
        if (ui.ShellState.tabContainers == null || tabIdx < 0 || tabIdx >= ui.ShellState.tabContainers.Length) {
            return;
        }
        View tab = ui.ShellState.tabContainers[tabIdx];
        if (tab == null || tab.Visibility != ViewStates.Visible) {
            return;
        }
        if (tab.Width > 0 && tab.Height > 0) {
            return;
        }
        View hostView = (tab.Parent as View) ?? ui.ShellState.rootFrameHost ?? host.Window?.DecorView;
        int w = hostView?.Width ?? 0;
        int h = hostView?.Height ?? 0;
        if (w <= 0 || h <= 0) {
            return;
        }
        int wSpec = View.MeasureSpec.MakeMeasureSpec(w, MeasureSpecMode.Exactly);
        int hSpec = View.MeasureSpec.MakeMeasureSpec(h, MeasureSpecMode.Exactly);
        tab.Measure(wSpec, hSpec);
        tab.Layout(0, 0, w, h);
    }

    internal static (int? bgArgb, float? cornerRadDp, bool customBg) InspectDrawableVisuals(Drawable bg, float density) {
        if (bg == null) {
            return (null, null, false);
        }
        if (bg is ColorDrawable cd) {
            int argb = cd.Color.ToArgb();
            return (Color.GetAlphaComponent(argb) > 0 ? argb : null, null, false);
        }
        if (bg is GradientDrawable gd) {
            int? col = null;
            try {
                if (gd.Color != null) {
                    int c = gd.Color.DefaultColor;
                    if (Color.GetAlphaComponent(c) > 0) {
                        col = c;
                    }
                }
                if (!col.HasValue) {
                    int[] cols = gd.GetColors();
                    if (cols != null && cols.Length > 0) {
                        int c0 = cols[0];
                        int c1 = cols[^1];
                        int a = (Color.GetAlphaComponent(c0) + Color.GetAlphaComponent(c1)) / 2;
                        if (a > 0) {
                            int r = (Color.GetRedComponent(c0) + Color.GetRedComponent(c1)) / 2;
                            int g = (Color.GetGreenComponent(c0) + Color.GetGreenComponent(c1)) / 2;
                            int b = (Color.GetBlueComponent(c0) + Color.GetBlueComponent(c1)) / 2;
                            col = Color.Argb(a, r, g, b);
                        }
                    }
                }
            } catch {
                // Ignore drawable color lookup edge cases
            }
            float? rad = null;
            try {
                float rPx = gd.CornerRadius;
                if (float.IsFinite(rPx) && rPx > 0.5f && density > 0f) {
                    rad = (float)Math.Round(rPx / density, 1);
                }
            } catch {
                // Ignore
            }
            return (col, rad, false);
        }
        if (bg is LayerDrawable ld && ld.NumberOfLayers > 0) {
            int? col = null;
            float? rad = null;
            bool hasCustom = false;
            int limit = Math.Min(ld.NumberOfLayers, 4);
            for (int i = 0; i < limit; i++) {
                // RippleDrawable inherits LayerDrawable and stores an opaque white mask at Android.Resource.Id.Mask;
                // never report the ripple hit mask as the visible background color.
                if (ld.GetId(i) == Android.Resource.Id.Mask) {
                    continue;
                }
                (int? lc, float? lr, bool lCustom) = InspectDrawableVisuals(ld.GetDrawable(i), density);
                col ??= lc;
                rad ??= lr;
                hasCustom |= lCustom;
                if (col.HasValue && rad.HasValue) {
                    break;
                }
            }
            return (col, rad, !col.HasValue && hasCustom);
        }
        if (bg is DrawableWrapper dw && dw.Drawable != null) {
            return InspectDrawableVisuals(dw.Drawable, density);
        }
        return (null, null, true);
    }

    internal static string GetScrollAxisTag(View v) => v switch {
        HorizontalScrollView => "h",
        ScrollView => "v",
        AbsListView => "v",
        _ => v.GetType().Name.Contains("Scroll", StringComparison.OrdinalIgnoreCase)
            ? (v.GetType().Name.Contains("Horizontal", StringComparison.OrdinalIgnoreCase) ? "h" : "v")
            : null
    };

    internal static string GetEllipsizeModeTag(TextUtils.TruncateAt ellipsize) {
        if (ellipsize == null) {
            return null;
        }
        if (ellipsize == TextUtils.TruncateAt.End) return "end";
        if (ellipsize == TextUtils.TruncateAt.Middle) return "middle";
        if (ellipsize == TextUtils.TruncateAt.Start) return "start";
        if (ellipsize == TextUtils.TruncateAt.Marquee) return "marquee";
        return ellipsize.ToString()?.ToLowerInvariant();
    }

    public Task<string> DumpUiTreeJsonAsync(int maxDepth, bool includeGeometry) =>
        LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            EnsureTabLaidOut(ui.ShellState.activeTab);
            object snap = BuildUiTreeSnapshotObject(maxDepth, includeGeometry);
            return JsonSerializer.Serialize(snap, new JsonSerializerOptions {
                WriteIndented = !includeGeometry,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
        });

    internal object BuildUiTreeSnapshotObject(
        int maxDepth,
        bool includeGeometry,
        View rootOverride = null,
        int? overrideDispX = null,
        int? overrideDispY = null,
        int? overrideDispW = null,
        int? overrideDispH = null,
        float? overrideFontScale = null,
        bool includeDialogs = true) {
        MainActivity host = ui.Host;
        Stopwatch walkSw = Stopwatch.StartNew();
        int nodes = 0;
        const int maxNodes = 480;
        float density = Math.Max(0.75f, host.Resources?.DisplayMetrics?.Density ?? 3f);
        float fontScale = overrideFontScale ?? Math.Max(0.5f, host.Resources?.Configuration?.FontScale ?? 1f);
        int screenW = host.Resources?.DisplayMetrics?.WidthPixels ?? 1080;
        int screenH = host.Resources?.DisplayMetrics?.HeightPixels ?? 2400;
        View mainRoot = rootOverride ?? ui.ShellState.rootFrameHost ?? host.Window?.DecorView;
        int dispX = overrideDispX ?? 0;
        int dispY = overrideDispY ?? 0;
        int dispW = overrideDispW ?? (mainRoot != null && mainRoot.Width > 0 ? mainRoot.Width : screenW);
        int dispH = overrideDispH ?? (mainRoot != null && mainRoot.Height > 0 ? mainRoot.Height : screenH);
        int[] locBuf = new int[2];

        View activeTabContainer = (ui.ShellState.tabContainers != null && ui.ShellState.activeTab >= 0 && ui.ShellState.activeTab < ui.ShellState.tabContainers.Length)
            ? ui.ShellState.tabContainers[ui.ShellState.activeTab]
            : null;

        object Walk(View v, int depth, float cumScaleX, float cumScaleY) {
            if (v == null || nodes >= maxNodes) {
                return null;
            }
            float nextScaleX = cumScaleX * (float.IsFinite(v.ScaleX) && v.ScaleX > 0.01f ? v.ScaleX : 1f);
            float nextScaleY = cumScaleY * (float.IsFinite(v.ScaleY) && v.ScaleY > 0.01f ? v.ScaleY : 1f);
            if (activeTabContainer != null && ui.ShellState.tabContainers != null && v != activeTabContainer) {
                for (int ti = 0; ti < ui.ShellState.tabContainers.Length; ti++) {
                    if (ti != ui.ShellState.activeTab && ReferenceEquals(v, ui.ShellState.tabContainers[ti])) {
                        return null;
                    }
                }
            }
            nodes++;
            string txt = v is TextView tvRaw ? (tvRaw.Text ?? "") : "";
            string txtEmit = txt.Length > 100 ? txt[..100] + "..." : txt;
            string cd = v.ContentDescription ?? "";
            bool isClickable = v.Clickable && v.Enabled;
            bool? isChecked = v is CompoundButton cb ? cb.Checked : null;
            int? progress = v is SeekBar sb ? sb.Progress : (v is OneUiWaveMediaSeekBar osb ? osb.Progress : null);
            int? selectedIdx = v is OneUiInlineSelector sel ? sel.SelectedIndex : null;

            int? x = null;
            int? y = null;
            string scrollAxis = null;
            string orient = null;
            bool? baselineAligned = null;
            bool? clipCh = null;
            int? ell = null;
            string ellMode = null;
            int? maxL = null;
            int? measW = null;
            int? fg = null;
            int? bg = null;
            bool? customBg = null;
            float? sp = null;
            float? radDp = null;
            int[] padDp = null;
            bool? hasClick = null;

            if (includeGeometry) {
                v.GetLocationOnScreen(locBuf);
                x = locBuf[0];
                y = locBuf[1];
                scrollAxis = GetScrollAxisTag(v);
                if (v is LinearLayout ll) {
                    orient = ll.Orientation == Orientation.Horizontal ? "h" : "v";
                    if (ll.Orientation == Orientation.Horizontal && ll.BaselineAligned) {
                        baselineAligned = true;
                    }
                }
                if (v is ViewGroup vgClip && !vgClip.ClipChildren) {
                    clipCh = false;
                }
                if (isClickable && !v.HasOnClickListeners) {
                    hasClick = false;
                }
                bool hasCustomBg;
                (bg, radDp, hasCustomBg) = InspectDrawableVisuals(v.Background, density);
                if (v is OneUiFrostedCapsuleView fc && !bg.HasValue) {
                    Color glaze = fc.GlazeBottomColor ?? fc.GlazeTopColor ?? OneUiTheme.SurfaceFloatingBar;
                    bg = glaze.ToArgb();
                    hasCustomBg = false;
                }
                if (hasCustomBg) {
                    customBg = true;
                }
                if (v is TextView tv) {
                    if (!string.IsNullOrEmpty(txt)) {
                        fg = tv.CurrentTextColor;
                        sp = (float)Math.Round(tv.TextSize / (density * fontScale), 1);
                        ellMode = GetEllipsizeModeTag(tv.Ellipsize);
                        int ml = tv.MaxLines;
                        if (ml is >= 1 and <= 4) {
                            maxL = ml;
                        }
                        Android.Text.Layout layout = tv.Layout;
                        if (layout != null) {
                            int ellSum = 0;
                            int lc = layout.LineCount;
                            for (int li = 0; li < lc; li++) {
                                ellSum += layout.GetEllipsisCount(li);
                            }
                            if (ellSum > 0) {
                                ell = ellSum;
                            }
                        }
                        if (ml == 1 && v.Width > 0 && tv.Paint != null) {
                            float measured = tv.Paint.MeasureText(txt) + tv.CompoundPaddingLeft + tv.CompoundPaddingRight;
                            if (float.IsFinite(measured) && measured > v.Width + 2f) {
                                measW = (int)Math.Ceiling(measured);
                            }
                        }
                    }
                }
                if (v.PaddingLeft > 0 || v.PaddingTop > 0 || v.PaddingRight > 0 || v.PaddingBottom > 0) {
                    if (v is Button || v is LinearLayout || v is FrameLayout) {
                        padDp = [
                            (int)Math.Round(v.PaddingLeft / density),
                            (int)Math.Round(v.PaddingTop / density),
                            (int)Math.Round(v.PaddingRight / density),
                            (int)Math.Round(v.PaddingBottom / density)
                        ];
                    }
                }
            }

            List<object> children = null;
            if (depth < maxDepth && v is ViewGroup vg && vg.ChildCount > 0) {
                children = [];
                for (int i = 0; i < vg.ChildCount && nodes < maxNodes; i++) {
                    View ch = vg.GetChildAt(i);
                    if (ch != null && ch.Visibility == ViewStates.Visible) {
                        bool isInactiveTab = false;
                        if (ui.ShellState.tabContainers != null) {
                            for (int t = 0; t < ui.ShellState.tabContainers.Length; t++) {
                                if (ReferenceEquals(ch, ui.ShellState.tabContainers[t]) && t != ui.ShellState.activeTab) {
                                    isInactiveTab = true;
                                    break;
                                }
                            }
                        }
                        if (isInactiveTab) {
                            continue;
                        }
                        object cNode = Walk(ch, depth + 1, nextScaleX, nextScaleY);
                        if (cNode != null) {
                            children.Add(cNode);
                        }
                    }
                }
            }
            int emitW = includeGeometry ? Math.Max(0, (int)Math.Round(v.Width * nextScaleX)) : v.Width;
            int emitH = includeGeometry ? Math.Max(0, (int)Math.Round(v.Height * nextScaleY)) : v.Height;
            return new {
                type = v.GetType().Name,
                clickable = isClickable ? (bool?)true : null,
                enabled = v.Enabled ? null : (bool?)false,
                hasClick,
                text = string.IsNullOrEmpty(txtEmit) ? null : txtEmit,
                desc = string.IsNullOrEmpty(cd) ? null : cd,
                @checked = isChecked,
                progress,
                selectedIdx,
                x,
                y,
                w = emitW,
                h = emitH,
                scrollAxis,
                orient,
                baselineAligned,
                clipCh,
                ell,
                ellMode,
                maxL,
                measW,
                fg,
                bg,
                customBg,
                sp,
                radDp,
                padDp,
                children = children != null && children.Count > 0 ? children : null
            };
        }

        List<object> dialogTrees = [];
        if (includeDialogs) {
            IReadOnlyList<Dialog> activeDlgs = OneUiModalDialog.GetActiveDialogs();
            for (int i = 0; i < activeDlgs.Count; i++) {
                View dv = activeDlgs[i]?.Window?.DecorView;
                if (dv != null) {
                    dialogTrees.Add(Walk(dv, 0, 1f, 1f));
                }
            }
        }
        object activityTree = mainRoot != null ? Walk(mainRoot, 0, 1f, 1f) : null;
        walkSw.Stop();

        return new {
            schemaVersion = includeGeometry ? 2 : 1,
            activeTab = ui.ShellState.activeTab,
            activeDialogs = dialogTrees.Count,
            dpDensity = includeGeometry ? (float?)Math.Round(density, 2) : null,
            fontScale = includeGeometry ? (float?)Math.Round(fontScale, 2) : null,
            displayRect = includeGeometry ? new { x = dispX, y = dispY, w = dispW, h = dispH, screenW, screenH } : null,
            walkMs = includeGeometry ? (double?)Math.Round(walkSw.Elapsed.TotalMilliseconds, 2) : null,
            nodeCount = nodes,
            designTokens = includeGeometry ? new {
                cardCornerDp = OneUiTheme.EffectiveCardCornerDp,
                buttonCornerDp = OneUiTheme.EffectiveButtonCornerDp,
                tileCornerDp = OneUiTheme.EffectiveTileCornerDp,
                bgScreen = OneUiTheme.BgScreen.ToArgb(),
                surfaceCard = OneUiTheme.SurfaceCard.ToArgb(),
                textPrimary = OneUiTheme.TextPrimary.ToArgb(),
                textSecondary = OneUiTheme.TextSecondary.ToArgb(),
                primary = OneUiTheme.Primary.ToArgb()
            } : null,
            dialogs = dialogTrees.Count > 0 ? dialogTrees : null,
            activity = activityTree
        };
    }

    public Task<string> CaptureUiScreenshotJsonAsync(int maxWidth, int quality) =>
        LiveBridgeHostController.RunOnUiThreadWithTimeoutAsync(ui, () => {
            MainActivity host = ui.Host;
            EnsureTabLaidOut(ui.ShellState.activeTab);
            IReadOnlyList<Dialog> dlgs = OneUiModalDialog.GetActiveDialogs();
            View root = dlgs.Count > 0 ? (dlgs[^1]?.Window?.DecorView?.RootView ?? host.Window?.DecorView?.RootView) : (host.Window?.DecorView?.RootView ?? ui.ShellState.rootFrameHost);
            if (root == null || root.Width <= 0 || root.Height <= 0) {
                return JsonSerializer.Serialize(new { ok = false, error = "Window DecorView not laid out yet." });
            }
            int srcW = root.Width;
            int srcH = root.Height;
            float scale = srcW > maxWidth ? (float)maxWidth / srcW : 1f;
            int dstW = Math.Max(64, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(64, (int)Math.Round(srcH * scale));

            using Bitmap bmp = Bitmap.CreateBitmap(dstW, dstH, Bitmap.Config.Argb8888);
            using Canvas canvas = new(bmp);
            canvas.Scale(scale, scale);
            root.Draw(canvas);

            // Deterministic downsampled BT.709 grayscale grid (48px wide) for zero-dep Golden SSIM visual diff
            int lumaW = 48;
            int lumaH = Math.Clamp((int)Math.Round((double)dstH * lumaW / Math.Max(1, dstW)), 32, 128);
            byte[] lumaBytes = new byte[lumaW * lumaH];
            using (Bitmap small = Bitmap.CreateScaledBitmap(bmp, lumaW, lumaH, true)) {
                int[] pxBuf = new int[lumaW * lumaH];
                small.GetPixels(pxBuf, 0, lumaW, 0, 0, lumaW, lumaH);
                for (int i = 0; i < pxBuf.Length; i++) {
                    int argb = pxBuf[i];
                    int r = (argb >> 16) & 0xFF;
                    int g = (argb >> 8) & 0xFF;
                    int b = argb & 0xFF;
                    int yVal = (int)Math.Round(0.2126 * r + 0.7152 * g + 0.0722 * b);
                    lumaBytes[i] = (byte)Math.Clamp(yVal, 0, 255);
                }
            }

            using MemoryStream ms = new();
            bmp.Compress(Bitmap.CompressFormat.Jpeg, Math.Clamp(quality, 40, 90), ms);
            string b64 = Convert.ToBase64String(ms.ToArray());
            return JsonSerializer.Serialize(new {
                width = dstW,
                height = dstH,
                quality,
                bytes = ms.Length,
                mime = "image/jpeg",
                capturedDialog = dlgs.Count > 0,
                lumaW,
                lumaH,
                lumaB64 = Convert.ToBase64String(lumaBytes),
                imageBase64 = b64
            });
        });

    internal void SettleActiveUiAnimationsForAudit(int? targetTab = null) {
        MainActivity host = ui.Host;
        if (ui.Shell.TabStripAnimator != null) {
            try { ui.Shell.TabStripAnimator.Cancel(); } catch { }
            try { ui.Shell.TabStripAnimator.Dispose(); } catch { }
            ui.Shell.TabStripAnimator = null;
        }
        int settledTab = targetTab ?? ui.ShellState.activeTab;
        if (ui.ShellState.tabContainers != null) {
            for (int i = 0; i < ui.ShellState.tabContainers.Length; i++) {
                View tc = ui.ShellState.tabContainers[i];
                if (tc == null) continue;
                tc.Animate()?.Cancel();
                tc.TranslationX = 0f;
                tc.TranslationY = 0f;
                tc.ScaleX = 1f;
                tc.ScaleY = 1f;
                tc.Alpha = 1f;
                tc.Visibility = i == settledTab ? ViewStates.Visible : ViewStates.Gone;
            }
        }
        if (ui.ShellState.navFrostedHost != null) {
            ui.ShellState.navVisAnimGen++;
            ui.ShellState.navFrostedHost.Animate()?.Cancel();
            bool shouldShowNav = ui.ShellState.isBottomNavVisible;
            ui.ShellState.navFrostedHost.Visibility = shouldShowNav ? ViewStates.Visible : ViewStates.Gone;
            ui.ShellState.navFrostedHost.Alpha = shouldShowNav ? 1f : 0f;
            ui.ShellState.navFrostedHost.TranslationX = 0f;
            ui.ShellState.navFrostedHost.TranslationY = 0f;
            ui.ShellState.navFrostedHost.ScaleX = 1f;
            ui.ShellState.navFrostedHost.ScaleY = 1f;
        }
        if (ui.ShellState.bottomScrimView != null) {
            ui.ShellState.bottomScrimView.Animate()?.Cancel();
            ui.ShellState.bottomScrimView.Visibility = ui.ShellState.isBottomNavVisible ? ViewStates.Visible : ViewStates.Gone;
            ui.ShellState.bottomScrimView.Alpha = ui.ShellState.isBottomNavVisible ? 1f : 0f;
        }
        if (ui.ShellState.tabIndicatorPill != null) {
            ui.ShellState.tabIndicatorPill.Animate()?.Cancel();
            ui.Shell.Navigation.PositionTabIndicator(animate: false);
        }
        IReadOnlyList<Dialog> dlgs = OneUiModalDialog.GetActiveDialogs();
        for (int i = 0; i < dlgs.Count; i++) {
            View dv = dlgs[i]?.Window?.DecorView;
            if (dv != null) {
                SettleViewSubtreeAnimations(dv, 0);
            }
        }
    }

    internal static void SettleViewSubtreeAnimations(View v, int depth) {
        if (v == null || depth > 8) {
            return;
        }
        v.Animate()?.Cancel();
        if (MathF.Abs(v.ScaleX - 1f) > 0.001f && v is not CavernizeAndroid.Ui.Music.RoundedArtworkView) {
            v.ScaleX = 1f;
        }
        if (MathF.Abs(v.ScaleY - 1f) > 0.001f && v is not CavernizeAndroid.Ui.Music.RoundedArtworkView) {
            v.ScaleY = 1f;
        }
        if (v.Alpha < 0.99f && v.Visibility == ViewStates.Visible) {
            v.Alpha = 1f;
        }
        if (v is ViewGroup vg) {
            for (int i = 0; i < vg.ChildCount; i++) {
                SettleViewSubtreeAnimations(vg.GetChildAt(i), depth + 1);
            }
        }
    }
}
