using Cavernize.Logic.CommandLine.BaseClasses;
using Cavernize.Logic.CommandLine.HiddenCommands;
using Cavernize.Logic.Models;

namespace Cavernize.Logic.CommandLine.BaseClasses {
    /// <summary>
    /// Abstract command line parameter.
    /// </summary>
    public abstract class Command {
        /// <summary>
        /// An instance of all usable commands.
        /// </summary>
        public static Command[] CommandPool {
            get {
                commandPool ??= [
                    // Main commands
                    new HelpCommand(),
                    new InputCommand(),
                    new FormatCommand(),
                    new TargetCommand(),
                    new OutputCommand(),

                    // Auxiliary commands
                    new EffectCommand(),
                    new Force24BitCommand(),
                    new MatrixCommand(),
                    new MuteBedCommand(),
                    new MuteGroundCommand(),
                    new SmoothnessCommand(),
                    new SpeakerVirtualizerCommand(),
                    new SurroundSwapCommand(),
                    new TrackCommand(),
                    new TracksCommand(),
                    new UpconvertCommand(),

                    // Hidden commands
                    new ExtractCommand(),
                    new FFmpegArgCommand(),
                    new HeightSqueezeCommand(),
                    new KeepTempFilesCommand(),
                    new MLPPresentationCommand(),
                    new OverrideBedCommand(),
                    new PedanticCommand(),
                    new RenderGainCommand(),
                    new UnsafeCommand(),
                ];
                return commandPool;
            }
        }

        /// <summary>
        /// Created command instances if any command is called.
        /// </summary>
        static Command[] commandPool;

        /// <summary>
        /// Full name of the command, including a preceding character like '-' if exists.
        /// </summary>
        public abstract string Name { get; }

        /// <summary>
        /// Shorthand for <see cref="Name"/>.
        /// </summary>
        public abstract string Alias { get; }

        /// <summary>
        /// Number of parameters this command will use.
        /// </summary>
        public abstract int Parameters { get; }

        /// <summary>
        /// Description of the command that is displayed in the command list (help).
        /// </summary>
        public abstract string Help { get; }

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="args">List of all calling arguments for the software</param>
        /// <param name="offset">The index of the first argument that is a parameter of this command</param>
        /// <param name="app">Reference to the application to perform setting changes and operations</param>
        public abstract void Execute(string[] args, int offset, ICavernizeApp app);

        /// <summary>
        /// Get the command an argument called.
        /// </summary>
        public static Command GetCommandByArgument(string argument) {
            for (int i = 0, c = CommandPool.Length; i < c; i++) {
                if (argument.Equals(commandPool[i].Name) || argument.Equals(commandPool[i].Alias)) {
                    return commandPool[i];
                }
            }
            return null;
        }

        /// <summary>
        /// Throw an exception that conversion is already in progress, and stop further processing of the command line arguments.
        /// </summary>
        protected static void InProgressError(ICavernizeApp app, string setting) =>
            throw new CommandException(string.Format(inProgress, setting));

        /// <summary>
        /// Error message when rendering is already in progress and the user is trying to change something.
        /// </summary>
        const string inProgress = "Rendering was already in progress, {0} can only be changed before the " +
            "-output (-o) argument. The export was cancelled and temporary files should be removed manually.";
    }

    /// <summary>
    /// A command that can be either on/yes/true or off/no/false.
    /// </summary>
    public abstract class BooleanCommand : Command {
        /// <inheritdoc/>
        public sealed override int Parameters => 1;

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="value">The value supplied</param>
        /// <param name="app">Reference to the application to perform setting changes and operations</param>
        public abstract void Execute(bool value, ICavernizeApp app);

        /// <inheritdoc/>
        public sealed override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (bool.TryParse(args[offset], out bool value)) {
                Execute(value, app);
                return;
            }
            if (args[offset].ToLowerInvariant().Equals(true1) ||
                args[offset].ToLowerInvariant().Equals(true2)) {
                Execute(true, app);
                return;
            }
            if (args[offset].ToLowerInvariant().Equals(false1) ||
                args[offset].ToLowerInvariant().Equals(false2)) {
                Execute(false, app);
                return;
            }

