using System.Globalization;

using Android.App;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;

using CavernizeAndroid.Language;
using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;

namespace CavernizeAndroid.Views;

/// <summary>
/// Manages host attachment for the floating recorder pill between <c>MainActivity.rootFrameHost</c>
/// and active <see cref="OneUiModalDialog"/> windows via <see cref="WindowManagerTypes.ApplicationSubPanel"/>
/// (with fail-safe <see cref="BadTokenException"/> fallback), plus the post-stop naming modal.
/// </summary>
internal sealed class FloatingRecorderHostAttachment {
    readonly Activity activity;
    readonly FrameLayout rootHost;
    readonly Handler uiHandler;
    readonly FloatingRecorderPillViewBuilder pillBuilder;
    readonly Action<string, string, Action, string> confirmDestructiveAction;
    readonly Action onRecordingsChanged;
    readonly Func<bool> isDisposed;
    readonly Func<bool> isEnabled;
    readonly Func<bool> isActivityResumed;
    readonly Func<bool> isActivityAlive;

    // Anchor state: either inside rootHost (attachedDialog == null) or promoted as TYPE_APPLICATION_SUB_PANEL
    bool isAttachedToWindowManager;
    Dialog attachedDialog;
    WindowManagerLayoutParams subPanelParams;
    Dialog suppressedNamingDialog;
    bool isOpeningNamingDialog;

    internal bool HasSubPanelState => isAttachedToWindowManager || attachedDialog != null;
    internal bool IsWindowManagerHosted => isAttachedToWindowManager && attachedDialog != null;

    internal FloatingRecorderHostAttachment(
        Activity activity,
        FrameLayout rootHost,
        Handler uiHandler,
        FloatingRecorderPillViewBuilder pillBuilder,
        Action<string, string, Action, string> confirmDestructiveAction,
        Action onRecordingsChanged,
        Func<bool> isDisposed,
        Func<bool> isEnabled,
        Func<bool> isActivityResumed,
        Func<bool> isActivityAlive) {
        this.activity = activity;
        this.rootHost = rootHost;
        this.uiHandler = uiHandler;
        this.pillBuilder = pillBuilder;
        this.confirmDestructiveAction = confirmDestructiveAction;
        this.onRecordingsChanged = onRecordingsChanged;
        this.isDisposed = isDisposed;
        this.isEnabled = isEnabled;
        this.isActivityResumed = isActivityResumed;
        this.isActivityAlive = isActivityAlive;
    }

    int Dp(float dp) => OneUiTheme.Dp(activity, dp);

    static AndroidStrings S => AndroidStrings.Active;

    internal void OnOneUiDialogShown(Dialog dialog) {
        if (!isActivityAlive() || !isEnabled() || !isActivityResumed() || dialog == null || isOpeningNamingDialog) {
            return;
        }
        if (ReferenceEquals(dialog, suppressedNamingDialog)) {
            return;
        }
        uiHandler.Post(() => {
            if (!isActivityAlive() || !isEnabled() || !isActivityResumed() || !dialog.IsShowing || isOpeningNamingDialog) {
                return;
            }
            if (ReferenceEquals(dialog, suppressedNamingDialog)) {
                return;
            }
            TryPromoteToDialogSubPanel(dialog);
        });
    }

    internal void OnOneUiDialogDismissed(Dialog dialog) {
        if (isDisposed()) {
            return;
        }
        bool wasSuppressedNaming = ReferenceEquals(dialog, suppressedNamingDialog);
        if (wasSuppressedNaming) {
            suppressedNamingDialog = null;
        }
        bool wasAttached = ReferenceEquals(attachedDialog, dialog);
        if (wasAttached && Looper.MainLooper == Looper.MyLooper()) {
            // Detach synchronously before Android tears down the dialog's parent window token (zero WindowLeaked)
            DetachSubPanelOnly();
        }
        if (wasAttached || wasSuppressedNaming) {
            uiHandler.Post(() => {
                if (!isActivityAlive()) {
                    return;
                }
                if (ReferenceEquals(attachedDialog, dialog)) {
                    DetachSubPanelOnly();
                }
                if (isEnabled() && isActivityResumed()) {
                    AttachToBestHost();
                }
            });
        }
    }

