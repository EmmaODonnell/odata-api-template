using System.Net;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using ODataApi.FunctionApp.Contract;
using ODataApi.FunctionApp.Security.Authorization;

namespace ODataApi.FunctionApp.Pipeline;

/// <summary>
/// Pipeline step 2: does the caller hold the operation's permission (Config/OData/request-config.json)? This is request steps 2
/// and 3 (see <see cref="Services.OData.ODataQueryService"/>).
/// Staff → unrestricted. Customers → the scope is put on the request, or 403.
/// </summary>
public sealed class AuthorizeStep(ApiAuthorizationPolicy authorization, ILogger<AuthorizeStep> logger) : IOperationStep
{
    public async Task<HttpResponseData> InvokeAsync(ODataApiOperationRequest request, OperationStepDelegate next, CancellationToken cancellationToken)
    {
        if (request.Principal is not { } principal)
        {
            return await next(request, cancellationToken); // anonymous operation
        }

        var decision = authorization.Authorize(principal, request.OperationId);
        if (decision.Outcome == AuthorizationOutcome.Denied)
        {
            logger.LogWarning(
                "Rejected {OperationId} request {CorrelationId}: permission denied ({Detail})",
                request.OperationId,
                request.CorrelationId,
                decision.Detail);
            return await PermissionDeniedAsync(request, cancellationToken);
        }

        if (decision.Outcome == AuthorizationOutcome.Scoped)
        {
            request.FunctionContext.Items[AuthorizationScope.FunctionContextItemKey] = decision.Scope!;
        }

        return await next(request, cancellationToken);
    }

    internal static Task<HttpResponseData> PermissionDeniedAsync(ODataApiOperationRequest request, CancellationToken cancellationToken) =>
        ApiErrorResponse.CreateAsync(
            request,
            HttpStatusCode.Forbidden,
            "FORBIDDEN_PERMISSION_REQUIRED",
            "The caller does not have permission for this operation.",
            cancellationToken);
}
