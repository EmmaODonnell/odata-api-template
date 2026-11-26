using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using ODataApi.FunctionApp.Operations;

namespace ODataApi.FunctionApp.Tests;

/// <summary>
/// APIM calls with its managed-identity token in Authorization and forwards the user's token in
/// X-Client-Authorization. The principal must always be the user, never the gateway.
/// </summary>
public sealed class GatewayAuthenticationTests
{
    private const string GatewayObjectId = "99999999-0000-0000-0000-000000000001";
    private const string GatewayAppId = "99999999-0000-0000-0000-0000000000aa";
    private const string UserObjectId = "aaaaaaaa-0000-0000-0000-000000000001";

    private readonly TestTokens _tokens = new();

    private ApiTokenValidator Validator(bool withGateway = true)
    {
        return _tokens.CreateValidator(withGateway
            ? TestTokens.BothIssuersConfiguration(("Auth:Gateway:ObjectId", GatewayObjectId))
            : TestTokens.BothIssuersConfiguration());
    }

    /// <summary>An app-only managed-identity token: workforce tenant, gateway oid, no scp.</summary>
    private string GatewayToken(Action<Dictionary<string, object>>? customize = null)
    {
        return _tokens.Internal(claims =>
        {
            claims["oid"] = GatewayObjectId;
            claims["azp"] = GatewayAppId;
            claims.Remove("scp");
            claims.Remove("preferred_username");
            customize?.Invoke(claims);
        });
    }

    private string CustomerToken()
    {
        return _tokens.External(claims =>
            claims["permissionAssignments"] = new[] { $"Dataverse|Account|{TestAuthorization.AccountA}|appointments.read" });
    }

    private static string[] Bearer(string token) => [$"Bearer {token}"];

    [Fact]
    public async Task Gateway_with_customer_token_gives_the_customer_principal()
    {
        var result = await Validator().AuthenticateAsync(Bearer(GatewayToken()), Bearer(CustomerToken()), CancellationToken.None);

        Assert.True(result.Succeeded);
        var principal = result.Principal!;
        Assert.True(principal.IsExternal);
        Assert.True(principal.ViaGateway);
        Assert.Equal(UserObjectId, principal.ObjectId);
        Assert.Equal(TestTokens.CallerAppId, principal.ClientAppId);
        Assert.Single(principal.PermissionAssignments);
    }

