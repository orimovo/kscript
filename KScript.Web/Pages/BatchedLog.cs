using System;
using System.IO;
using System.Threading;
using System.Text;

namespace KScript.Pages
{
    /// <summary>
    /// The server's one-line-per-request log in production: lines are queued and written together a few times a
    /// second, so a busy server makes one write for many requests rather than one each, and request threads never
    /// wait on one another (or on the terminal) to log.
    /// </summary>
    internal sealed class BatchedLog : TextWriter
    {
        private readonly TextWriter target;
        private readonly System.Collections.Concurrent.ConcurrentQueue<Entry> lines = new();

        /// <summary>A queued line: written text, or a request whose line is made when the batch is written.</summary>
        private readonly record struct Entry(string Text, string Time, string Method, string Path, string Query, long Took, int Status);

        // How request lines are laid out (see PageServer.AppendRequestLine): styled or not, and how wide.
        private bool styled;
        private int width = 80;
        // Writes the queued lines every Every ms: a thread that sleeps between, as a thread-pool timer this often
        // wakes pool threads that then spin looking for more work.
        private readonly Thread writer;
        private volatile bool stopped;
        private int writing;

        /// <summary>How often queued lines are written, in milliseconds.</summary>
        internal const int Every = 20;

        // Kept from one write to the next, so a busy second doesn't make a large new string each time.
        private readonly StringBuilder batch = new StringBuilder(20 * 1024);

        public BatchedLog(TextWriter target)
        {
            this.target = target;
            writer = new Thread(() =>
            {
                while (!stopped)
                {
                    Thread.Sleep(Every);
                    try { Flush(); }
                    catch (Exception) { }
                }
            }) { IsBackground = true, Name = "kscript request log" };
            writer.Start();
        }

        public override Encoding Encoding => target.Encoding;

        /// <summary>How request lines are laid out: as the terminal's other lines are, styled or not, at its width.</summary>
        public void LayOut(bool styled, int width)
        {
            this.styled = styled;
            this.width = width;
        }

        /// <summary>A request that ended: its line is made with the batch, away from the thread that answered it.</summary>
        public void Request(string time, string method, string path, string query, long took, int status) =>
            lines.Enqueue(new Entry(null, time, method, path ?? string.Empty, query ?? string.Empty, took, status));

        public override void WriteLine(string value) => lines.Enqueue(new Entry(value ?? string.Empty, null, null, null, null, 0, 0));

        public override void Write(char value) => lines.Enqueue(new Entry(value.ToString(), null, null, null, null, 0, 0));

        public override void Write(string value) => lines.Enqueue(new Entry(value ?? string.Empty, null, null, null, null, 0, 0));

        /// <summary>Writes what is queued. One flush at a time; another caller returns at once.</summary>
        public override void Flush()
        {
            if (Interlocked.Exchange(ref writing, 1) == 1) return;
            try
            {
                if (lines.IsEmpty) return;
                while (!lines.IsEmpty)
                {
                    // In pieces of about 16 KB, each one write.
                    while (batch.Length < 16 * 1024 && lines.TryDequeue(out Entry line))
                    {
                        if (line.Text != null) batch.Append(line.Text);
                        else PageServer.AppendRequestLine(batch, styled, width, line.Time, line.Method,
                            PageServer.LogText(line.Query.Length == 0 ? line.Path : line.Path + line.Query), line.Took, line.Status);
                        batch.Append(target.NewLine);
                    }
                    target.Write(batch);
                    batch.Clear();
                }
                target.Flush();
            }
            finally
            {
                Volatile.Write(ref writing, 0);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                stopped = true;
                // The writer's last batch is done before the rest is written here, so the two never share it.
                writer.Join();
                // Whatever came in last is written before the server stops.
                Volatile.Write(ref writing, 0);
                Flush();
            }
        }
    }
}
