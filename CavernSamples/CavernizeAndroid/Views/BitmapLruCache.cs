#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;

using Android.Graphics;

namespace CavernizeAndroid.Views;

/// <summary>
/// Thread-safe byte-budgeted LRU cache for Android bitmaps with optional reference-counted recycle leases.
/// </summary>
public sealed class BitmapLruCache {
    static readonly long defaultMaxBytes = Math.Clamp(
        (Java.Lang.Runtime.GetRuntime()?.MaxMemory() ?? 128L * 1024L * 1024L) / 8L,
        8L * 1024L * 1024L,
        24L * 1024L * 1024L);

    readonly object sync = new();
    readonly Dictionary<string, LinkedListNode<CacheEntry>> map = new(StringComparer.OrdinalIgnoreCase);
    readonly LinkedList<CacheEntry> lru = new();
    readonly Dictionary<Bitmap, int> liveBitmapRefs = new(ReferenceEqualityComparer.Instance);
    readonly HashSet<Bitmap> unleasedExposed = new(ReferenceEqualityComparer.Instance);
    readonly long maxBytes;
    long currentBytes;

    /// <summary>
    /// Creates a new byte-budgeted bitmap LRU cache.
    /// </summary>
    public BitmapLruCache(long maxBytes = 0) {
        this.maxBytes = maxBytes > 0 ? maxBytes : defaultMaxBytes;
    }

    /// <summary>
    /// Current number of cached entries.
    /// </summary>
    public int Count {
        get {
            lock (sync) {
                return map.Count;
            }
        }
    }

    /// <summary>
    /// Current total tracked byte size of cached entries.
    /// </summary>
    public long CurrentBytes {
        get {
            lock (sync) {
                return currentBytes;
            }
        }
    }

    /// <summary>
    /// Maximum byte budget before LRU eviction runs.
    /// </summary>
    public long MaxBytes => maxBytes;

    /// <summary>
    /// Acquires a reference-counted lease for a cached bitmap, preventing managed recycle while leased.
    /// </summary>
    public BitmapLease? AcquireLease(string? key) {
        if (string.IsNullOrEmpty(key)) {
            return null;
        }
        lock (sync) {
            if (!map.TryGetValue(key, out LinkedListNode<CacheEntry>? node)) {
                return null;
            }
            CacheEntry entry = node.Value;
            if (!IsBitmapAlive(entry.Bitmap)) {
                RemoveDeadNodeLocked(node);
                return null;
            }
            lru.Remove(node);
            lru.AddLast(node);
            entry.RefCount++;
            IncrementBitmapRefLocked(entry.Bitmap);
            return new BitmapLease(this, entry);
        }
    }

    /// <summary>
    /// Fast non-recycling lookup for legacy ImageView callers; disables managed recycle on hit.
    /// </summary>
    public Bitmap? TryGet(string? key) {
        if (string.IsNullOrEmpty(key)) {
            return null;
        }
        lock (sync) {
            if (!map.TryGetValue(key, out LinkedListNode<CacheEntry>? node)) {
                return null;
            }
            CacheEntry entry = node.Value;
            if (!IsBitmapAlive(entry.Bitmap)) {
                RemoveDeadNodeLocked(node);
                return null;
            }
            lru.Remove(node);
            lru.AddLast(node);
            entry.ManagedRecycle = false;
            unleasedExposed.Add(entry.Bitmap);
            return entry.Bitmap;
        }
    }

