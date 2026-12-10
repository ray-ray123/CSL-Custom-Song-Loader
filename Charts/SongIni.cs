using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace StageTourCustomSongs.Charts
{
    /// <summary>Clone Hero / YARG style song.ini ([song] section, key = value).</summary>
    public sealed class SongIni
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public static SongIni Load(string path)
        {
            var ini = new SongIni();
            if (!File.Exists(path)) return ini;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq).Trim();
                var val = line.Substring(eq + 1).Trim();
                ini._values[key] = val;
            }
            return ini;
        }

        public bool Has(string key) => _values.ContainsKey(key);

        public string Str(string key, string def = "")
        {
            if (!_values.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v)) return def;
            return StripTags(v);
        }

        public long Long(string key, long def)
        {
            if (_values.TryGetValue(key, out var v) &&
                long.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r)) return r;
            if (_values.TryGetValue(key, out v) &&
                double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return (long)d;
            return def;
        }

        public int Int(string key, int def) => (int)Long(key, def);

        public bool Bool(string key, bool def = false)
        {
            if (!_values.TryGetValue(key, out var v)) return def;
            v = v.Trim().ToLowerInvariant();
            return v == "true" || v == "1" || v == "yes";
        }

        /// <summary>Removes Clone Hero rich-text tags like &lt;color=#fff&gt; from display strings.</summary>
        public static string StripTags(string s) => Regex.Replace(s, "<[^>]*>", "").Trim();
    }
}