            throw new CommandException($"Invalid parameter for {Name} ({args[offset]}). Use either \"on\" or \"off\".");
        }

        /// <summary>
        /// A possible value for a true parameter.
        /// </summary>
        const string true1 = "on", true2 = "yes";

        /// <summary>
        /// A possible value for a false parameter.
        /// </summary>
        const string false1 = "off", false2 = "no";
    }

    /// <summary>
    /// A command with a single integer parameter.
    /// </summary>
    public abstract class IntegerCommand : Command {
        /// <inheritdoc/>
        public sealed override int Parameters => 1;

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="value">The value supplied</param>
        /// <param name="app">Reference to the application to perform setting changes and operations</param>
        public abstract void Execute(int value, ICavernizeApp app);

        /// <inheritdoc/>
        public sealed override void Execute(string[] args, int offset, ICavernizeApp app) {
            if (int.TryParse(args[offset], out int value)) {
                Execute(value, app);
                return;
            }

            throw new CommandException($"Invalid parameter for {Name}, {args[offset]} is not an integer.");
        }
    }

    /// <summary>
    /// Marks a command that won't show up under -help.
    /// </summary>
    public abstract class HiddenCommand : Command {
        /// <summary>
        /// Hidden commands don't have shorthands.
        /// </summary>
        public sealed override string Alias => string.Empty;
    }
}

namespace Cavernize.Logic.CommandLine {
    /// <summary>
    /// A command's execution has failed.
    /// </summary>
    public sealed class CommandException(string message) : Exception(message) { }

    /// <summary>
    /// Stop further command processing with no message.
    /// </summary>
    public sealed class CommandProcessingCanceledException : Exception { }

    /// <summary>
    /// Handles command line argument parsing for Cavernize implementations.
    /// </summary>
    public static class CommandLineProcessor {
        /// <summary>
        /// Prepares a Cavernize application for a conversion based on command line setup.
        /// </summary>
        public static bool Initialize(string[] args, ICavernizeApp app) {
            if (args.Length == 0) {
                Console.Error.WriteLine("No command line arguments provided. Use -help to list the commands.");
                return false;
            }

            int start = 0;
            if (File.Exists(args[0])) {
                try {
                    app.OpenContent(args[0]);
                } catch (Exception ex) {
                    Console.Error.WriteLine(ex.Message);
                }
                start = 1;
            }
            for (int i = start; i < args.Length;) {
                Command command = Command.GetCommandByArgument(args[i]);
                if (command == null) {
                    Console.Error.WriteLine($"Invalid command ({args[i]}), try using -help.");
                    return false;
                } else {
                    if (i + command.Parameters >= args.Length) {
                        Console.Error.WriteLine($"Too few arguments for {args[i]}.");
                        return false;
                    }

                    try {
                        command.Execute(args, ++i, app);
                    } catch (Exception exception) {
                        if (exception is not CommandProcessingCanceledException) {
                            if (string.IsNullOrEmpty(exception.Message)) {
                                Console.Error.WriteLine(exception);
                            } else {
                                Console.Error.WriteLine(exception.Message);
                            }
                        }
                        return false;
                    }
                    i += command.Parameters;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Lists all available commands.
    /// </summary>
    sealed class HelpCommand : Command {
        /// <inheritdoc/>
        public override string Name => "-help";

        /// <inheritdoc/>
        public override string Alias => "-h";

        /// <inheritdoc/>
        public override int Parameters => 0;

        /// <inheritdoc/>
        public override string Help => "Lists all available commands.";

        /// <inheritdoc/>
        public override void Execute(string[] args, int offset, ICavernizeApp app) {
            Command[] pool = CommandPool;
            for (int i = 0; i < pool.Length; i++) {
                if (pool[i] is not HiddenCommand) {
                    Console.WriteLine($"{pool[i].Name} ({pool[i].Alias})\t: {pool[i].Help}");
                }
            }
            throw new CommandProcessingCanceledException();
        }
    }
}