    /// <summary>
    /// Inserts or updates a bitmap entry and evicts oldest entries until within byte budget.
    /// </summary>
    public void Put(string key, Bitmap bmp, bool managedRecycle = false) {
        if (string.IsNullOrEmpty(key) || !IsBitmapAlive(bmp)) {
            return;
        }
        int byteSize = ComputeByteSize(bmp);
        List<Bitmap>? toRecycle = null;
        lock (sync) {
            if (byteSize > maxBytes) {
                if (map.TryGetValue(key, out LinkedListNode<CacheEntry>? oversizedOldNode)) {
                    bool sameBmp = ReferenceEquals(oversizedOldNode.Value.Bitmap, bmp);
                    EvictEntryLocked(oversizedOldNode, ref toRecycle, allowManagedRecycle: !sameBmp);
                }
            } else {
                if (!managedRecycle) {
                    unleasedExposed.Add(bmp);
                }
                IncrementBitmapRefLocked(bmp);
                if (map.TryGetValue(key, out LinkedListNode<CacheEntry>? existingNode)) {
                    EvictEntryLocked(existingNode, ref toRecycle);
                }
                CacheEntry entry = new(key, bmp, byteSize, managedRecycle);
                LinkedListNode<CacheEntry> node = lru.AddLast(entry);
                map[key] = node;
                currentBytes += byteSize;
                TrimToLocked(maxBytes, ref toRecycle);
            }
        }
        RecycleAllSafe(toRecycle);
    }

    /// <summary>
    /// Removes a specific key from the cache, recycling safely if managed and unleased.
    /// </summary>
    public bool Remove(string? key) {
        if (string.IsNullOrEmpty(key)) {
            return false;
        }
        List<Bitmap>? toRecycle = null;
        bool removed = false;
        lock (sync) {
            if (map.TryGetValue(key, out LinkedListNode<CacheEntry>? node)) {
                EvictEntryLocked(node, ref toRecycle);
                removed = true;
            }
        }
        RecycleAllSafe(toRecycle);
        return removed;
    }

    /// <summary>
    /// Invalidates either a single key or the entire cache when key is null or empty.
    /// </summary>
    public void Invalidate(string? key = null) {
        if (!string.IsNullOrEmpty(key)) {
            Remove(key);
            return;
        }
        List<Bitmap>? toRecycle = null;
        lock (sync) {
            TrimToLocked(0L, ref toRecycle);
        }
        RecycleAllSafe(toRecycle);
    }

    /// <summary>
    /// Trims cached entries down to the specified fraction of MaxBytes (0.0 trims all).
    /// </summary>
    public void TrimToFraction(float fraction) {
        float clamped = Math.Clamp(fraction, 0f, 1f);
        long targetBytes = clamped <= 0f ? 0L : (long)(maxBytes * (double)clamped);
        List<Bitmap>? toRecycle = null;
        lock (sync) {
            TrimToLocked(targetBytes, ref toRecycle);
        }
        RecycleAllSafe(toRecycle);
    }

    void ReleaseLease(CacheEntry entry) {
        List<Bitmap>? toRecycle = null;
        lock (sync) {
            if (entry.RefCount > 0) {
                entry.RefCount--;
            }
            bool allowRecycle = entry.ManagedRecycle && entry.PendingRecycle;
            if (entry.RefCount == 0) {
                entry.PendingRecycle = false;
            }
            ReleaseBitmapRefLocked(entry.Bitmap, allowRecycle, ref toRecycle);
        }
        RecycleAllSafe(toRecycle);
    }

    void RemoveDeadNodeLocked(LinkedListNode<CacheEntry> node) {
        CacheEntry entry = node.Value;
        lru.Remove(node);
        map.Remove(entry.Key);
        currentBytes = Math.Max(0L, currentBytes - entry.ByteSize);
        List<Bitmap>? unused = null;
        ReleaseBitmapRefLocked(entry.Bitmap, allowManagedRecycle: false, ref unused);
    }

    void EvictEntryLocked(LinkedListNode<CacheEntry> node, ref List<Bitmap>? toRecycle, bool allowManagedRecycle = true) {
        CacheEntry entry = node.Value;
        lru.Remove(node);
        map.Remove(entry.Key);
        currentBytes = Math.Max(0L, currentBytes - entry.ByteSize);
        bool canRecycle = allowManagedRecycle && entry.ManagedRecycle;
        if (canRecycle && entry.RefCount > 0) {
            entry.PendingRecycle = true;
        }
        ReleaseBitmapRefLocked(entry.Bitmap, canRecycle, ref toRecycle);
    }

