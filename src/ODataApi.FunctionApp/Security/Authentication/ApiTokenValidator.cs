using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ODataApi.FunctionApp.Security.Authorization;

namespace ODataApi.FunctionApp.Security.Authentication;

/// <summary>A trusted issuer plus the source of its signing keys.</summary>
public sealed record TrustedTokenIssuer(
    TrustedTokenIssuerSettings Settings,
    IConfigurationManager<OpenIdConnectConfiguration> SigningKeySource);

public enum ApiAuthenticationFailure
{
    None,
    MissingToken,
    MalformedToken,
    UntrustedIssuer,
    InvalidToken,
    MissingScope,
    ClientNotAllowed,
    SigningKeysUnavailable,
    GatewayRequired,
}

public sealed record ApiAuthenticationResult(
    ApiPrincipal? Principal,
    ApiAuthenticationFailure Failure,
    string? Detail = null)
{
    public bool Succeeded => Principal is not null;

    public HttpStatusCode StatusCode => Failure switch
    {
        ApiAuthenticationFailure.None => HttpStatusCode.OK,
        ApiAuthenticationFailure.MissingScope
            or ApiAuthenticationFailure.ClientNotAllowed
            or ApiAuthenticationFailure.GatewayRequired => HttpStatusCode.Forbidden,
        ApiAuthenticationFailure.SigningKeysUnavailable => HttpStatusCode.ServiceUnavailable,
        _ => HttpStatusCode.Unauthorized,
    };
}

/// <summary>
/// Validates Entra access tokens issued for one of the configured API app registrations
/// (workforce and/or External ID). Replaces App Service Authentication (Easy Auth).
/// </summary>
public sealed class ApiTokenValidator
{
    // Entra access tokens are a few KB; anything far larger is rejected before parsing.
    internal const int MaxTokenLength = 16 * 1024;
    private const string BearerPrefix = "Bearer ";

    /// <summary>
    /// Header in which the API gateway forwards the user's original <c>Authorization</c> value.
    /// Read only when the request's own bearer token is the gateway's; ignored otherwise.
    /// </summary>
    public const string ClientAuthorizationHeaderName = "X-Client-Authorization";

