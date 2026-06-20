using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RealPage.OneSite.Common.Base;

namespace RealPage.API.OneSite.Budgeting.Assistant
{
    /// <summary>
    /// Calls budgeting API endpoints on behalf of the assistant. It re-invokes the
    /// SAME API surface over HTTP, forwarding the caller's bearer token and tenant
    /// headers so that ALL existing authorization and multi-tenant isolation is
    /// preserved (the assistant can never see or do more than the user can).
    /// </summary>
    public class BudgetingApiClient
    {
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        private readonly string _baseUrl;     // e.g. https://host  (no trailing slash)
        private readonly string _bearerToken; // raw token (no "Bearer " prefix)
        private readonly WebApiContext _ctx;

        public BudgetingApiClient(string baseUrl, string bearerToken, WebApiContext ctx)
        {
            _baseUrl = (baseUrl ?? "").TrimEnd('/');
            _bearerToken = (bearerToken ?? "").Replace("Bearer ", "").Trim();
            _ctx = ctx;
        }

        /// <summary>
        /// Invoke an endpoint. Returns a JObject describing the outcome:
        /// { verb, path, ok, response } or { ok:false, errorList:[...] }.
        /// </summary>
        public async Task<JObject> CallAsync(string verb, string pathTemplate, JObject pathParams, JObject query, JObject body)
        {
            verb = (verb ?? "GET").ToUpperInvariant();

            List<string> missing;
            var resolved = SubstitutePath(pathTemplate, pathParams, out missing);
            if (missing.Count > 0)
            {
                return Fail(verb, pathTemplate, $"Missing required path parameter(s): {string.Join(", ", missing)}. Provide them in pathParams.");
            }

            var url = _baseUrl + resolved + BuildQuery(query);

            using (var req = new HttpRequestMessage(new HttpMethod(verb), url))
            {
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrEmpty(_bearerToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
                if (_ctx != null)
                {
                    req.Headers.TryAddWithoutValidation("company-id", _ctx.PMCID.ToString());
                    req.Headers.TryAddWithoutValidation("property-id", _ctx.SiteID.ToString());
                    req.Headers.TryAddWithoutValidation("user-id", _ctx.UserID.ToString());
                }

                if (verb != "GET" && verb != "DELETE")
                    req.Content = new StringContent(body != null ? body.ToString(Formatting.None) : "{}", Encoding.UTF8, "application/json");
                else if (body != null && verb == "DELETE")
                    req.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");

                HttpResponseMessage resp;
                try
                {
                    resp = await _http.SendAsync(req).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return Fail(verb, resolved, $"Could not reach the budgeting API at {_baseUrl} ({ex.Message}).");
                }

                using (resp)
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    JToken parsed;
                    try { parsed = string.IsNullOrWhiteSpace(text) ? JValue.CreateNull() : JToken.Parse(text); }
                    catch { parsed = new JValue(text); }

                    return new JObject
                    {
                        ["_source"] = "live",
                        ["verb"] = verb,
                        ["path"] = resolved,
                        ["ok"] = resp.IsSuccessStatusCode,
                        ["statusCode"] = (int)resp.StatusCode,
                        ["response"] = parsed
                    };
                }
            }
        }

        private static string SubstitutePath(string template, JObject pathParams, out List<string> missing)
        {
            var missingLocal = new List<string>();
            var resolved = Regex.Replace(template ?? "", @"\{([^}:]+)(?::[^}]+)?\}", m =>
            {
                var name = m.Groups[1].Value;
                var val = pathParams != null ? pathParams[name] : null;
                if (val == null || val.Type == JTokenType.Null || string.IsNullOrEmpty(val.ToString()))
                {
                    missingLocal.Add(name);
                    return m.Value;
                }
                return Uri.EscapeDataString(val.ToString());
            });
            missing = missingLocal;
            return resolved;
        }

        private static string BuildQuery(JObject query)
        {
            if (query == null || !query.HasValues) return "";
            var parts = query.Properties()
                .Where(p => p.Value != null && p.Value.Type != JTokenType.Null)
                .Select(p => Uri.EscapeDataString(p.Name) + "=" + Uri.EscapeDataString(
                    p.Value.Type == JTokenType.Object || p.Value.Type == JTokenType.Array
                        ? p.Value.ToString(Formatting.None)
                        : p.Value.ToString()));
            var s = string.Join("&", parts);
            return s.Length > 0 ? "?" + s : "";
        }

        private static JObject Fail(string verb, string path, string message) => new JObject
        {
            ["ok"] = false,
            ["verb"] = verb,
            ["path"] = path,
            ["errorList"] = new JArray { message }
        };
    }
}
