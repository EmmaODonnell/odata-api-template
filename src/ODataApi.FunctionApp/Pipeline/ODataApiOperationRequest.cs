using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;

namespace ODataApi.FunctionApp.Pipeline;

public sealed record ODataApiOperationRequest(
    string OperationId,
    string Method,
    string Path,
    HttpRequestData HttpRequest,
    FunctionContext FunctionContext,
    IReadOnlyDictionary<string, string> RouteValues)
{
    public string CorrelationId => FunctionContext.InvocationId;

    /// <summary>
    /// The caller authenticated by <see cref="AuthenticateStep"/> from the bearer
    /// token. Always set for operations that require authentication; <c>null</c> for anonymous
    /// operations such as <c>getHealth</c>.
    /// </summary>
    public ApiPrincipal? Principal =>
        FunctionContext.Items.TryGetValue(ApiPrincipal.FunctionContextItemKey, out var principal)
            ? principal as ApiPrincipal
            : null;

    /// <summary>
    /// The rows this caller may see, set by <see cref="AuthorizeStep"/> for enforced callers (customers).
    /// <c>null</c> means unrestricted (staff, or an anonymous operation). Handlers that implement
    /// <see cref="IAppliesAuthorizationScope"/> must add it to their backend query.
    /// </summary>
    public AuthorizationScope? AuthorizationScope =>
        FunctionContext.Items.TryGetValue(Security.Authorization.AuthorizationScope.FunctionContextItemKey, out var scope)
            ? scope as AuthorizationScope
            : null;
}
