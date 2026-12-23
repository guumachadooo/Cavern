using System.Numerics;

using Android.Graphics;
using Android.Views;
using Android.Widget;

using Cavern.Spatial;

using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Theme;

namespace CavernizeAndroid.Ui.Sound;

/// <summary>
/// Manages the 3D Stage channel/object mixer rows, solo/mute visual state,
/// ceiling hysteresis reordering, and category filter buttons.
/// </summary>
public sealed class StageMixerRowController {
    const long CeilingPromoteHoldMs = 350;
    const long CeilingPinHoldMs = 1500;
    const long MixerReorderCooldownMs = 450;

    public sealed class MixerRowRef {
        public TrackSourceItem Item;
        public LinearLayout Row;
        public TextView SubTv;
        public Button SoloBtn;
        public Button MuteBtn;
        public bool LastSoloVisual;
        public bool LastMuteVisual;
    }

    readonly MainUiContext ui;
    readonly List<MixerRowRef> mixerRowRefs = [];
    readonly Dictionary<int, long> ceilingActiveSinceMs = [];
    readonly Dictionary<int, long> ceilingPinUntilMs = [];
    long lastMixerReorderMs;
    bool pendingMixerReorder;
    bool roomScrollMixerHooked;

    internal LinearLayout MixerCardRef { get; set; }
    internal LinearLayout MixerContainer { get; set; }
    internal Button FilterAllBtn { get; set; }
    internal Button Filter3DBtn { get; set; }
    internal Button FilterStemsMicBtn { get; set; }
    internal Button FilterHeightBtn { get; set; }
    internal Button FilterBedsBtn { get; set; }

    PlayerTabController PlayerTabCtrl => ui.Controllers.GetOrCreate(() => new PlayerTabController(ui));
    Room3DSceneController Room3DCtrl => ui.Controllers.GetOrCreate(() => new Room3DSceneController(ui));

    public StageMixerRowController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    public void ClearCeilingTracking() {
        ceilingActiveSinceMs.Clear();
        ceilingPinUntilMs.Clear();
    }

    public void ClearAllSoloFilters() {
        IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
        if (items == null || items.Count == 0 || ui.Media.Binding.GetActiveTrack() == null) {
            Toast.MakeText(ui.Activity, ui.S["NoTrack"], ToastLength.Short).Show();
            return;
        }
        ui.PlayerEngine?.ClearSoloMute();
        if (ui.PlayerEngine != null) {
            ui.PlayerEngine.DynamicCeilingOnly = false;
        }
        ceilingActiveSinceMs.Clear();
        ceilingPinUntilMs.Clear();
        pendingMixerReorder = false;
        foreach (TrackSourceItem item in items) {
            item.IsSolo = false;
            item.IsMuted = false;
            item.IsDynamicallyFilteredOut = false;
        }
        ui.Store.MuteBed = false;
        ui.Store.MuteGround = false;
        ui.PlayerEngine.MuteBed = false;
        ui.PlayerEngine.MuteGround = false;
        ui.PlayerEngine.OnlyBeds = false;
        SyncMixerRowsVisualAndOrder(animate: true, forceImmediate: true);
        RefreshFilterButtonsUi();
        PlayerTabCtrl.RefreshBentoTilesUi?.Invoke();
        ui.Settings.Audio.RefreshSettingsTabButtons();
        Room3DCtrl.UpdateRoomCanvas();
    }

    public void ToggleDynamicCeilingFilter() {
        if (ui.PlayerEngine == null) {
            return;
        }
        IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
        if (items == null || items.Count == 0 || ui.Media.Binding.GetActiveTrack() == null) {
            Toast.MakeText(ui.Activity, ui.S["NoTrack"], ToastLength.Short).Show();
            return;
        }
        bool next = !ui.PlayerEngine.DynamicCeilingOnly;
        ceilingActiveSinceMs.Clear();
        ceilingPinUntilMs.Clear();
        pendingMixerReorder = false;
        ui.Store.MuteBed = false;
        ui.Store.MuteGround = false;
        ui.PlayerEngine.MuteBed = false;
        ui.PlayerEngine.MuteGround = false;
        ui.PlayerEngine.OnlyBeds = false;
        for (int i = 0; i < items.Count; i++) {
            items[i].IsSolo = false;
            if (!next) {
                items[i].IsDynamicallyFilteredOut = false;
            }
        }
        ui.PlayerEngine.DynamicCeilingOnly = next;
        SyncMixerRowsVisualAndOrder(animate: true, forceImmediate: true);
        RefreshFilterButtonsUi();
        PlayerTabCtrl.RefreshBentoTilesUi?.Invoke();
        ui.Settings.Audio.RefreshSettingsTabButtons();
        Room3DCtrl.UpdateRoomCanvas();
    }

