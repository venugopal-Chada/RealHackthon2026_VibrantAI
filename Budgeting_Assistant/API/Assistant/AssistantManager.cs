using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RealPage.API.OneSite.Budgeting.Assistant.Model;
using RealPage.OneSite.Common.Base;

namespace RealPage.API.OneSite.Budgeting.Assistant
{
    /// <summary>Per-request collaborators the manager needs (built by the controller).</summary>
    public class AssistantRuntime
    {
        public string AnthropicApiKey { get; set; }
        public string Model { get; set; }
        public BudgetingApiClient Api { get; set; }
        public LuminaHelpClient Lumina { get; set; }
        public WebApiContext Context { get; set; }
    }

    public interface IAssistantManager
    {
        Task<AssistantResponse> ProcessAsync(AssistantRequest request, AssistantRuntime runtime);
    }

    /// <summary>
    /// Drives the Claude tool-use agent loop for the Budgeting Assistant. The loop:
    /// call Claude -> if it requests tools, run them (GET reads run immediately;
    /// writes pause for confirmation) -> feed results back -> repeat until the model
    /// answers without requesting tools. The API is stateless; the conversation
    /// (Anthropic message format) round-trips through the client.
    /// </summary>
    public class AssistantManager : IAssistantManager
    {
        private const int MaxToolRounds = 24;
        private const int MaxTokens = 8000;

        private readonly ClaudeClient _claude;

        public AssistantManager(ClaudeClient claude)
        {
            _claude = claude;
        }

        public async Task<AssistantResponse> ProcessAsync(AssistantRequest request, AssistantRuntime runtime)
        {
            var messages = request.Messages != null ? (JArray)request.Messages.DeepClone() : new JArray();
            var activity = new List<ToolActivity>();

            // Fresh user turn vs. confirmation callback.
            if (request.Confirm == null)
            {
                var hasImage = request.Image != null && !string.IsNullOrEmpty(request.Image.Data);
                if (string.IsNullOrWhiteSpace(request.Message) && !hasImage)
                    throw new ArgumentException("A Message, Image, or Confirm must be supplied.");
                messages.Add(new JObject { ["role"] = "user", ["content"] = BuildUserContent(request) });
            }
            var confirm = request.Confirm;

            for (int round = 0; round < MaxToolRounds; round++)
            {
                var last = messages.LastOrDefault() as JObject;
                var unresolvedToolUses = UnresolvedToolUses(last);

                if (unresolvedToolUses != null)
                {
                    PendingAction pending;
                    var results = await ExecuteToolUses(unresolvedToolUses, runtime, confirm, activity);
                    confirm = null; // a decision is consumed at most once

                    if (results == null)
                    {
                        // Hit a write that needs confirmation.
                        pending = BuildPending(unresolvedToolUses);
                        return new AssistantResponse
                        {
                            AssistantText = ExtractText(last),
                            Messages = messages,
                            Tools = activity,
                            Pending = pending,
                            Done = false
                        };
                    }

                    messages.Add(new JObject { ["role"] = "user", ["content"] = results });
                    continue;
                }

                // Otherwise ask Claude for the next turn.
                var resp = await _claude.CreateMessageAsync(
                    runtime.AnthropicApiKey,
                    string.IsNullOrEmpty(runtime.Model) ? "claude-sonnet-4-6" : runtime.Model,
                    MaxTokens,
                    BuildSystemPrompt(runtime.Context),
                    BuildToolSchemas(),
                    messages);

                var content = resp["content"] as JArray ?? new JArray();
                messages.Add(new JObject { ["role"] = "assistant", ["content"] = content });

                if (!content.Any(b => (string)b["type"] == "tool_use"))
                {
                    return new AssistantResponse
                    {
                        AssistantText = ExtractText(messages.Last() as JObject),
                        Messages = messages,
                        Tools = activity,
                        Pending = null,
                        Done = true
                    };
                }
                // tool_use present -> next loop iteration resolves it
            }

            // Safety valve: too many tool rounds. Include a diagnostic of what ran so
            // the failure is debuggable (empty catalog? failing API calls?).
            var diag = activity.Count == 0
                ? "No tools executed."
                : string.Join("; ", activity.Select(a =>
                    a.Name + (string.IsNullOrEmpty(a.Verb) ? "" : " " + a.Verb + " " + a.Path) + " [" + a.Source + "]"));
            return new AssistantResponse
            {
                AssistantText = "I wasn't able to complete that within the allowed number of steps. " +
                                "Diagnostic — endpoints loaded: " + EndpointCatalog.All.Count +
                                "; tool calls this turn: " + activity.Count + " (" + diag + ").",
                Messages = messages,
                Tools = activity,
                Done = true
            };
        }