    void IncrementBitmapRefLocked(Bitmap bmp) {
        liveBitmapRefs[bmp] = liveBitmapRefs.TryGetValue(bmp, out int count) ? count + 1 : 1;
    }

    void ReleaseBitmapRefLocked(Bitmap bmp, bool allowManagedRecycle, ref List<Bitmap>? toRecycle) {
        if (!liveBitmapRefs.TryGetValue(bmp, out int count)) {
            bool exposedUnknown = unleasedExposed.Remove(bmp);
            if (allowManagedRecycle && !exposedUnknown) {
                toRecycle ??= new List<Bitmap>();
                toRecycle.Add(bmp);
            }
            return;
        }
        int next = count - 1;
        if (next > 0) {
            liveBitmapRefs[bmp] = next;
            return;
        }
        liveBitmapRefs.Remove(bmp);
        bool exposed = unleasedExposed.Remove(bmp);
        if (allowManagedRecycle && !exposed) {
            toRecycle ??= new List<Bitmap>();
            toRecycle.Add(bmp);
        }
    }

    void TrimToLocked(long targetBytes, ref List<Bitmap>? toRecycle) {
        while (currentBytes > targetBytes && lru.First != null) {
            EvictEntryLocked(lru.First, ref toRecycle);
        }
    }

    static int ComputeByteSize(Bitmap bmp) {
        try {
            int alloc = bmp.AllocationByteCount;
            if (alloc > 0) {
                return Math.Max(1024, alloc);
            }
            long product = (long)bmp.RowBytes * bmp.Height;
            int fallback = product > int.MaxValue ? int.MaxValue : (int)Math.Max(1L, product);
            return Math.Max(1024, fallback);
        } catch {
            return 1024;
        }
    }

    static bool IsBitmapAlive(Bitmap? bmp) {
        if (bmp == null) {
            return false;
        }
        try {
            return bmp.Handle != IntPtr.Zero && !bmp.IsRecycled;
        } catch {
            return false;
        }
    }

    static void RecycleAllSafe(List<Bitmap>? toRecycle) {
        if (toRecycle == null) {
            return;
        }
        for (int i = 0; i < toRecycle.Count; i++) {
            TryRecycleSafe(toRecycle[i]);
        }
    }

    static void TryRecycleSafe(Bitmap? bmp) {
        if (bmp == null) {
            return;
        }
        try {
            if (bmp.Handle != IntPtr.Zero && !bmp.IsRecycled) {
                bmp.Recycle();
            }
        } catch {
            // Ignore already-disposed or finalized native bitmaps
        }
    }

    internal sealed class CacheEntry {
        public string Key { get; }
        public Bitmap Bitmap { get; }
        public int ByteSize { get; set; }
        public int RefCount { get; set; }
        public bool ManagedRecycle { get; set; }
        public bool PendingRecycle { get; set; }

        public CacheEntry(string key, Bitmap bitmap, int byteSize, bool managedRecycle) {
            Key = key;
            Bitmap = bitmap;
            ByteSize = byteSize;
            ManagedRecycle = managedRecycle;
        }
    }

    /// <summary>
    /// Reference-counted lease holding a cached bitmap alive until disposed.
    /// </summary>
    public sealed class BitmapLease : IDisposable {
        readonly BitmapLruCache owner;
        readonly CacheEntry entry;
        int disposed;

        internal BitmapLease(BitmapLruCache owner, CacheEntry entry) {
            this.owner = owner;
            this.entry = entry;
            Bitmap = entry.Bitmap;
        }

        /// <summary>
        /// Underlying cached bitmap for the active lease.
        /// </summary>
        public Bitmap Bitmap { get; }

        /// <summary>
        /// Releases the lease reference and recycles the bitmap if eviction deferred recycling.
        /// </summary>
        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            owner.ReleaseLease(entry);
        }
    }
}
