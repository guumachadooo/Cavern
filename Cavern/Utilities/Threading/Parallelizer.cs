using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Cavern.Utilities.Threading {
    /// <summary>
    /// High-performance version of the <see cref="Parallel"/> class.
    /// </summary>
    public class Parallelizer : IDisposable {
        /// <summary>
        /// Pre-boxed indices to avoid per-block heap boxing on real-time audio threads.
        /// </summary>
        static readonly object[] boxedIndices = CreateBoxedIndices(64);

        /// <summary>
        /// Waits while started tasks work.
        /// </summary>
        readonly ManualResetEventSlim taskWaiter = new ManualResetEventSlim(false);

        /// <summary>
        /// The action to perform if an instance is created and not the static methods are called.
        /// </summary>
        readonly Action<int> action;

        /// <summary>
        /// Cached worker delegate for <see cref="For(int, int)"/> to eliminate per-call delegate allocations.
        /// </summary>
        readonly WaitCallback stepCallback;

        /// <summary>
        /// Cached worker delegate for <see cref="ForUnchecked(int, int)"/> to eliminate per-call delegate allocations.
        /// </summary>
        readonly WaitCallback stepUncheckedCallback;

        /// <summary>
        /// Remaining number of runs.
        /// </summary>
        int runs;

        /// <summary>
        /// In case an exception happens in a <see cref="Step"/>, this will hold the exception so it can be rethrown later.
        /// </summary>
        Exception exception;

        /// <summary>
        /// Creates a parallel runner for a predetermined <paramref name="action"/>.
        /// </summary>
        public Parallelizer(Action<int> action) {
            this.action = action;
            stepCallback = Step;
            stepUncheckedCallback = StepUnchecked;
        }

        /// <summary>
        /// Performs the <paramref name="action"/> for all values between <paramref name="start"/> (inclusive) and
        /// <paramref name="end"/> (exclusive) in parallel, while blocking the calling thread.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void For(int start, int end, Action<int> action) {
            using Parallelizer processor = new Parallelizer(action);
            processor.For(start, end);
        }

        /// <summary>
        /// Performs the <paramref name="action"/> for all values between <paramref name="start"/> (inclusive) and
        /// <paramref name="end"/> (exclusive) in <paramref name="multithreaded"/> if that's chosen, while blocking the calling thread.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void For(int start, int end, Action<int> action, bool multithreaded) {
            if (multithreaded) {
                For(start, end, action);
            } else {
                while (start < end) {
                    action(start++);
                }
            }
        }

        /// <summary>
        /// Performs the <paramref name="action"/> for all values between <paramref name="start"/> (inclusive) and
        /// <paramref name="end"/> (exclusive) in parallel, while blocking the calling thread.
        /// This function gets a deadlock on exceptions, but has better performance when the <paramref name="action"/> can't throw any exceptions.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ForUnchecked(int start, int end, Action<int> action) {
            using Parallelizer processor = new Parallelizer(action);
            processor.ForUnchecked(start, end);
        }

        /// <summary>
        /// Performs the <paramref name="action"/> for all values between <paramref name="start"/> (inclusive) and
        /// <paramref name="end"/> (exclusive) in <paramref name="multithreaded"/> if that's chosen, while blocking the calling thread.
        /// This function gets a deadlock on exceptions, but has better performance when the <paramref name="action"/> can't throw any exceptions.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ForUnchecked(int start, int end, Action<int> action, bool multithreaded) {
            if (multithreaded) {
                ForUnchecked(start, end, action);
            } else {
                while (start < end) {
                    action(start++);
                }
            }
        }

        /// <summary>
        /// Performs the <see cref="action"/> for all values between <paramref name="start"/> (inclusive) and
        /// <paramref name="end"/> (exclusive) in parallel, while blocking the calling thread.
        /// </summary>
        public void For(int start, int end) {
            int count = end - start;
            if (count <= 0) {
                return;
            }
            if (count == 1) {
                try {
                    action(start);
                } catch (Exception e) {
                    throw new OperationCanceledException("Parallel operation failed.", e);
                }
                return;
            }
            runs = count;
            exception = null;
            taskWaiter.Reset();
            for (int i = start + 1; i < end; i++) {
                ThreadPool.UnsafeQueueUserWorkItem(stepCallback, GetBoxedIndex(i));
            }
            try {
                action(start);
            } catch (Exception e) {
                exception = e;
            }
            if (Interlocked.Decrement(ref runs) > 0) {
                taskWaiter.Wait();
            }
            if (exception != null) {
                throw new OperationCanceledException("Parallel operation failed.", exception);
            }
        }

        /// <summary>
        /// Performs the <see cref="action"/> for all values between <paramref name="start"/> (inclusive) and
        /// <paramref name="end"/> (exclusive) in parallel, while blocking the calling thread.
        /// This function gets a deadlock on exceptions, but has better performance when the <see cref="action"/> can't throw any exceptions.
        /// </summary>
        public void ForUnchecked(int start, int end) {
            int count = end - start;
            if (count <= 0) {
                return;
            }
            if (count == 1) {
                action(start);
                return;
            }
            runs = count;
            taskWaiter.Reset();
            for (int i = start + 1; i < end; i++) {
                ThreadPool.UnsafeQueueUserWorkItem(stepUncheckedCallback, GetBoxedIndex(i));
            }
            action(start);
            if (Interlocked.Decrement(ref runs) > 0) {
                taskWaiter.Wait();
            }
        }

        /// <summary>
        /// Frees up resources used by the object.
        /// </summary>
        public void Dispose() => taskWaiter.Dispose();

        /// <summary>
        /// The function to be called on a worker thread.
        /// </summary>
        void Step(object iteration) {
            try {
                action((int)iteration);
            } catch (Exception e) {
                exception = e;
            }
            if (Interlocked.Decrement(ref runs) == 0) {
                taskWaiter.Set();
            }
        }

        /// <summary>
        /// The function to be called on a worker thread for unchecked calls.
        /// </summary>
        void StepUnchecked(object iteration) {
            action((int)iteration);
            if (Interlocked.Decrement(ref runs) == 0) {
                taskWaiter.Set();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static object GetBoxedIndex(int index) {
            return (uint)index < (uint)boxedIndices.Length ? boxedIndices[index] : (object)index;
        }

        static object[] CreateBoxedIndices(int count) {
            object[] indices = new object[count];
            for (int i = 0; i < count; i++) {
                indices[i] = i;
            }
            return indices;
        }
    }
}
