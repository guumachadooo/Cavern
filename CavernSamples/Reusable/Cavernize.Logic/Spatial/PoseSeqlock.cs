using System.Numerics;

namespace Cavernize.Logic.Spatial;

/// <summary>
/// Atomic snapshot of listener translation, head rotation, and room half-dimensions read in one consistent
/// operation by the real-time spatial audio thread.
/// </summary>
public readonly struct SpatialGeometrySnapshot {
    /// <summary>Listener position inside the simulated room.</summary>
    public Vector3 ListenerPosition { get; }

    /// <summary>Listener head rotation in Euler degrees (X=Pitch, Y=Yaw, Z=Roll).</summary>
    public Vector3 ListenerRotation { get; }

    /// <summary>Physical half-dimensions of the simulated listening room.</summary>
    public Vector3 EnvironmentSize { get; }

    /// <summary>Initializes an immutable geometry snapshot.</summary>
    public SpatialGeometrySnapshot(Vector3 listenerPosition, Vector3 listenerRotation, Vector3 environmentSize) {
        ListenerPosition = listenerPosition;
        ListenerRotation = listenerRotation;
        EnvironmentSize = environmentSize;
    }
}

/// <summary>
/// Lock-free, zero-allocation seqlock synchronizing 12-byte <see cref="Vector3"/> geometry triples
/// (<c>ListenerPosition</c>, <c>ListenerRotation</c>, <c>EnvironmentSize</c>) between UI/tracker writers
/// and the real-time audio render loop.
/// </summary>
public sealed class PoseSeqlock {
    const int MaxLockFreeSpins = 64;

    readonly object writeLock = new();
    int sequence;
    Vector3 listenerPosition = Vector3.Zero;
    Vector3 listenerRotation = Vector3.Zero;
    Vector3 environmentSize = new(10f, 7f, 10f);

    /// <summary>Updates listener position atomically.</summary>
    public void SetListenerPosition(Vector3 value) {
        lock (writeLock) {
            int seq = Volatile.Read(ref sequence);
            Volatile.Write(ref sequence, seq + 1);
            Thread.MemoryBarrier();
            listenerPosition = value;
            Thread.MemoryBarrier();
            Volatile.Write(ref sequence, seq + 2);
        }
    }

    /// <summary>Updates listener rotation atomically.</summary>
    public void SetListenerRotation(Vector3 value) {
        lock (writeLock) {
            int seq = Volatile.Read(ref sequence);
            Volatile.Write(ref sequence, seq + 1);
            Thread.MemoryBarrier();
            listenerRotation = value;
            Thread.MemoryBarrier();
            Volatile.Write(ref sequence, seq + 2);
        }
    }

    /// <summary>Updates room environment size atomically and returns whether the squared delta exceeded 1e-4.</summary>
    public bool SetEnvironmentSize(Vector3 value) {
        lock (writeLock) {
            bool changed = Vector3.DistanceSquared(environmentSize, value) > 1e-4f;
            if (!changed) {
                return false;
            }
            int seq = Volatile.Read(ref sequence);
            Volatile.Write(ref sequence, seq + 1);
            Thread.MemoryBarrier();
            environmentSize = value;
            Thread.MemoryBarrier();
            Volatile.Write(ref sequence, seq + 2);
            return true;
        }
    }

    /// <summary>Updates listener position and rotation in a single atomic seqlock write.</summary>
    public void SetPose(Vector3 position, Vector3 rotation) {
        lock (writeLock) {
            int seq = Volatile.Read(ref sequence);
            Volatile.Write(ref sequence, seq + 1);
            Thread.MemoryBarrier();
            listenerPosition = position;
            listenerRotation = rotation;
            Thread.MemoryBarrier();
            Volatile.Write(ref sequence, seq + 2);
        }
    }

    /// <summary>Reads listener position consistently without tearing.</summary>
    public Vector3 ReadListenerPosition() => ReadSnapshot().ListenerPosition;

    /// <summary>Reads listener rotation consistently without tearing.</summary>
    public Vector3 ReadListenerRotation() => ReadSnapshot().ListenerRotation;

    /// <summary>Reads room environment size consistently without tearing.</summary>
    public Vector3 ReadEnvironmentSize() => ReadSnapshot().EnvironmentSize;

    /// <summary>
    /// Reads all three <see cref="Vector3"/> geometry vectors consistently with zero allocations.
    /// Falls back to <c>writeLock</c> only if concurrent writers keep the seqlock contended for 64 spins.
    /// </summary>
    public SpatialGeometrySnapshot ReadSnapshot() {
        for (int attempt = 0; attempt < MaxLockFreeSpins; attempt++) {
            int seq1 = Volatile.Read(ref sequence);
            if ((seq1 & 1) != 0) {
                Thread.SpinWait(1);
                continue;
            }
            Thread.MemoryBarrier();
            Vector3 pos = listenerPosition;
            Vector3 rot = listenerRotation;
            Vector3 env = environmentSize;
            Thread.MemoryBarrier();
            int seq2 = Volatile.Read(ref sequence);
            if (seq1 == seq2) {
                return new SpatialGeometrySnapshot(pos, rot, env);
            }
        }
        lock (writeLock) {
            return new SpatialGeometrySnapshot(listenerPosition, listenerRotation, environmentSize);
        }
    }
}
