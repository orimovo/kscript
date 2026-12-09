using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

using KScript.Runtime.Dependencies;

namespace KScript.Testing
{
    /// <summary>What a worker needs to run test files the way the run that started it does.</summary>
    public sealed class TestWorkerSetup
    {
        /// <summary>Paths are shown relative to this folder.</summary>
        public string BaseDirectory { get; init; }

        public string Filter { get; init; }

        public double? Timeout { get; init; }

        /// <summary>The project whose test graph picks the tests, or null to run every test and record nothing.</summary>
        public string ProjectRoot { get; init; }

        public TestSelectionMode Mode { get; init; }

        /// <summary>For <see cref="TestSelectionMode.Changed"/>: the git base, or empty for the changes not committed yet.</summary>
        public string ChangedBase { get; init; }

        internal JsonObject ToJson() => new JsonObject
        {
            ["base_directory"] = BaseDirectory,
            ["filter"] = Filter,
            ["timeout"] = Timeout,
            ["project_root"] = ProjectRoot,
            ["mode"] = Mode.ToString(),
            ["changed_base"] = ChangedBase,
        };

        internal static TestWorkerSetup FromJson(JsonObject o) => new TestWorkerSetup
        {
            BaseDirectory = (string)o["base_directory"],
            Filter = (string)o["filter"],
            Timeout = (double?)o["timeout"],
            ProjectRoot = (string)o["project_root"],
            Mode = Enum.TryParse((string)o["mode"], out TestSelectionMode mode) ? mode : TestSelectionMode.All,
            ChangedBase = (string)o["changed_base"],
        };

        /// <summary>The settings a worker runs its files with: the run's, with the project's test graph read again.</summary>
        internal TestRunSettings Settings(CancellationToken cancellation)
        {
            var settings = new TestRunSettings { BaseDirectory = BaseDirectory, Filter = Filter, Timeout = Timeout, Cancellation = cancellation };
            if (ProjectRoot != null)
            {
                settings.Selection = Mode == TestSelectionMode.Changed
                    ? TestSelection.ForChanges(ProjectRoot, GitChanges.Since(ProjectRoot, string.IsNullOrEmpty(ChangedBase) ? null : ChangedBase))
                    : TestSelection.For(ProjectRoot, Mode);
            }
            return settings;
        }
    }

    /// <summary>
    /// <c>kscript test --parallel</c>: runs test files in worker processes, each a <c>kscript test --worker</c> that
    /// takes one file at a time and sends back its results, so a slow file never holds up the others. Results come
    /// back in the order the files were found, so the output reads the same as a run in one process. Each worker has
    /// its number in <c>KSCRIPT_TEST_WORKER</c>; each test file already gets its own app folders and in-memory
    /// database, and with <c>test.database: config</c> each worker gets a database of its own.
    /// </summary>
    public static class TestWorkers
    {
        /// <summary>Starts lines between the run and its workers, so anything else a worker prints is told apart.</summary>
        internal const string Marker = "\u0001kscript-test ";

        /// <summary>The flag that makes <c>kscript test</c> a worker.</summary>
        public const string WorkerFlag = "--worker";

        /// <summary>
        /// The program and first arguments that start this kscript again: the running binary, or <c>dotnet KScript.dll</c>
        /// when kscript runs through dotnet. Tests point it at the kscript they built.
        /// </summary>
        internal static Func<(string Program, string[] Arguments)> Command = SelfCommand;

