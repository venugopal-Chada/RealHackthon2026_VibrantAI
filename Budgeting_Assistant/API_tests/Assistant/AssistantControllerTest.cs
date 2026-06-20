using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web.Http;
using System.Web.Http.Hosting;
using Moq;
using Newtonsoft.Json.Linq;
using RealPage.API.OneSite.Budgeting.Assistant;
using RealPage.API.OneSite.Budgeting.Assistant.Controllers;
using RealPage.API.OneSite.Budgeting.Assistant.Model;
using RealPage.OneSite.Common.Base;
using Xunit;

namespace RealPage.API.OneSite.Budgeting.Tests.Assistant
{
    [ExcludeFromCodeCoverage]
    public class AssistantControllerTest
    {
        // Test seam: overrides the external flag + secret calls so the controller's
        // own logic (validation, gating, response shaping) can be tested in isolation.
        private class TestableAssistantController : AssistantController
        {
            private readonly bool _enabled;
            private readonly string _apiKey;

            public TestableAssistantController(IAssistantManager mgr, WebApiContext ctx, bool enabled, string apiKey)
                : base(mgr, ctx)
            {
                _enabled = enabled;
                _apiKey = apiKey;
            }

            protected override bool IsFeatureEnabled() => _enabled;
            protected override Task<string> GetApiKeyAsync() => Task.FromResult(_apiKey);
        }

        private static HttpRequestMessage NewRequest()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "http://localhost/api/budgeting/assistant/message");
            req.Properties[HttpPropertyKeys.HttpConfigurationKey] = new HttpConfiguration();
            return req;
        }

        private static WebApiContext Ctx() => new WebApiContext { PMCID = 1, SiteID = 2, UserID = 3 };

        [Fact]
        public async Task Message_NullRequest_ReturnsBadRequest()
        {
            var mgr = new Mock<IAssistantManager>();
            var controller = new TestableAssistantController(mgr.Object, Ctx(), true, "key") { Request = NewRequest() };

            var resp = await controller.Message(null);

            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        [Fact]
        public async Task Message_FeatureDisabled_ReturnsForbidden()
        {
            var mgr = new Mock<IAssistantManager>();
            var controller = new TestableAssistantController(mgr.Object, Ctx(), false, "key") { Request = NewRequest() };

            var resp = await controller.Message(new AssistantRequest { Message = "hi" });

            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            mgr.Verify(m => m.ProcessAsync(It.IsAny<AssistantRequest>(), It.IsAny<AssistantRuntime>()), Times.Never());
        }

        [Fact]
        public async Task Message_MissingApiKey_ReturnsServerError()
        {
            var mgr = new Mock<IAssistantManager>();
            var controller = new TestableAssistantController(mgr.Object, Ctx(), true, null) { Request = NewRequest() };

            var resp = await controller.Message(new AssistantRequest { Message = "hi" });

            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        }

        [Fact]
        public async Task Message_HappyPath_ReturnsOkWithAssistantText()
        {
            var mgr = new Mock<IAssistantManager>();
            mgr.Setup(m => m.ProcessAsync(It.IsAny<AssistantRequest>(), It.IsAny<AssistantRuntime>()))
               .ReturnsAsync(new AssistantResponse { AssistantText = "Hello!", Done = true, Messages = new JArray() });

            var controller = new TestableAssistantController(mgr.Object, Ctx(), true, "key") { Request = NewRequest() };

            var resp = await controller.Message(new AssistantRequest { Message = "What budgets exist?" });

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var objContent = Assert.IsAssignableFrom<ObjectContent>(resp.Content);
            var api = Assert.IsType<ApiResponse<AssistantResponse>>(objContent.Value);
            Assert.Equal("Hello!", api.Records.AssistantText);
            mgr.Verify(m => m.ProcessAsync(It.IsAny<AssistantRequest>(), It.IsAny<AssistantRuntime>()), Times.Once());
        }
    }

    [ExcludeFromCodeCoverage]
    public class EndpointCatalogTest
    {
        [Fact]
        public void Catalog_LoadsEndpoints_FromEmbeddedManifest()
        {
            Assert.True(EndpointCatalog.All.Count > 100, "Endpoint manifest should load many endpoints.");
        }

        [Fact]
        public void Search_FindsDashboardBudgets()
        {
            var results = EndpointCatalog.Search("dashboard budgets property");
            Assert.Contains(results, e => e.Path.Contains("dashboardbudgets"));
        }

        [Fact]
        public void Find_IsRouteTemplateTolerant()
        {
            var hit = EndpointCatalog.Search("dashboard budgets").Find(e => e.Path.Contains("dashboardbudgets"));
            Assert.NotNull(hit);
            Assert.NotNull(EndpointCatalog.Find(hit.Verb, hit.Path));
        }
    }
}
