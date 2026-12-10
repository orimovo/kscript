namespace KScript.Runtime
{
    /// <summary>
    /// Where a store lives, as the app's config chooses it: <c>$config.cache.store</c>, <c>$config.queue.default</c> and
    /// <c>$config.auth.sessions</c>. These lay over kscript.json's own settings, so a run environment (or kscript.&lt;env&gt;.json,
    /// or config.kscript reading an environment variable) can move the cache, the queue or the sessions to another
    /// store, such as a Redis server its provider starts, without editing kscript.json.
    /// </summary>
    public static class StoreChoice
    {
        /// <summary>
        /// The text the config holds at <paramref name="path"/>, checked against <paramref name="allowed"/> when it is
        /// given, or null when the config doesn't set it (or there is no config to read).
        /// </summary>
        public static string Get(KScriptHost host, string folder, string path, IReadOnlyCollection<string> allowed = null)
        {
            if (host == null) return null;
            if (!ConfigLoader.TryGet(ConfigValue.For(host, folder).Values, path, out object value) || value == null) return null;
            string text = Values.ToStr(value).Trim().ToLowerInvariant();
            if (text.Length == 0) return null;
            if (allowed != null && !allowed.Contains(text))
                throw new KScriptException($"$config.{path} is '{text}', which isn't one of {string.Join(", ", allowed)}. Fix it where the config sets it (kscript.json, kscript.<env>.json, config.kscript or the run environment).", ErrorTypes.Config);
            return text;
        }
    }
}
