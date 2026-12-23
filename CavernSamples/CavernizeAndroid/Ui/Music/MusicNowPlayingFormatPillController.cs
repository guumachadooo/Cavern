using Android.Animation;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Manages the expandable Now Playing audio format/variant switcher pill,
/// background quality analysis refresh, and smooth spatial-badge contraction animation.
/// </summary>
public sealed class MusicNowPlayingFormatPillController {
    readonly MainUiContext ui;

    public MusicNowPlayingFormatPillController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void RefreshActiveTrackFormatSwitcher(bool triggerDeepAnalysis = true) {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.musicFormatSwitchRow == null || ui.MusicRefs.musicFormatPillContainer == null) return;
        ui.MusicRefs.musicFormatSwitchRow.RemoveAllViews();
        ui.MusicRefs.currentTrackVariants.Clear();

        if (host.LoadedFile == null) {
            ui.MusicRefs.musicFormatPillContainer.Visibility = ViewStates.Gone;
            SetFormatPillExpanded(false, animate: false);
            return;
        }
        MediaLibrarySnapshot snap = ui.MusicRefs.librarySnapshot ?? MediaLibraryService.CachedSnapshot;
        if (snap == null) {
            ui.MusicRefs.musicFormatPillContainer.Visibility = ViewStates.Gone;
            SetFormatPillExpanded(false, animate: false);
            return;
        }
        string curPath = ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile.Path ?? "";
        List<LibraryTrackItem> variants = MediaLibraryService.FindVariantsForTrack(
            snap, curPath, ui.ShellState.currentMediaMeta?.Title ?? "", ui.ShellState.currentMediaMeta?.Artist ?? "", ui.ShellState.currentMediaMeta?.Album ?? "");
        if (variants.Count <= 1) {
            ui.MusicRefs.musicFormatPillContainer.Visibility = ViewStates.Gone;
            SetFormatPillExpanded(false, animate: false);
            return;
        }

        // Strict tier ordering (Atmos -> Surround -> Stereo) + scientific quality ranking inside each tier
        AudioQualityAnalyzer.SortVariantsIntelligently(variants, ui.Activity);
        ui.MusicRefs.currentTrackVariants.AddRange(variants);
        ui.MusicRefs.musicFormatPillContainer.Visibility = ViewStates.Visible;

        RebuildFormatPillChips();
        ApplyFormatPillExpandFraction(ui.MusicRefs.isFormatPillExpanded ? 1f : 0f);

