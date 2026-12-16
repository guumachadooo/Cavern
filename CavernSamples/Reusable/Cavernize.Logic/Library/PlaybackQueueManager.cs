#nullable enable

namespace Cavernize.Logic.Library;

/// <summary>
/// Thread-safe, pure playback queue state machine supporting enqueue, reorder, remove,
/// deterministic-seed shuffle, and repeat-mode cycling.
/// </summary>
public sealed class PlaybackQueueManager {
    sealed record QueueSlot(Guid SlotId, LibraryTrackRecord Track);

    readonly object syncLock = new();
    readonly List<QueueSlot> originalOrder = new();
    readonly List<QueueSlot> activeOrder = new();
    int currentIndex = -1;
    bool isShuffleEnabled;
    RepeatMode repeatMode = RepeatMode.Off;

    /// <summary>
    /// Snapshot of tracks in active playback order.
    /// </summary>
    public IReadOnlyList<LibraryTrackRecord> Items {
        get {
            lock (syncLock) {
                LibraryTrackRecord[] snapshot = new LibraryTrackRecord[activeOrder.Count];
                for (int i = 0; i < activeOrder.Count; i++) {
                    snapshot[i] = activeOrder[i].Track;
                }
                return snapshot;
            }
        }
    }

    /// <summary>
    /// Total number of tracks currently in the queue.
    /// </summary>
    public int Count {
        get {
            lock (syncLock) {
                return activeOrder.Count;
            }
        }
    }

    /// <summary>
    /// Active zero-based index in <see cref="Items"/>, or <c>-1</c> when empty.
    /// </summary>
    public int CurrentIndex {
        get {
            lock (syncLock) {
                return currentIndex;
            }
        }
    }

    /// <summary>
    /// True when shuffle mode is active.
    /// </summary>
    public bool IsShuffleEnabled {
        get {
            lock (syncLock) {
                return isShuffleEnabled;
            }
        }
    }

    /// <summary>
    /// Current repeat behavior (<see cref="RepeatMode.Off"/>, <see cref="RepeatMode.All"/>, <see cref="RepeatMode.One"/>).
    /// </summary>
    public RepeatMode RepeatMode {
        get {
            lock (syncLock) {
                return repeatMode;
            }
        }
    }

    /// <summary>
    /// Currently selected track, or <c>null</c> if the queue is empty or no track is active.
    /// </summary>
    public LibraryTrackRecord? CurrentTrack {
        get {
            lock (syncLock) {
                return currentIndex >= 0 && currentIndex < activeOrder.Count
                    ? activeOrder[currentIndex].Track
                    : null;
            }
        }
    }

    /// <summary>
    /// Replaces the queue with <paramref name="tracks"/> and selects <paramref name="startIndex"/>.
    /// Resets shuffle state to match the provided sequence.
    /// </summary>
    public void SetQueue(IReadOnlyList<LibraryTrackRecord> tracks, int startIndex = 0) {
        ArgumentNullException.ThrowIfNull(tracks);

        lock (syncLock) {
            originalOrder.Clear();
            activeOrder.Clear();

            for (int i = 0; i < tracks.Count; i++) {
                LibraryTrackRecord? item = tracks[i];
                if (item is not null) {
                    QueueSlot slot = new(Guid.NewGuid(), item);
                    originalOrder.Add(slot);
                    activeOrder.Add(slot);
                }
            }

            isShuffleEnabled = false;
            if (activeOrder.Count == 0) {
                currentIndex = -1;
            } else {
                currentIndex = Math.Clamp(startIndex, 0, activeOrder.Count - 1);
            }
        }
    }

    /// <summary>
    /// Appends <paramref name="track"/> to the end of the queue, selecting it automatically if the queue was empty.
    /// </summary>
    public void Enqueue(LibraryTrackRecord track) {
        ArgumentNullException.ThrowIfNull(track);

        lock (syncLock) {
            QueueSlot slot = new(Guid.NewGuid(), track);
            originalOrder.Add(slot);
            activeOrder.Add(slot);
            if (currentIndex < 0) {
                currentIndex = 0;
            }
        }
    }

