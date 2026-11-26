using System.Security.Claims;
using ODataApi.FunctionApp.Security.Authorization;

namespace ODataApi.FunctionApp.Security.Authentication;

/// <summary>
/// The caller established from a validated bearer access token. Created only by
/// <see cref="ApiTokenValidator"/>; never built from request headers supplied by the caller.
/// </summary>
public sealed class ApiPrincipal
{
    internal const string FunctionContextItemKey = "ODataApi.ApiPrincipal";

    private static readonly string[] EmailClaimTypes = ["preferred_username", "upn", "email"];

    public ApiPrincipal(
        string issuerName,
        string tenantId,
        string? objectId,
        string? clientAppId,
        IReadOnlySet<string> scopes,
        ClaimsIdentity identity,
        IReadOnlyList<PermissionAssignment>? permissionAssignments = null,
        bool viaGateway = false)
    {
        ViaGateway = viaGateway;
        IssuerName = issuerName;
        TenantId = tenantId;
        ObjectId = objectId;
        ClientAppId = clientAppId;
        Scopes = scopes;
        Identity = identity;
        PermissionAssignments = permissionAssignments ?? [];
    }

    /// <summary>
    /// Grants parsed from the <c>permissionAssignments</c> claim. Only read from external (customer)
    /// tokens; always empty for staff tokens. Malformed entries are dropped.
    /// </summary>
    public IReadOnlyList<PermissionAssignment> PermissionAssignments { get; }

    /// <summary>
    /// True when the request came through the API gateway (APIM). The principal is still the user,
    /// built from the user's own validated token that the gateway forwarded; never the gateway.
    /// </summary>
    public bool ViaGateway { get; }

    /// <summary><c>internal</c> (workforce tenant) or <c>external</c> (External ID / CIAM tenant).</summary>
    public string IssuerName { get; }

    public string TenantId { get; }

    /// <summary>The user's object ID (<c>oid</c>) in the issuing tenant.</summary>
    public string? ObjectId { get; }

    /// <summary>The calling application's client ID (<c>azp</c>, or <c>appid</c> for v1 tokens).</summary>
    public string? ClientAppId { get; }

    public IReadOnlySet<string> Scopes { get; }

    /// <summary>Validated token claims, with JWT claim names (no inbound claim-type mapping).</summary>
    public ClaimsIdentity Identity { get; }

    public bool IsExternal => string.Equals(IssuerName, ApiAuthenticationSettings.ExternalIssuerName, StringComparison.Ordinal);

    public bool HasScope(string scope) => Scopes.Contains(scope);

    /// <summary>
    /// A sign-in name for display and audit (e.g. order "created by"). Not a stable identifier and
    /// not proof of email ownership; use <see cref="TenantId"/> + <see cref="ObjectId"/> to identify users.
    /// </summary>
    public string? Email =>
        EmailClaimTypes
            .Select(type => Identity.FindFirst(type)?.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
