using System;
using System.Runtime.CompilerServices;

using Cavern.Utilities;

namespace Cavern.Format.Decoders.EnhancedAC3 {
    /// <summary>
    /// Converts a channel-based audio stream and JOC to object output samples.
    /// </summary>
    class JointObjectCodingApplier : IDisposable {
        /// <summary>
        /// ETSI TS 103 420 Table 47 surround channel indices (<c>Ls</c>, <c>Rs</c>) in <see cref="JointObjectCodingTables.inputMatrix"/>.
        /// Both <c>joc_dmx_config_idx == 3</c> (5.X) and <c>joc_dmx_config_idx == 4</c> (5.X+2) apply +90 deg encoding to <c>Ls</c>/<c>Rs</c>.
        /// </summary>
        const int SurroundLeftIndex = 3;
        const int SurroundRightIndex = 4;

        /// <summary>
        /// Cavern is run by a legacy Mono runtime without hardware SIMD; prefer scalar paths when true.
        /// </summary>
        readonly bool mono;

        /// <summary>
        /// Length of an AC-3 frame.
        /// </summary>
        readonly int frameSize;

        /// <summary>
        /// Recycled timeslot object output arrays.
        /// </summary>
        readonly float[][] timeslotCache;

        /// <summary>
        /// Recycled forward transformation result holder.
        /// </summary>
        readonly (float[] real, float[] imaginary)[] results;

        /// <summary>
        /// Recycled QMFB operation arrays.
        /// </summary>
        readonly (float[] real, float[] imaginary)[] qmfbCache;

        /// <summary>
        /// Recycled QMFB transform objects.
        /// </summary>
        readonly QuadratureMirrorFilterBank[] converters;

        /// <summary>
        /// Channels to objects matrix.
        /// </summary>
        float[][][][] mixMatrix;

        /// <summary>
        /// Next timeslot to read in the current JOC.
        /// </summary>
        int timeslot;

        /// <summary>
        /// Creates a converter from a channel-based audio stream and JOC to object output samples.
        /// </summary>
        public JointObjectCodingApplier(JointObjectCoding joc, int frameSize) {
            mono = CavernAmp.IsMono();
            int maxChannels = JointObjectCodingTables.inputMatrix.Length;
            int objects = joc.ObjectCount;
            this.frameSize = frameSize;

            timeslotCache = new float[objects][];
            results = new (float[], float[])[maxChannels];
            qmfbCache = new (float[], float[])[objects];
            for (int obj = 0; obj < objects; obj++) {
                timeslotCache[obj] = new float[QuadratureMirrorFilterBank.subbands];
                qmfbCache[obj] = (new float[QuadratureMirrorFilterBank.subbands], new float[QuadratureMirrorFilterBank.subbands]);
            }

            int converterCount = Math.Max(maxChannels, objects);
            converters = new QuadratureMirrorFilterBank[converterCount];
            for (int i = 0; i < converterCount; i++) {
                converters[i] = new QuadratureMirrorFilterBank();
            }
        }

        /// <summary>
        /// Gets the audio samples of each object for the next timeslot.
        /// </summary>
        public unsafe float[][] Apply(float[][] input, JointObjectCoding joc) {
            if (timeslot == 0) {
                mixMatrix = joc.GetMixingMatrices(frameSize);
            }

            // Inline forward QMFB transformations (zero ThreadPool wakeups/allocations per 64-sample timeslot)
            for (int ch = 0; ch < joc.ChannelCount; ch++) {
                fixed (float* pInput = input[ch]) {
                    results[ch] = !mono
                        ? converters[ch].ProcessForward(pInput)
                        : converters[ch].ProcessForward_Mono(pInput);
                }
            }

            // ETSI TS 103 420 Table 47 (joc_dmx_config_idx 3 & 4): undo encoder +90 deg shift on Ls/Rs via exact
            // complex analytic QMF rotation by -j ((re, im) -> (im, -re)). Zero latency, zero group-delay dispersion,
            // zero allocations, leaving L/R/C/LFE/heights bit-untouched and time-aligned.
            if (joc.LastPairPhaseShift && joc.ChannelCount > SurroundRightIndex) {
                ApplyQmfMinus90PhaseShift(results[SurroundLeftIndex]);
                ApplyQmfMinus90PhaseShift(results[SurroundRightIndex]);
            }

            // Inline inverse QMFB transformations
            int objects = joc.ObjectCount;
            for (int obj = 0; obj < objects; obj++) {
                if (CavernAmp.Available) {
                    ProcessObject_Amp(joc, obj, mixMatrix[obj][timeslot], joc.Gain);
                } else if (!mono) {
                    ProcessObject(joc, obj, mixMatrix[obj][timeslot], joc.Gain);
                } else {
                    ProcessObject_Mono(joc, obj, mixMatrix[obj][timeslot], joc.Gain);
                }
            }

            if (++timeslot == input.Length) {
                timeslot = 0;
            }
            return timeslotCache;
        }