        if (triggerDeepAnalysis) {
            string ffLoc = ui.Ffmpeg?.Found == true ? ui.Ffmpeg.Location : null;
            AudioQualityAnalyzer.AnalyzeVariantsInBackground(ui.Activity, variants, ffLoc, () => {
                ui.Activity.RunOnUiThread(() => {
                    if (!ui.ShellState.uiDestroyed) {
                        RefreshActiveTrackFormatSwitcher(triggerDeepAnalysis: false);
                    }
                });
            });
        }
    }

    public void RebuildFormatPillChips(bool? forceExpandedChips = null) {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.musicFormatSwitchRow == null || ui.MusicRefs.currentTrackVariants.Count <= 1 || host.LoadedFile == null) {
            return;
        }
        bool showExpanded = forceExpandedChips ?? ui.MusicRefs.isFormatPillExpanded;
        ui.MusicRefs.isFormatPillShowingExpandedChips = showExpanded;
        ui.MusicRefs.musicFormatSwitchRow.RemoveAllViews();
        string curPath = ui.ShellState.currentMediaMeta?.SourceMediaPath ?? host.LoadedFile.Path ?? "";
        Typeface sfBold = OneUiTheme.GetAppleFontBold(ui.Activity);

        int activeIdx = 0;
        for (int i = 0; i < ui.MusicRefs.currentTrackVariants.Count; i++) {
            LibraryTrackItem v = ui.MusicRefs.currentTrackVariants[i];
            if (string.Equals(v.FilePath, curPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(v.FilePath, host.LoadedFile.Path, StringComparison.OrdinalIgnoreCase)) {
                activeIdx = i;
                break;
            }
        }

        if (!showExpanded) {
            // Compact collapsed pill (26dp total height; chips fill exact 22dp inner height for mathematical centering)
            LibraryTrackItem activeVar = ui.MusicRefs.currentTrackVariants[activeIdx];
            string activeLabel = MediaLibraryService.GetDistinctVariantLabel(activeVar, ui.MusicRefs.currentTrackVariants);

            TextView activeChip = new(ui.Activity) {
                Text = activeLabel,
                TextSize = 10f,
                Gravity = GravityFlags.Center
            };
            activeChip.SetTypeface(sfBold, TypefaceStyle.Bold);
            activeChip.SetIncludeFontPadding(false);
            activeChip.SetSingleLine(true);
            activeChip.Ellipsize = TextUtils.TruncateAt.End;
            activeChip.SetPadding(ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8), 0);
            activeChip.SetTextColor(Color.Rgb(18, 20, 26));
            activeChip.Background = OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(240, 252, 252, 255), 99f);

            TextView moreCountTv = new(ui.Activity) {
                Text = $"+{ui.MusicRefs.currentTrackVariants.Count - 1}",
                TextSize = 9.8f,
                Gravity = GravityFlags.Center
            };
            moreCountTv.SetTypeface(sfBold, TypefaceStyle.Bold);
            moreCountTv.SetIncludeFontPadding(false);
            moreCountTv.SetSingleLine(true);
            moreCountTv.SetPadding(ui.Shell.Helpers.Dp(5), 0, ui.Shell.Helpers.Dp(6), 0);
            moreCountTv.SetTextColor(Color.Argb(232, 245, 248, 255));

            ui.MusicRefs.musicFormatSwitchRow.AddView(activeChip, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.MatchParent));
            ui.MusicRefs.musicFormatSwitchRow.AddView(moreCountTv, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.MatchParent));

            void ExpandHandler(object s, EventArgs e) => SetFormatPillExpanded(true, animate: true);
            activeChip.Click += ExpandHandler;
            moreCountTv.Click += ExpandHandler;

            ui.MusicRefs.musicFormatSwitchRow.Measure(
                View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified),
                View.MeasureSpec.MakeMeasureSpec(ui.Shell.Helpers.Dp(26), MeasureSpecMode.Exactly));
            ui.MusicRefs.formatCollapsedWidthPx = Math.Max(ui.Shell.Helpers.Dp(54), ui.MusicRefs.musicFormatSwitchRow.MeasuredWidth);
            return;
        }

        // Expanded mode: show all variants preserving active variant's relative index + 3 bespoke category vector logos
        bool hasMultipleCategories = ui.MusicRefs.currentTrackVariants
            .Select(AudioQualityAnalyzer.ClassifyCategory)
            .Distinct()
            .Count() > 1;

        AudioTierCategory? lastCategory = null;
        View activeChipView = null;

        for (int i = 0; i < ui.MusicRefs.currentTrackVariants.Count; i++) {
            LibraryTrackItem v = ui.MusicRefs.currentTrackVariants[i];
            AudioTierCategory cat = AudioQualityAnalyzer.ClassifyCategory(v);

            if (hasMultipleCategories && lastCategory != cat) {
                if (lastCategory.HasValue) {
                    View divider = new(ui.Activity) {
                        Background = new Android.Graphics.Drawables.ColorDrawable(Color.Argb(54, 255, 255, 255)),
                        Tag = "extra"
                    };
                    ui.MusicRefs.musicFormatSwitchRow.AddView(divider, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(1), ui.Shell.Helpers.Dp(12)) {
                        Gravity = GravityFlags.CenterVertical,
                        LeftMargin = ui.Shell.Helpers.Dp(4),
                        RightMargin = ui.Shell.Helpers.Dp(3)
                    });
                }

                OneUiIconType logoIcon = cat switch {
                    AudioTierCategory.Atmos => OneUiIconType.AudioLogoAtmos,
                    AudioTierCategory.Surround => OneUiIconType.AudioLogoSurround,
                    _ => OneUiIconType.AudioLogoStereo
                };
                Color logoColor = cat switch {
                    AudioTierCategory.Atmos => OneUiTheme.PrimaryHigh,
                    AudioTierCategory.Surround => OneUiTheme.PeachText,
                    _ => Color.Argb(204, 232, 236, 245)
                };
                OneUiIconView catLogo = new(ui.Activity, logoIcon, logoColor) {
                    Tag = "extra"
                };
                ui.MusicRefs.musicFormatSwitchRow.AddView(catLogo, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(14), ui.Shell.Helpers.Dp(14)) {
                    Gravity = GravityFlags.CenterVertical,
                    LeftMargin = ui.Shell.Helpers.Dp(4),
                    RightMargin = ui.Shell.Helpers.Dp(3)
                });
                lastCategory = cat;
            }

            bool isActive = i == activeIdx;
            string lbl = MediaLibraryService.GetDistinctVariantLabel(v, ui.MusicRefs.currentTrackVariants);

            TextView chip = new(ui.Activity) {
                Text = lbl,
                TextSize = 10f,
                Gravity = GravityFlags.Center,
                Tag = isActive ? "active" : "extra"
            };
            chip.SetTypeface(sfBold, TypefaceStyle.Bold);
            chip.SetIncludeFontPadding(false);
            chip.SetSingleLine(true);
            chip.Ellipsize = TextUtils.TruncateAt.End;
            chip.SetPadding(ui.Shell.Helpers.Dp(8), 0, ui.Shell.Helpers.Dp(8), 0);
            Color inactiveFg = cat switch {
                AudioTierCategory.Atmos => OneUiTheme.PrimaryHigh,
                AudioTierCategory.Surround => OneUiTheme.PeachText,
                _ => Color.Argb(224, 240, 242, 248)
            };
            chip.SetTextColor(isActive ? Color.Rgb(18, 20, 26) : inactiveFg);
            chip.Background = isActive
                ? OneUiTheme.CreateRoundedDrawable(ui.Activity, Color.Argb(240, 252, 252, 255), 99f)
                : null;
            OneUiTheme.AttachRecoil(chip, 0.92f);

            LibraryTrackItem capturedVar = v;
            bool capturedActive = isActive;
            chip.Click += (_, _) => {
                SetFormatPillExpanded(false, animate: true);
                if (!capturedActive) {
                    ui.Media.Variant.SwitchActiveTrackVariant(capturedVar, ui.MusicRefs.currentTrackVariants);
                }
            };
            ui.MusicRefs.musicFormatSwitchRow.AddView(chip, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent,
                ViewGroup.LayoutParams.MatchParent) {
                RightMargin = i < ui.MusicRefs.currentTrackVariants.Count - 1 ? ui.Shell.Helpers.Dp(2) : 0
            });
            if (isActive) {
                activeChipView = chip;
            }
        }

        ui.MusicRefs.musicFormatSwitchRow.Measure(
            View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified),
            View.MeasureSpec.MakeMeasureSpec(ui.Shell.Helpers.Dp(26), MeasureSpecMode.Exactly));
        ui.MusicRefs.formatExpandedWidthPx = Math.Max(ui.MusicRefs.formatCollapsedWidthPx, ui.MusicRefs.musicFormatSwitchRow.MeasuredWidth);

        if (activeChipView != null) {
            ui.MusicRefs.musicFormatScrollView?.Post(() => {
                if (ui.ShellState.uiDestroyed || ui.MusicRefs.musicFormatScrollView == null) return;
                int scrollX = Math.Max(0, activeChipView.Left - (ui.MusicRefs.musicFormatScrollView.Width - activeChipView.Width) / 2);
                ui.MusicRefs.musicFormatScrollView.SmoothScrollTo(scrollX, 0);
            });
        }
    }

    public void SetFormatPillExpanded(bool expanded, bool animate) {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.musicSpatialBadgePill == null || ui.MusicRefs.musicFormatPillContainer == null) {
            ui.MusicRefs.isFormatPillExpanded = false;
            return;
        }
        bool wasExpanded = ui.MusicRefs.isFormatPillExpanded;
        ui.MusicRefs.isFormatPillExpanded = expanded;
        try {
            ui.MusicRefs.formatPillAnimator?.Cancel();
            ui.MusicRefs.formatPillAnimator?.Dispose();
        } catch { }
        ui.MusicRefs.formatPillAnimator = null;

        float target = expanded ? 1f : 0f;
        if (!animate || ui.MusicRefs.currentTrackVariants.Count <= 1) {
            RebuildFormatPillChips(forceExpandedChips: expanded);
            ui.MusicRefs.formatExpandFraction = target;
            ApplyFormatPillExpandFraction(target);
            return;
        }

        if (expanded) {
            // Capture exact collapsed width before swapping to expanded chips so the pill morphs from collapsedW -> expandedW with zero jump
            if (!ui.MusicRefs.isFormatPillShowingExpandedChips && ui.MusicRefs.musicFormatPillContainer.Width > ui.Shell.Helpers.Dp(40)) {
                ui.MusicRefs.formatCollapsedWidthPx = ui.MusicRefs.musicFormatPillContainer.Width;
            }
            RebuildFormatPillChips(forceExpandedChips: true);
        } else if (!wasExpanded && !ui.MusicRefs.isFormatPillShowingExpandedChips) {
            RebuildFormatPillChips(forceExpandedChips: false);
            ui.MusicRefs.formatExpandFraction = 0f;
            ApplyFormatPillExpandFraction(0f);
            return;
        }

        float startF = ui.MusicRefs.formatExpandFraction;
        bool targetExpanded = expanded;
        ui.MusicRefs.formatPillAnimator = ValueAnimator.OfFloat(startF, target);
        ui.MusicRefs.formatPillAnimator.SetDuration(expanded ? 320 : 280);
        ui.MusicRefs.formatPillAnimator.SetInterpolator(CavernizeAndroid.Ui.Shell.NavigationShellController.CreateOneUiEase());
        ui.MusicRefs.formatPillAnimator.Update += (_, e) => {
            float f = (float)(e.Animation?.AnimatedValue ?? target);
            ui.MusicRefs.formatExpandFraction = f;
            ApplyFormatPillExpandFraction(f);
        };
        ui.MusicRefs.formatPillAnimator.AnimationEnd += (_, _) => {
            if (ui.ShellState.uiDestroyed) return;
            if (!targetExpanded && !ui.MusicRefs.isFormatPillExpanded) {
                RebuildFormatPillChips(forceExpandedChips: false);
                ui.MusicRefs.formatExpandFraction = 0f;
                ApplyFormatPillExpandFraction(0f);
            }
        };
        ui.MusicRefs.formatPillAnimator.Start();
    }

    public void ApplyFormatPillExpandFraction(float f) {
        MainActivity host = ui.Host;
        if (ui.MusicRefs.musicSpatialBadgePill == null || ui.MusicRefs.musicSpatialBadgeText == null || ui.MusicRefs.musicSpatialBadgeIcon == null) {
            return;
        }
        f = Math.Clamp(f, 0f, 1f);

        // Measure natural full width of spatial badge text
        string txt = ui.MusicRefs.musicSpatialBadgeText.Text ?? "";
        int measuredTextW = Math.Max(ui.Shell.Helpers.Dp(20), (int)Math.Ceiling(ui.MusicRefs.musicSpatialBadgeText.Paint.MeasureText(txt)) + ui.Shell.Helpers.Dp(4));
        ui.MusicRefs.spatialBadgeFullTextWidthPx = measuredTextW;

        int rowW = ui.MusicRefs.badgeFormatRow?.Width > 0
            ? ui.MusicRefs.badgeFormatRow.Width
            : Math.Max(ui.Shell.Helpers.Dp(280), (ui.Activity.Resources?.DisplayMetrics?.WidthPixels ?? 1080) - ui.Shell.Helpers.Dp(40));

        int floorSpatialW = ui.Shell.Helpers.Dp(26); // Guaranteed 26dp x 26dp circular icon floor
        int fullSpatialW = ui.Shell.Helpers.Dp(18) + ui.Shell.Helpers.Dp(12) + ui.Shell.Helpers.Dp(5) + ui.MusicRefs.spatialBadgeFullTextWidthPx;
        int gapPx = ui.MusicRefs.musicFormatPillContainer?.Visibility == ViewStates.Visible ? ui.Shell.Helpers.Dp(7) : 0;

        if ((f <= 0.001f && !ui.MusicRefs.isFormatPillShowingExpandedChips) || ui.MusicRefs.musicFormatPillContainer?.Visibility != ViewStates.Visible) {
            if (ui.MusicRefs.musicSpatialBadgePill.LayoutParameters is LinearLayout.LayoutParams spLp0) {
                spLp0.Width = ViewGroup.LayoutParams.WrapContent;
                ui.MusicRefs.musicSpatialBadgePill.LayoutParameters = spLp0;
            }
            ui.MusicRefs.musicSpatialBadgePill.SetPadding(ui.Shell.Helpers.Dp(9), 0, ui.Shell.Helpers.Dp(9), 0);
            if (ui.MusicRefs.musicSpatialBadgeIcon.LayoutParameters is LinearLayout.LayoutParams icoLp0) {
                icoLp0.RightMargin = ui.Shell.Helpers.Dp(5);
                ui.MusicRefs.musicSpatialBadgeIcon.LayoutParameters = icoLp0;
            }
            if (ui.MusicRefs.musicSpatialBadgeText.LayoutParameters is LinearLayout.LayoutParams txtLp0) {
                txtLp0.Width = ViewGroup.LayoutParams.WrapContent;
                ui.MusicRefs.musicSpatialBadgeText.LayoutParameters = txtLp0;
            }
            ui.MusicRefs.musicSpatialBadgeText.Alpha = 1f;
            ui.MusicRefs.musicSpatialBadgeText.Visibility = ViewStates.Visible;

            if (ui.MusicRefs.musicFormatPillContainer?.LayoutParameters is LinearLayout.LayoutParams fmtLp0) {
                fmtLp0.Width = ViewGroup.LayoutParams.WrapContent;
                ui.MusicRefs.musicFormatPillContainer.LayoutParameters = fmtLp0;
            }
            return;
        }

        // Smooth clipped width interpolation for the format pill (collapsedW -> targetExpandedFormatW)
        int maxExpandedFormatW = Math.Max(ui.Shell.Helpers.Dp(72), rowW - gapPx - floorSpatialW);
        int targetExpandedFormatW = Math.Min(Math.Max(ui.MusicRefs.formatExpandedWidthPx, ui.Shell.Helpers.Dp(72)), maxExpandedFormatW);
        int startCollapsedFormatW = Math.Clamp(ui.MusicRefs.formatCollapsedWidthPx > 0 ? ui.MusicRefs.formatCollapsedWidthPx : ui.Shell.Helpers.Dp(68), ui.Shell.Helpers.Dp(52), targetExpandedFormatW);
        int curFormatW = (int)Math.Round(startCollapsedFormatW + (targetExpandedFormatW - startCollapsedFormatW) * f);

        // Spatial badge contracts only as much as needed to make room, smoothly down to the 26dp circular icon floor
        int availableSpatialW = Math.Max(floorSpatialW, rowW - gapPx - curFormatW);
        int curSpatialW = Math.Clamp(availableSpatialW, floorSpatialW, fullSpatialW);
        float shrinkProgress = fullSpatialW > floorSpatialW
            ? Math.Clamp((fullSpatialW - curSpatialW) / (float)(fullSpatialW - floorSpatialW), 0f, 1f)
            : 0f;

        int padH = (int)Math.Round(ui.Shell.Helpers.Dp(9) * (1f - shrinkProgress));
        int icoRight = (int)Math.Round(ui.Shell.Helpers.Dp(5) * (1f - shrinkProgress));
        int textAreaW = Math.Max(0, curSpatialW - (padH * 2) - ui.Shell.Helpers.Dp(12) - icoRight);

        if (ui.MusicRefs.musicSpatialBadgePill.LayoutParameters is LinearLayout.LayoutParams spLp) {
            spLp.Width = Math.Max(floorSpatialW, curSpatialW);
            ui.MusicRefs.musicSpatialBadgePill.LayoutParameters = spLp;
        }
        ui.MusicRefs.musicSpatialBadgePill.SetPadding(padH, 0, padH, 0);
        if (ui.MusicRefs.musicSpatialBadgeIcon.LayoutParameters is LinearLayout.LayoutParams icoLp) {
            icoLp.RightMargin = icoRight;
            ui.MusicRefs.musicSpatialBadgeIcon.LayoutParameters = icoLp;
        }
        if (textAreaW <= ui.Shell.Helpers.Dp(4)) {
            ui.MusicRefs.musicSpatialBadgeText.Visibility = ViewStates.Gone;
            ui.MusicRefs.musicSpatialBadgeText.Alpha = 0f;
        } else {
            ui.MusicRefs.musicSpatialBadgeText.Visibility = ViewStates.Visible;
            ui.MusicRefs.musicSpatialBadgeText.Alpha = Math.Clamp(1f - shrinkProgress * 1.35f, 0f, 1f);
            if (ui.MusicRefs.musicSpatialBadgeText.LayoutParameters is LinearLayout.LayoutParams txtLp) {
                txtLp.Width = textAreaW;
                ui.MusicRefs.musicSpatialBadgeText.LayoutParameters = txtLp;
            }
        }

        if (ui.MusicRefs.musicFormatPillContainer?.LayoutParameters is LinearLayout.LayoutParams fmtLp) {
            fmtLp.Width = curFormatW;
            ui.MusicRefs.musicFormatPillContainer.LayoutParameters = fmtLp;
        }

        // Cross-fade secondary variants & category logos smoothly while keeping the active variant anchored at full opacity
        if (ui.MusicRefs.musicFormatSwitchRow != null && ui.MusicRefs.isFormatPillShowingExpandedChips) {
            float extraAlpha = Math.Clamp((f - 0.10f) / 0.75f, 0f, 1f);
            for (int i = 0; i < ui.MusicRefs.musicFormatSwitchRow.ChildCount; i++) {
                View child = ui.MusicRefs.musicFormatSwitchRow.GetChildAt(i);
                if (child != null && string.Equals(child.Tag?.ToString(), "extra", StringComparison.Ordinal)) {
                    child.Alpha = extraAlpha;
                }
            }
        }
    }
}
