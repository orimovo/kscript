using System.Text;

using KScript.Pages;

namespace KScript.Tests;

/// <summary>
/// The production server's request log (<see cref="BatchedLog"/>): each thread queues its own lines, and a batch writes
/// them in the order they were logged, to the console's stream in one write.
/// </summary>
public sealed class BatchedLogTests
{
    [Fact]
    public void LinesFromManyThreadsComeOutInTheOrderTheyWereLogged()
    {
        var target = new StringWriter { NewLine = "\n" };
        using (var log = new BatchedLog(target))
        {
            // Each thread logs a number once the one before has: one after another in time, from different threads.
            var turn = 0;
            var threads = Enumerable.Range(0, 4).Select(t => new Thread(() =>
            {
                for (int n = t; n < 400; n += 4)
                {
                    while (Volatile.Read(ref turn) != n) Thread.Yield();
                    log.WriteLine(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    Volatile.Write(ref turn, n + 1);
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
        }
        string[] lines = target.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Enumerable.Range(0, 400).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)), lines);
    }

    [Fact]
    public void ABatchGoesToTheRawStreamInOneWrite()
    {
        var target = new Utf8Writer { NewLine = "\n" };
        var raw = new CountingStream();
        using (var log = new BatchedLog(target, raw))
        {
            // Long enough that the batch's StringBuilder holds it in several chunks, with a surrogate pair at each length.
            for (int i = 0; i < 200; i++) log.WriteLine(new string('a', i % 7) + "\U0001F600 line " + i);
        }
        Assert.Equal(string.Empty, target.ToString());
        // The writer thread may take the lines in two batches if it wakes while they are logged; through the console's
        // writer, 256 characters at a time, they were more than a dozen writes.
        Assert.InRange(raw.Writes, 1, 3);
        string written = Encoding.UTF8.GetString(raw.ToArray());
        Assert.Equal(string.Concat(Enumerable.Range(0, 200).Select(i => new string('a', i % 7) + "\U0001F600 line " + i + "\n")), written);
    }

    private sealed class Utf8Writer : StringWriter
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }

    private sealed class CountingStream : MemoryStream
    {
        public int Writes;

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes++;
            base.Write(buffer, offset, count);
        }
    }
}