        private static (string, string[]) SelfCommand()
        {
            string self = Environment.ProcessPath ?? throw new InvalidOperationException("kscript can't tell where its own program is, so it can't start test workers.");
            if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                && Environment.GetCommandLineArgs() is { Length: > 0 } args && args[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                // Run through dotnet: the first argument is kscript's dll (Assembly.Location is empty in a single-file build).
                return (self, new[] { args[0] });
            return (self, Array.Empty<string>());
        }

        /// <summary>The number of workers to use when none is given: one per CPU core.</summary>
        public static int DefaultCount => Math.Max(1, Environment.ProcessorCount);

        #region The run

        /// <summary>
        /// Runs <paramref name="files"/> across up to <paramref name="workers"/> workers and gives each file's result
        /// to <paramref name="onResult"/>, in the order of <paramref name="files"/>. Files the run leaves out aren't sent
        /// to a worker, and with one file (or one worker) to run there's no worker at all. Gives the number of workers
        /// that ran. Throws <see cref="OperationCanceledException"/> when the run is stopped.
        /// </summary>
        public static int Run(IReadOnlyList<string> files, TestRunSettings settings, TestWorkerSetup setup, int workers, Action<TestFileResult> onResult)
        {
            var results = new TestFileResult[files.Count];
            var queue = new Queue<int>();
            for (int i = 0; i < files.Count; i++)
            {
                results[i] = TestRunner.NotRun(files[i], settings);
                if (results[i] == null) queue.Enqueue(i);
            }
            int count = Math.Min(workers, queue.Count);
            if (count <= 1)
            {
                // Nothing to share out: one process runs it all, with no worker to start.
                for (int i = 0; i < files.Count; i++) onResult(results[i] ?? TestRunner.RunFile(files[i], settings));
                return 1;
            }

            var done = new System.Collections.Concurrent.BlockingCollection<(int Index, TestFileResult Result)>();
            var gate = new object();
            var running = new List<Worker>();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(settings.Cancellation);
            string setupLine = Marker + setup.ToJson().ToJsonString();

            void Work(int number)
            {
                Worker worker = null;
                while (true)
                {
                    int index;
                    lock (gate)
                    {
                        if (queue.Count == 0 || stop.IsCancellationRequested) break;
                        index = queue.Dequeue();
                    }
                    TestFileResult result;
                    try
                    {
                        if (worker == null)
                        {
                            worker = Worker.Start(number, settings.BaseDirectory, setupLine);
                            lock (gate) running.Add(worker);
                        }
                        result = worker.Run(files[index], settings.BaseDirectory);
                    }
                    catch (WorkerFailed failed)
                    {
                        // The worker stopped (a crash, or it was killed): the file reports it, and a new worker takes the rest.
                        result = Broken(files[index], settings.BaseDirectory, failed.Message);
                        worker?.Dispose();
                        worker = null;
                    }
                    done.Add((index, result));
                }
                worker?.Dispose();
            }

            int waiting = queue.Count, next = 0;
            var threads = Enumerable.Range(1, count).Select(n => new Thread(() => Work(n)) { IsBackground = true, Name = "kscript test worker " + n }).ToList();
            foreach (Thread t in threads) t.Start();
            try
            {
                while (true)
                {
                    // Files are shown in the order they were found, each as soon as the ones before it are done.
                    while (next < files.Count && results[next] != null) onResult(results[next++]);
                    if (waiting == 0) break;
                    (int index, TestFileResult result) = done.Take(settings.Cancellation);
                    results[index] = result;
                    waiting--;
                }
            }
            catch (OperationCanceledException)
            {
                stop.Cancel();
                lock (gate)
                {
                    foreach (Worker w in running) w.Kill();
                }
                throw;
            }
            finally
            {
                foreach (Thread t in threads) t.Join();
            }
            return count;
        }

        private static TestFileResult Broken(string file, string baseDirectory, string why)
        {
            string full = Path.GetFullPath(file);
            string rel = Path.GetRelativePath(baseDirectory ?? KScript.Runtime.WorkingFolder.Current, full);
            return new TestFileResult
            {
                Path = full,
                DisplayPath = (rel.StartsWith("..", StringComparison.Ordinal) ? full : rel).Replace('\\', '/'),
                Error = why,
            };
        }

        private sealed class WorkerFailed : Exception
        {
            public WorkerFailed(string message) : base(message)
            {
            }
        }

        /// <summary>One worker process, and the pipes to it.</summary>
        private sealed class Worker : IDisposable
        {
            private readonly Process process;
            private readonly StringBuilder errors = new StringBuilder();
            private readonly int number;

            private Worker(Process process, int number)
            {
                this.process = process;
                this.number = number;
            }

            public static Worker Start(int number, string folder, string setupLine)
            {
                (string program, string[] first) = Command();
                var start = new ProcessStartInfo(program)
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = folder ?? KScript.Runtime.WorkingFolder.Current,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                foreach (string a in first) start.ArgumentList.Add(a);
                start.ArgumentList.Add("test");
                start.ArgumentList.Add(WorkerFlag);
                start.Environment[KScript.Runtime.EnvironmentVariables.TestWorker] = number.ToString(CultureInfo.InvariantCulture);
                Process process;
                try
                {
                    process = Process.Start(start) ?? throw new WorkerFailed($"Test worker {number} didn't start.");
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    throw new WorkerFailed($"Test worker {number} didn't start: {ex.Message}");
                }
                var worker = new Worker(process, number);
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    lock (worker.errors)
                    {
                        if (worker.errors.Length < 8000) worker.errors.AppendLine(e.Data);
                    }
                };
                process.BeginErrorReadLine();
                worker.Send(setupLine);
                return worker;
            }

            /// <summary>Runs one file in the worker and gives its result.</summary>
            public TestFileResult Run(string file, string baseDirectory)
            {
                Send(Marker + new JsonObject { ["file"] = Path.GetFullPath(file) }.ToJsonString());
                while (true)
                {
                    string line;
                    try
                    {
                        line = process.StandardOutput.ReadLine();
                    }
                    catch (IOException)
                    {
                        line = null;
                    }
                    if (line == null) throw new WorkerFailed(Stopped());
                    if (!line.StartsWith(Marker, StringComparison.Ordinal)) continue;
                    if (JsonNode.Parse(line.Substring(Marker.Length)) is JsonObject o) return ResultFromJson(o);
                }
            }

            private void Send(string line)
            {
                try
                {
                    process.StandardInput.WriteLine(line);
                    process.StandardInput.Flush();
                }
                catch (IOException)
                {
                    throw new WorkerFailed(Stopped());
                }
            }

            /// <summary>Why the worker stopped, with what it printed to stderr.</summary>
            private string Stopped()
            {
                process.WaitForExit(2000);
                string code = process.HasExited ? $" (exit code {process.ExitCode})" : string.Empty;
                process.WaitForExit(500);
                string said;
                lock (errors) said = errors.ToString().Trim();
                return $"Test worker {number} stopped while running this file{code}." + (said.Length > 0 ? "\n" + said : string.Empty);
            }

            public void Kill()
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // It had already gone.
                }
            }

