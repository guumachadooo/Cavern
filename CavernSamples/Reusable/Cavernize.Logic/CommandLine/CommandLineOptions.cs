using Cavern.Format.Common;
using Cavern.Format.Decoders;
using Cavern.Format.Renderers;
using Cavern.Format.Utilities;
using Cavern.Format;
using Cavern.Restoration;
using Cavern.Utilities;
using Cavernize.Logic.CavernSettings;
using Cavernize.Logic.CommandLine.BaseClasses;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Models;

namespace Cavernize.Logic.CommandLine {
    /// <summary>
    /// Sets height generation effect strength for the upconverter.
    /// </summary>
    sealed class EffectCommand : IntegerCommand {
        /// <inheritdoc/>
        public override string Name => "-effect";

        /// <inheritdoc/>
        public override string Alias => "-e";

        /// <inheritdoc/>
        public override string Help => "Sets height generation effect strength for the upconverter in percent.";

        /// <inheritdoc/>
        public override void Execute(int value, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "effect");
            }

            app.UpmixingSettings.Effect = value * .01f;
        }
    }

    /// <summary>
    /// Forces 24-bit export for formats that support it, like WAV or LAF.
    /// </summary>
    sealed class Force24BitCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-force_24_bit";

        /// <inheritdoc/>
        public override string Alias => "-f24";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "Forces 24-bit export for formats that support it, like WAV or LAF.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "forcing 24-bit");
            }

            app.RenderingSettings.Force24Bit = true;
        }
    }

    /// <summary>
    /// Turns 7.1-creation from channel-based sources with less channels on or off.
    /// </summary>
    sealed class MatrixCommand : BooleanCommand {
        /// <inheritdoc/>
        public override string Name => "-matrix";

        /// <inheritdoc/>
        public override string Alias => "-mx";

        /// <inheritdoc/>
        public override string Help => "Turns 7.1-creation from channel-based sources with less channels on or off.";

        /// <inheritdoc/>
        public override void Execute(bool value, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "matrixing");
            }

            app.UpmixingSettings.MatrixUpmixing = value;
        }
    }

    /// <summary>
    /// Mutes the fixed bed channels.
    /// </summary>
    sealed class MuteBedCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-mute_bed";

        /// <inheritdoc/>
        public override string Alias => "-mb";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "Mutes the fixed bed channels.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "muting");
            }

            app.RenderingSettings.MuteBed = true;
        }
    }

    /// <summary>
    /// Mutes objects that are not elevated.
    /// </summary>
    sealed class MuteGroundCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-mute_gnd";

        /// <inheritdoc/>
        public override string Alias => "-mg";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "Mutes objects that are not elevated.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "muting");
            }

            app.RenderingSettings.MuteGround = true;
        }
    }

    /// <summary>
    /// Sets generated object movement smoothness for the upconverter.
    /// </summary>
    sealed class SmoothnessCommand : IntegerCommand {
        /// <inheritdoc/>
        public override string Name => "-smooth";

        /// <inheritdoc/>
        public override string Alias => "-s";

        /// <inheritdoc/>
        public override string Help => "Sets generated object movement smoothness for the upconverter in percent.";

        /// <inheritdoc/>
        public override void Execute(int value, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "smoothness");
            }

            app.UpmixingSettings.Smoothness = value * .01f;
        }
    }

    /// <summary>
    /// Virtualizes and downmixes elevated objects to ground-only layouts.
    /// </summary>
    sealed class SpeakerVirtualizerCommand : BooleanCommand {
        /// <inheritdoc/>
        public override string Name => "-speaker_virt";

        /// <inheritdoc/>
        public override string Alias => "-sv";

        /// <inheritdoc/>
        public override string Help => "Virtualizes and downmixes elevated objects to ground-only layouts.";

        /// <inheritdoc/>
        public override void Execute(bool value, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "speaker virtualization");
            }

            app.RenderingSettings.SpeakerVirtualizer = value;
        }
    }

    /// <summary>
    /// Swaps the side and rear surround outputs with each other.
    /// </summary>
    sealed class SurroundSwapCommand : BooleanCommand {
        /// <inheritdoc/>
        public override string Name => "-surround_swap";

        /// <inheritdoc/>
        public override string Alias => "-ss";

        /// <inheritdoc/>
        public override string Help => "Swaps the side and rear surround outputs with each other.";

        /// <inheritdoc/>
        public override void Execute(bool value, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "surround swap");
            }

            app.RenderingSettings.SurroundSwap = value;
        }
    }

    /// <summary>
    /// Turns height generation from regular content on or off, up to 7.1.
    /// </summary>
    sealed class UpconvertCommand : BooleanCommand {
        /// <inheritdoc/>
        public override string Name => "-upconvert";

        /// <inheritdoc/>
        public override string Alias => "-u";

        /// <inheritdoc/>
        public override string Help => "Turns height generation from regular content up to 7.1 on or off.";

        /// <inheritdoc/>
        public override void Execute(bool value, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "upconversion");
            }

            app.UpmixingSettings.Cavernize = value;
        }
    }
}

