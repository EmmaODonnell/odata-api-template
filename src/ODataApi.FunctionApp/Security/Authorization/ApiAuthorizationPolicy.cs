using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Security.Authorization;

/// <summary>Marks a handler that applies <see cref="ODataApiOperationRequest.AuthorizationScope"/> to its query.</summary>
public interface IAppliesAuthorizationScope;

public enum AuthorizationOutcome
{
    /// <summary>The caller's issuer is not enforced (e.g. staff): no data restriction.</summary>
    Unrestricted,

    /// <summary>The caller may use the operation, limited to <see cref="ApiAuthorizationDecision.Scope"/>.</summary>
    Scoped,

    Denied,
}

public sealed record ApiAuthorizationDecision(AuthorizationOutcome Outcome, AuthorizationScope? Scope = null, string? Detail = null);

/// <summary>
/// The rows a caller may see for one operation: <c>field eq id</c> for each granted resource,
/// combined with OR. Empty means the caller holds the permission but for none of these rows.
/// </summary>
public sealed record AuthorizationScope(string OperationId, IReadOnlyDictionary<string, IReadOnlyList<Guid>> IdsByField)
{
    internal const string FunctionContextItemKey = "ODataApi.AuthorizationScope";

    public bool IsEmpty => IdsByField.Values.All(ids => ids.Count == 0);

    /// <summary>An OData <c>$filter</c> fragment. Field names come from validated config; values are GUIDs.</summary>
    public string ToODataFilter()
    {
        if (IsEmpty)
        {
            throw new InvalidOperationException("An empty scope matches no rows; return an empty result instead of querying.");
        }

        var terms = IdsByField.SelectMany(pair => pair.Value.Select(id => $"{pair.Key} eq {id:D}"));
        return $"({string.Join(" or ", terms)})";
    }
}

/// <summary>
/// Steps 2 and 3 of a request: turns a principal's permission assignments (step 1, from the claim) into a decision for one
/// operation, using <see cref="ServiceConfig"/> (<c>Config/OData/request-config.json</c>): the operation's <c>System</c>,
/// <c>Permissions</c> and <c>Scope</c>.
/// </summary>
public sealed class ApiAuthorizationPolicy(ServiceConfig config)
{
    public ServiceConfig Config { get; } = config;

    public ApiAuthorizationDecision Authorize(ApiPrincipal principal, string operationId)
    {
        if (!Config.IssuersToEnforce.Contains(principal.IssuerName))
        {
            return new ApiAuthorizationDecision(AuthorizationOutcome.Unrestricted);
        }

        // Deny by default: an operation not in request-config.json, or with no Permissions, is closed to customers.
        if (!Config.Operations.TryGetValue(operationId, out var policy) || policy.Permissions.Length == 0)
        {
            return Deny($"{operationId} has no Permissions in {ServiceConfig.RequestFileName}");
        }

        // Step 2: only assignments for the operation's system (e.g. Dataverse) and a scope it maps to a field count.
        var relevant = principal.PermissionAssignments
            .Where(assignment =>
                string.Equals(assignment.System, policy.System, StringComparison.OrdinalIgnoreCase) &&
                policy.Scope.ContainsKey(assignment.Scope))
            .ToArray();

        // Step 3: the operation's permissions (e.g. listContacts → contacts.read) must each be granted.
        var missing = policy.Permissions.FirstOrDefault(permission =>
            !relevant.Any(assignment => string.Equals(assignment.Permission, permission, StringComparison.OrdinalIgnoreCase)));
        if (missing is not null)
        {
            return Deny($"{operationId} requires {missing}");
        }

        // Per scope type, a resource is visible only if every required permission is granted on it.
        var idsByField = new Dictionary<string, IReadOnlyList<Guid>>(StringComparer.Ordinal);
        foreach (var (scope, field) in policy.Scope)
        {
            IEnumerable<Guid>? ids = null;
            foreach (var permission in policy.Permissions)
            {
                var granted = relevant
                    .Where(assignment =>
                        string.Equals(assignment.Scope, scope, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(assignment.Permission, permission, StringComparison.OrdinalIgnoreCase))
                    .Select(assignment => assignment.ResourceId);
                ids = ids is null ? granted : ids.Intersect(granted);
            }

            idsByField[field] = (ids ?? []).Distinct().ToArray();
        }

        return new ApiAuthorizationDecision(AuthorizationOutcome.Scoped, new AuthorizationScope(operationId, idsByField));
    }

    private static ApiAuthorizationDecision Deny(string detail) => new(AuthorizationOutcome.Denied, Detail: detail);
}

public static class ApiAuthorizationServiceCollectionExtensions
{
    /// <summary>Registers the authorization policy. Its config, <see cref="ServiceConfig"/>, is registered by AddODataApiConfig.</summary>
    public static IServiceCollection AddODataApiAuthorization(this IServiceCollection services)
    {
        services.AddSingleton<ApiAuthorizationPolicy>();
        return services;
    }
}