    public bool IsCategorySoloActive(Func<TrackSourceItem, bool> predicate) {
        IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
        if (items == null || items.Count == 0) {
            return false;
        }
        bool anyMatch = false;
        for (int i = 0; i < items.Count; i++) {
            bool matches = predicate(items[i]);
            if (matches) {
                anyMatch = true;
            }
            if (items[i].IsSolo != matches) {
                return false;
            }
        }
        return anyMatch;
    }

    public void ToggleCategorySolo(Func<TrackSourceItem, bool> predicate, Action<bool> fallbackWhenNoTrack) {
        if (ui.PlayerEngine != null) {
            ui.PlayerEngine.DynamicCeilingOnly = false;
        }
        ceilingActiveSinceMs.Clear();
        ceilingPinUntilMs.Clear();
        pendingMixerReorder = false;
        IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
        if (items == null || items.Count == 0 || ui.Media.Binding.GetActiveTrack() == null) {
            fallbackWhenNoTrack?.Invoke(true);
            Toast.MakeText(ui.Activity, ui.S["NoTrack"], ToastLength.Short).Show();
            PlayerTabCtrl.RefreshBentoTilesUi?.Invoke();
            RefreshFilterButtonsUi();
            ui.Settings.Audio.RefreshSettingsTabButtons();
            Room3DCtrl.UpdateRoomCanvas();
            return;
        }

        bool alreadyActive = IsCategorySoloActive(predicate);
        // Clear hard category mutes so individual visual Solo state controls what plays and renders
        ui.Store.MuteBed = false;
        ui.Store.MuteGround = false;
        ui.PlayerEngine.MuteBed = false;
        ui.PlayerEngine.MuteGround = false;
        ui.PlayerEngine.OnlyBeds = false;

        if (alreadyActive) {
            for (int i = 0; i < items.Count; i++) {
                items[i].IsSolo = false;
                items[i].IsDynamicallyFilteredOut = false;
            }
        } else {
            int matchedCount = 0;
            for (int i = 0; i < items.Count; i++) {
                bool m = predicate(items[i]);
                items[i].IsSolo = m;
                items[i].IsDynamicallyFilteredOut = false;
                if (m) {
                    matchedCount++;
                }
            }
            if (matchedCount == 0) {
                Toast.MakeText(ui.Activity, ui.S["FilterNoMatchToast"], ToastLength.Short).Show();
            }
        }

        SyncMixerRowsVisualAndOrder(animate: true, forceImmediate: true);
        RefreshFilterButtonsUi();
        PlayerTabCtrl.RefreshBentoTilesUi?.Invoke();
        ui.Settings.Audio.RefreshSettingsTabButtons();
        Room3DCtrl.UpdateRoomCanvas();
    }

