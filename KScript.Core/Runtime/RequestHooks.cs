using System.Runtime.CompilerServices;

namespace KScript.Runtime
{
    /// <summary>
    /// Work that runs when a web request has been answered, keyed by the request's <c>$request</c> map. A package
    /// that keeps state for a request (KScript.Auth's session) adds a step; the server that answered the request
    /// (a route or a page) runs the steps and adds the Set-Cookie headers they return to the response.
    /// </summary>
    public static class RequestHooks
    {
        private static readonly ConditionalWeakTable<ScriptMap, List<Func<IEnumerable<string>>>> Steps =
            new ConditionalWeakTable<ScriptMap, List<Func<IEnumerable<string>>>>();
        private static readonly ConditionalWeakTable<ScriptMap, ResponseHeaders> Headers = new();

        private sealed class ResponseHeaders
        {
            public bool Committed;
            public List<Action> Checks { get; } = new();
        }

        /// <summary>Checks that a request can start sending its headers before it has finished running.</summary>
        public static void BeforeCommitHeaders(ScriptMap request, Action check)
        {
            var headers = Headers.GetValue(request, _ => new ResponseHeaders());
            lock (headers) headers.Checks.Add(check);
        }

        /// <summary>Freezes cookie-producing operations before the first frame of a streamed response.</summary>
        public static void CommitHeaders(ScriptMap request)
        {
            var headers = Headers.GetValue(request, _ => new ResponseHeaders());
            lock (headers)
            {
                if (headers.Committed) return;
                foreach (Action check in headers.Checks) check();
                headers.Committed = true;
            }
        }

        /// <summary>Rejects operations that would change cookies after response headers have already been sent.</summary>
        public static void RequireWritableCookies(ScriptMap request)
        {
            if (request == null || !Headers.TryGetValue(request, out var headers)) return;
            lock (headers)
            {
                if (headers.Committed)
                    throw new KScriptException("This action already started streaming and cannot change a response cookie.", ErrorTypes.Context);
            }
        }

        /// <summary>
        /// Runs <paramref name="step"/> once the request is answered. It returns Set-Cookie header values (or none).
        /// </summary>
        public static void OnFinish(ScriptMap request, Func<IEnumerable<string>> step)
        {
            List<Func<IEnumerable<string>>> steps = Steps.GetOrCreateValue(request);
            lock (steps) steps.Add(step);
        }

        /// <summary>Runs the request's steps, once, and returns the cookies they set.</summary>
        public static List<string> Finish(ScriptMap request)
            => FinishIfAny(request) ?? new List<string>();

        internal static List<string> FinishIfAny(ScriptMap request)
        {
            if (request == null) return null;
            // The request is answered, so nothing checks its headers again.
            Headers.Remove(request);
            if (!Steps.TryGetValue(request, out List<Func<IEnumerable<string>>> steps)) return null;
            var cookies = new List<string>();
            Steps.Remove(request);
            foreach (Func<IEnumerable<string>> step in steps) cookies.AddRange(step() ?? Enumerable.Empty<string>());
            return cookies;
        }
    }
}