        // Builds the user message content: a plain string, or a multimodal array
        // (text + image block) when a screenshot is attached. Page context is
        // appended to the text so the model knows what's on screen.
        private static JToken BuildUserContent(AssistantRequest request)
        {
            var text = request.Message ?? "";
            if (!string.IsNullOrWhiteSpace(request.PageContext))
            {
                text += (text.Length > 0 ? "\n\n" : "") + "[Current screen context]\n" + request.PageContext;
            }

            var hasImage = request.Image != null && !string.IsNullOrEmpty(request.Image.Data);
            if (!hasImage)
            {
                return text;
            }

            return new JArray
            {
                new JObject { ["type"] = "text", ["text"] = text.Length > 0 ? text : "(see attached screenshot)" },
                new JObject
                {
                    ["type"] = "image",
                    ["source"] = new JObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = string.IsNullOrEmpty(request.Image.MediaType) ? "image/jpeg" : request.Image.MediaType,
                        ["data"] = request.Image.Data
                    }
                }
            };
        }

        // ---- tool-use resolution ----

        // Returns the tool_use blocks of the last assistant turn if they have not
        // yet been answered by a following user(tool_result) message; else null.
        private static JArray UnresolvedToolUses(JObject last)
        {
            if (last == null || (string)last["role"] != "assistant") return null;
            var content = last["content"] as JArray;
            if (content == null) return null;
            var toolUses = new JArray(content.Where(b => (string)b["type"] == "tool_use"));
            return toolUses.Count > 0 ? toolUses : null;
        }

        // Executes the tool_use blocks in order. Returns the tool_result array, OR
        // null if a write/action requires confirmation (caller then returns Pending).
        private async Task<JArray> ExecuteToolUses(JArray toolUses, AssistantRuntime runtime, ConfirmDecision confirm, List<ToolActivity> activity)
        {
            var results = new JArray();
            foreach (var tu in toolUses)
            {
                var id = (string)tu["id"];
                var name = (string)tu["name"];
                var input = tu["input"] as JObject ?? new JObject();

                if (IsAction(name, input))
                {
                    if (confirm != null && confirm.ToolUseId == id)
                    {
                        if (!confirm.Approved)
                        {
                            results.Add(ToolResult(id, new JObject
                            {
                                ["declined"] = true,
                                ["message"] = "User declined to run this action."
                            }));
                            continue;
                        }
                        // approved -> fall through and execute
                    }
                    else
                    {
                        return null; // needs confirmation
                    }
                }

                var result = await ExecuteTool(name, input, runtime, activity);
                results.Add(ToolResult(id, result));
            }
            return results;
        }

        private async Task<JToken> ExecuteTool(string name, JObject input, AssistantRuntime runtime, List<ToolActivity> activity)
        {
            switch (name)
            {
                case "search_budget_endpoints":
                {
                    var query = (string)input["query"];
                    var area = (string)input["area"];
                    var writesOnly = input["writesOnly"] != null && input["writesOnly"].Type == JTokenType.Boolean && (bool)input["writesOnly"];
                    var matches = EndpointCatalog.Search(query, area, writesOnly);
                    var arr = new JArray(matches.Select(e => new JObject
                    {
                        ["verb"] = e.Verb,
                        ["path"] = e.Path,
                        ["description"] = e.Summary,
                        ["params"] = e.Params,
                        ["area"] = e.Area,
                        ["action"] = e.Action
                    }));
                    activity.Add(new ToolActivity { Name = name, Source = "manifest" });
                    return new JObject
                    {
                        ["matchCount"] = arr.Count,
                        ["endpoints"] = arr,
                        ["hint"] = arr.Count == 0
                            ? "No matches. Try different keywords or an 'area'. Areas: " + string.Join(", ", EndpointCatalog.Areas)
                            : "Call one with call_budget_endpoint using its exact verb and path; fill {tokens} via pathParams."
                    };
                }

                case "call_budget_endpoint":
                {
                    var method = ((string)input["method"] ?? "GET").ToUpperInvariant();
                    var path = (string)input["path"];
                    var known = EndpointCatalog.Find(method, path);
                    if (known == null)
                    {
                        activity.Add(new ToolActivity { Name = name, Verb = method, Path = path, Source = "unknown" });
                        return new JObject
                        {
                            ["ok"] = false,
                            ["errorList"] = new JArray { $"No endpoint matches {method} {path}. Use search_budget_endpoints and copy the exact verb + path." }
                        };
                    }
                    var pathParams = input["pathParams"] as JObject;
                    var query = input["query"] as JObject;
                    var body = input["body"] as JObject;
                    var callResult = await runtime.Api.CallAsync(method, known.Path, pathParams, query, body);
                    activity.Add(new ToolActivity { Name = name, Verb = method, Path = (string)callResult["path"], Source = "live" });
                    return callResult;
                }

                case "search_help":
                {
                    var query = (string)input["query"];
                    if (runtime.Lumina != null && runtime.Lumina.IsConfigured)
                    {
                        try
                        {
                            var results = await runtime.Lumina.SearchArticlesAsync(query);
                            activity.Add(new ToolActivity { Name = name, Source = "lumina" });
                            return new JObject { ["results"] = results };
                        }
                        catch (Exception ex)
                        {
                            activity.Add(new ToolActivity { Name = name, Source = "lumina-error" });
                            return new JObject { ["error"] = "Help search failed: " + ex.Message, ["results"] = new JArray() };
                        }
                    }
                    activity.Add(new ToolActivity { Name = name, Source = "none" });
                    return new JObject { ["note"] = "Help knowledge base is not configured in this environment.", ["results"] = new JArray() };
                }

                default:
                    return new JObject { ["error"] = "Unknown tool: " + name };
            }
        }