    internal void AttachToBestHost() {
        if (isDisposed() || !isEnabled() || pillBuilder.PillContainer == null) {
            return;
        }
        Dialog topDlg = OneUiModalDialog.GetTopActiveDialog();
        if (topDlg != null && !ReferenceEquals(topDlg, suppressedNamingDialog) && TryPromoteToDialogSubPanel(topDlg)) {
            return;
        }
        AttachToRootHost();
    }

    internal void AttachToRootHost() {
        LinearLayout pill = pillBuilder.PillContainer;
        if (isDisposed() || pill == null || activity.IsFinishing || activity.IsDestroyed) {
            return;
        }
        if (!isAttachedToWindowManager && attachedDialog == null && ReferenceEquals(pill.Parent, rootHost)) {
            pill.Visibility = ViewStates.Visible;
            pill.BringToFront();
            pillBuilder.ApplyClampedPosition(animateSnap: false);
            return;
        }
        EnsureDetachedForReattach();
        pill = pillBuilder.PillContainer;
        if (pill == null) {
            return;
        }
        try {
            FrameLayout.LayoutParams lp = new(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) {
                Gravity = GravityFlags.Top | GravityFlags.Start
            };
            rootHost.AddView(pill, lp);
            pill.Visibility = ViewStates.Visible;
            pill.BringToFront();
            pill.Post(() => {
                if (isActivityAlive() && isEnabled()) {
                    pillBuilder.ApplyClampedPosition(animateSnap: false);
                }
            });
        } catch (Exception ex) {
            AppLogger.Warn("RECORDER", $"AttachToRootHost failed cleanly: {ex.Message}");
        }
    }

    internal bool TryPromoteToDialogSubPanel(Dialog dialog) {
        LinearLayout pill = pillBuilder.PillContainer;
        if (isDisposed() || pill == null || activity.IsFinishing || activity.IsDestroyed || dialog == null || !dialog.IsShowing) {
            return false;
        }
        if (isAttachedToWindowManager && ReferenceEquals(attachedDialog, dialog) && pill.IsAttachedToWindow) {
            return true;
        }
        View decor = dialog.Window?.DecorView;
        IBinder token = decor?.WindowToken;
        if (decor == null || !decor.IsAttachedToWindow || token == null) {
            return false;
        }
        IWindowManager wm = activity.WindowManager;
        if (wm == null) {
            return false;
        }

        EnsureDetachedForReattach();
        pill = pillBuilder.PillContainer;
        if (pill == null) {
            return false;
        }
        pillBuilder.ClampCurrentPosition();

        WindowManagerLayoutParams lp = new(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent,
            WindowManagerTypes.ApplicationSubPanel,
            WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen | WindowManagerFlags.HardwareAccelerated,
            Format.Translucent) {
            Gravity = GravityFlags.Top | GravityFlags.Start,
            Token = token,
            X = (int)Math.Round(pillBuilder.CurrentX),
            Y = (int)Math.Round(pillBuilder.CurrentY)
        };

        try {
            pill.TranslationX = 0f;
            pill.TranslationY = 0f;
            pill.Visibility = ViewStates.Visible;
            wm.AddView(pill, lp);
            isAttachedToWindowManager = true;
            attachedDialog = dialog;
            subPanelParams = lp;
            return true;
        } catch (Exception ex) {
            // KILL W64-WIN-03: Never crash on BadTokenException; fall back cleanly to MainActivity rootFrameHost
            AppLogger.Warn("RECORDER", $"SubPanel attach fallback to rootHost: {ex.Message}");
            isAttachedToWindowManager = false;
            attachedDialog = null;
            subPanelParams = null;
            EnsureDetachedForReattach();
            AttachToRootHost();
            return false;
        }
    }

    internal bool TryUpdateSubPanelLayout(float x, float y) {
        LinearLayout pill = pillBuilder.PillContainer;
        if (!isAttachedToWindowManager || attachedDialog == null || subPanelParams == null || pill == null || !pill.IsAttachedToWindow) {
            return false;
        }
        subPanelParams.X = (int)Math.Round(x);
        subPanelParams.Y = (int)Math.Round(y);
        try {
            activity.WindowManager?.UpdateViewLayout(pill, subPanelParams);
        } catch {
            // Ignore transient layout update errors while dialog is closing
        }
        return true;
    }

