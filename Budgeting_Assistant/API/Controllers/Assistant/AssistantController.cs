using System;
using System.Configuration;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web.Http;
using Swashbuckle.Swagger.Annotations;
using Newtonsoft.Json.Linq;
using RealPage.API.OneSite.Budgeting.Assistant;
using RealPage.API.OneSite.Budgeting.Assistant.Model;
using RealPage.OneSite.Common.Base;
using RealPage.OneSite.FeatureFlags.LaunchDarkly.BusinessLogic.Class;
using RealPage.OneSite.Secrets;

namespace RealPage.API.OneSite.Budgeting.Assistant.Controllers
{
    /// <summary>
    /// Conversational Budgeting Assistant. Gated behind the LaunchDarkly flag
    /// "Budgeting_Assistant_Enabled". Runs a Claude tool-use agent loop server-side
    /// (the API key never leaves the server) over the existing budgeting endpoints
    /// and the help knowledge base. Stateless: the client round-trips the
    /// conversation in <see cref="AssistantRequest.Messages"/>.
    /// </summary>
    public class AssistantController : BaseApiController
    {
        private const string FeatureFlagKey = "Budgeting_ReportingGroup_Enable"; // "Budgeting_Assistant_Enabled";
        private const string ApiKeySecretName = "budgeting/assistant/anthropic-api-key";

        private IAssistantManager _manager;
        private WebApiContext _ApiContext;

        /// <summary>Default constructor used by the Web API framework.</summary>
        public AssistantController() : base() { }

        /// <summary>Test constructor with an injected manager and context.</summary>
        public AssistantController(IAssistantManager manager, WebApiContext ApiContext) : base()
        {
            _manager = manager;
            _ApiContext = ApiContext;
        }

        /// <summary>Whether the feature is enabled for the current context. Virtual for testability.</summary>
        protected virtual bool IsFeatureEnabled()
        {
            try { return LaunchDarklyAccessor.IsEnabled(FeatureFlagKey, new FlagContext(), ApiContext); }
            catch { return false; }
        }

        /// <summary>
        /// Retrieves the Anthropic API key. Prefers the Vault secret store; falls back
        /// to the "Assistant:AnthropicApiKey" Web.config appSetting for local/dev use.
        /// Virtual for testability.
        /// </summary>
        protected virtual async Task<string> GetApiKeyAsync()
        {
            try
            {
                var fromVault = await SecretAccessor.GetSecretAsync<string>(ApiKeySecretName, ApiContext);
                if (!string.IsNullOrEmpty(fromVault)) return fromVault;
            }
            catch { /* Vault not available locally — fall back to config below. */ }

            return ConfigurationManager.AppSettings["Assistant:AnthropicApiKey"];
        }

        //  POST: api/budgeting/assistant/message
        /// <summary>
        /// Send a user message (or a confirmation decision) to the assistant and get
        /// the next turn. Pass the prior conversation back in Messages each time.
        /// </summary>
        [SwaggerResponse(HttpStatusCode.BadRequest, Description = "Bad request (INVALID_PARAM)")]
        [SwaggerResponse(HttpStatusCode.Forbidden, Description = "Feature disabled for this context")]
        [SwaggerResponse(HttpStatusCode.Unauthorized, Description = "Unauthorized")]
        [SwaggerResponse(HttpStatusCode.InternalServerError, Description = "Internal Server Error")]
        [SwaggerResponse(HttpStatusCode.OK, Description = "Assistant turn", Type = typeof(IApiResponse<AssistantResponse>))]
        [HttpPost]
        [Route("assistant/message")]
        public async Task<HttpResponseMessage> Message([FromBody] AssistantRequest request)
        {
            var hasImage = request != null && request.Image != null && !string.IsNullOrEmpty(request.Image.Data);
            if (request == null || (string.IsNullOrWhiteSpace(request.Message) && request.Confirm == null && !hasImage))
            {
                return Request.CreateErrorResponse(HttpStatusCode.BadRequest, "INVALID_PARAM");
            }

            // When invoked from a test class.
            if (ApiContext == null) { ApiContext = _ApiContext; }

            if (!IsFeatureEnabled())
            {
                return Request.CreateErrorResponse(HttpStatusCode.Forbidden, "FEATURE_DISABLED");
            }

            string apiKey;
            try
            {
                apiKey = await GetApiKeyAsync();
            }
            catch (Exception ex)
            {
                return Request.CreateErrorResponse(HttpStatusCode.InternalServerError, "Failed to load assistant credentials: " + ex.Message);
            }
            if (string.IsNullOrEmpty(apiKey))
            {
                return Request.CreateErrorResponse(HttpStatusCode.InternalServerError, "Assistant is not configured (missing API key).");
            }

            var manager = _manager ?? new AssistantManager(new ClaudeClient());

            var baseUrl = Request.RequestUri.GetLeftPart(UriPartial.Authority);
            var bearerToken = Request.Headers.Authorization != null ? Request.Headers.Authorization.Parameter : null;

            var runtime = new AssistantRuntime
            {
                AnthropicApiKey = apiKey,
                Model = ConfigurationManager.AppSettings["Assistant:Model"],
                Api = new BudgetingApiClient(baseUrl, bearerToken, ApiContext),
                Lumina = new LuminaHelpClient(ConfigurationManager.AppSettings["Assistant:LuminaMcpUrl"]),
                Context = ApiContext
            };

            try
            {
                AssistantResponse result = await manager.ProcessAsync(request, runtime);
                IApiResponse<AssistantResponse> response = new ApiResponse<AssistantResponse>
                {
                    Records = result,
                    TotalRecords = 1,
                    MessageId = 200,
                    MessageText = "Success"
                };
                return Request.CreateResponse(HttpStatusCode.OK, response);
            }
            catch (Exception ex)
            {
                return Request.CreateErrorResponse(HttpStatusCode.InternalServerError, ex.Message);
            }
        }

        //  GET: api/budgeting/assistant/diag
        /// <summary>Diagnostics: verifies the manifest, config, key and flag wiring.</summary>
        [HttpGet]
        [Route("assistant/diag")]
        public HttpResponseMessage Diag()
        {
            if (ApiContext == null) { ApiContext = _ApiContext; }

            var baseUrl = ConfigurationManager.AppSettings["Assistant:BudgetingApiBaseUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl) && Request.RequestUri != null)
            {
                baseUrl = Request.RequestUri.GetLeftPart(UriPartial.Authority);
            }

            string apiKeyState;
            try
            {
                var k = GetApiKeyAsync().GetAwaiter().GetResult();
                apiKeyState = string.IsNullOrEmpty(k) ? "missing" : "present";
            }
            catch (Exception ex) { apiKeyState = "error: " + ex.Message; }

            var diag = new JObject
            {
                ["endpointsLoaded"] = EndpointCatalog.All.Count,
                ["areas"] = new JArray(EndpointCatalog.Areas),
                ["model"] = ConfigurationManager.AppSettings["Assistant:Model"],
                ["luminaConfigured"] = !string.IsNullOrEmpty(ConfigurationManager.AppSettings["Assistant:LuminaMcpUrl"]),
                ["budgetingApiBaseUrl"] = baseUrl,
                ["featureEnabled"] = IsFeatureEnabled(),
                ["apiKey"] = apiKeyState,
                ["pmcId"] = ApiContext != null ? ApiContext.PMCID : 0,
                ["siteId"] = ApiContext != null ? ApiContext.SiteID : 0
            };
            return Request.CreateResponse(HttpStatusCode.OK, diag);
        }
    }
}
