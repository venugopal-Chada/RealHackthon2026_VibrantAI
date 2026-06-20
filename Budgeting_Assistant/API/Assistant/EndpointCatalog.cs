using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RealPage.API.OneSite.Budgeting.Assistant
{
    /// <summary>One budgeting API endpoint extracted from the controllers.</summary>
    public class EndpointInfo
    {
        public string Area { get; set; }
        public string Controller { get; set; }
        public string Method { get; set; }
        public string Verb { get; set; }
        public string Path { get; set; }
        public string RouteTemplate { get; set; }
        public string Summary { get; set; }
        public string Params { get; set; }
        public bool Action { get; set; }
    }

    /// <summary>
    /// In-memory catalog of all budgeting endpoints, loaded once from the embedded
    /// "endpoints.json" manifest (generated from the controllers). Provides keyword
    /// search (for the assistant's discovery step) and exact lookup/validation
    /// (so a call can only target a real, known endpoint).
    /// </summary>
    public static class EndpointCatalog
    {
        private const string ResourceSuffix = "Assistant.endpoints.json";

        private static readonly Lazy<List<EndpointInfo>> _all = new Lazy<List<EndpointInfo>>(Load);
        private static readonly Lazy<Dictionary<string, EndpointInfo>> _byKey =
            new Lazy<Dictionary<string, EndpointInfo>>(() =>
            {
                var map = new Dictionary<string, EndpointInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in _all.Value)
                {
                    var k = Key(e.Verb, e.Path);
                    if (!map.ContainsKey(k)) map[k] = e;
                }
                return map;
            });

        public static IReadOnlyList<EndpointInfo> All => _all.Value;

        public static IReadOnlyList<string> Areas =>
            _all.Value.Select(e => e.Area).Distinct().OrderBy(a => a).ToList();

        private static List<EndpointInfo> Load()
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames()
                          .FirstOrDefault(n => n.EndsWith(ResourceSuffix, StringComparison.OrdinalIgnoreCase));
            if (name == null) return new List<EndpointInfo>();
            using (var stream = asm.GetManifestResourceStream(name))
            using (var reader = new StreamReader(stream))
            {
                var json = reader.ReadToEnd();
                return JsonConvert.DeserializeObject<List<EndpointInfo>>(json) ?? new List<EndpointInfo>();
            }
        }

        // Normalize route-template type constraints: {id:int} -> {id}
        private static string NormalizePath(string p) =>
            Regex.Replace(p ?? "", @"\{([^}:]+)(?::[^}]+)?\}", "{$1}");

        private static string Key(string verb, string path) =>
            (verb ?? "GET").ToUpperInvariant() + " " + NormalizePath(path);

        /// <summary>Look up a known endpoint by verb + path (route-template tolerant).</summary>
        public static EndpointInfo Find(string verb, string path)
        {
            EndpointInfo e;
            return _byKey.Value.TryGetValue(Key(verb, path), out e) ? e : null;
        }

        /// <summary>Keyword search over the catalog. Returns up to <paramref name="limit"/> ranked matches.</summary>
        public static List<EndpointInfo> Search(string query, string area = null, bool writesOnly = false, int limit = 15)
        {
            var terms = (query ?? "")
                .ToLowerInvariant()
                .Split(new[] { ' ', '\t', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries);

            IEnumerable<EndpointInfo> pool = _all.Value;
            if (!string.IsNullOrWhiteSpace(area))
                pool = pool.Where(e => string.Equals(e.Area, area, StringComparison.OrdinalIgnoreCase));
            if (writesOnly)
                pool = pool.Where(e => e.Action);

            return pool
                .Select(e => new { e, score = Score(e, terms) })
                .Where(x => x.score > 0)
                .OrderByDescending(x => x.score)
                .Take(limit)
                .Select(x => x.e)
                .ToList();
        }

        private static int Score(EndpointInfo e, string[] terms)
        {
            var hay = ((e.Summary ?? "") + " " + (e.Path ?? "") + " " + (e.Controller ?? "") + " " +
                       (e.Method ?? "") + " " + (e.Area ?? "")).ToLowerInvariant();
            var summary = (e.Summary ?? "").ToLowerInvariant();
            var method = (e.Method ?? "").ToLowerInvariant();
            int score = 0;
            foreach (var t in terms)
            {
                if (hay.Contains(t)) score += 1;
                if (summary.Contains(t)) score += 1; // weight summary
                if (method.Contains(t)) score += 1;
            }
            return score;
        }
    }
}