            public void Dispose()
            {
                try
                {
                    // No more files: the worker ends when its input does.
                    process.StandardInput.Close();
                    if (!process.WaitForExit(5000)) Kill();
                }
                catch (IOException)
                {
                    Kill();
                }
                process.Dispose();
            }
        }

        #endregion

        #region The worker

        /// <summary>
        /// <c>kscript test --worker</c>: reads the run's settings, then one test file at a time, from
        /// <paramref name="input"/>, runs each and writes its results to <paramref name="output"/>, until the input ends.
        /// </summary>
        public static int Serve(TextReader input, TextWriter output, CancellationToken cancellation)
        {
            TestRunSettings settings = null;
            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (!line.StartsWith(Marker, StringComparison.Ordinal) || JsonNode.Parse(line.Substring(Marker.Length)) is not JsonObject o) continue;
                if (settings == null)
                {
                    settings = TestWorkerSetup.FromJson(o).Settings(cancellation);
                    continue;
                }
                TestFileResult result;
                try
                {
                    result = TestRunner.RunFile((string)o["file"], settings);
                }
                catch (OperationCanceledException)
                {
                    return 130;
                }
                output.WriteLine(Marker + ResultToJson(result).ToJsonString());
                output.Flush();
            }
            return 0;
        }

        #endregion

        #region Results as JSON

        internal static JsonObject ResultToJson(TestFileResult r)
        {
            var tests = new JsonArray();
            foreach (TestResult t in r.Tests)
            {
                tests.Add((JsonNode)new JsonObject
                {
                    ["file"] = t.File,
                    ["name"] = t.Name,
                    ["groups"] = new JsonArray(t.Groups.Select(g => (JsonNode)g).ToArray()),
                    ["outcome"] = t.Outcome.ToString(),
                    ["message"] = t.Message,
                    ["error_type"] = t.ErrorType,
                    ["location"] = t.Location,
                    ["output"] = t.Output,
                    ["ticks"] = t.Duration.Ticks,
                    ["line"] = t.Line,
                    ["reached"] = Reached(t.Reached),
                });
            }
            return new JsonObject
            {
                ["path"] = r.Path,
                ["display"] = r.DisplayPath,
                ["error"] = r.Error,
                ["output"] = r.Output,
                ["ticks"] = r.Duration.Ticks,
                ["reached"] = Reached(r.Reached),
                ["collected"] = r.Collected == null ? null : new JsonArray(r.Collected.Select(c => (JsonNode)new JsonArray(c.Name, c.Hash)).ToArray()),
                ["unchanged"] = r.Unchanged,
                ["not_run"] = r.NotRun,
                ["tests"] = tests,
            };
        }

        internal static TestFileResult ResultFromJson(JsonObject o)
        {
            var r = new TestFileResult
            {
                Path = (string)o["path"],
                DisplayPath = (string)o["display"],
                Error = (string)o["error"],
                Output = (string)o["output"],
                Duration = TimeSpan.FromTicks((long?)o["ticks"] ?? 0),
                Reached = Reached(o["reached"] as JsonObject),
                Collected = (o["collected"] as JsonArray)?.Select(c => ((string)c[0], (string)c[1])).ToList(),
                Unchanged = (int?)o["unchanged"] ?? 0,
                NotRun = (bool?)o["not_run"] ?? false,
            };
            foreach (JsonObject t in (o["tests"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                r.Tests.Add(new TestResult
                {
                    File = (string)t["file"],
                    Name = (string)t["name"],
                    Groups = (t["groups"] as JsonArray)?.Select(g => (string)g).ToList() ?? new List<string>(),
                    Outcome = Enum.TryParse((string)t["outcome"], out TestOutcome outcome) ? outcome : TestOutcome.Failed,
                    Message = (string)t["message"],
                    ErrorType = (string)t["error_type"],
                    Location = (string)t["location"],
                    Output = (string)t["output"],
                    Duration = TimeSpan.FromTicks((long?)t["ticks"] ?? 0),
                    Line = (int?)t["line"] ?? 0,
                    Reached = Reached(t["reached"] as JsonObject),
                });
            }
            return r;
        }

        private static JsonObject Reached(DependencySet set)
        {
            if (set == null) return null;
            var o = new JsonObject();
            foreach ((string path, IReadOnlyCollection<string> keys) in set.Files) o[path] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray());
            return o;
        }

        private static DependencySet Reached(JsonObject o)
        {
            if (o == null) return null;
            var set = new DependencySet();
            foreach ((string path, JsonNode keys) in o)
            {
                foreach (JsonNode key in keys as JsonArray ?? new JsonArray()) set.Add(path, (string)key);
            }
            return set;
        }

        #endregion
    }
}