namespace Cavernize.Logic.CommandLine.HiddenCommands {
    /// <summary>
    /// Disables checks for conditions that don't inherently break operation, but are mandated by standards.
    /// </summary>
    class UnsafeCommand : HiddenCommand {
        /// <inheritdoc/>
        public override string Name => "--unsafe";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "Disables checks for conditions that are mandated by standards but might don't break decoding.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) => CavernFormatGlobal.Unsafe = true;
    }

    /// <summary>
    /// Enables more thorough checks for conditions that are mandated by standards.
    /// </summary>
    class PedanticCommand : HiddenCommand {
        /// <inheritdoc/>
        public override string Name => "--pedantic";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "Enables more thorough checks for conditions that are mandated by standards.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) => CavernFormatGlobal.Pedantic = true;
    }

    /// <summary>
    /// Makes Cavernize not delete intermediate files when using external converters.
    /// </summary>
    class KeepTempFilesCommand : HiddenCommand {
        /// <inheritdoc/>
        public override string Name => "--keep-temp-files";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "Makes Cavernize not delete intermediate files when using external converters.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) => RenderingSettings.KeepTempFiles = true;
    }

    /// <summary>
    /// Extracts the raw bytes of the track with the given index, regardless if it's supported.
    /// </summary>
    sealed class ExtractCommand : UnsafeCommand {
        /// <inheritdoc/>
        public override string Name => "--extract";

        /// <inheritdoc/>
        public override int Parameters => 2;

        /// <inheritdoc/>
        public override string Help => "Extracts the raw bytes of the track with the given index (starting from 0), regardless if it's supported.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            CavernizeTrack first = app.LoadedFile.Tracks.FirstOrDefault(x => x.Supported) ??
                throw new CommandException("At least one supported track is required to list tracks.");
            Track[] tracks = first.Track.Source.Tracks;

            if (!int.TryParse(args[offset], out int index) || index < 0 || index >= tracks.Length) {
                throw new CommandException($"The provided index ({args[offset]}) is invalid.");
            }

