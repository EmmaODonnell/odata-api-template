using System.Net;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Generated;
using ODataApi.FunctionApp.Operations;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Services.OData;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Tests;

/// <summary>The pipeline's shape: fixed step order, and what the dispatch step decides.</summary>
public sealed class PipelineOrderTests
{
    private readonly TestTokens _tokens = new();

    [Fact]
    public void Steps_run_authenticate_then_authorize_then_dispatch()
    {
        var pipeline = TestPipeline.Create([], _tokens.CreateValidator(), TestAuthorization.Policy());

        Assert.Collection(
            pipeline.Steps,
            step => Assert.IsType<AuthenticateStep>(step),
            step => Assert.IsType<AuthorizeStep>(step),
            step => Assert.IsType<DispatchStep>(step));
    }

    [Fact]
    public async Task Staff_calling_an_unimplemented_operation_gets_501()
    {
        var pipeline = TestPipeline.Create([], _tokens.CreateValidator(), TestAuthorization.Policy());

        var response = await Run(pipeline, "notARealOperation", _tokens.Internal());

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Contains("OPERATION_NOT_IMPLEMENTED", response.ReadBody());
    }

    [Fact]
    public async Task Customer_scope_is_refused_when_the_handler_would_not_apply_it()
    {
        var handler = new ScopeIgnoringHandler();
        var pipeline = TestPipeline.Create([handler], _tokens.CreateValidator(), TestAuthorization.Policy());
        var token = _tokens.External(claims => claims["permissionAssignments"] = new[] { "Dataverse|Account|2057255e-9550-e511-80c6-0050569d45ae|appointments.read" });

        var response = await Run(pipeline, "listAppointments", token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("FORBIDDEN_PERMISSION_REQUIRED", response.ReadBody());
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void Generated_endpoints_and_the_pipeline_resolve_as_wired_in_Program()
    {
        var configuration = ShippedConfig.Configuration(
            ("Auth:Internal:TenantId", "11111111-1111-1111-1111-111111111111"),
            ("Auth:Internal:ClientId", "22222222-2222-2222-2222-222222222222"));
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<HttpClient>()
            .AddODataApiConfig(configuration, ShippedConfig.OpenApiPath)
            .AddODataApiAuthentication(configuration)
            .AddODataApiAuthorization()
            .AddODataService()
            .AddODataApiFeatures()
            .AddODataApiPipeline()
            .BuildServiceProvider();

        var endpoints = ActivatorUtilities.CreateInstance<OperationFunctions>(services);

        Assert.NotNull(endpoints);
    }

    private static async Task<FakeHttpResponseData> Run(OperationPipeline pipeline, string operationId, string token)
    {
        var context = new FakeFunctionContext();
        var request = new FakeHttpRequestData(context, ("Authorization", $"Bearer {token}"));
        return (FakeHttpResponseData)await pipeline.RunAsync(
            new ODataApiOperationRequest(operationId, "GET", "/test", request, context, new Dictionary<string, string>()),
            CancellationToken.None);
    }

    private sealed class ScopeIgnoringHandler : IFeature
    {
        public string OperationId => "listAppointments";

        public string ContractHash => string.Empty;

        public int Calls { get; private set; }

        public Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<HttpResponseData>(request.HttpRequest.CreateResponse(HttpStatusCode.OK));
        }
    }
}
