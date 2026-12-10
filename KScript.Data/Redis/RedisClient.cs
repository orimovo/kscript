using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

using KScript.Runtime;

namespace KScript.Data
{
    /// <summary>A Redis (or Valkey) server's answer that is an error, such as WRONGTYPE or NOSCRIPT.</summary>
    public sealed class RedisError : KScriptException
    {
        public RedisError(string reply) : base("Redis refused a step: " + reply, ErrorTypes.Connection) => Reply = reply;

        /// <summary>The server's own words, such as "WRONGPASS invalid username-password pair".</summary>
        public string Reply { get; }

        /// <summary>The error's first word: ERR, WRONGTYPE, NOSCRIPT and so on.</summary>
        public string Code => Reply.Split(' ', 2)[0];

        /// <summary>True when the server's words hold this text: a script's own error, such as NOTNUMBER, comes after ERR on some servers.</summary>
        public bool Says(string text) => Reply.Contains(text, StringComparison.Ordinal);
    }

    /// <summary>A Lua script run on the server, sent once and then called by its SHA1 (EVALSHA).</summary>
    public sealed class RedisScript
    {
        public RedisScript(string text)
        {
            Text = text;
            Sha = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        public string Text { get; }

        public string Sha { get; }
    }

    /// <summary>
    /// A client for a Redis or Valkey server, which speak the same protocol (RESP). It keeps a few connections open and
    /// lends one to each command, so requests and workers running side by side don't wait for one another. Replies
    /// come back as text (or null), whole numbers as long, and lists as object[].
    /// </summary>
    public sealed class RedisClient
    {
        private static readonly ConcurrentDictionary<string, RedisClient> Clients = new ConcurrentDictionary<string, RedisClient>(StringComparer.Ordinal);

        /// <summary>Most idle connections kept open for later commands; more can be open while busy.</summary>
        internal const int IdleConnections = 16;

        private readonly ConcurrentBag<RedisConnection> idle = new ConcurrentBag<RedisConnection>();

        private int idleCount;

        private RedisClient(RedisSettings settings) => Settings = settings;

        public RedisSettings Settings { get; }

        /// <summary>The client for these settings: one per server, database and user for the whole process.</summary>
        public static RedisClient For(RedisSettings settings) => Clients.GetOrAdd(settings.Identity, _ => new RedisClient(settings));

        /// <summary>Where the server is, for messages: host:port (never the password).</summary>
        public string Where => Settings.Where;

        /// <summary>Runs one command and returns its reply.</summary>
        public object Call(params string[] command) => With(c => c.Call(command));

        /// <summary>Runs a Lua script with its keys and arguments, sending its text only when the server doesn't have it yet.</summary>
        public object Run(RedisScript script, string[] keys, params string[] args) => With(c => c.Run(script, keys, args));

        /// <summary>Sends several commands at once and returns their replies in order: one round trip instead of many.</summary>
        public object[] Pipeline(IReadOnlyList<string[]> commands) => With(c => c.Pipeline(commands));

        /// <summary>
        /// Lends a connection for work that needs the same one throughout, such as WATCH, then MULTI and EXEC. A
        /// connection that fails is closed rather than lent again.
        /// </summary>
        public T With<T>(Func<RedisConnection, T> work)
        {
            RedisConnection connection = Take();
            bool healthy = false;
            try
            {
                T result = work(connection);
                healthy = true;
                return result;
            }
            catch (RedisError)
            {
                // The server answered: the connection is fine.
                healthy = !connection.InTransaction;
                throw;
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or AuthenticationException)
            {
                throw new KScriptException($"Redis at {Where} stopped answering: {ex.Message}", ErrorTypes.Connection, ex);
            }
            finally
            {
                if (healthy) Give(connection);
                else connection.Dispose();
            }
        }

        private RedisConnection Take()
        {
            if (idle.TryTake(out RedisConnection connection))
            {
                Interlocked.Decrement(ref idleCount);
                return connection;
            }
            return RedisConnection.Open(Settings);
        }

        private void Give(RedisConnection connection)
        {
            if (Interlocked.Increment(ref idleCount) <= IdleConnections)
            {
                idle.Add(connection);
                return;
            }
            Interlocked.Decrement(ref idleCount);
            connection.Dispose();
        }

        /// <summary>Closes every connection of every client (tests).</summary>
        internal static void CloseAll()
        {
            foreach (RedisClient client in Clients.Values)
            {
                while (client.idle.TryTake(out RedisConnection c)) c.Dispose();
                client.idleCount = 0;
            }
            Clients.Clear();
        }

        /// <summary>A reply as text: bulk strings and simple strings as they are, numbers in invariant digits.</summary>
        public static string Text(object reply) => reply switch
        {
            null => null,
            string s => s,
            long n => n.ToString(CultureInfo.InvariantCulture),
            _ => throw new KScriptException("Redis answered with a list where text was expected.", ErrorTypes.Connection),
        };

