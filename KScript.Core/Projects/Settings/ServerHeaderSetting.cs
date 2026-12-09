using System;
using System.Collections.Generic;

namespace KScript.Projects
{
    /// <summary>What one environment's Server header says: nothing, kscript, or kscript/0.65.3.</summary>
    public enum ServerHeaderMode
    {
        Off,
        Name,
        Version,
    }

    /// <summary>
    /// http.server_header: whether responses say that KScript answered them. Off by default, since naming the server
    /// (and above all its version) tells someone probing the site which known bugs to try. false, true or "version"
    /// sets every environment; an object names environments ({ "local": "version", "staging": true }) and every other
    /// environment sends nothing.
    /// </summary>
    public sealed class ServerHeaderSetting
    {
        /// <summary>The mode for every environment, when no environment is named.</summary>
        public ServerHeaderMode Everywhere { get; set; } = ServerHeaderMode.Off;

        /// <summary>The named environments' modes. When any is named, the others send nothing.</summary>
        public Dictionary<string, ServerHeaderMode> Environments { get; } = new Dictionary<string, ServerHeaderMode>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The mode for <paramref name="environment"/> (null when none was picked).</summary>
        public ServerHeaderMode For(string environment)
        {
            if (Environments.Count == 0) return Everywhere;
            return environment != null && Environments.TryGetValue(environment, out ServerHeaderMode mode) ? mode : ServerHeaderMode.Off;
        }

        /// <summary>The Server header to send in <paramref name="environment"/>, or null to send none.</summary>
        public string ValueFor(string environment) => For(environment) switch
        {
            ServerHeaderMode.Name => KScript.Runtime.HttpIdentity.Product,
            ServerHeaderMode.Version => KScript.Runtime.HttpIdentity.ProductWithVersion,
            _ => null,
        };

        /// <summary>A JSON value as a mode: false, true or "version"; null for anything else.</summary>
        public static ServerHeaderMode? Parse(System.Text.Json.JsonElement value) => value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.False => ServerHeaderMode.Off,
            System.Text.Json.JsonValueKind.True => ServerHeaderMode.Name,
            System.Text.Json.JsonValueKind.String when value.GetString() == "version" => ServerHeaderMode.Version,
            _ => null,
        };
    }
}
