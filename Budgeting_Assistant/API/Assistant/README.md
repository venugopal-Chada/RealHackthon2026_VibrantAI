# Budgeting Assistant — Phase 1 (C# API)

Server-side, tool-using conversational assistant for the Budgeting application,
ported from the Node prototype (`/budgeting-assistant-prototype`). It runs a
Claude agent loop **inside the API** (the API key never reaches the browser) over
the existing `/api/budgeting/*` endpoints and the Lumina help knowledge base.

> **Status:** Phase 1, non-streaming. Authored to the project's conventions but
> **not yet compiled in this environment** (no VS/MSBuild + internal NuGet feed
> here). Build in Visual Studio; expect to resolve a few package/reference
> details — see *Build notes* below.

## Endpoint

```
POST /api/budgeting/assistant/message
```

Gated by the LaunchDarkly flag **`Budgeting_Assistant_Enabled`** (per `ApiContext`).
Inherits `BaseApiController`, so it requires a valid bearer token like every other
budgeting route.

### Request (`AssistantRequest`)
| Field | Meaning |
|-------|---------|
| `message` | New user message (first turn / normal turn). |
| `messages` | Prior conversation (Anthropic format) returned by the previous response. Echo it back each turn. |
| `image` | Optional screenshot: `{ mediaType, data }` (base64, no `data:` prefix). Sent to the multimodal model as an image block. |
| `pageContext` | Optional short text (route, title, PMC/site) describing what's on the user's screen; appended to the message. |
| `confirm` | `{ toolUseId, approved }` — sent in response to a `pending` write action. |

A request needs at least one of `message`, `image`, or `confirm`.

### Screenshots & screen context (multimodal)

The widget can attach a screenshot so the model can "see" what the user is looking at:
- **Screen/window capture** via the browser's `getDisplayMedia` (any screen/window/tab; requires a **secure context/HTTPS** and prompts the user each time).
- **Page snapshot** via `html2canvas`, lazy-loaded from a CDN at runtime (may be blocked by **CSP** or unavailable offline — the widget shows an error and the user can use Screen capture instead).
- After capture, the user can **drag-select a region** to crop. Images are downscaled (max 1568px edge) and JPEG-encoded before upload.
- A lightweight `pageContext` (route, title, PMC/site from `sessionStorage` AppContext, breadcrumb) is sent alongside.

The model is multimodal (`claude-sonnet-4-6`); `AssistantManager.BuildUserContent` emits a text+image content array when an image is present. **Reads values off the screenshot only to orient itself — still calls tools for authoritative data.**

### Response (`AssistantResponse`)
| Field | Meaning |
|-------|---------|
| `assistantText` | The reply to show the user. |
| `messages` | Updated conversation — **persist and resend** next turn. |
| `tools` | Tools that ran this turn (name/verb/path/source) for UI transparency. |
| `pending` | Non-null when a write needs confirmation: `{ toolUseId, toolName, summary }`. |
| `done` | True when the turn finished without needing confirmation. |

**Confirmation flow (stateless):** when `pending` is returned, prompt the user,
then POST again with the **same `messages`** plus `confirm: { toolUseId, approved }`.

## How it works

```
AssistantController
  → flag check (Budgeting_Assistant_Enabled)
  → API key from SecretManager (budgeting/assistant/anthropic-api-key)
  → AssistantManager.ProcessAsync  (the agent loop)
       → ClaudeClient            (Anthropic Messages API)
       → EndpointCatalog         (embedded endpoints.json — ~850 endpoints)
       → BudgetingApiClient      (calls /api/budgeting/* forwarding the caller's bearer token)
       → LuminaHelpClient        (help KB over MCP-HTTP)
```

Three tools are exposed to the model (small surface, full coverage):
- `search_budget_endpoints` — discover endpoints from the embedded manifest.
- `call_budget_endpoint` — invoke one. **GET runs immediately; POST/PUT/DELETE pause for confirmation.**
- `search_help` — Lumina help articles.

The manifest `endpoints.json` is generated from the controllers by
`/budgeting-assistant-prototype/scripts/generate-manifest.mjs`. **Re-run it and
re-copy the file here whenever budgeting controllers change.**

## Configuration

`Web.config` → `appSettings`:
- `Assistant:Model` — Claude model id (default `claude-sonnet-4-6`).
- `Assistant:LuminaMcpUrl` — Lumina help MCP endpoint (token-bearing). Leave the
  token-bearing value to the environment transform / secret store; blank disables help search.

Secret (Vault): `budgeting/assistant/anthropic-api-key` — the Anthropic API key,
read via `SecretAccessor.GetSecretAsync<string>`.

LaunchDarkly: create flag `Budgeting_Assistant_Enabled` and target as needed.

## Build notes (resolve in VS)

- New files are registered in `RealPage.API.OneSite.Budgeting.csproj` (classic
  format — explicit `<Compile>` / `<EmbeddedResource>` includes).
- Added references + `packages.config` entries: `RealPage.OneSite.Secrets`
  (0.1.4) and `RealPage.Secrets` (1.3.0), mirroring the Sample project. **Verify
  the available package versions** against Artifactory; adjust if restore fails.
- `LuminaHelpClient` speaks MCP Streamable-HTTP (initialize → tools/call,
  handles JSON or SSE). This path could not be integration-tested here — verify
  against the live endpoint and adjust handshake/headers if needed.
- The two external-call seams on the controller (`IsFeatureEnabled`,
  `GetApiKeyAsync`) are `protected virtual` so tests can override them without
  the LaunchDarkly/Secrets infrastructure.

## Tests

`RealPage.API.OneSite.Budgeting.Tests/Assistant/AssistantControllerTest.cs`:
- bad request, feature-disabled (403, manager never called), missing key (500),
  happy path (200 + assistant text);
- `EndpointCatalog` loads the embedded manifest and search/lookup work.

## Not in Phase 1 (future)

- **Streaming** (SSE/`PushStreamContent`) for token-by-token UI — Phase 2.
- **Angular chat widget** in `ui-src/budgeting` — Phase 2.
- Conversation persistence / history service (currently client-held).
- Routing the model through an internal AI gateway if mandated by policy.