    [Fact]
    public async Task Gateway_with_staff_token_gives_the_staff_principal()
    {
        var result = await Validator().AuthenticateAsync(Bearer(GatewayToken()), Bearer(_tokens.Internal()), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(result.Principal!.IsExternal);
        Assert.True(result.Principal.ViaGateway);
        Assert.Equal("user@example.test", result.Principal.Email);
    }

    [Fact]
    public async Task Gateway_without_user_token_is_401()
    {
        var result = await Validator().AuthenticateAsync(Bearer(GatewayToken()), null, CancellationToken.None);

        Assert.Equal(ApiAuthenticationFailure.MissingToken, result.Failure);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
    }

    [Fact]
    public async Task Gateway_with_invalid_user_token_is_401()
    {
        var forged = _tokens.External(key: _tokens.InternalKey);

        var result = await Validator().AuthenticateAsync(Bearer(GatewayToken()), Bearer(forged), CancellationToken.None);

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task Gateway_forwarding_its_own_token_is_rejected()
    {
        var token = GatewayToken();

        var result = await Validator().AuthenticateAsync(Bearer(token), Bearer(token), CancellationToken.None);

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task User_token_still_needs_the_delegated_scope_through_the_gateway()
    {
        var noScope = _tokens.External(claims => claims.Remove("scp"));

        var result = await Validator().AuthenticateAsync(Bearer(GatewayToken()), Bearer(noScope), CancellationToken.None);

        Assert.Equal(ApiAuthenticationFailure.MissingScope, result.Failure);
    }

    [Fact]
    public async Task Customer_calling_directly_is_403_when_a_gateway_is_configured()
    {
        var result = await Validator().AuthenticateAsync(Bearer(CustomerToken()), null, CancellationToken.None);

        Assert.Equal(ApiAuthenticationFailure.GatewayRequired, result.Failure);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
    }

    [Fact]
    public async Task Customer_calling_directly_is_allowed_when_no_gateway_is_configured()
    {
        var result = await Validator(withGateway: false).AuthenticateAsync(Bearer(CustomerToken()), null, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(result.Principal!.ViaGateway);
    }

    [Fact]
    public async Task Staff_calling_directly_ignores_a_forwarded_header()
    {
        // A direct caller can't become someone else by adding X-Client-Authorization.
        var result = await Validator().AuthenticateAsync(Bearer(_tokens.Internal()), Bearer(CustomerToken()), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(result.Principal!.IsExternal);
        Assert.False(result.Principal.ViaGateway);
    }

    [Fact]
    public async Task Delegated_token_with_the_gateway_oid_is_not_the_gateway()
    {
        // Only app-only tokens (no scp) count as the gateway.
        var delegated = GatewayToken(claims => claims["scp"] = "access_as_user");

        var result = await Validator().AuthenticateAsync(Bearer(delegated), Bearer(CustomerToken()), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(result.Principal!.ViaGateway);
        Assert.False(result.Principal.IsExternal);
    }

    [Fact]
    public async Task External_token_with_the_gateway_oid_is_not_the_gateway()
    {
        var external = _tokens.External(claims =>
        {
            claims["oid"] = GatewayObjectId;
            claims.Remove("scp");
        });

        var result = await Validator().AuthenticateAsync(Bearer(external), Bearer(_tokens.Internal()), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(ApiAuthenticationFailure.MissingScope, result.Failure);
    }

    [Theory]
    [InlineData("not-a-guid")]
    public void Invalid_gateway_object_id_fails_at_startup(string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ApiAuthenticationSettings.Load(TestTokens.BothIssuersConfiguration(("Auth:Gateway:ObjectId", value))));
        Assert.Contains("Auth:Gateway:ObjectId", exception.Message);
    }

    [Fact]
    public void Gateway_requires_the_internal_issuer()
    {
        var configuration = TestTokens.Configuration(
            ("Auth:External:TenantId", TestTokens.ExternalTenantId),
            ("Auth:External:ClientId", TestTokens.ExternalClientId),
            ("Auth:Gateway:ObjectId", GatewayObjectId));

        var exception = Assert.Throws<InvalidOperationException>(() => ApiAuthenticationSettings.Load(configuration));
        Assert.Contains("Auth:Internal", exception.Message);
    }

    [Fact]
    public async Task Pipeline_passes_the_forwarded_user_to_the_handler()
    {
        var handler = new PrincipalRecorder();
        var pipeline = TestPipeline.Create(
            [handler],
            Validator(),
            TestAuthorization.Policy());

        var response = await Run(
            pipeline,
            ("Authorization", $"Bearer {GatewayToken()}"),
            (ApiTokenValidator.ClientAuthorizationHeaderName, $"Bearer {CustomerToken()}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(handler.LastPrincipal!.IsExternal);
        Assert.True(handler.LastPrincipal.ViaGateway);
        Assert.NotNull(handler.LastScope);
    }

    [Fact]
    public async Task Pipeline_returns_403_gateway_required_for_a_direct_customer()
    {
        var handler = new PrincipalRecorder();
        var pipeline = TestPipeline.Create(
            [handler],
            Validator(),
            TestAuthorization.Policy());

        var response = await Run(pipeline, ("Authorization", $"Bearer {CustomerToken()}"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            "FORBIDDEN_GATEWAY_REQUIRED",
            JsonDocument.Parse(response.ReadBody()).RootElement.GetProperty("code").GetString());
        Assert.Equal(0, handler.Calls);
    }

    private static async Task<FakeHttpResponseData> Run(
        OperationPipeline pipeline,
        params (string Name, string Value)[] headers)
    {
        var context = new FakeFunctionContext();
        var request = new FakeHttpRequestData(context, headers);
        var response = await pipeline.RunAsync(
            new ODataApiOperationRequest("listAppointments", "GET", "/appointments", request, context, new Dictionary<string, string>()),
            CancellationToken.None);
        return (FakeHttpResponseData)response;
    }

    private sealed class PrincipalRecorder : IFeature, IAppliesAuthorizationScope
    {
        public string OperationId => "listAppointments";

        public string ContractHash => "sha256:test";

        public int Calls { get; private set; }

        public ApiPrincipal? LastPrincipal { get; private set; }

        public AuthorizationScope? LastScope { get; private set; }

        public Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastPrincipal = request.Principal;
            LastScope = request.AuthorizationScope;
            var response = request.HttpRequest.CreateResponse();
            response.StatusCode = HttpStatusCode.OK;
            return Task.FromResult(response);
        }
    }
}
