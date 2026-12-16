#nullable enable

using Cavern;
using Cavern.Format.Renderers;
using Cavern.Listeners;
using Cavern.Virtualizer;

using Cavernize.Logic.Models;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Platform;

namespace Cavernize.Logic.Rendering;

/// <summary>
/// Handles main steps of the Cavernize process while being extensible.
/// </summary>
public sealed class ConversionEnvironment {
    /// <summary>
    /// Isolated platform and listener context bound to this conversion environment.
    /// </summary>
    public ConversionContext Context { get; }

    /// <summary>
    /// Playback environment used for rendering.
    /// </summary>
    public Listener Listener { get; private set; }

    /// <summary>
    /// Keeper of loaded files and settings.
    /// </summary>
    readonly ICavernizeApp app;

    /// <summary>
    /// Handles main steps of the Cavernize process while being extensible.
    /// </summary>
    /// <param name="app">Application implementation keeping loaded files and settings.</param>
    /// <param name="context">Optional isolated conversion context; if null, a fresh isolated context is created.</param>
    public ConversionEnvironment(ICavernizeApp app, ConversionContext? context = null) {
        this.app = app ?? throw new ArgumentNullException(nameof(app));
        Context = context ?? ConversionContext.CreateIsolated();
        using var _ = Context.EnterListenerScope();
        Listener = new Listener(Context.ListenerContext, loadGlobals: false) {
            UpdateRate = 64,
            AudioQuality = QualityModes.Perfect
        };
    }

    /// <summary>
    /// Enters an isolated <see cref="VirtualizerFilter"/> static-state scope followed by this environment's
    /// <see cref="ListenerContext"/> scope on the calling thread, disposing them in reverse order.
    /// </summary>
    public IDisposable EnterIsolatedScope() => new IsolatedConversionScope(Context);

    /// <summary>
    /// Set up the listening environment for playing back the specified track.
    /// </summary>
    public void AttachToListener(CavernizeTrack target) {
        using ListenerContext.Scope listenerScope = Context.EnterListenerScope();
        ListenerContext listenerCtx = Context.ListenerContext;
        app.RenderTarget.Apply(app.RenderingSettings.SurroundSwap, listenerCtx);
        if (app.RenderTarget is not VirtualizerRenderTarget && app.ExportFormat.MaxChannels < listenerCtx.Channels.Length) {
            throw new OverMaxChannelsException(listenerCtx.Channels.Length, app.ExportFormat.MaxChannels);
        }

        if (app.RenderingSettings.SpeakerVirtualizer) {
            VirtualizerFilter.SetupForSpeakers();
            Listener.SampleRate = VirtualizerFilter.FilterSampleRate;
        }

        // Prevent height limiting without double-attenuating E-AC-3 JOC (EnhancedAC3Renderer already applies 0.707f per object)
        float safeGain = target.Renderer.HasObjects && target.Renderer is not EnhancedAC3Renderer
            ? app.RenderTarget.GetSafeGain()
            : 1f;
        Listener.Volume = app.RenderingSettings.Gain * safeGain;
        Listener.LFEVolume = app.RenderingSettings.LFEVolume;
        Listener.LFESeparation = app.RenderTarget is VirtualizerRenderTarget || !HasPhysicalLfe(listenerCtx.Channels);

        if (app.RenderTarget is VirtualizerRenderTarget || app.RenderingSettings.SpeakerVirtualizer) {
            if (app.RenderingSettings.RoomCorrection != null && app.RenderingSettings.RoomCorrection.SampleRate != VirtualizerFilter.FilterSampleRate) {
                throw new SampleRateMismatchException();
            }
            Listener.SampleRate = VirtualizerFilter.FilterSampleRate;
        } else {
            Listener.SampleRate = app.RenderingSettings.RoomCorrection?.SampleRate ?? target.SampleRate;
        }

        if (app.RenderingSettings.RoomCorrectionUsable) {
            Listener = new ConvolvedListener(listenerCtx, loadGlobals: false) {
                SampleRate = Listener.SampleRate,
                UpdateRate = Listener.UpdateRate,
                AudioQuality = Listener.AudioQuality,
                Volume = Listener.Volume,
                LFEVolume = Listener.LFEVolume,
                LFESeparation = Listener.LFESeparation,
                ConvolutionClip = app.RenderingSettings.RoomCorrection
            };
        } else if (Listener is ConvolvedListener) {
            Listener = new Listener(listenerCtx, loadGlobals: false) {
                SampleRate = Listener.SampleRate,
                UpdateRate = 64,
                AudioQuality = QualityModes.Perfect,
                Volume = Listener.Volume,
                LFEVolume = Listener.LFEVolume,
                LFESeparation = Listener.LFESeparation
            };
        }

        Listener.DetachAllSources();
        target.Attach(Listener, app.UpmixingSettings);

        if (app.RenderTarget is VirtualizerRenderTarget || app.RenderingSettings.SpeakerVirtualizer) {
            Listener.SampleRate = VirtualizerFilter.FilterSampleRate;
        } else if (app.RenderingSettings.RoomCorrection != null) {
            Listener.SampleRate = app.RenderingSettings.RoomCorrection.SampleRate;
        }
    }

    /// <summary>
    /// Checks whether any channel in <paramref name="channels"/> is marked as a dedicated LFE subwoofer.
    /// </summary>
    static bool HasPhysicalLfe(Channel[]? channels) {
        if (channels == null) {
            return false;
        }
        for (int i = 0; i < channels.Length; i++) {
            if (channels[i].LFE) {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Reset the environment, prepare for next attachment.
    /// </summary>
    public void Reset() {
        using ListenerContext.Scope scope = Context.EnterListenerScope();
        Listener.DetachAllSources();
    }

    sealed class IsolatedConversionScope : IDisposable {
        readonly IDisposable virtualizerScope;
        ListenerContext.Scope listenerScope;
        bool disposed;

        public IsolatedConversionScope(ConversionContext context) {
            virtualizerScope = VirtualizerFilter.BeginStaticStateScope();
            try {
                listenerScope = context.EnterListenerScope();
            } catch {
                virtualizerScope.Dispose();
                throw;
            }
        }

        public void Dispose() {
            if (disposed) {
                return;
            }
            disposed = true;
            try {
                listenerScope.Dispose();
            } finally {
                virtualizerScope.Dispose();
            }
        }
    }
}