    internal void EnsureDetachedForReattach() {
        pillBuilder.PillContainer?.Animate()?.Cancel();
        DetachFromCurrentHost();
        LinearLayout pill = pillBuilder.PillContainer;
        if (pill != null && pill.Parent != null) {
            // Defensive safety net: if Android left a stale ViewRootImpl/parent on a dying dialog window,
            // rebuild a fresh detached pill so ViewGroup.AddView / WindowManager.AddView can NEVER throw IllegalStateException.
            AppLogger.Warn("RECORDER", $"Pill retained parent ({pill.Parent.GetType().Name}) after detach; rebuilding clean pill.");
            pillBuilder.RebuildDetachedPill();
        }
    }

    internal void DetachFromCurrentHost() {
        try { suppressedNamingDialog?.Dismiss(); } catch { }
        suppressedNamingDialog = null;
        DetachSubPanelOnly();
        RemoveFromViewParentIfAny();
    }

    internal void DetachSubPanelOnly() {
        LinearLayout pill = pillBuilder.PillContainer;
        // WindowManager-attached root views have android.view.ViewRootImpl as Parent (non-null, non-ViewGroup).
        bool hasNonViewGroupParent = pill?.Parent != null && pill.Parent is not ViewGroup;
        if (!isAttachedToWindowManager && attachedDialog == null && subPanelParams == null && !hasNonViewGroupParent) {
            return;
        }
        isAttachedToWindowManager = false;
        attachedDialog = null;
        subPanelParams = null;
        if (pill != null) {
            try {
                // RemoveViewImmediate synchronously clears ViewRootImpl parent before returning (unlike async RemoveView)
                activity.WindowManager?.RemoveViewImmediate(pill);
            } catch {
                // Window already torn down or not registered in WindowManager
            }
        }
    }

    internal void RemoveFromViewParentIfAny() {
        if (pillBuilder.PillContainer?.Parent is ViewGroup vg) {
            try {
                vg.RemoveView(pillBuilder.PillContainer);
            } catch {
                // Best-effort detach
            }
        }
    }