    private readonly IReadOnlyDictionary<string, TrustedTokenIssuer> _issuersByIssuer;
    private readonly string _requiredScope;
    private readonly string? _gatewayObjectId;
    private readonly ILogger<ApiTokenValidator> _logger;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };

    public ApiTokenValidator(
        IEnumerable<TrustedTokenIssuer> issuers,
        string requiredScope,
        ILogger<ApiTokenValidator> logger,
        string? gatewayObjectId = null)
    {
        _gatewayObjectId = gatewayObjectId;
        _issuersByIssuer = issuers.ToDictionary(issuer => issuer.Settings.Issuer, StringComparer.Ordinal);
        if (_issuersByIssuer.Count == 0)
        {
            throw new ArgumentException("At least one trusted issuer is required.", nameof(issuers));
        }

        _requiredScope = requiredScope;
        _logger = logger;
    }

    public string RequiredScope => _requiredScope;

    public Task<ApiAuthenticationResult> AuthenticateAsync(
        IEnumerable<string>? authorizationHeaderValues,
        CancellationToken cancellationToken)
    {
        return AuthenticateAsync(authorizationHeaderValues, clientAuthorizationHeaderValues: null, cancellationToken);
    }

    /// <summary>
    /// Authenticates a request. A direct call carries the user's token in <c>Authorization</c>.
    /// A call through the API gateway carries the gateway's managed-identity token in
    /// <c>Authorization</c> and the user's token in <see cref="ClientAuthorizationHeaderName"/>;
    /// both are validated and the principal is built from the user's token.
    /// </summary>
    public async Task<ApiAuthenticationResult> AuthenticateAsync(
        IEnumerable<string>? authorizationHeaderValues,
        IEnumerable<string>? clientAuthorizationHeaderValues,
        CancellationToken cancellationToken)
    {
        var caller = await ValidateBearerAsync(authorizationHeaderValues, cancellationToken);
        if (caller.Failure is not null)
        {
            return caller.Failure;
        }

        if (IsGateway(caller.Validation!, caller.Issuer!.Settings))
        {
            var user = await ValidateBearerAsync(clientAuthorizationHeaderValues, cancellationToken);
            if (user.Failure is not null)
            {
                return user.Failure with { Detail = $"via gateway, user token: {user.Failure.Detail ?? user.Failure.Failure.ToString()}" };
            }

            if (IsGateway(user.Validation!, user.Issuer!.Settings))
            {
                return Fail(ApiAuthenticationFailure.InvalidToken, "via gateway: forwarded token is the gateway's own");
            }

            return CreatePrincipal(user.Validation!, user.Issuer!.Settings, viaGateway: true);
        }

        var direct = CreatePrincipal(caller.Validation!, caller.Issuer!.Settings, viaGateway: false);
        if (_gatewayObjectId is not null && direct.Principal is { IsExternal: true })
        {
            return Fail(ApiAuthenticationFailure.GatewayRequired, "external tokens are accepted only through the API gateway");
        }

        return direct;
    }

    /// <summary>
    /// The gateway is identified by its managed identity's object ID in a validated workforce-tenant
    /// token. Managed-identity tokens are app-only, so they carry no delegated scope.
    /// </summary>
    private bool IsGateway(TokenValidationResult validation, TrustedTokenIssuerSettings settings)
    {
        var identity = validation.ClaimsIdentity;
        return _gatewayObjectId is not null &&
            settings.Name == ApiAuthenticationSettings.InternalIssuerName &&
            string.Equals(identity.FindFirst("oid")?.Value, _gatewayObjectId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(identity.FindFirst("tid")?.Value, settings.TenantId, StringComparison.OrdinalIgnoreCase) &&
            identity.FindFirst("scp") is null;
    }

    private sealed record BearerValidation(
        TokenValidationResult? Validation,
        TrustedTokenIssuer? Issuer,
        ApiAuthenticationResult? Failure);

    private static BearerValidation Rejected(ApiAuthenticationFailure failure, string? detail = null)
    {
        return new BearerValidation(null, null, Fail(failure, detail));
    }

    /// <summary>Validates one bearer header: signature, issuer, audience and lifetime.</summary>
    private async Task<BearerValidation> ValidateBearerAsync(
        IEnumerable<string>? authorizationHeaderValues,
        CancellationToken cancellationToken)
    {
        var headerValues = authorizationHeaderValues?.ToArray() ?? [];
        if (headerValues.Length == 0)
        {
            return Rejected(ApiAuthenticationFailure.MissingToken);
        }

        if (headerValues.Length > 1)
        {
            return Rejected(ApiAuthenticationFailure.MalformedToken, "multiple Authorization headers");
        }

        var headerValue = headerValues[0].Trim();
        if (!headerValue.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return Rejected(ApiAuthenticationFailure.MissingToken, "Authorization scheme is not Bearer");
        }

        var token = headerValue[BearerPrefix.Length..].Trim();
        if (token.Length == 0 || token.Length > MaxTokenLength || token.Any(char.IsWhiteSpace) || !_handler.CanReadToken(token))
        {
            return Rejected(ApiAuthenticationFailure.MalformedToken, "token is not a compact JWT");
        }

        // The unvalidated issuer is used only to choose which configured issuer to validate
        // against; validation then requires that exact issuer, its audience, and its keys.
        string? unvalidatedIssuer;
        try
        {
            unvalidatedIssuer = new JsonWebToken(token).Issuer;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            // ArgumentException (incl. SecurityTokenMalformedException): bad JSON or a non-string iss.
            // FormatException: segments that pass CanReadToken but are not valid base64url (seen with
            // five-segment, JWE-shaped input). Either way it is the caller's malformed token: 401, not 500.
            return Rejected(ApiAuthenticationFailure.MalformedToken, "token could not be parsed");
        }

        if (string.IsNullOrEmpty(unvalidatedIssuer) ||
            !_issuersByIssuer.TryGetValue(unvalidatedIssuer, out var issuer))
        {
            return Rejected(ApiAuthenticationFailure.UntrustedIssuer);
        }

        var validation = await ValidateAsync(token, issuer, refreshKeys: false, cancellationToken);
        if (validation is { IsValid: false, Exception: SecurityTokenSignatureKeyNotFoundException })
        {
            // Signing keys may have rotated since they were cached; refresh once and retry.
            issuer.SigningKeySource.RequestRefresh();
            validation = await ValidateAsync(token, issuer, refreshKeys: true, cancellationToken);
        }

        if (validation is null)
        {
            return Rejected(ApiAuthenticationFailure.SigningKeysUnavailable, issuer.Settings.Name);
        }

        if (!validation.IsValid)
        {
            // Log the exception type only: IdentityModel messages can contain token content.
            return Rejected(
                ApiAuthenticationFailure.InvalidToken,
                $"{issuer.Settings.Name}: {validation.Exception?.GetType().Name ?? "validation failed"}");
        }

        return new BearerValidation(validation, issuer, null);
    }

    private async Task<TokenValidationResult?> ValidateAsync(
        string token,
        TrustedTokenIssuer issuer,
        bool refreshKeys,
        CancellationToken cancellationToken)
    {
        OpenIdConnectConfiguration configuration;
        try
        {
            configuration = await issuer.SigningKeySource.GetConfigurationAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                "Could not load signing keys for API token issuer '{IssuerName}' (refresh={Refresh}): {ExceptionType}",
                issuer.Settings.Name,
                refreshKeys,
                exception.GetType().Name);
            return null;
        }

        var parameters = new TokenValidationParameters
        {
            ValidIssuer = issuer.Settings.Issuer,
            ValidAudience = issuer.Settings.Audience,
            IssuerSigningKeys = configuration.SigningKeys,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            RequireAudience = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        };

        return await _handler.ValidateTokenAsync(token, parameters);
    }

    private ApiAuthenticationResult CreatePrincipal(TokenValidationResult validation, TrustedTokenIssuerSettings settings, bool viaGateway)
    {
        var identity = validation.ClaimsIdentity;

        var tenantId = identity.FindFirst("tid")?.Value;
        if (!string.Equals(tenantId, settings.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(ApiAuthenticationFailure.InvalidToken, $"{settings.Name}: tid does not match the issuer tenant");
        }

        // Delegated (user) tokens carry scp. App-only tokens carry roles and no scp, and are rejected.
        var scopes = new HashSet<string>(
            (identity.FindFirst("scp")?.Value ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.Ordinal);
        if (!scopes.Contains(_requiredScope))
        {
            return Fail(ApiAuthenticationFailure.MissingScope, settings.Name);
        }

        var clientAppId = identity.FindFirst("azp")?.Value ?? identity.FindFirst("appid")?.Value;
        if (settings.AllowedClientAppIds.Count > 0 &&
            (clientAppId is null || !settings.AllowedClientAppIds.Contains(clientAppId)))
        {
            return Fail(ApiAuthenticationFailure.ClientNotAllowed, settings.Name);
        }

        var principal = new ApiPrincipal(
            settings.Name,
            settings.TenantId,
            identity.FindFirst("oid")?.Value,
            clientAppId,
            scopes,
            identity,
            ReadPermissionAssignments(identity, settings),
            viaGateway);
        return new ApiAuthenticationResult(principal, ApiAuthenticationFailure.None);
    }

    /// <summary>
    /// Parses the <c>permissionAssignments</c> claim (one claim per array item). Only the external
    /// (CIAM) issuer produces it, so it is ignored on staff tokens. Malformed entries are dropped,
    /// never treated as a grant. No configuration is used here: mapping grants to data happens later.
    /// </summary>
    private IReadOnlyList<PermissionAssignment> ReadPermissionAssignments(ClaimsIdentity identity, TrustedTokenIssuerSettings settings)
    {
        if (settings.Name != ApiAuthenticationSettings.ExternalIssuerName)
        {
            return [];
        }

        var assignments = new List<PermissionAssignment>();
        var malformed = 0;
        foreach (var claim in identity.Claims.Where(claim =>
            string.Equals(claim.Type, PermissionAssignment.ClaimType, StringComparison.OrdinalIgnoreCase)))
        {
            if (PermissionAssignment.TryParse(claim.Value, out var assignment))
            {
                assignments.Add(assignment!);
            }
            else
            {
                malformed++;
            }
        }

        if (malformed > 0)
        {
            _logger.LogWarning(
                "Ignored {MalformedCount} malformed permission assignment(s) from issuer '{IssuerName}'.",
                malformed,
                settings.Name);
        }

        return assignments.Distinct().ToArray();
    }

    private static ApiAuthenticationResult Fail(ApiAuthenticationFailure failure, string? detail = null)
    {
        return new ApiAuthenticationResult(null, failure, detail);
    }
}