        public static long Number(object reply) => reply switch
        {
            long n => n,
            string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) => n,
            null => 0,
            _ => throw new KScriptException("Redis answered with something that isn't a number.", ErrorTypes.Connection),
        };

        public static object[] List(object reply) => reply as object[] ?? Array.Empty<object>();

        /// <summary>A time as milliseconds since 1970, as Redis keeps scores and PXAT.</summary>
        public static string Ms(DateTime time) =>
            new DateTimeOffset(time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime()).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        public static DateTime Time(long ms) => DateTime.UnixEpoch.AddMilliseconds(ms);

        /// <summary>A key's text with glob characters escaped, for SCAN MATCH.</summary>
        public static string Glob(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c is '*' or '?' or '[' or ']' or '\\') sb.Append('\\');
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Every key matching a SCAN pattern, read a batch at a time so a large database isn't blocked.</summary>
        public List<string> Keys(string pattern)
        {
            var keys = new List<string>();
            string cursor = "0";
            do
            {
                object[] reply = List(Call("SCAN", cursor, "MATCH", pattern, "COUNT", "500"));
                cursor = Text(reply[0]);
                foreach (object key in List(reply[1])) keys.Add(Text(key));
            }
            while (cursor != "0");
            return keys.Distinct(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>One open connection to the server: commands are written as RESP arrays and replies read back in order.</summary>
    public sealed class RedisConnection : IDisposable
    {
        private readonly TcpClient tcp;
        private readonly Stream stream;
        private readonly byte[] buffer = new byte[16 * 1024];
        private int start, end;
        private readonly MemoryStream output = new MemoryStream();

        private RedisConnection(TcpClient tcp, Stream stream)
        {
            this.tcp = tcp;
            this.stream = stream;
        }

        /// <summary>True between MULTI and EXEC (or DISCARD).</summary>
        internal bool InTransaction { get; private set; }

        internal static TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

        internal static TimeSpan ReplyTimeout = TimeSpan.FromSeconds(15);

        public static RedisConnection Open(RedisSettings settings)
        {
            var tcp = new TcpClient { NoDelay = true, ReceiveTimeout = (int)ReplyTimeout.TotalMilliseconds, SendTimeout = (int)ReplyTimeout.TotalMilliseconds };
            try
            {
                using (var cancel = new CancellationTokenSource(ConnectTimeout))
                    tcp.ConnectAsync(settings.Host, settings.Port, cancel.Token).AsTask().GetAwaiter().GetResult();
                Stream stream = tcp.GetStream();
                if (settings.Tls)
                {
                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    ssl.AuthenticateAsClient(settings.Host);
                    stream = ssl;
                }
                var connection = new RedisConnection(tcp, stream);
                if (settings.Password != null)
                {
                    if (settings.Username != null) connection.Call("AUTH", settings.Username, settings.Password);
                    else connection.Call("AUTH", settings.Password);
                }
                if (settings.Database != 0) connection.Call("SELECT", settings.Database.ToString(CultureInfo.InvariantCulture));
                return connection;
            }
            catch (RedisError ex)
            {
                tcp.Dispose();
                string hint = ex.Code is "WRONGPASS" or "NOAUTH" ? " Check the password (and user) in the redis connection's settings." : string.Empty;
                throw new KScriptException($"Redis at {settings.Where} refused the connection: {ex.Reply}.{hint}", ErrorTypes.Connection, ex);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or AuthenticationException)
            {
                tcp.Dispose();
                throw new KScriptException($"Can't reach Redis at {settings.Where}: {ex.Message} Start a Redis or Valkey server there, or point the redis connection in your config at one.", ErrorTypes.Connection, ex);
            }
        }

        public object Call(params string[] command)
        {
            Write(command);
            Flush();
            return Reply(command[0]);
        }

        public object Run(RedisScript script, string[] keys, string[] args)
        {
            try
            {
                return Call(Eval("EVALSHA", script.Sha, keys, args));
            }
            catch (RedisError ex) when (ex.Code == "NOSCRIPT")
            {
                return Call(Eval("EVAL", script.Text, keys, args));
            }
        }

        private static string[] Eval(string verb, string body, string[] keys, string[] args)
        {
            var command = new string[3 + keys.Length + args.Length];
            command[0] = verb;
            command[1] = body;
            command[2] = keys.Length.ToString(CultureInfo.InvariantCulture);
            keys.CopyTo(command, 3);
            args.CopyTo(command, 3 + keys.Length);
            return command;
        }

        public object[] Pipeline(IReadOnlyList<string[]> commands)
        {
            foreach (string[] command in commands) Write(command);
            Flush();
            var replies = new object[commands.Count];
            RedisError first = null;
            for (int i = 0; i < commands.Count; i++)
            {
                try
                {
                    replies[i] = Reply(commands[i][0]);
                }
                catch (RedisError ex)
                {
                    // Every reply is read so the connection stays in step; the first error is thrown after.
                    first ??= ex;
                }
            }
            if (first != null) throw first;
            return replies;
        }

        private object Reply(string verb)
        {
            object reply = Read();
            if (verb.Equals("MULTI", StringComparison.OrdinalIgnoreCase)) InTransaction = true;
            else if (verb.Equals("EXEC", StringComparison.OrdinalIgnoreCase) || verb.Equals("DISCARD", StringComparison.OrdinalIgnoreCase)) InTransaction = false;
            return reply;
        }

        private void Write(string[] command)
        {
            WriteHeader('*', command.Length);
            foreach (string part in command)
            {
                string text = part ?? string.Empty;
                int length = Encoding.UTF8.GetByteCount(text);
                WriteHeader('$', length);
                int at = (int)output.Length;
                output.SetLength(at + length);
                Encoding.UTF8.GetBytes(text, 0, text.Length, output.GetBuffer(), at);
                output.Position = at + length;
                output.WriteByte((byte)'\r');
                output.WriteByte((byte)'\n');
            }
        }

        private void WriteHeader(char kind, int count)
        {
            output.WriteByte((byte)kind);
            Span<byte> digits = stackalloc byte[12];
            count.TryFormat(digits, out int written, provider: CultureInfo.InvariantCulture);
            output.Write(digits[..written]);
            output.WriteByte((byte)'\r');
            output.WriteByte((byte)'\n');
        }

        private void Flush()
        {
            stream.Write(output.GetBuffer(), 0, (int)output.Length);
            stream.Flush();
            output.SetLength(0);
            // A large command (a big value) doesn't keep its memory for the connection's whole life.
            if (output.Capacity > 1 << 20) output.Capacity = 4096;
        }

        private object Read()
        {
            byte kind = NextByte();
            string line = Line();
            switch ((char)kind)
            {
                case '+':
                    return line;
                case '-':
                    throw new RedisError(line);
                case ':':
                    return long.Parse(line, NumberStyles.Integer, CultureInfo.InvariantCulture);
                case '$':
                {
                    int length = int.Parse(line, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (length < 0) return null;
                    byte[] bytes = length <= buffer.Length ? null : new byte[length];
                    string text = ReadText(length, bytes);
                    NextByte();
                    NextByte();
                    return text;
                }
                case '*':
                {
                    int count = int.Parse(line, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    if (count < 0) return null;
                    var items = new object[count];
                    RedisError first = null;
                    for (int i = 0; i < count; i++)
                    {
                        try
                        {
                            items[i] = Read();
                        }
                        catch (RedisError ex)
                        {
                            first ??= ex;
                        }
                    }
                    if (first != null) throw first;
                    return items;
                }
                default:
                    throw new IOException($"Redis sent a reply KScript doesn't understand ('{(char)kind}').");
            }
        }

        private string ReadText(int length, byte[] large)
        {
            if (large == null && Fill(length))
            {
                string text = Encoding.UTF8.GetString(buffer, start, length);
                start += length;
                return text;
            }
            large ??= new byte[length];
            int copied = 0;
            while (copied < length)
            {
                if (start == end) More();
                int n = Math.Min(length - copied, end - start);
                Buffer.BlockCopy(buffer, start, large, copied, n);
                start += n;
                copied += n;
            }
            return Encoding.UTF8.GetString(large, 0, length);
        }

        /// <summary>Makes sure <paramref name="length"/> bytes are in the buffer, moving what's there to its start first.</summary>
        private bool Fill(int length)
        {
            if (end - start >= length) return true;
            if (length > buffer.Length) return false;
            if (start > 0)
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                end -= start;
                start = 0;
            }
            while (end < length)
            {
                int n = stream.Read(buffer, end, buffer.Length - end);
                if (n <= 0) throw new IOException("the connection was closed.");
                end += n;
            }
            return true;
        }

        private void More()
        {
            start = 0;
            end = stream.Read(buffer, 0, buffer.Length);
            if (end <= 0)
            {
                end = 0;
                throw new IOException("the connection was closed.");
            }
        }

        private byte NextByte()
        {
            if (start == end) More();
            return buffer[start++];
        }

        private string Line()
        {
            var sb = new StringBuilder();
            while (true)
            {
                byte b = NextByte();
                if (b == '\r')
                {
                    NextByte();
                    return sb.ToString();
                }
                sb.Append((char)b);
            }
        }

        public void Dispose()
        {
            stream.Dispose();
            tcp.Dispose();
        }
    }
}
