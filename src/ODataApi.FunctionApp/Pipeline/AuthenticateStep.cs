using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using ODataApi.FunctionApp.Contract;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;

namespace ODataApi.FunctionApp.Pipeline;

/// <summary>
/// Pipeline step 1: bearer token → principal on the request, or 401/403/503. This is request step 1 (see
/// <see cref="Services.OData.ODataQueryService"/>): the principal carries the parsed permissionAssignments claim,
/// <c>&lt;system&gt;|&lt;scope&gt;|&lt;resourceId&gt;|&lt;permission&gt;</c> (<see cref="PermissionAssignment"/>).
/// </summary>
public sealed class AuthenticateStep(ApiTokenValidator tokenValidator, ILogger<AuthenticateStep> logger) : IOperationStep
{
    /// <summary>
    /// Operations that the OpenAPI contract marks <c>security: []</c>. Every other operation
    /// requires a valid bearer token. A test keeps this list in sync with the contract.
    /// </summary>
    public static readonly IReadOnlySet<string> AnonymousOperationIds =
        new HashSet<string>(["getHealth"], StringComparer.OrdinalIgnoreCase);

    public async Task<HttpResponseData> InvokeAsync(ODataApiOperationRequest request, OperationStepDelegate next, CancellationToken cancellationToken)
    {
        // The principal comes only from the validated bearer token below. Request headers such as
        // X-MS-CLIENT-PRINCIPAL are caller-controlled once Easy Auth is off and are never read.
        request.FunctionContext.Items.Remove(ApiPrincipal.FunctionContextItemKey);
        request.FunctionContext.Items.Remove(AuthorizationScope.FunctionContextItemKey);

        if (AnonymousOperationIds.Contains(request.OperationId))
        {
            return await next(request, cancellationToken);
        }

        request.HttpRequest.Headers.TryGetValues("Authorization", out var authorizationValues);
        // Only used when Authorization is the API gateway's own token (see ApiTokenValidator).
        request.HttpRequest.Headers.TryGetValues(ApiTokenValidator.ClientAuthorizationHeaderName, out var clientAuthorizationValues);
        var authentication = await tokenValidator.AuthenticateAsync(authorizationValues, clientAuthorizationValues, cancellationToken);
        if (!authentication.Succeeded)
        {
            return await CreateErrorResponseAsync(request, authentication, cancellationToken);
        }

        request.FunctionContext.Items[ApiPrincipal.FunctionContextItemKey] = authentication.Principal!;
        return await next(request, cancellationToken);
    }

    private async Task<HttpResponseData> CreateErrorResponseAsync(
        ODataApiOperationRequest request,
        ApiAuthenticationResult authentication,
        CancellationToken cancellationToken)
    {
        var logLevel = authentication.Failure == ApiAuthenticationFailure.SigningKeysUnavailable
            ? LogLevel.Error
            : LogLevel.Warning;
        logger.Log(
            logLevel,
            "Rejected {OperationId} request {CorrelationId}: {Failure} {Detail}",
            request.OperationId,
            request.CorrelationId,
            authentication.Failure,
            authentication.Detail);

        // Callers get a generic reason; the specific cause is only logged.
        var (code, message, challenge) = authentication.Failure switch
        {
            ApiAuthenticationFailure.MissingToken => (
                "UNAUTHENTICATED",
                "A bearer access token is required.",
                "Bearer"),
            ApiAuthenticationFailure.MissingScope => (
                "FORBIDDEN_SCOPE_REQUIRED",
                "The required delegated API scope is missing.",
                $"Bearer error=\"insufficient_scope\", scope=\"{tokenValidator.RequiredScope}\""),
            ApiAuthenticationFailure.ClientNotAllowed => (
                "FORBIDDEN_CLIENT_NOT_ALLOWED",
                "The calling application is not permitted to use this API.",
                "Bearer error=\"insufficient_scope\""),
            ApiAuthenticationFailure.GatewayRequired => (
                "FORBIDDEN_GATEWAY_REQUIRED",
                "This caller must use the API gateway.",
                (string?)null),
            ApiAuthenticationFailure.SigningKeysUnavailable => (
                "AUTHENTICATION_UNAVAILABLE",
                "The access token could not be validated. Try again later.",
                (string?)null),
            _ => (
                "UNAUTHENTICATED",
                "The bearer access token is not valid for this API.",
                "Bearer error=\"invalid_token\""),
        };

        var response = await ApiErrorResponse.CreateAsync(request, authentication.StatusCode, code, message, cancellationToken);
        if (challenge is not null)
        {
            response.Headers.Add("WWW-Authenticate", challenge);
        }

        return response;
    }
}
