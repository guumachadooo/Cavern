using Cavern.Format;
using Cavern.Format.Common;

using Cavernize.Logic.External;
using Cavernize.Logic.Models;
using Cavernize.Logic.Spatial;

using CavernizeAndroid.Playback;
using CavernizeAndroid.Services;

namespace CavernizeAndroid.Ui.Media;

/// <summary>Captures snapshot state for an in-flight background format-variant hot-swap.</summary>
public sealed class VariantSwapState {
    public LibraryTrackItem TargetVariant;
    public string TargetPath, TargetResolvedPath, PrevTitle, PrevPathSnap, FfLocSnap;
    public string NewFallbackDir, NewTrueHDSession, SwappedOldFallback, SwappedOldTrueHDSession;
    public int Generation, LgsrCfgHash;
    public bool WasPlaying, SameSong, Swapped, StaleAfterEngineBind, CommittedToRetained;
    public double BaseSec, LiveSec;
    public long StartElapsedMs, ExpectedTrackLoadEpoch, CommittedEpoch;
    public MediaArtworkMetadata PrevMetaSnap, Meta;
    public CavernizeTrack PrevTrackSnap, BestTrack, ReadyTrack;
    public UniversalLosslessTwinProvider ActiveTwinSnap, PreboundTwin;
    public RetainedMediaSessionState CommittedRetainedState, PreviousRetainedSnap;
    public CancellationToken SwapCt;
    public AudioFile NewFile, SwappedOldFile;
    public ExternalDecodedTrack NewDecodedTrueHD, SwappedOldDecoded;
}
