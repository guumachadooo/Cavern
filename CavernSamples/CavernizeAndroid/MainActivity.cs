using System.Text.Json;

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;

using Cavern.CavernSettings;
using Cavern.Format;

using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;

using CavernizeAndroid.Services;
using CavernizeAndroid.Ui;
using CavernizeAndroid.Ui.Diagnostics;

namespace CavernizeAndroid;

/// <summary>
/// Thin Android <see cref="Activity"/> shell hosting the One UI 9 Cavernize surface.
/// Preserves all 13 <see cref="ConfigChanges"/> flags, foreground-service audio survival across
/// <see cref="OnDestroy"/>, and delegates all lifecycle, UI, media, DSP, and diagnostic logic
/// to modular non-partial controllers via <see cref="MainUiContext"/>.
/// </summary>
[Activity(
    Label = "Cavernize",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Density | ConfigChanges.FontScale | ConfigChanges.LayoutDirection | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation | ConfigChanges.Locale | ConfigChanges.ColorMode)]
[IntentFilter(
    [Intent.ActionView, Intent.ActionSend],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataMimeTypes = ["audio/*", "video/*", "application/octet-stream", "application/x-matroska"])]
public sealed class MainActivity : Activity, ICavernizeApp, ILiveBridgeAppHost {
    readonly CancellationTokenSource uiTeardownCts = new();
    Handler uiHandler;
    UiModalRunner uiModalRunner;
    MainUiContext uiContext;

    /// <summary>Active modular UI dependency context.</summary>
    internal MainUiContext Ui => uiContext;

    // ICavernizeApp implementation
    public bool Rendering => uiContext?.ShellState.isOperationRunning ?? false;
    public AudioFile LoadedFile { get; private set; }

    public CavernizeTrack SelectedTrack {
        get => uiContext?.ShellState.selectedTrack;
        set {
            if (uiContext == null) {
                return;
            }
            uiContext.ShellState.selectedTrack = value;
            uiContext.Media.Binding?.OnSelectedTrackChanged();
        }
    }

    public ExportFormat ExportFormat { get; set; }
    public RenderTarget RenderTarget { get; set; }
    public UpmixingSettings UpmixingSettings => uiContext?.ShellState.upmixingSettings;
    public RenderingSettings RenderingSettings => uiContext?.ShellState.renderingSettings;

    internal void SetLoadedFileInternal(AudioFile file) => LoadedFile = file;

    public void OpenContent(string path) => uiContext?.Media.Loader?.OpenContent(path);
    public void OpenContent(AudioFile file) => uiContext?.Media.Binding?.OpenContent(file);
    public void Reset() => uiContext?.Media.Loader?.Reset();
    public Action GetRenderTask(string path) => uiContext?.Export.ConverterClassic?.GetRenderTask(path);
    public void RenderContent(string path) => uiContext?.Export.ConverterClassic?.RenderContent(path);

    // Android Activity lifecycle delegation
    protected override void OnCreate(Bundle savedInstanceState) {
        base.OnCreate(savedInstanceState);
        uiHandler = new Handler(Looper.MainLooper);
        uiModalRunner = new UiModalRunner(this, uiHandler, uiTeardownCts.Token);
        uiContext = new MainUiContext(this, uiHandler, uiTeardownCts.Token, uiModalRunner);
        uiContext.ShellState.uiTeardownCts = uiTeardownCts;
        uiContext.Shell.Bootstrap.RunOnCreate(savedInstanceState);
    }

    protected override void OnResume() {
        base.OnResume();
        uiContext?.Shell.Teardown?.OnResume();
    }

    protected override void OnPause() {
        uiContext?.Shell.Teardown?.OnPause();
        base.OnPause();
    }

    protected override void OnStop() {
        uiContext?.Shell.Teardown?.OnStop();
        base.OnStop();
    }

    protected override void OnNewIntent(Intent intent) {
        base.OnNewIntent(intent);
        uiContext?.Shell.Teardown?.OnNewIntent(intent);
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig) {
        base.OnConfigurationChanged(newConfig);
        uiContext?.Shell.Teardown?.OnConfigurationChanged(newConfig);
    }

    protected override void OnSaveInstanceState(Bundle outState) {
        uiContext?.Shell.Teardown?.OnSaveInstanceState(outState);
        base.OnSaveInstanceState(outState);
    }

    public override void OnTrimMemory(TrimMemory level) {
        base.OnTrimMemory(level);
        if (uiContext?.ShellState.uiDestroyed == true) {
            if (level >= TrimMemory.RunningLow || level == TrimMemory.UiHidden) {
                MediaLibraryService.InvalidateThumbCache();
            }
            return;
        }
        uiContext?.Shell.Teardown?.OnTrimMemory(level);
    }

    public override void OnLowMemory() {
        base.OnLowMemory();
        if (uiContext?.ShellState.uiDestroyed == true) {
            MediaLibraryService.InvalidateThumbCache();
            return;
        }
        uiContext?.Shell.Teardown?.OnLowMemory();
    }

    protected override void OnDestroy() {
        uiContext?.Shell.Teardown?.OnDestroy();
        base.OnDestroy();
    }

    public override bool DispatchTouchEvent(MotionEvent ev) {
        uiContext?.Shell.Touch?.OnDispatchTouchEvent(ev);
        return base.DispatchTouchEvent(ev);
    }

