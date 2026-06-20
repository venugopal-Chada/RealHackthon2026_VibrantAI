using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RealPage.API.OneSite.Budgeting.Assistant
{
    /// <summary>
    /// Client for the Lumina help knowledge base, exposed as an HTTP-transport MCP
    /// server. Performs the MCP handshake (initialize -> initialized) and calls the
    /// "search_articles" tool. Returns simplified articles { title, url, snippet, score }.
    ///
    /// NOTE: MCP Streamable HTTP may return either application/json or an SSE stream;
    /// this handles both. If LUMINA_MCP_URL is not configured or the call fails, the
    /// caller falls back gracefully. (This path could not be integration-tested in
    /// the dev environment — verify against the live endpoint.)
    /// </summary>
    public class LuminaHelpClient
    {
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly string _url;

        public LuminaHelpClient(string mcpUrl)
        {
            _url = (mcpUrl ?? "").Trim();
        }

        public bool IsConfigured => !string.IsNullOrEmpty(_url);

        private class RpcResult
        {
            public JObject Body { get; set; }
            public string SessionId { get; set; }
        }

        public async Task<JArray> SearchArticlesAsync(string prompt, string productFilter = "Budgeting", int limit = 4)
        {
            // 1. initialize
            var init = await RpcAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JObject(),
                    ["clientInfo"] = new JObject { ["name"] = "budgeting-assistant", ["version"] = "0.1.0" }
                }
            }, null);
            var sessionId = init.SessionId;

            // 2. notify initialized (notification: no id, no response expected)
            await RpcNotifyAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized"
            }, sessionId);

            // 3. tools/call search_articles
            var call = await RpcAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JObject
                {
                    ["name"] = "search_articles",
                    ["arguments"] = new JObject { ["prompt"] = prompt, ["productFilter"] = productFilter }
                }
            }, sessionId);

            var text = call.Body?["result"]?["content"]?.FirstOrDefault(c => (string)c["type"] == "text")?["text"]?.ToString();
            if (string.IsNullOrEmpty(text)) return new JArray();

            JObject parsed;
            try { parsed = JObject.Parse(text); }
            catch { return new JArray(); }

            var results = new JArray();
            foreach (var a in (parsed["articles"] as JArray ?? new JArray()).Take(limit))
            {
                var content = (string)a["Content"] ?? "";
                results.Add(new JObject
                {
                    ["id"] = a["Id"],
                    ["title"] = (string)a["Title"] ?? Field(content, "title"),
                    ["url"] = Field(content, "URL"),
                    ["score"] = a["RelevanceScore"],
                    ["summary"] = Field(content, "symptom"),
                    ["content"] = Body(content)
                });
            }
            return results;
        }

        private async Task<RpcResult> RpcAsync(JObject message, string sessionId)
        {
            using (var req = BuildRequest(message, sessionId))
            using (var resp = await _http.SendAsync(req).ConfigureAwait(false))
            {
                var newSessionId = sessionId;
                IEnumerable<string> sidValues;
                if (resp.Headers.TryGetValues("Mcp-Session-Id", out sidValues))
                    newSessionId = sidValues.FirstOrDefault() ?? sessionId;

                var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                return new RpcResult { Body = ParseRpcResponse(raw), SessionId = newSessionId };
            }
        }

        private async Task RpcNotifyAsync(JObject message, string sessionId)
        {
            using (var req = BuildRequest(message, sessionId))
            using (await _http.SendAsync(req).ConfigureAwait(false)) { }
        }

        private HttpRequestMessage BuildRequest(JObject message, string sessionId)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            if (!string.IsNullOrEmpty(sessionId))
                req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
            req.Content = new StringContent(message.ToString(Formatting.None), Encoding.UTF8, "application/json");
            return req;
        }

        // Accept either a single JSON-RPC object or an SSE stream with data: lines.
        private static JObject ParseRpcResponse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new JObject();
            var trimmed = raw.TrimStart();
            if (trimmed.StartsWith("{"))
            {
                try { return JObject.Parse(trimmed); } catch { return new JObject(); }
            }
            // SSE: concatenate data: payloads, take the last JSON object that has "result".
            JObject last = null;
            foreach (var line in raw.Split('\n'))
            {
                var l = line.Trim();
                if (!l.StartsWith("data:")) continue;
                var payload = l.Substring(5).Trim();
                if (payload.Length == 0 || payload == "[DONE]") continue;
                try
                {
                    var obj = JObject.Parse(payload);
                    if (obj["result"] != null || obj["error"] != null) last = obj;
                }
                catch { /* skip non-JSON data lines */ }
            }
            return last ?? new JObject();
        }

        private static string Field(string content, string name)
        {
            var m = System.Text.RegularExpressions.Regex.Match(content ?? "", $@"(?:^|\n)\s*{name}:\s*(.+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        private const int BodyCap = 4000;

        // Extract the real article body. Articles come in two formats: some have a
        // metadata header then a "----" divider then the body (sometimes after a
        // "How To:" label); others put the body right after the title block. Take the
        // text after the last divider, drop a leading "How To:" label, cap length.
        private static string Body(string content)
        {
            if (string.IsNullOrEmpty(content)) return "";
            var parts = System.Text.RegularExpressions.Regex.Split(content, @"(?m)^\s*-{4,}\s*$");
            var body = (parts.Length > 1 ? parts[parts.Length - 1] : content).Trim();
            body = System.Text.RegularExpressions.Regex.Replace(body, @"^How To:\s*", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            return body.Length > BodyCap ? body.Substring(0, BodyCap) + " …(truncated)" : body;
        }
    }
}
