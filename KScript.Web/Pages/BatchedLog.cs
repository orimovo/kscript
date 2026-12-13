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

        // The stream under the target, when it is the console's: each batch goes to it as one write. The console's own
        // writer passes text on 256 characters at a time, so a 16 KB batch through it was about 64 writes.
        private readonly Stream raw;
        private readonly Encoder rawEncoder;
        private byte[] bytes = Array.Empty<byte>();
        private readonly string newLine;

        // A queue for each thread that logs: one queue every thread added to was the costliest part of a small
        // request's log line, as each core in turn took the queue's end from the others. The writer puts the queues'
        // lines back in the order they were logged (At).
        private readonly System.Collections.Generic.List<System.Collections.Concurrent.ConcurrentQueue<Entry>> queues = new();
        private System.Collections.Concurrent.ConcurrentQueue<Entry>[] queued = Array.Empty<System.Collections.Concurrent.ConcurrentQueue<Entry>>();
        [ThreadStatic] private static BatchedLog mineFor;
        [ThreadStatic] private static System.Collections.Concurrent.ConcurrentQueue<Entry> mine;

        // A batch's lines, each queue's in a run of its own (runs holds where each ends), then put in sequence order in sorted.
        private readonly System.Collections.Generic.List<Entry> pending = new();
        private readonly System.Collections.Generic.List<Entry> sorted = new();
        private readonly System.Collections.Generic.List<int> runs = new();
        // Lines taken from the queues that were logged after this batch began, kept in sequence order for the next one.
        private readonly System.Collections.Generic.List<Entry> carried = new();

        /// <summary>A queued line: written text, or a request whose line is made when the batch is written.</summary>
        private readonly record struct Entry(long At, string Text, string Time, string Method, string Path, string Query, long Took, int Status);

        // How request lines are laid out (see PageServer.AppendRequestLine): styled or not, and how wide.
        private bool styled;
        private int width = 80;
        // Writes the queued lines every Every ms: a thread that sleeps between, as a thread-pool timer this often
        // wakes pool threads that then spin looking for more work.
        private readonly Thread writer;
        private volatile bool stopped;
        private int writing;

        // Clock readings can tie across threads. Give each line a unique order
        // and snapshot the same counter at the start of each flush.
        private long sequence;

        /// <summary>How often queued lines are written, in milliseconds.</summary>
        internal const int Every = 20;

        // Kept from one write to the next, so a busy second doesn't make a large new string each time.
        private readonly StringBuilder batch = new StringBuilder(20 * 1024);

        public BatchedLog(TextWriter target, Stream raw = null)
        {
            this.target = target;
            this.raw = raw;
            rawEncoder = raw == null ? null : target.Encoding.GetEncoder();
            // Read once: the console's synchronised writer takes its lock to answer.
            newLine = target.NewLine;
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
            Mine().Enqueue(new Entry(Interlocked.Increment(ref sequence), null, time, method, path ?? string.Empty, query ?? string.Empty, took, status));

        public override void WriteLine(string value) => Add(value ?? string.Empty);

        public override void Write(char value) => Add(value.ToString());

        public override void Write(string value) => Add(value ?? string.Empty);

        private void Add(string text) => Mine().Enqueue(new Entry(Interlocked.Increment(ref sequence), text, null, null, null, null, 0, 0));

        /// <summary>This thread's queue, made the first time it logs.</summary>
        private System.Collections.Concurrent.ConcurrentQueue<Entry> Mine()
        {
            if (ReferenceEquals(mineFor, this)) return mine;
            var queue = new System.Collections.Concurrent.ConcurrentQueue<Entry>();
            lock (queues)
            {
                queues.Add(queue);
                Volatile.Write(ref queued, queues.ToArray());
            }
            mineFor = this;
            mine = queue;
            return queue;
        }

        /// <summary>Writes what is queued. One flush at a time; another caller returns at once.</summary>
        public override void Flush() => Flush(all: false);

        private void Flush(bool all)
        {
            if (Interlocked.Exchange(ref writing, 1) == 1) return;
            try
            {
                // The queues are emptied one after another, so a line can land in one already emptied while a line
                // logged after it lands in one not yet reached. Only lines logged before the batch began go now: a line
                // the batch missed was queued after that, so every line logged after it is later too and waits with it.
                long upTo = all ? long.MaxValue : Volatile.Read(ref sequence);
                pending.Clear();
                runs.Clear();
                pending.AddRange(carried);
                carried.Clear();
                if (pending.Count > 0) runs.Add(pending.Count);
                foreach (var queue in Volatile.Read(ref queued))
                {
                    while (queue.TryDequeue(out Entry line)) pending.Add(line);
                    if (pending.Count > (runs.Count == 0 ? 0 : runs[^1])) runs.Add(pending.Count);
                }
                if (pending.Count == 0) return;
                System.Collections.Generic.List<Entry> lines = runs.Count == 1 ? pending : Merge();
                int end = lines.Count;
                while (end > 0 && lines[end - 1].At > upTo) end--;
                for (int later = end; later < lines.Count; later++) carried.Add(lines[later]);
                if (end == 0) return;
                int next = 0;
                while (next < end)
                {
                    // In pieces of about 16 KB, each one write.
                    while (batch.Length < 16 * 1024 && next < end)
                    {
                        Entry line = lines[next++];
                        if (line.Text != null) batch.Append(line.Text);
                        else PageServer.AppendRequestLine(batch, styled, width, line.Time, line.Method,
                            PageServer.LogText(line.Query.Length == 0 ? line.Path : line.Path + line.Query), line.Took, line.Status);
                        batch.Append(newLine);
                    }
                    WriteBatch(batch);
                    batch.Clear();
                }
                pending.Clear();
                sorted.Clear();
                if (raw != null) raw.Flush();
                else target.Flush();
            }
            finally
            {
                Volatile.Write(ref writing, 0);
            }
        }

        /// <summary>
        /// The pending lines in the order they were logged: each queue's run is in order already, so the runs are merged,
        /// taking the earliest of their next lines each time (one run per thread that logged, so only a few).
        /// </summary>
        private System.Collections.Generic.List<Entry> Merge()
        {
            sorted.Clear();
            Span<int> at = runs.Count <= 64 ? stackalloc int[runs.Count] : new int[runs.Count];
            for (int r = 0; r < runs.Count; r++) at[r] = r == 0 ? 0 : runs[r - 1];
            while (sorted.Count < pending.Count)
            {
                int best = -1;
                for (int r = 0; r < runs.Count; r++)
                {
                    // On equal times the earlier run wins, so the merge is stable.
                    if (at[r] < runs[r] && (best < 0 || pending[at[r]].At < pending[at[best]].At)) best = r;
                }
                sorted.Add(pending[at[best]++]);
            }
            return sorted;
        }

        private void WriteBatch(StringBuilder text)
        {
            if (raw == null)
            {
                target.Write(text);
                return;
            }
            int most = target.Encoding.GetMaxByteCount(text.Length);
            if (bytes.Length < most) bytes = new byte[Math.Max(most, 64 * 1024)];
            // An encoder, not the encoding: a chunk can end between the two halves of a surrogate pair.
            int length = 0;
            foreach (ReadOnlyMemory<char> chunk in text.GetChunks()) length += rawEncoder.GetBytes(chunk.Span, bytes.AsSpan(length), flush: false);
            length += rawEncoder.GetBytes(ReadOnlySpan<char>.Empty, bytes.AsSpan(length), flush: true);
            // Whatever was written to the console straight (an error's report) goes out first.
            target.Flush();
            raw.Write(bytes, 0, length);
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
                Flush(all: true);
            }
        }
    }
}
