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
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();
        private readonly Timer timer;
        private int writing;

        /// <summary>How often queued lines are written, in milliseconds.</summary>
        internal const int Every = 20;

        // Kept from one write to the next, so a busy second doesn't make a large new string each time.
        private readonly StringBuilder batch = new StringBuilder(20 * 1024);

        public BatchedLog(TextWriter target)
        {
            this.target = target;
            timer = new Timer(_ => Flush(), null, Every, Every);
        }

        public override Encoding Encoding => target.Encoding;

        public override void WriteLine(string value) => lines.Enqueue(value ?? string.Empty);

        public override void Write(char value) => lines.Enqueue(value.ToString());

        public override void Write(string value) => lines.Enqueue(value ?? string.Empty);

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
                    while (batch.Length < 16 * 1024 && lines.TryDequeue(out string line)) batch.Append(line).Append(target.NewLine);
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
                timer.Dispose();
                // Whatever came in last is written before the server stops.
                Volatile.Write(ref writing, 0);
                Flush();
            }
        }
    }
}
