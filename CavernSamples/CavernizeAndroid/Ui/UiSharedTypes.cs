using Android.Content;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Ui.Shell;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>Music player stage display modes.</summary>
public enum PlayerStageMode { Cover, Video, Lyrics }

/// <summary>In-app music library root browse categories.</summary>
public enum LibraryCategory { Albums, Tracks, Artists, Folders }

/// <summary>Registry entry for searchable Settings cards.</summary>
public sealed class SettingsCardEntry {
    public LinearLayout Card;
    public int CategoryIndex;
    public bool IsProOnly;
    public string ExtraKeywords;
}

/// <summary>Workspace source file header bar widget references shared across Sound and Export tabs.</summary>
public sealed class WorkspaceSourceBar {
    public LinearLayout Root;
    public LinearLayout FilePillBtn;
    public TextView FileText;
    public LinearLayout TrackBadge;
    public TextView TrackBadgeLabel;
    public OneUiIconView Chevron;
    public LinearLayout DetailsDrawer;
    public TextView SummaryText;
    public LinearLayout InlineTrackList;
}

/// <summary>Android activity result and runtime permission request codes.</summary>
public static class ActivityRequestCodes {
    public const int ReqOpenMedia = 1001;
    public const int ReqBatchMedia = 1002;
    public const int ReqLoadHrir = 1003;
    public const int ReqLoadFilters = 1004;
    public const int ReqPermissions = 1007;
    public const int ReqLoadSubtitles = 1008;
    public const int ReqLoadAutoEq = 1009;
    public const int ReqBluetoothPermissions = 1010;
    public const int ReqLoadOnnxModel = 1011;
    public const int ReqRecordAudioPermission = 1012;
}

/// <summary>Shared discrete preset arrays used across Settings controls.</summary>
public static class SettingsPresetConstants {
    public static readonly float[] MagLsCutoffPresets = [0f, 1500f, 2500f, 3500f, 5000f];
    public static readonly int[] NeuralTrackCachePresetsMb = [256, 512, 1024, 2048, 4096];
    public static readonly int[] ProAudioSampleRateValues = [0, 44100, 48000, 96000, 192000];
}

/// <summary>Horizontal tab swipe host layout forwarding touch gestures to <see cref="NavigationShellSwipeHost"/>.</summary>
public sealed class TabSwipeHostLayout : FrameLayout {
    readonly NavigationShellSwipeHost swipeHost;

    public TabSwipeHostLayout(
        Context ctx,
        Func<int> getActiveTab,
        Func<int> getTabCount,
        Func<int, View> getContainerAt,
        Action<int, float> switchTabFromDrag,
        Func<bool> canSwipeTabs = null) : base(ctx) =>
        swipeHost = new NavigationShellSwipeHost(
            this, getActiveTab, getTabCount, getContainerAt, switchTabFromDrag, canSwipeTabs);

    public override bool OnInterceptTouchEvent(MotionEvent ev) => swipeHost.OnInterceptTouchEvent(ev);
    public override bool OnTouchEvent(MotionEvent ev) => swipeHost.OnTouchEvent(ev, base.OnTouchEvent);
}
