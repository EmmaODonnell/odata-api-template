using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using ODataApi.FunctionApp.Operations;
using static ODataApi.FunctionApp.Tests.TestAuthorization;

namespace ODataApi.FunctionApp.Tests;

/// <summary>Step 2: the pipeline checks the permission before the operation runs and hands the scope to the handler.</summary>
public sealed class PipelineAuthorizationTests
{
    private readonly TestTokens _tokens = new();
    private readonly ScopeAwareHandler _appointments = new("listAppointments");
    private readonly ScopeRecordingHandler _cases = new("exportTasks");

    private async Task<FakeHttpResponseData> Run(string operationId, string token)
    {
        var pipeline = TestPipeline.Create(
            [_appointments, _cases],
            _tokens.CreateValidator(),
            Policy());
        var context = new FakeFunctionContext();
        var request = new FakeHttpRequestData(context, ("Authorization", $"Bearer {token}"));
        return (FakeHttpResponseData)await pipeline.RunAsync(
            new ODataApiOperationRequest(operationId, "GET", "/test", request, context, new Dictionary<string, string>()),
            CancellationToken.None);
    }

    [Fact]
    public async Task Customer_with_permission_reaches_handler_with_scope()
    {
        var token = _tokens.External(claims => claims["permissionAssignments"] = new[] { $"Dataverse|Account|{AccountA}|appointments.read" });

        var response = await Run("listAppointments", token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"(_regardingobjectid_value eq {AccountA})", _appointments.LastScope!.ToODataFilter());
    }

    [Fact]
    public async Task Customer_without_permission_is_403_and_handler_is_not_called()
    {
        var response = await Run("listAppointments", _tokens.External());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("FORBIDDEN_PERMISSION_REQUIRED", JsonDocument.Parse(response.ReadBody()).RootElement.GetProperty("code").GetString());
        Assert.Equal(0, _appointments.Calls);
    }

    [Fact]
    public async Task Staff_reach_handler_without_scope()
    {
        var response = await Run("listAppointments", _tokens.Internal());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, _appointments.Calls);
        Assert.Null(_appointments.LastScope);
    }

    [Fact]
    public async Task Handler_that_does_not_apply_scope_is_denied_for_customers()
    {
        var token = _tokens.External(claims => claims["permissionAssignments"] = new[]
        {
            $"Dataverse|Account|{AccountA}|tasks.read",
            $"Dataverse|Account|{AccountA}|tasks.export",
        });

        var response = await Run("exportTasks", token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, _cases.Calls);
    }

    /// <summary>Declares that it applies the scope, like a configured list operation.</summary>
    private sealed class ScopeAwareHandler(string operationId) : ScopeRecordingHandler(operationId), IAppliesAuthorizationScope;

    /// <summary>Does not declare it, like a handler someone forgot to update.</summary>
    private class ScopeRecordingHandler(string operationId) : IFeature
    {
        public string OperationId { get; } = operationId;

        public string ContractHash => "sha256:test";

        public int Calls { get; private set; }

        public AuthorizationScope? LastScope { get; private set; }

        public Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastScope = request.AuthorizationScope;
            var response = request.HttpRequest.CreateResponse();
            response.StatusCode = HttpStatusCode.OK;
            return Task.FromResult(response);
        }
    }
}