    public void RefreshFilterButtonsUi() {
        bool dynCeil = ui.PlayerEngine?.DynamicCeilingOnly ?? false;
        bool solo3D = !dynCeil && IsCategorySoloActive(item => item.IsDynamicObject);
        bool soloStemsMic = !dynCeil && IsCategorySoloActive(item =>
            item.Layer == SourceLayer.NeuralStem || item.Layer == SourceLayer.RestoredResidual || item.Layer == SourceLayer.LiveMicrophone);
        bool soloBeds = !dynCeil && IsCategorySoloActive(item => item.IsBed);
        bool noneActive = !dynCeil && !solo3D && !soloStemsMic && !soloBeds && !ui.TrackSourceItems.Any(x => x.IsSolo);

        void Style(Button b, bool active, Color accent) {
            if (b == null) return;
            b.Background = active
                ? OneUiTheme.CreateRippleRoundedDrawable(ui.Activity, accent, OneUiTheme.PillCornerDp)
                : OneUiTheme.CreateGlassCardDrawable(ui.Activity, OneUiTheme.SurfaceSubTile, OneUiTheme.PillCornerDp);
            b.SetTextColor(active ? OneUiTheme.GetContrastingTextColor(accent) : ui.ColText);
            b.SetTypeface(null, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        }

        Style(FilterAllBtn, noneActive, OneUiTheme.IconSpatial);
        Style(Filter3DBtn, solo3D, OneUiTheme.IconAtmosUpmix);
        Style(FilterStemsMicBtn, soloStemsMic, OneUiTheme.IconSliderMedia);
        Style(FilterHeightBtn, dynCeil, OneUiTheme.IconStemsCalib);
        Style(FilterBedsBtn, soloBeds, OneUiTheme.IconStudioExport);
    }

    public void ApplyMixerRowVisualState(MixerRowRef r, bool dynCeil, bool forceRedraw = false) {
        TrackSourceItem item = r.Item;
        bool isVisuallySolo = item.IsSolo || (dynCeil && !item.IsDynamicallyFilteredOut);
        bool isMuted = item.IsMuted;

        if (forceRedraw || isVisuallySolo != r.LastSoloVisual || isMuted != r.LastMuteVisual) {
            r.LastSoloVisual = isVisuallySolo;
            r.LastMuteVisual = isMuted;

            r.SoloBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(
                ui.Activity, isVisuallySolo ? OneUiTheme.SoloGold : OneUiTheme.SurfaceElevated, OneUiTheme.PillCornerDp);
            r.SoloBtn.SetTextColor(isVisuallySolo ? Color.Black : ui.ColText);
            r.SoloBtn.SetTypeface(null, isVisuallySolo ? TypefaceStyle.Bold : TypefaceStyle.Normal);

            r.MuteBtn.Background = OneUiTheme.CreateRippleRoundedDrawable(
                ui.Activity, isMuted ? ui.ColDanger : OneUiTheme.SurfaceElevated, OneUiTheme.PillCornerDp);
            r.MuteBtn.SetTextColor(ui.ColText);

            r.Row.Background = OneUiTheme.CreateGlassCardDrawable(
                ui.Activity, OneUiTheme.SurfaceSubTile, 18f, isVisuallySolo ? OneUiTheme.SoloGold : null);
        }

        // Only manually muted rows dim; inactive rows under Solo / Ceiling stay crisp at full contrast
        float targetAlpha = isMuted ? 0.42f : 1f;
        if (MathF.Abs(r.Row.Alpha - targetAlpha) > 0.04f) r.Row.Alpha = targetAlpha;
    }

    public bool IsMixerTopVisibleInViewport() {
        if (MixerContainer == null || ui.ShellState.tabContainers == null || ui.ShellState.tabContainers.Length <= 1) return true;
        if (ui.Music.NowPlayingSheet.Stage3dScrollView is not ScrollView roomScroll) return true;
        int topInScroll = 0;
        View cur = MixerContainer;
        while (cur != null && cur != roomScroll) {
            topInScroll += cur.Top;
            cur = cur.Parent as View;
        }
        return roomScroll.ScrollY <= topInScroll + ui.Shell.Helpers.Dp(56);
    }

    public void EnsureRoomScrollMixerHook() {
        if (roomScrollMixerHooked || ui.ShellState.tabContainers == null || ui.ShellState.tabContainers.Length <= 1) return;
        if (ui.Music.NowPlayingSheet.Stage3dScrollView is ScrollView roomScroll) {
            roomScrollMixerHooked = true;
            roomScroll.ScrollChange += (_, _) => {
                if (pendingMixerReorder && ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen && ui.Music.NowPlayingSheet.ActiveNowPlayingSubView == 2 && IsMixerTopVisibleInViewport()) {
                    pendingMixerReorder = false;
                    ReorderMixerRows(animate: true, forceImmediate: false);
                }
            };
        }
    }

    public void SyncMixerRowsVisualAndOrder(bool animate, bool forceImmediate) {
        if (MixerContainer == null) return;
        IReadOnlyList<TrackSourceItem> liveItems = ui.TrackSourceItems;
        bool staleRefs = mixerRowRefs.Count != liveItems.Count;
        if (!staleRefs) {
            for (int i = 0; i < mixerRowRefs.Count; i++) {
                if (!ReferenceEquals(mixerRowRefs[i].Item, liveItems[i])) { staleRefs = true; break; }
            }
        }
        if (staleRefs) { RefreshPlayerSourcesList(); return; }
        bool dynCeil = ui.PlayerEngine?.DynamicCeilingOnly ?? false;
        for (int i = 0; i < mixerRowRefs.Count; i++) ApplyMixerRowVisualState(mixerRowRefs[i], dynCeil);
        ReorderMixerRows(animate, forceImmediate);
    }

    public void ReorderMixerRows(bool animate, bool forceImmediate) {
        if (MixerContainer == null || mixerRowRefs.Count <= 1) return;
        EnsureRoomScrollMixerHook();

        long nowMs = Android.OS.SystemClock.UptimeMillis();
        bool dynCeil = ui.PlayerEngine?.DynamicCeilingOnly ?? false;
        bool anyManualSolo = false;
        for (int i = 0; i < mixerRowRefs.Count; i++) {
            if (mixerRowRefs[i].Item.IsSolo) { anyManualSolo = true; break; }
        }

        // Anti-chaos protection for live dynamic ceiling updates:
        // 1) Pause automatic reordering while user is scrolled further down inspecting lower channels.
        // 2) Apply cooldown + promote/pin hysteresis so fast-moving ceiling objects don't bounce rows chaotically.
        if (!forceImmediate) {
            if (!IsMixerTopVisibleInViewport()) {
                pendingMixerReorder = true;
                return;
            }
            if (nowMs - lastMixerReorderMs < MixerReorderCooldownMs) {
                return;
            }
        }

        HashSet<int> promoted = [];
        if (dynCeil) {
            for (int i = 0; i < mixerRowRefs.Count; i++) {
                TrackSourceItem item = mixerRowRefs[i].Item;
                bool activeNow = !item.IsDynamicallyFilteredOut;
                if (activeNow) {
                    if (!ceilingActiveSinceMs.TryGetValue(item.Index, out long since)) {
                        since = nowMs;
                        ceilingActiveSinceMs[item.Index] = since;
                    }
                    if (forceImmediate || (nowMs - since) >= CeilingPromoteHoldMs) {
                        promoted.Add(item.Index);
                        ceilingPinUntilMs[item.Index] = nowMs + CeilingPinHoldMs;
                    }
                } else {
                    ceilingActiveSinceMs.Remove(item.Index);
                    if (!forceImmediate &&
                        ceilingPinUntilMs.TryGetValue(item.Index, out long pinUntil) &&
                        nowMs < pinUntil) {
                        promoted.Add(item.Index);
                    } else {
                        ceilingPinUntilMs.Remove(item.Index);
                    }
                }
            }
        } else if (anyManualSolo) {
            for (int i = 0; i < mixerRowRefs.Count; i++) {
                if (mixerRowRefs[i].Item.IsSolo) {
                    promoted.Add(mixerRowRefs[i].Item.Index);
                }
            }
        }

        List<MixerRowRef> desired = new(mixerRowRefs);
        desired.Sort((a, b) => {
            int pa = promoted.Contains(a.Item.Index) ? 0 : 1;
            int pb = promoted.Contains(b.Item.Index) ? 0 : 1;
            int cmp = pa.CompareTo(pb);
            return cmp != 0 ? cmp : a.Item.Index.CompareTo(b.Item.Index);
        });

        bool changed = MixerContainer.ChildCount != desired.Count;
        if (!changed) {
            for (int i = 0; i < desired.Count; i++) {
                if (MixerContainer.GetChildAt(i) != desired[i].Row) {
                    changed = true;
                    break;
                }
            }
        }
        if (!changed) {
            pendingMixerReorder = false;
            return;
        }

        lastMixerReorderMs = nowMs;
        pendingMixerReorder = false;

        if (animate && MixerContainer.IsLaidOut) {
            try {
                Android.Transitions.ChangeBounds cb = new();
                cb.SetDuration(300);
                cb.SetInterpolator(CavernizeAndroid.Ui.Shell.NavigationShellController.CreateOneUiEase());
                Android.Transitions.TransitionManager.BeginDelayedTransition(MixerContainer, cb);
            } catch { }
        }

        for (int i = 0; i < desired.Count; i++) {
            View row = desired[i].Row;
            if (i < MixerContainer.ChildCount && MixerContainer.GetChildAt(i) == row) {
                continue;
            }
            MixerContainer.RemoveView(row);
            MixerContainer.AddView(row, i);
        }
    }

    public TrackSourceItem ResolveLiveSourceItem(TrackSourceItem item) {
        if (item == null) {
            return null;
        }
        IReadOnlyList<TrackSourceItem> live = ui.TrackSourceItems;
        for (int i = 0; i < live.Count; i++) {
            if (ReferenceEquals(live[i], item)) {
                return live[i];
            }
        }
        if (!string.IsNullOrEmpty(item.StableKey)) {
            for (int i = 0; i < live.Count; i++) {
                if (string.Equals(live[i].StableKey, item.StableKey, StringComparison.Ordinal)) {
                    return live[i];
                }
            }
        }
        if (!string.IsNullOrEmpty(item.Name)) {
            for (int i = 0; i < live.Count; i++) {
                if (string.Equals(live[i].Name, item.Name, StringComparison.OrdinalIgnoreCase)) {
                    return live[i];
                }
            }
        }
        return item.Index >= 0 && item.Index < live.Count ? live[item.Index] : null;
    }

    public void UpdateMixerRowsLive() {
        if (mixerRowRefs.Count == 0 || !ui.Music.NowPlayingSheet.IsNowPlayingSheetOpen || ui.Music.NowPlayingSheet.ActiveNowPlayingSubView != 2) {
            return;
        }
        IReadOnlyList<TrackSourceItem> liveItems = ui.TrackSourceItems;
        if (mixerRowRefs.Count != liveItems.Count || !ReferenceEquals(mixerRowRefs[0].Item, liveItems[0])) {
            RefreshPlayerSourcesList();
            return;
        }
        bool dynCeil = ui.PlayerEngine?.DynamicCeilingOnly ?? false;
        for (int i = 0; i < mixerRowRefs.Count; i++) {
            MixerRowRef r = mixerRowRefs[i];
            TrackSourceItem item = r.Item;
            ApplyMixerRowVisualState(r, dynCeil);
            Vector3 p = item.NormalizedPosition;
            string delayTag = !item.IsLFE && item.PropagationDelayMs > 0.05f ? $" • Δt {item.PropagationDelayMs:0.0}ms" : string.Empty;
            string pinTag = item.HasCustomPosition ? $" • [{ui.S["XRayObjectPinnedBadge"]}]" : string.Empty;
            if (item.IsDynamicObject || dynCeil || item.HasCustomPosition || delayTag.Length > 0) {
                r.SubTv.Text = dynCeil && !item.IsDynamicallyFilteredOut
                    ? $"({p.X:0.0}, {p.Y:0.0}, {p.Z:0.0}){delayTag}{pinTag} • {ui.S["CeilingLiveBadge"]}"
                    : $"({p.X:0.0}, {p.Y:0.0}, {p.Z:0.0}){delayTag}{pinTag}";
            }
        }
        if (dynCeil || pendingMixerReorder) {
            ReorderMixerRows(animate: true, forceImmediate: false);
        }
    }

    public void RefreshPlayerSourcesList() {
        if (MixerContainer == null) {
            return;
        }
        MixerContainer.RemoveAllViews();
        mixerRowRefs.Clear();
        ceilingActiveSinceMs.Clear();
        ceilingPinUntilMs.Clear();
        pendingMixerReorder = false;
        IReadOnlyList<TrackSourceItem> items = ui.TrackSourceItems;
        if (items.Count == 0) {
            MixerContainer.AddView(ui.Shell.Helpers.Label(ui.S["NoTrack"], 12f, ui.ColMuted));
            return;
        }

        bool dynCeil = ui.PlayerEngine?.DynamicCeilingOnly ?? false;

        foreach (TrackSourceItem item in items) {
            LinearLayout row = ui.Shell.Helpers.HRow();
            row.SetPadding(ui.Shell.Helpers.Dp(12), ui.Shell.Helpers.Dp(9), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(9));
            LinearLayout.LayoutParams rlp = new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
                BottomMargin = ui.Shell.Helpers.Dp(6)
            };

            LinearLayout infoCol = new(ui.Activity) { Orientation = Orientation.Vertical };
            TextView nameTv = ui.Shell.Helpers.Label(item.Name, 12.5f, item.IsDynamicObject ? OneUiTheme.DynamicObject : ui.ColCyan);
            nameTv.SetSingleLine(true);
            nameTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            TextView subTv = ui.Shell.Helpers.Label(
                string.Format(ui.S["MixerSourcePosFmt"], item.NormalizedPosition.X, item.NormalizedPosition.Y, item.NormalizedPosition.Z),
                10.5f,
                ui.ColMuted);
            subTv.SetSingleLine(true);
            subTv.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            infoCol.AddView(nameTv);
            infoCol.AddView(subTv);
            row.AddView(infoCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            Button soloBtn = new(ui.Activity) { Text = "S", TextSize = 11.5f };
            Button muteBtn = new(ui.Activity) { Text = "M", TextSize = 11.5f };
            soloBtn.SetIncludeFontPadding(false);
            muteBtn.SetIncludeFontPadding(false);
            soloBtn.SetMinimumWidth(0);
            muteBtn.SetMinimumWidth(0);
            soloBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
            muteBtn.SetMinimumHeight(ui.Shell.Helpers.Dp(34));
            soloBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));
            muteBtn.SetPadding(ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4), ui.Shell.Helpers.Dp(10), ui.Shell.Helpers.Dp(4));
            OneUiTheme.AttachRecoil(soloBtn, 0.90f);
            OneUiTheme.AttachRecoil(muteBtn, 0.90f);

