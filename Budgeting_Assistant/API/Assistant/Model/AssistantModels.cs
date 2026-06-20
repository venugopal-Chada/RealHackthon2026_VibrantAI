using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace RealPage.API.OneSite.Budgeting.Assistant.Model
{
    /// <summary>
    /// Request payload for the Budgeting Assistant. The API is stateless: the
    /// client holds the conversation and sends <see cref="Messages"/> back each
    /// turn (the value returned in the previous response). On the first turn,
    /// Messages is null/empty and only <see cref="Message"/> is supplied.
    /// </summary>
    public class AssistantRequest
    {
        /// <summary>
        /// Prior conversation in Anthropic message format (the JArray returned by
        /// the previous AssistantResponse). Null or empty on the first turn.
        /// </summary>
        public JArray Messages { get; set; }

        /// <summary>The new user message. Required unless <see cref="Confirm"/> or <see cref="Image"/> is set.</summary>
        public string Message { get; set; }

        /// <summary>Optional screenshot the user attached (base64), shown to the multimodal model.</summary>
        public AssistantImage Image { get; set; }

        /// <summary>
        /// Optional lightweight context about what's on the user's screen (route, title,
        /// PMC/site). Appended to the user's message so the model can orient itself.
        /// </summary>
        public string PageContext { get; set; }

        /// <summary>
        /// Set when responding to a pending action confirmation. When present,
        /// Messages must be the array from the response that requested confirmation.
        /// </summary>
        public ConfirmDecision Confirm { get; set; }
    }

    /// <summary>A base64-encoded image attachment.</summary>
    public class AssistantImage
    {
        /// <summary>e.g. "image/jpeg" or "image/png".</summary>
        public string MediaType { get; set; }
        /// <summary>Base64 image data (no data: URL prefix).</summary>
        public string Data { get; set; }
    }

    /// <summary>User's decision on a pending write/action tool call.</summary>
    public class ConfirmDecision
    {
        public string ToolUseId { get; set; }
        public bool Approved { get; set; }
    }

    /// <summary>Response payload for one assistant turn.</summary>
    public class AssistantResponse
    {
        /// <summary>The assistant's natural-language reply for this turn.</summary>
        public string AssistantText { get; set; }

        /// <summary>
        /// Updated conversation (Anthropic format). The client must persist this
        /// and send it back as Messages on the next turn.
        /// </summary>
        public JArray Messages { get; set; }

        /// <summary>Tools that ran during this turn (for UI transparency).</summary>
        public List<ToolActivity> Tools { get; set; } = new List<ToolActivity>();

        /// <summary>
        /// Non-null when the assistant wants to perform a write/action and is
        /// waiting for the user to confirm. The client should prompt the user and
        /// call back with <see cref="AssistantRequest.Confirm"/>.
        /// </summary>
        public PendingAction Pending { get; set; }

        /// <summary>True when the turn completed without requesting confirmation.</summary>
        public bool Done { get; set; }
    }

    /// <summary>A single tool invocation summary surfaced to the UI.</summary>
    public class ToolActivity
    {
        public string Name { get; set; }
        public string Verb { get; set; }
        public string Path { get; set; }
        public string Source { get; set; }
    }

    /// <summary>Describes a write/action the assistant wants confirmation for.</summary>
    public class PendingAction
    {
        public string ToolUseId { get; set; }
        public string ToolName { get; set; }
        public string Summary { get; set; }
    }
}