            Track track = tracks[index];
            using FileStream output = File.Create(args[offset + 1]);
            string fileName = Path.GetFileName(args[offset + 1]);
            Console.WriteLine($"Extracting track {index} to \"{fileName}\"...");
            while (track.IsNextBlockAvailable()) {
                byte[] block = track.ReadNextBlock();
                output.Write(block, 0, block.Length);
            }
            throw new CommandProcessingCanceledException();
        }
    }

    internal class FFmpegArgCommand : UnsafeCommand {
        /// <inheritdoc/>
        public override string Name => "--ffmpeg-arg";

        /// <inheritdoc/>
        public override int Parameters => 2;

        /// <inheritdoc/>
        public override string Help => "Add custom arguments to FFmpeg's calls when using it for merging to containers.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) => app.RenderingSettings.MergeArguments.Add(new(args[offset], args[offset + 1]));
    }

    /// <summary>
    /// Move elevated channels inward by this percentage. 0 is at the sides, 1 is at the center.
    /// </summary>
    sealed class HeightSqueezeCommand : UnsafeCommand {
        /// <inheritdoc/>
        public override string Name => "--height-squeeze";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Move elevated channels inward by this percentage.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (!int.TryParse(args[offset], out int percent)) {
                throw new CommandException($"The provided squeeze percentage ({args[offset]}) is not a whole number.");
            }
            RenderTarget.HeightSqueeze = percent * .01f;
        }
    }

    /// <summary>
    /// Force the selected Meridian Lossless Packing presentation index.
    /// </summary>
    sealed class MLPPresentationCommand : UnsafeCommand {
        /// <inheritdoc/>
        public override string Name => "--mlp-presentation";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Force the selected MLP presentation index.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (!int.TryParse(args[offset], out int presentation) || presentation < 0) {
                throw new CommandException($"The selected presentation ({args[offset]}) is not a non-negative whole number.");
            }
            MeridianLosslessPackingRenderer.ForcedPresentation = presentation;
        }
    }

    /// <summary>
    /// Adds additional gain to renders.
    /// </summary>
    sealed class RenderGainCommand : UnsafeCommand {
        /// <inheritdoc/>
        public override string Name => "--render-gain";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Applies additional gain to the content volume in decibels.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (!QMath.TryParseFloat(args[offset], out float attenuation)) {
                throw new CommandException($"The provided render gain ({args[offset]}) is not a number.");
            }
            app.RenderingSettings.Gain = QMath.DbToGain(attenuation);
        }
    }

    /// <summary>
    /// Overrides the PCM source of JOC encoded objects in E-AC-3 tracks.
    /// </summary>
    sealed class OverrideBedCommand : HiddenCommand {
        /// <inheritdoc/>
        public override string Name => "--override-bed";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "[Enhanced AC-3] Overrides the PCM source of JOC encoded objects.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (!File.Exists(args[offset])) {
                throw new FileNotFoundException(args[offset]);
            }
            if (app.LoadedFile == null) {
                throw new CommandException("Set the input before setting the bed override.");
            }

            AudioReader overrider = AudioReader.Open(args[offset]);
            overrider.ReadHeader();

            OverrideBedFile file = new OverrideBedFile(app.LoadedFile.Path, overrider);
            if (file.Tracks[0].Renderer.Channels != overrider.ChannelCount) {
                throw new CommandException("Channel count of the overriding stream don't match the source stream.");
            }
            if (file.Tracks[0].SampleRate != overrider.SampleRate) {
                throw new CommandException("Sample rate of the overriding stream don't match the source stream.");
            }
            if (file.Tracks[0].Length != overrider.Length) {
                throw new CommandException("Length of the overriding stream don't match the source stream.");
            }
            file.Reset();
            app.OpenContent(file);
        }
    }

    /// <summary>
    /// Converts an Enhanced AC-3 bitstream to raw samples, replaces the PCM data with an external lossless bed,
    /// optionally phase-aligned to sub-sample precision via <see cref="SubSampleSyncEngine"/>.
    /// </summary>
    /// <param name="reader">Accesses the linear E-AC-3 bitstream</param>
    /// <param name="fileSize">Length of the E-AC-3 bitstream</param>
    /// <param name="overrider">Stream to override the PCM data with - only applies to the source PCM data,
    /// not the JOC-decoded objects</param>
    /// <param name="subSampleOffsetFrames">Optional fractional frame offset (overriderFrame = eac3Frame + offset)
    /// computed via <see cref="SubSampleSyncEngine.Align"/>.</param>
    public sealed class OverrideBedDecoder(
        BlockBuffer<byte> reader,
        long fileSize,
        AudioReader overrider,
        double subSampleOffsetFrames = 0.0) : EnhancedAC3Decoder(reader, fileSize) {

        bool offsetApplied;
        float[] prevFrameCarry;
        readonly double fracOffset = subSampleOffsetFrames - Math.Floor(subSampleOffsetFrames);
        readonly long intOffsetFrames = (long)Math.Floor(subSampleOffsetFrames);

        /// <summary>
        /// Computes sub-sample alignment between an E-AC-3 reference mono probe and an external lossless bed mono probe
        /// using <see cref="SubSampleSyncEngine"/> (3-stage GCC-PHAT + parabolic peak interpolation).
        /// </summary>
        public static SubSampleSyncResult AlignOverrideBed(
            float[] eac3BedMonoProbe,
            float[] losslessBedMonoProbe,
            int sampleRate,
            float maxSearchSeconds = SubSampleSyncEngine.DefaultMaxMacroSearchSeconds) {
            if (eac3BedMonoProbe == null || losslessBedMonoProbe == null ||
                eac3BedMonoProbe.Length < SubSampleSyncEngine.GccFftSize ||
                losslessBedMonoProbe.Length < SubSampleSyncEngine.GccFftSize) {
                return default;
            }
            return SubSampleSyncEngine.Align(eac3BedMonoProbe, losslessBedMonoProbe, sampleRate, maxSearchSeconds);
        }

        /// <inheritdoc/>
        protected override float[] DecodeFrame() {
            float[] result = base.DecodeFrame();
            if (overrider == null || result == null || result.Length == 0) {
                return result;
            }
            int channels = Math.Max(1, ChannelCount);
            if (!offsetApplied) {
                offsetApplied = true;
                if (intOffsetFrames > 0) {
                    long samplesToSkip = intOffsetFrames * channels;
                    float[] scratch = new float[Math.Min(samplesToSkip, 4096 * channels)];
                    while (samplesToSkip > 0) {
                        int take = (int)Math.Min(samplesToSkip, scratch.Length);
                        overrider.ReadBlock(scratch, 0, take);
                        samplesToSkip -= take;
                    }
                }
            }
            overrider.ReadBlock(result, 0, result.Length);
            if (Math.Abs(fracOffset) > 1e-4) {
                ApplyFractionalShiftInPlace(result, channels, (float)fracOffset);
            }
            return result;
        }

        void ApplyFractionalShiftInPlace(float[] interleaved, int channels, float frac) {
            int frames = interleaved.Length / channels;
            if (frames < 2) {
                return;
            }
            prevFrameCarry ??= new float[channels];
            float oneMinus = 1f - frac;
            for (int ch = 0; ch < channels; ch++) {
                float prev = prevFrameCarry[ch];
                for (int f = 0; f < frames; f++) {
                    int idx = f * channels + ch;
                    float cur = interleaved[idx];
                    interleaved[idx] = prev * frac + cur * oneMinus;
                    prev = cur;
                }
                prevFrameCarry[ch] = prev;
            }
        }
    }

    /// <summary>
    /// A hacked version of <see cref="AudioFile"/> that loads the <see cref="overrider"/> stream.
    /// </summary>
    /// <param name="path">Path of the original E-AC-3 file</param>
    /// <param name="overrider">Stream to override the PCM data with - only applies to the source PCM data,
    /// not the JOC-decoded objects</param>
    sealed class OverrideBedFile(string path, AudioReader overrider) : AudioFile(path) {
        /// <summary>
        /// Reloads the tracklist to be able to start reading from the beginning.
        /// </summary>
        /// <remarks>Only supports codecs that can be overridden.</remarks>
        public override void Reset() {
            Dispose();
            tracks.Clear();
            switch (Path[^3..]) {
                case "ac3":
                case "eac3":
                case "ec3":
                    tracks.Add(new CavernizeTrack(new OverrideBedReader(Path, overrider), Codec.EnhancedAC3, 0));
                    break;
                default:
                    throw new CommandException("This command only supports Enhanced AC-3 files.");
            }
        }
    }

    /// <summary>
    /// Enhanced AC-3 file reader that reads the PCM data from another file, optionally phase-aligned via
    /// <see cref="Cavern.Restoration.SubSampleSyncEngine"/>.
    /// </summary>
    /// <param name="path">Path of the original E-AC-3 file</param>
    /// <param name="overrider">Stream to override the PCM data with - only applies to the source PCM data,
    /// not the JOC-decoded objects</param>
    /// <param name="subSampleOffsetFrames">Sub-sample frame offset computed by <see cref="OverrideBedDecoder.AlignOverrideBed"/></param>
    public sealed class OverrideBedReader(string path, AudioReader overrider, double subSampleOffsetFrames = 0.0) : EnhancedAC3Reader(path) {
        /// <inheritdoc/>
        public override EnhancedAC3Decoder CreateDecoder(bool skipSyncWord) =>
            new OverrideBedDecoder(BlockBuffer<byte>.Create(reader, 10 * 1024 * 1024), fileSize, overrider, subSampleOffsetFrames);
    }
}
