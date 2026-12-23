using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;

using Cavernize.Logic.Spatial;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;

namespace CavernizeAndroid.Ui.Shell;

/// <summary>
/// Manages Android runtime permission requests/results (media, Bluetooth, microphone/narration),
/// incoming view/send intents, and SAF/document activity result dispatching.
/// </summary>
public sealed class PermissionsAndIntentsController {
    readonly MainUiContext ui;

    /// <summary>Initializes a new <see cref="PermissionsAndIntentsController"/> bound to <paramref name="ui"/>.</summary>
    public PermissionsAndIntentsController(MainUiContext ui) {
        this.ui = ui ?? throw new ArgumentNullException(nameof(ui));
    }

    MainActivity Host => ui.Host;
    AndroidStrings S => ui.S;
    FileExplorerLauncherController FileExplorer => ui.Controllers.GetOrCreate(() => new FileExplorerLauncherController(ui));

    public void RequestMediaPermissionsIfNeeded() {
        MainActivity host = Host;
        List<string> needed = [];
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) {
            if (host.CheckSelfPermission(Manifest.Permission.ReadMediaAudio) != Permission.Granted) {
                needed.Add(Manifest.Permission.ReadMediaAudio);
            }
            bool hasVisualAccess = host.CheckSelfPermission(Manifest.Permission.ReadMediaVideo) == Permission.Granted ||
                (OperatingSystem.IsAndroidVersionAtLeast(34) &&
                 host.CheckSelfPermission(Manifest.Permission.ReadMediaVisualUserSelected) == Permission.Granted);
            if (!hasVisualAccess) {
                needed.Add(Manifest.Permission.ReadMediaVideo);
            }
            if (host.CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted) {
                needed.Add(Manifest.Permission.PostNotifications);
            }
        } else {
            if (host.CheckSelfPermission(Manifest.Permission.ReadExternalStorage) != Permission.Granted) {
                needed.Add(Manifest.Permission.ReadExternalStorage);
            }
            if (!OperatingSystem.IsAndroidVersionAtLeast(30) &&
                host.CheckSelfPermission(Manifest.Permission.WriteExternalStorage) != Permission.Granted) {
                needed.Add(Manifest.Permission.WriteExternalStorage);
            }
        }
        if (needed.Count > 0) {
            host.RequestPermissions(needed.ToArray(), CavernizeAndroid.Ui.ActivityRequestCodes.ReqPermissions);
        }
    }

    public void RequestBluetoothPermissionsIfNeeded(HeadTrackerSourceKind source) {
        MainActivity host = Host;
        List<string> needed = [];
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) {
            if (host.CheckSelfPermission(Manifest.Permission.BluetoothConnect) != Permission.Granted) {
                needed.Add(Manifest.Permission.BluetoothConnect);
            }
            if (source == HeadTrackerSourceKind.BleOsc &&
                host.CheckSelfPermission(Manifest.Permission.BluetoothScan) != Permission.Granted) {
                needed.Add(Manifest.Permission.BluetoothScan);
            }
        } else if (source == HeadTrackerSourceKind.BleOsc &&
                   host.CheckSelfPermission(Manifest.Permission.AccessFineLocation) != Permission.Granted) {
            needed.Add(Manifest.Permission.AccessFineLocation);
        }
        if (needed.Count > 0) {
            host.RequestPermissions(needed.ToArray(), CavernizeAndroid.Ui.ActivityRequestCodes.ReqBluetoothPermissions);
        }
    }

    public bool RequestRecordAudioPermissionIfNeeded() {
        MainActivity host = Host;
        if (host.CheckSelfPermission(Manifest.Permission.RecordAudio) == Permission.Granted) {
            return true;
        }
        host.RequestPermissions([Manifest.Permission.RecordAudio], CavernizeAndroid.Ui.ActivityRequestCodes.ReqRecordAudioPermission);
        return false;
    }

    public bool EnsureVoiceNarrationMicPermissionFromOverlay() {
        bool granted = RequestRecordAudioPermissionIfNeeded();
        ui.Settings.FlightRecorder.RefreshFlightRecorderUi();
        return granted;
    }

    public bool HasAnyMediaReadPermission() {
        MainActivity host = Host;
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) {
            return host.CheckSelfPermission(Manifest.Permission.ReadMediaAudio) == Permission.Granted ||
                host.CheckSelfPermission(Manifest.Permission.ReadMediaVideo) == Permission.Granted ||
                (OperatingSystem.IsAndroidVersionAtLeast(34) &&
                 host.CheckSelfPermission(Manifest.Permission.ReadMediaVisualUserSelected) == Permission.Granted);
        }
        return host.CheckSelfPermission(Manifest.Permission.ReadExternalStorage) == Permission.Granted;
    }

    public void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults) {
        MainActivity host = Host;
        if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqPermissions) {
            if (HasAnyMediaReadPermission()) {
                ui.Music.Library.RefreshLibraryScanAsync(force: ui.MusicRefs.librarySnapshot == null || ui.MusicRefs.librarySnapshot.Tracks.Count == 0);
            }
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqBluetoothPermissions) {
            bool allGranted = grantResults != null && grantResults.Length > 0 && grantResults.All(r => r == Permission.Granted);
            if (!allGranted) {
                FileExplorer.ShowToast(S["HeadTrackingPermNeededToast"]);
            }
            ui.ShellState.headTrackingManager?.ApplySettings();
            ui.Settings.Headphones.RefreshHeadTrackingUi();
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqRecordAudioPermission) {
            bool granted = grantResults != null && grantResults.Length > 0 && grantResults[0] == Permission.Granted;
            if (!granted) {
                if (ui.ShellState.store?.FloatingRecorderIncludeVoiceNarration == true) {
                    FileExplorer.ShowToast(S["FlightRecVoicePermDeniedToast"]);
                } else {
                    FileExplorer.ShowToast(S["ProAudioMicPermNeededToast"]);
                }
            }
            if (ui.ShellState.store?.FloatingRecorderIncludeVoiceNarration == true) {
                ui.Settings.FlightRecorder.RefreshFlightRecorderUi();
                ui.ShellState.floatingRecorderOverlay?.RefreshVoiceToggleVisuals();
            }
            ui.ShellState.audioOutput?.ApplyProAudioConfig(ui.ShellState.store.BuildProAudioConfig());
            ui.Settings.ProAudio.RefreshProAudioUi();
        }
    }

    public void HandleIncomingIntent(Intent intent) {
        Android.Net.Uri uri = intent.Data;
        if (uri == null) {
            if (OperatingSystem.IsAndroidVersionAtLeast(33)) {
                uri = intent.GetParcelableExtra(Intent.ExtraStream, Java.Lang.Class.FromType(typeof(Android.Net.Uri))) as Android.Net.Uri;
            } else if (intent.Extras != null) {
#pragma warning disable CS0618, CA1422
                uri = intent.GetParcelableExtra(Intent.ExtraStream) as Android.Net.Uri;
#pragma warning restore CS0618, CA1422
            }
        }
        if (uri != null) {
            ui.Media.Loader.LoadUriAsync(uri);
        }
    }

    void ResolvePickedUriAndDispatch(Android.Net.Uri pickedUri, string opTag, Action<string> onResolvedUi) {
        if (pickedUri == null || !ui.IsUiAlive) {
            return;
        }
        MainActivity host = Host;
        _ = Task.Run(() => {
            string path;
            try {
                path = AndroidFileHelper.ResolveReadablePath(host, pickedUri);
            } catch (Exception ex) {
                AppLogger.Warn($"{opTag} SAF resolve failed: {ex.Message}");
                ui.RunOnUiThreadSafe(() => {
                    if (!ui.IsUiAlive) {
                        return;
                    }
                    ui.Shell.Helpers?.ShowError(ex.Message);
                });
                return;
            }
            ui.RunOnUiThreadSafe(() => {
                if (!ui.IsUiAlive) {
                    return;
                }
                onResolvedUi(path);
            });
        });
    }

    public void OnActivityResult(int requestCode, Result resultCode, Intent data) {
        if (resultCode != Result.Ok || data == null) {
            return;
        }
        if (ui.Sound.Presets.TryHandleEpoch5ActivityResult(requestCode, resultCode, data)) {
            return;
        }

        if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqOpenMedia && data.Data != null) {
            ui.Media.Loader.LoadUriAsync(data.Data);
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqBatchMedia) {
            List<Android.Net.Uri> uris = [];
            if (data.ClipData != null) {
                for (int i = 0; i < data.ClipData.ItemCount; i++) {
                    Android.Net.Uri itemUri = data.ClipData.GetItemAt(i)?.Uri;
                    if (itemUri != null) {
                        uris.Add(itemUri);
                    }
                }
            } else if (data.Data != null) {
                uris.Add(data.Data);
            }
            if (uris.Count > 0) {
                ui.Settings.Queue.AddUrisToQueueAsync(uris);
            }
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadHrir && data.Data != null) {
            Android.Net.Uri pickedUri = data.Data;
            ResolvePickedUriAndDispatch(pickedUri, "ReqLoadHrir", path => ui.Settings.Binaural?.ImportCustomBinauralFile(path));
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadFilters && data.Data != null) {
            Android.Net.Uri pickedUri = data.Data;
            ResolvePickedUriAndDispatch(pickedUri, "ReqLoadFilters", path => ui.Settings.Headphones?.TryLoadRoomFilters(path));
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadSubtitles && data.Data != null) {
            Android.Net.Uri pickedUri = data.Data;
            ResolvePickedUriAndDispatch(pickedUri, "ReqLoadSubtitles", path => FileExplorer?.LoadExternalSubtitleFromPath(path));
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadAutoEq && data.Data != null) {
            Android.Net.Uri pickedUri = data.Data;
            ResolvePickedUriAndDispatch(pickedUri, "ReqLoadAutoEq", path => ui.Settings.AutoEq?.ImportCustomAutoEqFile(path));
        } else if (requestCode == CavernizeAndroid.Ui.ActivityRequestCodes.ReqLoadOnnxModel && data.Data != null) {
            Android.Net.Uri pickedUri = data.Data;
            ResolvePickedUriAndDispatch(pickedUri, "ReqLoadOnnxModel", path => ui.Settings.OnnxImport?.ImportCustomOnnxModelFromPath(path));
        }
    }
}