    internal void ShowPostStopNamingModal(FlightRecordingManifest manifest) {
        if (isDisposed() || !isActivityAlive() || manifest == null || activity.IsFinishing || activity.IsDestroyed) {
            return;
        }
        // Drop pill cleanly behind the naming modal while the user types bug title & notes
        if (isEnabled() && isAttachedToWindowManager) {
            AttachToRootHost();
        }

        LinearLayout body = new(activity) { Orientation = Orientation.Vertical };
        body.SetPadding(0, Dp(2), 0, Dp(4));

        string audioTag = !string.IsNullOrEmpty(manifest.AudioOutputFile)
            ? $"{manifest.AudioSampleRate / 1000.0:0.#}kHz {(manifest.FlacCompressed ? "FLAC" : "WAV")}"
            : S["FlightRecAudioNone"];
        string summaryLine = string.Format(
            CultureInfo.InvariantCulture,
            S["FlightRecNameSummaryFmt"],
            manifest.DurationSeconds,
            audioTag,
            Math.Max(1L, manifest.TotalBytes / 1024L),
            manifest.JankCount,
            manifest.GlitchWindows,
            manifest.ErrorCount);
        TextView summaryTv = new(activity) {
            Text = summaryLine,
            TextSize = 11.5f
        };
        summaryTv.SetTextColor(OneUiTheme.PrimaryHigh);
        summaryTv.Typeface = OneUiTheme.GetAppleFontBold(activity);
        summaryTv.SetPadding(Dp(10), Dp(7), Dp(10), Dp(7));
        summaryTv.Background = OneUiTheme.CreateRoundedDrawable(
            activity,
            OneUiTheme.WithAlpha(OneUiTheme.Primary, 36),
            12f,
            OneUiTheme.WithAlpha(OneUiTheme.Primary, 115),
            1f);
        body.AddView(summaryTv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        if (manifest.StoppedByCap && !string.IsNullOrEmpty(manifest.CapReason)) {
            TextView capTv = new(activity) {
                Text = string.Format(S["FlightRecAutoStopCapFmt"], manifest.CapReason),
                TextSize = 11.2f
            };
            capTv.SetTextColor(OneUiTheme.FunctionalAmber);
            capTv.SetPadding(0, 0, 0, Dp(8));
            body.AddView(capTv);
        }

        TextView nameLbl = new(activity) {
            Text = S["FlightRecNameInputLabel"],
            TextSize = 12f
        };
        nameLbl.SetTextColor(OneUiTheme.TextSub);
        nameLbl.SetPadding(0, Dp(2), 0, Dp(4));
        body.AddView(nameLbl);

        EditText nameInput = new(activity) {
            Text = "",
            Hint = S["FlightRecNameInputHint"],
            TextSize = 13.5f,
            InputType = InputTypes.ClassText | InputTypes.TextFlagCapSentences
        };
        nameInput.SetSingleLine(true);
        nameInput.SetTextColor(OneUiTheme.TextPrimary);
        nameInput.SetHintTextColor(OneUiTheme.TextMuted);
        nameInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        nameInput.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        body.AddView(nameInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) {
            BottomMargin = Dp(8)
        });

        TextView notesLbl = new(activity) {
            Text = S["FlightRecNotesInputLabel"],
            TextSize = 12f
        };
        notesLbl.SetTextColor(OneUiTheme.TextSub);
        notesLbl.SetPadding(0, Dp(2), 0, Dp(4));
        body.AddView(notesLbl);

        EditText notesInput = new(activity) {
            Text = "",
            Hint = S["FlightRecNotesInputHint"],
            TextSize = 12.5f,
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences
        };
        notesInput.SetMinLines(2);
        notesInput.SetMaxLines(4);
        notesInput.SetTextColor(OneUiTheme.TextPrimary);
        notesInput.SetHintTextColor(OneUiTheme.TextMuted);
        notesInput.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
        notesInput.Background = OneUiTheme.CreateRoundedDrawable(activity, OneUiTheme.SurfaceModalRow, 14f, OneUiTheme.BorderSubtle, 1f);
        body.AddView(notesInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        Dialog dlg;
        isOpeningNamingDialog = true;
        try {
            dlg = OneUiModalDialog.Show(
                activity,
                S["FlightRecNameModalTitle"],
                customContent: body,
                icon: OneUiIconType.Logs,
                iconBadgeColor: OneUiTheme.FunctionalRed,
                positiveText: S["FlightRecSaveBtn"],
                onPositive: () => {
                    string rawTitle = nameInput.Text?.Trim() ?? "";
                    string rawNotes = notesInput.Text?.Trim() ?? "";
                    string finalTitle = string.IsNullOrWhiteSpace(rawTitle) ? manifest.Name : rawTitle;
                    _ = Task.Run(() => {
                        (bool ok, FlightRecordingManifest updated, _) =
                            DiagnosticFlightRecorderService.RenameRecording(manifest.Id, finalTitle, rawNotes);
                        uiHandler.Post(() => {
                            if (!isActivityAlive()) {
                                return;
                            }
                            onRecordingsChanged?.Invoke();
                            Toast.MakeText(
                                activity,
                                string.Format(S["FlightRecSavedToastFmt"], ok && updated != null ? updated.Name : finalTitle),
                                ToastLength.Short).Show();
                        });
                    });
                },
                negativeText: S["FlightRecDiscardBtn"],
                onNegative: () => {
                    // Rule #15: Mandatory 2-step confirmation before destructive discard
                    confirmDestructiveAction?.Invoke(
                        S["FlightRecDiscardConfirmTitle"],
                        S["FlightRecDiscardConfirmMsg"],
                        () => {
                            _ = Task.Run(() => {
                                DiagnosticFlightRecorderService.DeleteRecording(manifest.Id);
                                uiHandler.Post(() => {
                                    if (!isActivityAlive()) {
                                        return;
                                    }
                                    onRecordingsChanged?.Invoke();
                                    Toast.MakeText(activity, S["FlightRecDiscardedToast"], ToastLength.Short).Show();
                                });
                            });
                        },
                        S["FlightRecDiscardBtn"]);
                },
                cancelable: false);
            suppressedNamingDialog = dlg;
        } catch (WindowManagerBadTokenException ex) {
            AppLogger.Warn("RECORDER", $"ShowPostStopNamingModal skipped (bad window token): {ex.Message}");
            suppressedNamingDialog = null;
        } catch (Exception ex) {
            AppLogger.Warn("RECORDER", $"ShowPostStopNamingModal failed: {ex.Message}");
            suppressedNamingDialog = null;
        } finally {
            isOpeningNamingDialog = false;
        }
    }
}