    /// <summary>
    /// Moves an item from <paramref name="fromIndex"/> to <paramref name="toIndex"/> while keeping <see cref="CurrentTrack"/> pinned.
    /// </summary>
    public bool MoveItem(int fromIndex, int toIndex) {
        lock (syncLock) {
            if (fromIndex < 0 || fromIndex >= activeOrder.Count || toIndex < 0 || toIndex >= activeOrder.Count) {
                return false;
            }
            if (fromIndex == toIndex) {
                return true;
            }

            QueueSlot? current = currentIndex >= 0 && currentIndex < activeOrder.Count
                ? activeOrder[currentIndex]
                : null;

            QueueSlot item = activeOrder[fromIndex];
            activeOrder.RemoveAt(fromIndex);
            activeOrder.Insert(toIndex, item);

            if (!isShuffleEnabled) {
                originalOrder.Clear();
                originalOrder.AddRange(activeOrder);
            }

            if (current is not null) {
                if (currentIndex == fromIndex) {
                    currentIndex = toIndex;
                } else if (fromIndex < currentIndex && toIndex >= currentIndex) {
                    currentIndex--;
                } else if (fromIndex > currentIndex && toIndex <= currentIndex) {
                    currentIndex++;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Removes the item at <paramref name="index"/> and updates <see cref="CurrentIndex"/> safely.
    /// </summary>
    public bool RemoveAt(int index) {
        lock (syncLock) {
            if (index < 0 || index >= activeOrder.Count) {
                return false;
            }

            QueueSlot removed = activeOrder[index];
            activeOrder.RemoveAt(index);
            for (int i = 0; i < originalOrder.Count; i++) {
                if (originalOrder[i].SlotId == removed.SlotId) {
                    originalOrder.RemoveAt(i);
                    break;
                }
            }

            if (activeOrder.Count == 0) {
                currentIndex = -1;
            } else if (index < currentIndex) {
                currentIndex--;
            } else if (currentIndex >= activeOrder.Count) {
                currentIndex = activeOrder.Count - 1;
            }

            return true;
        }
    }

    /// <summary>
    /// Advances to the next track according to <see cref="RepeatMode"/>, returning <c>null</c> if the end is reached in <see cref="RepeatMode.Off"/>.
    /// </summary>
    public LibraryTrackRecord? Next() {
        lock (syncLock) {
            if (activeOrder.Count == 0) {
                currentIndex = -1;
                return null;
            }

            if (repeatMode == RepeatMode.One) {
                if (currentIndex < 0) {
                    currentIndex = 0;
                }
                return activeOrder[currentIndex].Track;
            }

            if (currentIndex + 1 < activeOrder.Count) {
                currentIndex++;
                return activeOrder[currentIndex].Track;
            }

            if (repeatMode == RepeatMode.All) {
                currentIndex = 0;
                return activeOrder[currentIndex].Track;
            }

            return null;
        }
    }

    /// <summary>
    /// Moves to the previous track according to <see cref="RepeatMode"/>, returning <c>null</c> at the start in <see cref="RepeatMode.Off"/>.
    /// </summary>
    public LibraryTrackRecord? Previous() {
        lock (syncLock) {
            if (activeOrder.Count == 0) {
                currentIndex = -1;
                return null;
            }

            if (repeatMode == RepeatMode.One) {
                if (currentIndex < 0) {
                    currentIndex = 0;
                }
                return activeOrder[currentIndex].Track;
            }

            if (currentIndex > 0) {
                currentIndex--;
                return activeOrder[currentIndex].Track;
            }

            if (repeatMode == RepeatMode.All) {
                currentIndex = activeOrder.Count - 1;
                return activeOrder[currentIndex].Track;
            }

            return null;
        }
    }

    /// <summary>
    /// Toggles shuffle mode using Fisher-Yates permutation (deterministic when <paramref name="seed"/> is specified),
    /// keeping the currently playing track pinned.
    /// </summary>
    public bool ToggleShuffle(int? seed = null) {
        lock (syncLock) {
            QueueSlot? current = currentIndex >= 0 && currentIndex < activeOrder.Count
                ? activeOrder[currentIndex]
                : null;

            if (!isShuffleEnabled) {
                isShuffleEnabled = true;
                if (activeOrder.Count <= 1) {
                    return true;
                }

                List<QueueSlot> pool = new(activeOrder);
                if (current is not null && currentIndex >= 0) {
                    pool.RemoveAt(currentIndex);
                }

                Random rng = seed.HasValue ? new Random(seed.Value) : new Random();
                for (int i = pool.Count - 1; i > 0; i--) {
                    int j = rng.Next(i + 1);
                    (pool[i], pool[j]) = (pool[j], pool[i]);
                }

                activeOrder.Clear();
                if (current is not null) {
                    activeOrder.Add(current);
                    currentIndex = 0;
                }
                activeOrder.AddRange(pool);
                return true;
            }

            isShuffleEnabled = false;
            activeOrder.Clear();
            activeOrder.AddRange(originalOrder);

            if (activeOrder.Count == 0) {
                currentIndex = -1;
            } else if (current is not null) {
                int restoredIndex = -1;
                for (int i = 0; i < activeOrder.Count; i++) {
                    if (activeOrder[i].SlotId == current.SlotId) {
                        restoredIndex = i;
                        break;
                    }
                }
                currentIndex = restoredIndex >= 0 ? restoredIndex : 0;
            } else {
                currentIndex = 0;
            }

            return false;
        }
    }

    /// <summary>
    /// Cycles <see cref="RepeatMode"/> in order: <c>Off -&gt; All -&gt; One -&gt; Off</c>.
    /// </summary>
    public RepeatMode CycleRepeatMode() {
        lock (syncLock) {
            repeatMode = repeatMode switch {
                RepeatMode.Off => RepeatMode.All,
                RepeatMode.All => RepeatMode.One,
                _ => RepeatMode.Off
            };
            return repeatMode;
        }
    }

    /// <summary>
    /// Selects a specific zero-based index in the active queue.
    /// </summary>
    public LibraryTrackRecord? JumpTo(int index) {
        lock (syncLock) {
            if (index < 0 || index >= activeOrder.Count) {
                return null;
            }
            currentIndex = index;
            return activeOrder[currentIndex].Track;
        }
    }
}
