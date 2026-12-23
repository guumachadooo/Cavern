using Android.Animation;
using Android.Widget;

using CavernizeAndroid.Services;
using CavernizeAndroid.Theme;
using CavernizeAndroid.Views;

namespace CavernizeAndroid.Ui;

/// <summary>Shared Music, Library, and Lyrics view/cache references across modular Music controllers.</summary>
public sealed class UiMusicViewRefs {
    public List<(LibraryAlbumGroup Alb, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> cachedAlbumEntries = [];
    public List<(LibraryArtistGroup Art, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> cachedArtistEntries = [];
    public List<(LibraryFolderGroup Fld, List<LibraryMergedTrack> Merged, long MaxModTicks, double MaxScore, int BestTier)> cachedFolderEntries = [];
    public List<(LibraryAlbumGroup Alb, List<LibraryMergedTrack> Merged)> cachedQueryAlbums = [];
    public List<(LibraryArtistGroup Art, List<LibraryMergedTrack> Merged)> cachedQueryArtists = [];
    public List<(LibraryFolderGroup Fld, List<LibraryMergedTrack> Merged)> cachedQueryFolders = [];
    public LibraryCategory libraryCategory = LibraryCategory.Albums;
    public LibraryCategory cachedQueryCat;
    public LibraryAlbumGroup selectedLibraryAlbum;
    public LibraryFolderGroup selectedLibraryFolder;
    public MediaLibrarySnapshot librarySnapshot, cachedLibIndexSnap, cachedQuerySnap;
    public string lastStageBoundPath, selectedLibraryArtist, librarySearchQuery = "", inFlightLibIndexFingerprint = "", cachedLibFoldersJson = "", cachedQueryStr = "";
    public int libraryRenderLimit = 72, libraryRenderGeneration, onlineEnrichGeneration, activeLibraryQueueIndex = -1, libraryFilterRevision = 1, libraryIndexRequestSeq;
    public int cachedLibIndexRevision = -1, cachedLibSpatialMode = -1, cachedLibMediaMode = -1, cachedLibSortMode = -1, cachedLibFolderMode = -1, cachedHiddenNoiseCount, cachedQueryRevision = -1;
    public bool isLibraryScanning, isIncrementalSyncRunning, cachedLibHideNoise, isLyricsSingDockExpanded, isFormatPillExpanded, isFormatPillShowingExpandedChips;
    public volatile bool isLibraryIndexBuilding;
    public readonly List<LibraryTrackItem> activeLibraryQueue = [];
    public List<LibraryTrackItem> cachedVisibleTracks = [], currentTrackVariants = [];
    public List<LibraryMergedTrack> cachedMergedTracks = [], cachedQueryMergedTracks = [];
    public List<SmartCleanInspectionEntry> cachedSmartCleanEntries = [];
    public EditText librarySearchInput;
    public Java.Lang.Runnable librarySearchDebounceRunnable;
    public TextView[] libCatTabs, libMediaTypeTabs;
    public Android.App.Dialog fullscreenVideoDlg;
    public CavernizeAndroid.Ui.Music.RoundedArtworkView musicLyricsMiniArt;
    public OneUiSeekBar musicLyricsVocalSeekBar;
    public HorizontalScrollView musicFormatScrollView;
    public ValueAnimator formatPillAnimator;
    public float formatExpandFraction;
    public int spatialBadgeFullTextWidthPx, formatCollapsedWidthPx, formatExpandedWidthPx, stageAnimGen;
    public FrameLayout librarySearchClearBtn, musicFormatPillContainer, musicBottomLeftBtn, musicBottomLoopBtn;
    public LinearLayout libQualityFilterBtn, libSortBtn, libNoiseToggleBtn, libFolderScopeChip, libraryListHost;
    public LinearLayout musicLyricsContainer, musicLyricsSingDock, musicLyricsSingToggleBtn, musicTitleRow, badgeFormatRow, musicSpatialBadgePill, musicFormatSwitchRow, musicTransportRow, musicVolRow, musicSpatialToggleRow, musicBottomActionRow, musicUpmixToggleBtn, musicBottomSpatialBtn, musicAiToggleBtn;
    public OneUiIconView libQualityFilterIcon, libSortIcon, libNoiseToggleIcon, libFolderScopeIcon, musicLyricsSingToggleIcon, musicLyricsSingMicIcon, musicSpatialBadgeIcon, musicUpmixIcon, musicBottomSpatialIcon, musicAiToggleIcon, musicBottomLeftIcon, musicBottomLoopIcon;
    public TextView libQualityFilterText, libSortText, libNoiseToggleText, libFolderScopeText, libraryStatusText, musicLyricsHeaderTitle, musicLyricsHeaderSub, musicLyricsSingToggleText, musicLyricsSingPctText, musicTitleText, musicArtistText, musicSpatialBadgeText, musicUpmixText, musicBottomSpatialText, musicAiToggleText;
    public Button musicLyricsKaraokeBtn, musicLyricsPureInstrBtn, musicLyricsLiveMicBtn, musicLyricsMicSourceBtn, musicLyricsCacheBtn, musicLyricsMixMatchBtn, musicLyricsVocalAbBtn, musicLyricsScarlettBtn;
}
