using System.Reflection;
using System.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// How kscript shows an error to a person: always as a KScript error (<c>file:line: Type: message</c>) with the
    /// KScript calls it came up through, never as the runtime's exception and stack. Exceptions that didn't come from a
    /// script are turned into the KScript error type that fits (FileNotFound, IO, Network, ...), or Internal when
    /// nothing does; an Internal error's runtime details go to a crash report file for a bug report, never on screen.
    /// </summary>
    /// <summary>
    /// An exception from a part of kscript that isn't a script (kscript.json, a template, a page) that knows which
    /// KScript error it is, so <see cref="ErrorReport"/> shows it as that error.
    /// </summary>
    public interface IKScriptError
    {
        KScriptException ToKScriptError();
    }

    public static class ErrorReport
    {
        /// <summary>A KScript error from a message and a location such as <c>pages/index.html:12</c> (file, line, column).</summary>
        public static KScriptException At(string message, string type, string location, Exception inner = null)
        {
            var error = new KScriptException(message, type, inner);
            if (string.IsNullOrEmpty(location)) return error;
            var m = System.Text.RegularExpressions.Regex.Match(location, @"^(.*?):(\d+)(?::(\d+))?$");
            error.File = m.Success ? m.Groups[1].Value : location;
            if (m.Success) error.Line = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (m.Success && m.Groups[3].Success) error.Column = int.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            return error;
        }

        /// <summary>The error type for an exception kscript didn't expect: a bug in kscript, not in the script.</summary>
        public const string InternalType = "Internal";

        /// <summary>The environment variable that turns on <see cref="StackTrace"/>.</summary>
        public const string StackTraceVariable = EnvironmentVariables.StackTrace;

        /// <summary>True when errors list every call they came up through, not only the innermost few: --stack-trace, or KSCRIPT_STACK_TRACE set (and not 0 or false).</summary>
        public static bool StackTrace { get; set; } = IsOn(Environment.GetEnvironmentVariable(StackTraceVariable));

        internal static bool IsOn(string value) => KScript.Syntax.Text.FlagText.Read(value) != false;

        /// <summary>The exception as a KScript error. A KScriptException is returned as it is.</summary>
        public static KScriptException ToKScript(Exception ex)
        {
            ex = Unwrap(ex);
            if (ex is KScriptException k) return k;
            if (ex is IKScriptError own) return own.ToKScriptError();
            // getcwd fails with a bare "Unable to find the specified file" when kscript's folder was deleted or replaced.
            if (ex is FileNotFoundException && ex.StackTrace?.Contains("GetCwd", StringComparison.Ordinal) == true)
                return WorkingFolder.Missing(WorkingFolder.Remembered, ex);
            return Interpreter.Wrap(ex) ?? ex switch
            {
                ControlSignal => new KScriptException(ex.Message, ErrorTypes.Context, ex),
                OperationCanceledException => new KScriptException("The work was stopped.", ErrorTypes.Cancelled, ex),
                _ => InternalErrors.From(ex),
            };
        }

        /// <summary>The exception a wrapper (a task, a reflection call, a static constructor) is carrying.</summary>
        internal static Exception Unwrap(Exception ex)
        {
            while (true)
            {
                switch (ex)
                {
                    case AggregateException a when a.InnerExceptions.Count == 1:
                        ex = a.InnerExceptions[0];
                        break;
                    case TargetInvocationException t when t.InnerException != null:
                        ex = t.InnerException;
                        break;
                    case TypeInitializationException ti when ti.InnerException != null:
                        ex = ti.InnerException;
                        break;
                    default:
                        return ex;
                }
            }
        }

        /// <summary>
        /// The error as plain text: <c>file:line: Type: message</c>, each cause on its own line, then the calls it came
        /// up through (all of them with <see cref="StackTrace"/>). This is what the CLI prints after its ERROR label and
        /// what error pages show. An Internal error also says where its crash report is.
        /// </summary>
        public static string Format(Exception ex, bool? stackTrace = null)
        {
            KScriptException error = ToKScript(ex);
            var text = new StringBuilder(error.ToString());
            for (KScriptException cause = error.Cause; cause != null; cause = cause.Cause)
                text.Append("\nCaused by ").Append(cause.ToString());
            text.Append(CallChain.Text(error, stackTrace ?? StackTrace));

            if (error.Type == InternalType)
            {
                string report = CrashReports.Save(ex, error);
                text.Append("\nThis is a problem in kscript, not in your script. Please report it at " + GitHubProject.Url + "/issues");
                text.Append(report != null ? $" with the crash report in {report}." : ".");
            }
            return text.ToString();
        }

        /// <summary>
        /// The calls an error came up through, one per line, each line starting with a line break (empty when it came
        /// from no function): the innermost few, or all of them with <see cref="StackTrace"/> or <paramref name="all"/>.
        /// </summary>
        public static string CallChainText(KScriptException error, bool? all = null) => CallChain.Text(error, all ?? StackTrace);

        /// <summary>
        /// Prints the error in the CLI's style: <c>  ERROR  message</c>, the label bold white on red when
        /// <paramref name="colour"/> is on, later lines lined up under the message. <paramref name="colour"/> defaults to
        /// on when <paramref name="output"/> is the console's error stream at a terminal (NO_COLOR and FORCE_COLOR are honoured).
        /// </summary>
        public static void Write(TextWriter output, Exception ex, bool? colour = null) => WriteLabelled(output, Format(ex), colour ?? UseColour(output));

        /// <summary>
        /// Prints what kscript was doing (<c>Could not start the server.</c>) with the error on the lines under it.
        /// </summary>
        public static void Write(TextWriter output, string doing, Exception ex, bool? colour = null) =>
            WriteLabelled(output, doing + "\n" + Format(ex), colour ?? UseColour(output));

        /// <summary>Prints a message after the ERROR label (for errors that aren't exceptions, such as a bad option).</summary>
        public static void WriteMessage(TextWriter output, string message, bool? colour = null) => WriteLabelled(output, message, colour ?? UseColour(output));

        private static void WriteLabelled(TextWriter output, string message, bool colour) =>
            new KScript.Output.CliOutput(output, colour).Error(message, format: false);

        /// <summary>The CLI's colour rule (--ansi/--no-ansi, FORCE_COLOR, NO_COLOR, a terminal), from CliStyle.</summary>
        internal static bool UseColour(TextWriter output) => KScript.Output.CliStyle.Supports(output);
    }
}
