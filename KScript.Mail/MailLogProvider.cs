using System.Text;

using KScript.Runtime;

using Message = KScript.Mail.MailMessage;

namespace KScript.Mail
{
    /// <summary>
    /// A log provider that emails entries: <c>{ type: 'mail', to: 'ops@example.com', level: 'error' }</c> in
    /// logging.providers. Entries are gathered into one email, sent through config.mail (the same driver, server and
    /// from address as @send_mail) when the run ends or the log is flushed, and at most once every <c>every</c> (a duration,
    /// 5m by default), so a burst of errors is one email rather than hundreds. An email lists at most 100 entries
    /// and says how many more there were.
    /// </summary>
    internal sealed class MailLogProvider : ILogProvider
    {
        internal const int MaxListed = 100;

        private readonly LogProviderContext context;
        private readonly List<string> to;
        private readonly string subject;
        private readonly TimeSpan every;
        private readonly List<LogEntry> pending = new List<LogEntry>();
        private int more;
        private DateTime lastSent = DateTime.MinValue;

        /// <summary>The clock; tests set it.</summary>
        internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

        public MailLogProvider(LogProviderContext c)
        {
            context = c;
            object recipients = c.Get("to") ?? throw new KScriptException($"{c.Where} needs to: the address (or list of addresses) to email.", ErrorTypes.Config);
            to = Addresses.Of(recipients, $"{c.Where} to");
            if (to.Count == 0) throw new KScriptException($"{c.Where} needs to: the address (or list of addresses) to email.", ErrorTypes.Config);
            subject = c.Str("subject");
            double seconds = c.Get("every") is object e ? Duration.Seconds(e, $"{c.Where} every") : 300;
            if (seconds < 0) throw new KScriptException($"{c.Where}: every should be no time (0s) or more.", ErrorTypes.Config);
            every = TimeSpan.FromSeconds(seconds);
        }

        public void Write(LogEntry entry)
        {
            lock (pending)
            {
                if (pending.Count < MaxListed) pending.Add(entry);
                else more++;
            }
        }

        public void Flush()
        {
            List<LogEntry> entries;
            int left;
            lock (pending)
            {
                if (pending.Count == 0 || Clock() - lastSent < every) return;
                entries = new List<LogEntry>(pending);
                left = more;
                pending.Clear();
                more = 0;
                lastSent = Clock();
            }
            var message = new Message
            {
                To = to,
                Subject = subject ?? Subject(entries, left),
                Text = Body(entries, left),
            };
            MailSettings settings = MailSettings.For(context.Host, context.Directory);
            message.From ??= settings.From;
            Mailer.Deliver(context.Interpreter, context.Module, settings, message);
        }

        /// <summary>The subject when none is set: the first entry's message, and how many others came with it.</summary>
        internal static string Subject(List<LogEntry> entries, int left)
        {
            int others = entries.Count - 1 + left;
            string first = entries[0].Message ?? string.Empty;
            if (first.Length > 120) first = first.Substring(0, 117) + "...";
            return $"[{LogLevels.Name(entries[0].Level)}] {first}" + (others > 0 ? $" (and {others} more)" : string.Empty);
        }

        /// <summary>Each entry as the console shows it (time, level, category, message), then its fields one per line.</summary>
        internal static string Body(List<LogEntry> entries, int left)
        {
            var text = new StringBuilder();
            foreach (LogEntry entry in entries)
            {
                text.Append(entry.Time.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(' ').Append(LogLevels.Name(entry.Level).ToUpperInvariant());
                if (entry.Category != null) text.Append(" [").Append(entry.Category).Append(']');
                text.Append(' ').Append(entry.Message).Append('\n');
                foreach (var kv in entry.Fields)
                {
                    if (kv.Value is List<object> list)
                    {
                        text.Append("  ").Append(kv.Key).Append(":\n");
                        foreach (object item in list) text.Append("    ").Append(Values.ToStr(item)).Append('\n');
                    }
                    else text.Append("  ").Append(kv.Key).Append(": ").Append(Values.ToStr(kv.Value)).Append('\n');
                }
                text.Append('\n');
            }
            if (left > 0) text.Append($"... and {left} more, not listed.\n");
            return text.ToString();
        }
    }
}