        /// <summary>
        /// Multiplies all complex analytic QMF subbands by <c>-j</c> (<c>(re, im) -&gt; (im, -re)</c>),
        /// producing an exact -90 degree phase shift with zero latency and zero group-delay dispersion.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ApplyQmfMinus90PhaseShift((float[] real, float[] imaginary) subbands) {
            float[] real = subbands.real;
            float[] imaginary = subbands.imaginary;
            for (int sb = 0; sb < QuadratureMirrorFilterBank.subbands; sb++) {
                float re = real[sb];
                real[sb] = imaginary[sb];
                imaginary[sb] = -re;
            }
        }

        /// <summary>
        /// Free up resources used by this object.
        /// </summary>
        public void Dispose() { }

        /// <summary>
        /// Mixes channel-based samples by a matrix to the objects.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        unsafe void ProcessObject(JointObjectCoding joc, int obj, float[][] mixMatrix, float gain) {
            (float[] real, float[] imaginary) = qmfbCache[obj];
            fixed (float* channelReal = results[0].real, channelImaginary = results[0].imaginary, channelMatrix = mixMatrix[0]) {
                QMath.MultiplyAndSet(channelReal, channelMatrix, real, QuadratureMirrorFilterBank.subbands);
                QMath.MultiplyAndSet(channelImaginary, channelMatrix, imaginary, QuadratureMirrorFilterBank.subbands);
            }
            for (int ch = 1; ch < joc.ChannelCount; ch++) {
                fixed (float* channelReal = results[ch].real, channelImaginary = results[ch].imaginary, channelMatrix = mixMatrix[ch]) {
                    QMath.MultiplyAndAdd(channelReal, channelMatrix, real, QuadratureMirrorFilterBank.subbands);
                    QMath.MultiplyAndAdd(channelImaginary, channelMatrix, imaginary, QuadratureMirrorFilterBank.subbands);
                }
            }
            converters[obj].ProcessInverse(qmfbCache[obj], timeslotCache[obj]);
            if (gain != 1) {
                WaveformUtils.Gain(timeslotCache[obj], gain);
            }
        }

        /// <summary>
        /// Mixes channel-based samples by a matrix to the objects.
        /// This version of the function is faster when <see cref="CavernAmp"/> is available.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        unsafe void ProcessObject_Amp(JointObjectCoding joc, int obj, float[][] mixMatrix, float gain) {
            (float[] real, float[] imaginary) = qmfbCache[obj];
            fixed (float* pReal = real, pImaginary = imaginary) {
                fixed (float* channelReal = results[0].real, channelImaginary = results[0].imaginary, channelMatrix = mixMatrix[0]) {
                    CavernAmp.MultiplyAndSet(channelReal, channelMatrix, pReal, QuadratureMirrorFilterBank.subbands);
                    CavernAmp.MultiplyAndSet(channelImaginary, channelMatrix, pImaginary, QuadratureMirrorFilterBank.subbands);
                }
                for (int ch = 1; ch < joc.ChannelCount; ch++) {
                    fixed (float* channelReal = results[ch].real, channelImaginary = results[ch].imaginary, channelMatrix = mixMatrix[ch]) {
                        CavernAmp.MultiplyAndAdd(channelReal, channelMatrix, pReal, QuadratureMirrorFilterBank.subbands);
                        CavernAmp.MultiplyAndAdd(channelImaginary, channelMatrix, pImaginary, QuadratureMirrorFilterBank.subbands);
                    }
                }
            }
            if (!mono) {
                converters[obj].ProcessInverse(qmfbCache[obj], timeslotCache[obj]);
            } else {
                fixed (float* pReal = real, pImaginary = imaginary) {
                    converters[obj].ProcessInverse_Amp(pReal, pImaginary, timeslotCache[obj]);
                }
            }
            if (gain != 1) {
                WaveformUtils.Gain(timeslotCache[obj], gain);
            }
        }

        /// <summary>
        /// Mixes channel-based samples by a matrix to the objects.
        /// This version of the function is faster only in a Mono runtime (like Unity).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        unsafe void ProcessObject_Mono(JointObjectCoding joc, int obj, float[][] mixMatrix, float gain) {
            (float[] real, float[] imaginary) = qmfbCache[obj];
            fixed (float* pReal = real, pImaginary = imaginary) {
                fixed (float* channelReal = results[0].real, channelImaginary = results[0].imaginary, channelMatrix = mixMatrix[0]) {
                    QMath.MultiplyAndSet_Mono(channelReal, channelMatrix, pReal, QuadratureMirrorFilterBank.subbands);
                    QMath.MultiplyAndSet_Mono(channelImaginary, channelMatrix, pImaginary, QuadratureMirrorFilterBank.subbands);
                }
                for (int ch = 1; ch < joc.ChannelCount; ch++) {
                    fixed (float* channelReal = results[ch].real, channelImaginary = results[ch].imaginary, channelMatrix = mixMatrix[ch]) {
                        QMath.MultiplyAndAdd_Mono(channelReal, channelMatrix, pReal, QuadratureMirrorFilterBank.subbands);
                        QMath.MultiplyAndAdd_Mono(channelImaginary, channelMatrix, pImaginary, QuadratureMirrorFilterBank.subbands);
                    }
                }
            }
            fixed (float* output = timeslotCache[obj]) {
                converters[obj].ProcessInverse_Mono(qmfbCache[obj], output);
            }
            if (gain != 1) {
                WaveformUtils.Gain(timeslotCache[obj], gain);
            }
        }
    }
}
