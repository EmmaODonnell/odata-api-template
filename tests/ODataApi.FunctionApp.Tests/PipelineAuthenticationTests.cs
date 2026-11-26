using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using ODataApi.FunctionApp.Operations;

namespace ODataApi.FunctionApp.Tests;

public sealed class PipelineAuthenticationTests
{
    private readonly TestTokens _tokens = new();
    private readonly RecordingHandler _protectedHandler = new("listAppointments");
    private readonly RecordingHandler _healthHandler = new("getHealth");

    private OperationPipeline CreatePipeline()
    {
        return TestPipeline.Create(
            [_protectedHandler, _healthHandler],
            _tokens.CreateValidator(),
            TestAuthorization.Policy());
    }

    private static async Task<FakeHttpResponseData> Run(
        OperationPipeline pipeline,
        string operationId,
        params (string Name, string Value)[] headers)
    {
        var context = new FakeFunctionContext();
        var request = new FakeHttpRequestData(context, headers);
        var response = await pipeline.RunAsync(
            new ODataApiOperationRequest(operationId, "GET", "/test", request, context, new Dictionary<string, string>()),
            CancellationToken.None);
        return (FakeHttpResponseData)response;
    }

    [Fact]
    public async Task Protected_operation_without_token_is_401_and_handler_is_not_called()
    {
        var response = await Run(CreatePipeline(), "listAppointments");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", Assert.Single(response.Headers.GetValues("WWW-Authenticate")));
        Assert.Equal("UNAUTHENTICATED", JsonDocument.Parse(response.ReadBody()).RootElement.GetProperty("code").GetString());
        Assert.Null(_protectedHandler.LastPrincipal);
        Assert.Equal(0, _protectedHandler.Calls);
    }

    [Fact]
    public async Task Forged_easy_auth_principal_header_is_ignored()
    {
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"auth_typ":"aad","claims":[{"typ":"scp","val":"access_as_user"},{"typ":"preferred_username","val":"admin@example.test"}]}"""));

        var response = await Run(
            CreatePipeline(),
            "listAppointments",
            ("X-MS-CLIENT-PRINCIPAL", forged),
            ("X-MS-CLIENT-PRINCIPAL-NAME", "admin@example.test"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, _protectedHandler.Calls);
    }

    [Fact]
    public async Task Invalid_token_is_401_with_invalid_token_challenge()
    {
        var response = await Run(CreatePipeline(), "listAppointments", ("Authorization", "Bearer a.b.c"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer error=\"invalid_token\"", Assert.Single(response.Headers.GetValues("WWW-Authenticate")));
        Assert.Equal(0, _protectedHandler.Calls);
    }

    [Fact]
    public async Task Missing_scope_is_403()
    {
        var token = _tokens.Internal(claims => claims["scp"] = "User.Read");

        var response = await Run(CreatePipeline(), "listAppointments", ("Authorization", $"Bearer {token}"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            "FORBIDDEN_SCOPE_REQUIRED",
            JsonDocument.Parse(response.ReadBody()).RootElement.GetProperty("code").GetString());
        Assert.Equal(0, _protectedHandler.Calls);
    }

    [Theory]
    [InlineData("internal")]
    [InlineData("external")]
    public async Task Valid_token_reaches_handler_with_principal(string issuer)
    {
        var token = issuer == "internal"
            ? _tokens.Internal()
            : _tokens.External(claims => claims["permissionAssignments"] = new[] { $"Dataverse|Account|{TestAuthorization.AccountA}|appointments.read" });

        var response = await Run(CreatePipeline(), "listAppointments", ("Authorization", $"Bearer {token}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, _protectedHandler.Calls);
        Assert.Equal(issuer, _protectedHandler.LastPrincipal!.IssuerName);
    }

    [Fact]
    public async Task Health_is_anonymous()
    {
        var response = await Run(CreatePipeline(), "getHealth");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, _healthHandler.Calls);
        Assert.Null(_healthHandler.LastPrincipal);
    }

    [Fact]
    public async Task Unknown_operation_requires_authentication_before_reporting_missing_handler()
    {
        var response = await Run(CreatePipeline(), "notARealOperation");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private sealed class RecordingHandler(string operationId) : IFeature, IAppliesAuthorizationScope
    {
        public string OperationId { get; } = operationId;

        public string ContractHash => "sha256:test";

        public int Calls { get; private set; }

        public ApiPrincipal? LastPrincipal { get; private set; }

        public Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastPrincipal = request.Principal;
            var response = request.HttpRequest.CreateResponse();
            response.StatusCode = HttpStatusCode.OK;
            return Task.FromResult(response);
        }
    }
}
