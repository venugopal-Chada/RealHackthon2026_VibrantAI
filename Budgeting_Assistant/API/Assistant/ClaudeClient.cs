using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RealPage.API.OneSite.Budgeting.Assistant
{
    /// <summary>
    /// Minimal client for the Anthropic (Claude) Messages API. Uses Newtonsoft
    /// JObject/JArray for the request/response so we don't have to model the full
    /// wire format. The API key is supplied per call (resolved from the secret
    /// store by the manager) and is NEVER persisted or logged.
    /// </summary>
    public class ClaudeClient
    {
        private const string Endpoint = "https://api.anthropic.com/v1/messages";
        private const string AnthropicVersion = "2023-06-01";

        // Single shared HttpClient (recommended to avoid socket exhaustion).
        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

        /// <summary>
        /// Send one Messages API request and return the parsed response object.
        /// </summary>
        public async Task<JObject> CreateMessageAsync(
            string apiKey,
            string model,
            int maxTokens,
            string system,
            JArray tools,
            JArray messages)
        {
            var body = new JObject
            {
                ["model"] = model,
                ["max_tokens"] = maxTokens,
                ["system"] = system,
                ["tools"] = tools ?? new JArray(),
                ["messages"] = messages ?? new JArray()
            };

            using (var req = new HttpRequestMessage(HttpMethod.Post, Endpoint))
            {
                req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
                req.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");

                using (var resp = await _http.SendAsync(req).ConfigureAwait(false))
                {
                    var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        throw new ClaudeApiException(
                            $"Claude API returned {(int)resp.StatusCode} {resp.StatusCode}: {Truncate(text, 1000)}");
                    }
                    return JObject.Parse(text);
                }
            }
        }

        private static string Truncate(string s, int n) =>
            string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n);
    }

    /// <summary>Raised when the Claude API returns a non-success status.</summary>
    public class ClaudeApiException : Exception
    {
        public ClaudeApiException(string message) : base(message) { }
    }
}
