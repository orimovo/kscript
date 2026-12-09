using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using KScript.Runtime;

namespace KScript.Pages
{
    /// <summary>
    /// Sends what goes wrong on a served site to the log providers in <c>$config.logging</c> (<c>logging.providers</c>
    /// in kscript.json): a webhook (<c>http</c>), Sentry (<c>sentry</c>), an email (<c>mail</c>) or a file. Each failure
    /// (a 500, or a request that ran out of time) is one entry at error level in the <c>http</c> category, with the
    /// request's method, path and status and the error's type, file, line and calls as fields.
    /// <para>
    /// A request only adds its entry to a queue: a thread of this class's own, started by the first failure, hands the
    /// entries to the providers, so a slow webhook or mail server never holds a visitor up. The queue holds at most
    /// <see cref="Capacity"/> entries; when errors come faster than they can be sent, the rest are counted and the next
    /// entry says how many were left out. Without logging providers in the settings there is nothing to send to, and
    /// nothing is made.
    /// </para>
    /// </summary>
    public sealed class ServerErrors : IDisposable
    {
        /// <summary>How many failures wait to be sent before more are left out.</summary>
        internal const int Capacity = 1000;

        /// <summary>How long the sending thread waits for more before it flushes providers that hold entries back (mail).</summary>
        internal static TimeSpan Tick = TimeSpan.FromSeconds(30);

        private readonly LogHub hub;
        private readonly TextWriter log;
        private readonly BlockingCollection<LogEntry> queue = new BlockingCollection<LogEntry>(new ConcurrentQueue<LogEntry>(), Capacity);
        private readonly object gate = new object();
        private Thread thread;
        private int dropped;

        private ServerErrors(LogHub hub, TextWriter log)
        {
            this.hub = hub;
            this.log = log;
        }

        /// <summary>The reporter for a site whose settings list log providers, or null when they list none.</summary>
        public static ServerErrors For(PageSite site, TextWriter log)
        {
            ConfigValue config = site.StartupConfig;
            if (config == null) return null;
            object logging;
            try
            {
                if (!config.Values.TryGetValue("logging", out logging) || Values.Unwrap(logging) is not ScriptMap section
                    || !section.TryGetValue("providers", out object providers) || providers == null) return null;
            }
            catch (KScriptException)
            {
                // The settings themselves are wrong: the first request says so.
                return null;
            }
            var host = new KScriptHost(TextWriter.Null, log ?? TextWriter.Null)
            {
                WorkingDirectory = config.Directory ?? site.Root,
                FileRoot = config.Directory ?? site.Root,
                FileRootName = "the project folder",
            };
            config.CopyTo(host);
            try
            {
                // A fn provider is a function in a script, so it is for that script's own entries.
                var own = new ScriptMap((ScriptMap)Values.Unwrap(logging), StringComparer.Ordinal);
                if (Values.Unwrap(own["providers"]) is List<object> list)
                    own["providers"] = list.Where(p => Values.Unwrap(p) is not ScriptMap m || !m.ContainsKey("fn")).ToList();
                host.Logs.Configure(own, new Interpreter(host), module: null);
            }
            catch (KScriptException ex)
            {
                if (log != null) ErrorReport.Write(log, "logging.providers has an error, so the site's errors go only to this log.", ex);
                return null;
            }
            return new ServerErrors(host.Logs, log);
        }

        /// <summary>Queues a failure to send. It never waits, and never throws.</summary>
        public void Report(Exception ex, string method, string path, int status)
        {
            LogEntry entry;
            try
            {
                entry = Entry(ex, method, path, status, Interlocked.Exchange(ref dropped, 0));
            }
            catch (Exception)
            {
                return;
            }
            if (!queue.TryAdd(entry))
            {
                Interlocked.Increment(ref dropped);
                return;
            }
            if (Volatile.Read(ref thread) != null) return;
            lock (gate)
            {
                if (thread != null || queue.IsAddingCompleted) return;
                thread = new Thread(Send) { IsBackground = true, Name = "kscript error reports" };
                thread.Start();
            }
        }

        /// <summary>The log entry for a failure: the error's message, with where it happened and the request as fields.</summary>
        internal static LogEntry Entry(Exception ex, string method, string path, int status, int left)
        {
            KScriptException error = ErrorReport.ToKScript(ex);
            var fields = new ScriptMap(StringComparer.Ordinal)
            {
                ["method"] = method,
                ["path"] = path,
                ["status"] = (double)status,
                ["type"] = error.Type,
            };
            if (error.File != null) fields["file"] = error.File;
            if (error.Line > 0) fields["line"] = (double)error.Line;
            List<string> calls = CallChain.Lines(error, all: true).ToList();
            if (calls.Count > 0) fields["calls"] = calls.Cast<object>().ToList();
            if (left > 0) fields["left_out"] = (double)left;
            return new LogEntry
            {
                Time = DateTimeOffset.Now,
                Level = LogLevel.Error,
                Category = "http",
                Message = $"{method} {path} failed: {error.Message}",
                Fields = fields,
                Script = error.File != null ? Path.GetFileName(error.File) : null,
                Line = error.Line > 0 ? error.Line : null,
            };
        }

        private void Send()
        {
            while (!queue.IsCompleted)
            {
                bool any = false;
                try
                {
                    while (queue.TryTake(out LogEntry entry, any ? 0 : (int)Tick.TotalMilliseconds))
                    {
                        any = true;
                        hub.Write(entry);
                    }
                }
                catch (InvalidOperationException)
                {
                    // Completed while waiting: flush what is held and stop.
                }
                hub.Flush();
            }
        }

        /// <summary>Sends what is queued (waiting up to a few seconds), then stops.</summary>
        public void Dispose()
        {
            Thread running;
            lock (gate)
            {
                queue.CompleteAdding();
                running = thread;
            }
            if (running != null && !running.Join(TimeSpan.FromSeconds(5)) && log != null)
                log.WriteLine("  Some error reports were not sent before the server stopped.");
        }
    }
}