            MixerRowRef rowRef = new() {
                Item = item,
                Row = row,
                SubTv = subTv,
                SoloBtn = soloBtn,
                MuteBtn = muteBtn
            };

            soloBtn.Click += (_, _) => {
                TrackSourceItem live = ResolveLiveSourceItem(item);
                if (live == null) {
                    RefreshPlayerSourcesList();
                    return;
                }
                IReadOnlyList<TrackSourceItem> liveItems = ui.TrackSourceItems;
                if (ui.PlayerEngine != null && ui.PlayerEngine.DynamicCeilingOnly) {
                    ui.PlayerEngine.DynamicCeilingOnly = false;
                    ceilingActiveSinceMs.Clear();
                    ceilingPinUntilMs.Clear();
                    for (int k = 0; k < liveItems.Count; k++) {
                        liveItems[k].IsDynamicallyFilteredOut = false;
                    }
                }
                live.IsSolo = !live.IsSolo;
                SyncMixerRowsVisualAndOrder(animate: true, forceImmediate: true);
                RefreshFilterButtonsUi();
                PlayerTabCtrl.RefreshBentoTilesUi?.Invoke();
                Room3DCtrl.UpdateRoomCanvas();
            };
            muteBtn.Click += (_, _) => {
                TrackSourceItem live = ResolveLiveSourceItem(item);
                if (live == null) {
                    RefreshPlayerSourcesList();
                    return;
                }
                live.IsMuted = !live.IsMuted;
                if (!ReferenceEquals(live, item)) {
                    RefreshPlayerSourcesList();
                } else {
                    ApplyMixerRowVisualState(rowRef, ui.PlayerEngine?.DynamicCeilingOnly ?? false, forceRedraw: true);
                }
                Room3DCtrl.UpdateRoomCanvas();
            };
            ApplyMixerRowVisualState(rowRef, dynCeil, forceRedraw: true);

            row.AddView(soloBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(38), ViewGroup.LayoutParams.WrapContent) { RightMargin = ui.Shell.Helpers.Dp(6) });
            row.AddView(muteBtn, new LinearLayout.LayoutParams(ui.Shell.Helpers.Dp(38), ViewGroup.LayoutParams.WrapContent));
            MixerContainer.AddView(row, rlp);
            mixerRowRefs.Add(rowRef);
        }

        ReorderMixerRows(animate: false, forceImmediate: true);
    }
}