    public override bool DispatchKeyEvent(KeyEvent e) {
        if (uiContext?.Shell.Touch?.TryHandleKeyEvent(e) == true) {
            return true;
        }
        return base.DispatchKeyEvent(e);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults) {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        uiContext?.Shell.Permissions?.OnRequestPermissionsResult(requestCode, permissions, grantResults);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent data) {
        base.OnActivityResult(requestCode, resultCode, data);
        uiContext?.Shell.Permissions?.OnActivityResult(requestCode, resultCode, data);
    }

    public override void OnBackPressed() {
        if (uiContext?.Shell.InsetsBack?.HandleInternalBackStep() == true) {
            return;
        }
        base.OnBackPressed();
    }

    LiveBridgeHostController TryGetBridge() =>
        uiContext is { IsUiAlive: true }
            ? uiContext.Controllers.Get<LiveBridgeHostController>() ?? uiContext.Diag.Bridge
            : null;

    // ILiveBridgeAppHost delegation
    Task<string> ILiveBridgeAppHost.GetAppStateJsonAsync() => TryGetBridge()?.GetAppStateJsonAsync() ?? Task.FromResult("{}");
    Task<string> ILiveBridgeAppHost.GetRuntimeTelemetryJsonAsync() => TryGetBridge()?.GetRuntimeTelemetryJsonAsync() ?? Task.FromResult("{}");
    Task<string> ILiveBridgeAppHost.GetSoakSnapshotJsonAsync(bool forceGc) => TryGetBridge()?.GetSoakSnapshotJsonAsync(forceGc) ?? Task.FromResult("{}");
    Task<string> ILiveBridgeAppHost.GetMutualExclusionSnapshotJsonAsync() => TryGetBridge()?.GetMutualExclusionSnapshotJsonAsync() ?? Task.FromResult("{}");
    Task<string> ILiveBridgeAppHost.GetDspTelemetryJsonAsync() => TryGetBridge()?.GetDspTelemetryJsonAsync() ?? Task.FromResult("{}");
    Task<string> ILiveBridgeAppHost.QueryLibraryJsonAsync(string query, int limit, bool musicOnly) => TryGetBridge()?.QueryLibraryJsonAsync(query, limit, musicOnly) ?? Task.FromResult("{}");
    Task<string> ILiveBridgeAppHost.DumpUiTreeJsonAsync(int maxDepth, bool includeGeometry) => TryGetBridge()?.DumpUiTreeJsonAsync(maxDepth, includeGeometry) ?? Task.FromResult("{}");
    Task<string> ILiveBridgeAppHost.CaptureUiScreenshotJsonAsync(int maxWidth, int quality) => TryGetBridge()?.CaptureUiScreenshotJsonAsync(maxWidth, quality) ?? Task.FromResult("{}");
    Task<(bool ok, string message)> ILiveBridgeAppHost.SwitchTabAsync(int tabIndex, string tabName) => TryGetBridge()?.SwitchTabAsync(tabIndex, tabName) ?? Task.FromResult((false, "ui_host_detached"));
    Task<(bool ok, string message)> ILiveBridgeAppHost.PlaybackControlAsync(string action, double? value) => TryGetBridge()?.PlaybackControlAsync(action, value) ?? Task.FromResult((false, "ui_host_detached"));
    Task<(bool ok, string message)> ILiveBridgeAppHost.OpenFileAsync(string path, bool autoPlay, int? switchToTab) => TryGetBridge()?.OpenFileAsync(path, autoPlay, switchToTab) ?? Task.FromResult((false, "ui_host_detached"));
    Task<(bool ok, string message)> ILiveBridgeAppHost.ExecuteUiActionAsync(string action, string message) => TryGetBridge()?.ExecuteUiActionAsync(action, message) ?? Task.FromResult((false, "ui_host_detached"));
    Task<(bool ok, string message)> ILiveBridgeAppHost.ClickUiElementAsync(string textQuery, int index) => TryGetBridge()?.ClickUiElementAsync(textQuery, index) ?? Task.FromResult((false, "ui_host_detached"));
    Task<(bool ok, string json)> ILiveBridgeAppHost.UiInteractAsync(JsonElement argsEl) => TryGetBridge()?.UiInteractAsync(argsEl) ?? Task.FromResult((false, "ui_host_detached"));
    Task<(bool ok, string output)> ILiveBridgeAppHost.ExecuteOnUiThreadReflectAsync(Func<(bool ok, string output)> fn) => TryGetBridge()?.ExecuteOnUiThreadReflectAsync(fn) ?? Task.FromResult((false, "ui_host_detached"));
    object ILiveBridgeAppHost.GetReflectionRoot(string rootName) => TryGetBridge()?.GetReflectionRoot(rootName);
    Task<(List<SelfCheckItem> Checks, List<UiPerfSample> PerfSamples)> ILiveBridgeAppHost.RunLiveUiSelfAuditAsync(Action<string> onProgress, CancellationToken ct) => TryGetBridge()?.RunLiveUiSelfAuditAsync(onProgress, ct) ?? Task.FromResult((new List<SelfCheckItem>(), new List<UiPerfSample>()));
    Task ILiveBridgeAppHost.ApplySettingsChangedAsync() => TryGetBridge()?.ApplySettingsChangedAsync() ?? Task.CompletedTask;
}