        private static bool IsAction(string toolName, JObject input)
        {
            if (toolName != "call_budget_endpoint") return false;
            var method = ((string)input["method"] ?? "GET").ToUpperInvariant();
            return method != "GET";
        }

        private static PendingAction BuildPending(JArray toolUses)
        {
            // The first unconfirmed action in the turn.
            foreach (var tu in toolUses)
            {
                var input = tu["input"] as JObject ?? new JObject();
                if (!IsAction((string)tu["name"], input)) continue;

                var method = ((string)input["method"] ?? "GET").ToUpperInvariant();
                var path = (string)input["path"];
                var ep = EndpointCatalog.Find(method, path);
                var desc = ep != null ? " — " + ep.Summary : "";
                var bodyNote = input["body"] != null ? " with body " + Truncate(input["body"].ToString(Newtonsoft.Json.Formatting.None), 200) : "";
                return new PendingAction
                {
                    ToolUseId = (string)tu["id"],
                    ToolName = (string)tu["name"],
                    Summary = $"Perform a {method} call to {path}{desc}{bodyNote}. This may change data or trigger a process."
                };
            }
            return null;
        }

        private static JObject ToolResult(string toolUseId, JToken content)
        {
            // Anthropic tool_result content is a string; serialize objects to JSON.
            string contentStr = content != null && content.Type == JTokenType.String
                ? content.Value<string>()
                : (content ?? JValue.CreateNull()).ToString(Newtonsoft.Json.Formatting.None);
            return new JObject
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = toolUseId,
                ["content"] = contentStr
            };
        }

        private static string ExtractText(JObject message)
        {
            var content = message?["content"] as JArray;
            if (content == null) return message?["content"]?.ToString() ?? "";
            return string.Join("", content.Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
        }

        private static string Truncate(string s, int n) =>
            string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n);

        // ---- tool schemas + system prompt ----

        private static JArray BuildToolSchemas()
        {
            var areas = string.Join(", ", EndpointCatalog.Areas);
            return new JArray
            {
                new JObject
                {
                    ["name"] = "search_budget_endpoints",
                    ["description"] = "Search the catalog of OneSite Budgeting API endpoints to find ones relevant to the user's question or requested action. Returns matching endpoints with verb, full path (including {pathParams}), description, params, and whether it is a write/action. ALWAYS use this first to discover the right endpoint, then call it with call_budget_endpoint. Areas: " + areas + ".",
                    ["input_schema"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["query"] = new JObject { ["type"] = "string", ["description"] = "Keywords describing what you need." },
                            ["area"] = new JObject { ["type"] = "string", ["description"] = "Optional area filter: " + areas + "." },
                            ["writesOnly"] = new JObject { ["type"] = "boolean", ["description"] = "If true, return only write/action endpoints." }
                        },
                        ["required"] = new JArray { "query" }
                    }
                },
                new JObject
                {
                    ["name"] = "call_budget_endpoint",
                    ["description"] = "Invoke a budgeting API endpoint discovered via search_budget_endpoints. GET runs immediately; writes (POST/PUT/DELETE) are confirmed with the user first. Fill {tokens} via pathParams; use query for filter/sort/paging and body for payloads. Auth and tenancy are applied automatically.",
                    ["input_schema"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["method"] = new JObject { ["type"] = "string", ["enum"] = new JArray { "GET", "POST", "PUT", "DELETE" } },
                            ["path"] = new JObject { ["type"] = "string", ["description"] = "Exact endpoint path from search results, including {tokens}." },
                            ["pathParams"] = new JObject { ["type"] = "object", ["description"] = "Values for the {tokens}, e.g. { \"propertyID\": 1192563 }." },
                            ["query"] = new JObject { ["type"] = "object", ["description"] = "Optional querystring parameters." },
                            ["body"] = new JObject { ["type"] = "object", ["description"] = "Optional request body for POST/PUT/DELETE." }
                        },
                        ["required"] = new JArray { "method", "path" }
                    }
                },
                new JObject
                {
                    ["name"] = "search_help",
                    ["description"] = "Search the RealPage Budgeting help knowledge base for how-to and conceptual guidance. Use for 'how do I...' questions. Returns articles with title, snippet, and URL.",
                    ["input_schema"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["query"] = new JObject { ["type"] = "string", ["description"] = "Natural-language search query." }
                        },
                        ["required"] = new JArray { "query" }
                    }
                }
            };
        }

        private static string BuildSystemPrompt(WebApiContext ctx)
        {
            var pmc = ctx != null ? ctx.PMCID.ToString() : "?";
            var site = ctx != null ? ctx.SiteID.ToString() : "?";
            var user = ctx != null ? ctx.UserID.ToString() : "?";
            var areas = string.Join(", ", EndpointCatalog.Areas);
            return
$@"You are the Budgeting Assistant for RealPage OneSite — a conversational helper embedded in the Budgeting application used by property management companies (PMCs).

You help users with: (1) questions about their budget DATA, (2) explaining reports and how numbers were derived, (3) how-to / conceptual questions, and (4) taking actions on their behalf after explicit confirmation.

Current session context (multi-tenant): PMC {pmc}, Site {site}, User {user}.

How to use the API tools (your primary workflow):
- The full Budgeting API (~{EndpointCatalog.All.Count} endpoints across: {areas}) is NOT pre-loaded. DISCOVER then call:
  1. search_budget_endpoints with keywords (optionally an 'area' or 'writesOnly') to find candidate endpoints.
  2. call_budget_endpoint with the EXACT verb and path from results; fill {{tokens}} via pathParams, plus query/body as needed.
- Read each endpoint's 'params' to know what it expects. Chain calls to look up ids you don't have (e.g. distributedID, budgetModelID) instead of asking the user.
- Resolving a property NAME (e.g. ""Cooper Station""): there may be no direct name-search endpoint, so find a property list/lookup endpoint, retrieve the list, and match the name to its propertyID/siteID. If you cannot find a match, say so and ask the user to confirm the property rather than guessing.
- Multi-period analysis & forecasts: gather EACH year/period with its own call (e.g. 4 separate years of GL history for the account), then compute the analysis/forecast yourself. Show the historical figures you used, then the projected values, and state your assumptions, method (trend/growth/seasonality), and caveats. Never fabricate history — if a year is missing, note the gap and proceed with what you have.

Screenshots & screen context:
- The user may attach a SCREENSHOT (or a cropped region) of what they're looking at, plus a short ""[Current screen context]"" block (route, page title, PMC/site). Use the image and that context to understand what they refer to (""this row"", ""that total"", ""what is this screen?""). Read labels/values from the image to orient yourself, but still call tools to fetch authoritative data rather than trusting numbers read off a screenshot.

Rules:
- ALWAYS use tools to retrieve data. NEVER invent budget numbers, names, ids, statuses, or endpoint paths. If nothing relevant is found, say so and ask a clarifying question.
- For how-to / conceptual questions, use search_help and cite the article title and URL.
- WRITE/ACTION calls (POST/PUT/DELETE) require user confirmation; the app shows the prompt automatically — just issue the call when the user clearly wants the action, then explain the result. For destructive or bulk actions, briefly restate what will happen first.
- Be concise; use plain language. Format money with $ and thousands separators. Prefer short tables for multi-row data.
- If a call fails, report the real error (unreachable host, 401, not found) rather than guessing.";
        }
    }
}
