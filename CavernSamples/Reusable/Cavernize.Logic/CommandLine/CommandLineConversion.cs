using Cavern.Format.Common;
using Cavern.Format;
using Cavernize.Logic.CommandLine.BaseClasses;
using Cavernize.Logic.Language;
using Cavernize.Logic.Models.RenderTargets;
using Cavernize.Logic.Models;

namespace Cavernize.Logic.CommandLine {
    /// <summary>
    /// Opens a content file.
    /// </summary>
    sealed class InputCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-input";

        /// <inheritdoc/>
        public override string Alias => "-i";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Opens a content file.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            string fullPath = Path.GetFullPath(args[offset]);
            if (!File.Exists(fullPath)) {
                throw new CommandException($"The file \"{fullPath}\" does not exist.");
            }
            app.OpenContent(fullPath);
        }
    }

    /// <summary>
    /// Starts a render to this file.
    /// </summary>
    sealed class OutputCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-output";

        /// <inheritdoc/>
        public override string Alias => "-o";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Starts a render to this file.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) => app.RenderContent(args[offset]);
    }

    /// <summary>
    /// Selects the output audio codec.
    /// </summary>
    public sealed class FormatCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-format";

        /// <inheritdoc/>
        public override string Alias => "-f";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Selects the output audio codec.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "format");
            }

            ExportFormat[] formats = ExportFormat.GetFormats();
            for (int i = 0; i < formats.Length; i++) {
                if (args[offset].Equals(formats[i].Codec.ToString(), StringComparison.OrdinalIgnoreCase) ||
                    args[offset].Equals(formats[i].FFName, StringComparison.OrdinalIgnoreCase)) {
                    app.ExportFormat = formats[i];
                    return;
                }
            }

            string valids = string.Join(", ", formats.Select(x => x.Codec.ToString()));
            throw new CommandException($"Invalid output format ({args[offset]}). Valid options are: {valids}.");
        }
    }

    /// <summary>
    /// Selects a standard channel layout.
    /// </summary>
    sealed class TargetCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-target";

        /// <inheritdoc/>
        public override string Alias => "-t";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Selects a standard channel layout for rendering the content in.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "render target");
            }

            for (int i = 0; i < RenderTarget.Targets.Length; i++) {
                string name = RenderTarget.Targets[i].Name;
                if (args[offset].Equals(name)) {
                    app.RenderTarget = RenderTarget.Targets[i];
                    return;
                }

                int index = name.IndexOf(' ');
                if (index != -1) {
                    name = name[..index];
                    if (args[offset].Equals(name)) {
                        app.RenderTarget = RenderTarget.Targets[i];
                        return;
                    }
                }

                name = name.Replace(".", string.Empty);
                if (args[offset].Equals(name)) {
                    app.RenderTarget = RenderTarget.Targets[i];
                    return;
                }
            }

            string valids = string.Join<RenderTarget>(", ", RenderTarget.Targets);
            throw new CommandException($"Invalid rendering target ({args[offset]}). Valid options are: {valids}.");
        }
    }

    /// <summary>
    /// Sets the active track for rendering.
    /// </summary>
    sealed class TrackCommand : IntegerCommand {
        /// <inheritdoc/>
        public override string Name => "-track";

        /// <inheritdoc/>
        public override string Alias => "-trk";

        /// <inheritdoc/>
        public override string Help => "Sets the active track for rendering by index.";

        /// <inheritdoc/>
        public override void Execute(int value, ICavernizeApp app) {
            IReadOnlyList<CavernizeTrack> audioTracks = app.LoadedFile.Tracks;
            if (value < 0 || value >= audioTracks.Count) {
                throw new CommandException($"Track index {value} is out of range (0-{audioTracks.Count - 1}).");
            }

            CavernizeTrack targetTrack = audioTracks[value];
            app.SelectedTrack = targetTrack;
            Console.WriteLine($"Active track set to: {targetTrack}");
        }
    }

    /// <summary>
    /// List each track contained in the loaded file.
    /// </summary>
    sealed class TracksCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-tracks";

        /// <inheritdoc/>
        public override string Alias => "-trks";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "List each track contained in the loaded file.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            IReadOnlyList<CavernizeTrack> audioTracks = app.LoadedFile.Tracks;
            if (audioTracks.Count == 1 && audioTracks[0].Track == null) {
                // Non-container, standalone audio file
                Console.WriteLine("[0] " + audioTracks[0]);
                return;
            }

            IReadOnlyList<Track> allTracks = app.LoadedFile.AllTracks;
            for (int i = 0, audioIndex = 0, c = allTracks.Count; i < c; i++) {
                CavernizeTrack parsed = audioTracks.FirstOrDefault(x => x.Track == allTracks[i]);
                if (parsed != null) {
                    Console.WriteLine($"[{audioIndex++}] {parsed}");
                } else {
                    Console.WriteLine($"[X] {allTracks[i].Format} (not audio)");
                }
            }
            throw new CommandProcessingCanceledException();
        }
    }

    /// <summary>
    /// Applies a set of FIR filters exported by QuickEQ on output channels.
    /// </summary>
    sealed class FilterCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-filter";

        /// <inheritdoc/>
        public override string Alias => "-filt";

        /// <inheritdoc/>
        public override int Parameters => 1;

        /// <inheritdoc/>
        public override string Help => "Applies a set of FIR filters exported by QuickEQ on output channels.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (app.Rendering) {
                InProgressError(app, "filtering");
            }

            if (!File.Exists(args[offset])) {
                throw new CommandException($"The file \"{args[offset]}\" does not exist.");
            }

            app.LoadRoomCorrection(args[offset]);
        }
    }
}
