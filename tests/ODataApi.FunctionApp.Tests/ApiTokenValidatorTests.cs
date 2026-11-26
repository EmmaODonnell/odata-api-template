using System.Net;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ODataApi.FunctionApp.Security.Authentication;
using Xunit;
using static ODataApi.FunctionApp.Tests.TestTokens;

namespace ODataApi.FunctionApp.Tests;

public sealed class ApiTokenValidatorTests
{
    private readonly TestTokens _tokens = new();

    private static Task<ApiAuthenticationResult> Authenticate(ApiTokenValidator validator, string? token)
    {
        return validator.AuthenticateAsync(token is null ? null : [$"Bearer {token}"], CancellationToken.None);
    }

    [Fact]
    public async Task Internal_token_is_accepted()
    {
        var result = await Authenticate(_tokens.CreateValidator(), _tokens.Internal());

        Assert.True(result.Succeeded);
        Assert.Equal("internal", result.Principal!.IssuerName);
        Assert.False(result.Principal.IsExternal);
        Assert.Equal(InternalTenantId, result.Principal.TenantId);
        Assert.Equal(CallerAppId, result.Principal.ClientAppId);
        Assert.True(result.Principal.HasScope("access_as_user"));
        Assert.Equal("user@example.test", result.Principal.Email);
    }

    [Fact]
    public async Task External_token_is_accepted()
    {
        var result = await Authenticate(_tokens.CreateValidator(), _tokens.External());

        Assert.True(result.Succeeded);
        Assert.True(result.Principal!.IsExternal);
        Assert.Equal(ExternalTenantId, result.Principal.TenantId);
    }

    [Fact]
    public async Task Bearer_scheme_is_case_insensitive()
    {
        var result = await _tokens.CreateValidator()
            .AuthenticateAsync([$"bearer {_tokens.Internal()}"], CancellationToken.None);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task Missing_header_is_401()
    {
        var result = await Authenticate(_tokens.CreateValidator(), null);

        Assert.Equal(ApiAuthenticationFailure.MissingToken, result.Failure);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
    }

    [Theory]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Bearer not-a-jwt")]
    [InlineData("Bearer a.b c.d")]
    public async Task Malformed_header_is_401(string header)
    {
        var result = await _tokens.CreateValidator().AuthenticateAsync([header], CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
    }

    [Theory]
    [InlineData("""{"alg":"RS256"}""", """{"iss":123}""", "sig")]                 // iss not a string
    [InlineData("""{"alg":"RS256"}""", """{"iss":["a","b"]}""", "sig")]           // iss is an array
    [InlineData("""{"alg":"RS256"}""", "not json", "sig")]                         // payload not JSON
    [InlineData("""{"alg":"RSA-OAEP","enc":"A256GCM"}""", "a", "b.c.d")]           // JWE-shaped, invalid base64url
    public async Task Unparseable_token_is_401_not_an_exception(string header, string payload, string rest)
    {
        static string Encode(string value) => Base64UrlEncoder.Encode(System.Text.Encoding.UTF8.GetBytes(value));
        var token = rest == "b.c.d"
            ? $"{Encode(header)}.{payload}.{rest}"
            : $"{Encode(header)}.{Encode(payload)}.{rest}";

        var result = await Authenticate(_tokens.CreateValidator(), token);

        Assert.Equal(ApiAuthenticationFailure.MalformedToken, result.Failure);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
    }

    [Fact]
    public async Task Multiple_authorization_headers_are_rejected()
    {
        var token = _tokens.Internal();
        var result = await _tokens.CreateValidator()
            .AuthenticateAsync([$"Bearer {token}", $"Bearer {token}"], CancellationToken.None);

        Assert.Equal(ApiAuthenticationFailure.MalformedToken, result.Failure);
    }

    [Fact]
    public async Task Oversized_token_is_rejected_before_parsing()
    {
        var token = new string('a', ApiTokenValidator.MaxTokenLength + 1);

        var result = await Authenticate(_tokens.CreateValidator(), token);

        Assert.Equal(ApiAuthenticationFailure.MalformedToken, result.Failure);
    }

    [Fact]
    public async Task Unknown_issuer_is_rejected()
    {
        var otherTenant = "99999999-9999-9999-9999-999999999999";
        var token = Create(
            $"https://login.microsoftonline.com/{otherTenant}/v2.0",
            InternalClientId,
            otherTenant,
            _tokens.InternalKey);

        var result = await Authenticate(_tokens.CreateValidator(), token);

        Assert.Equal(ApiAuthenticationFailure.UntrustedIssuer, result.Failure);
    }

    [Fact]
    public async Task Internal_issuer_with_external_audience_is_rejected()
    {
        var token = Create(InternalIssuer, ExternalClientId, InternalTenantId, _tokens.InternalKey);

        var result = await Authenticate(_tokens.CreateValidator(), token);

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task External_issuer_with_internal_audience_is_rejected()
    {
        var token = Create(ExternalIssuer, InternalClientId, ExternalTenantId, _tokens.ExternalKey);

        var result = await Authenticate(_tokens.CreateValidator(), token);

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task External_issuer_signed_with_internal_key_is_rejected()
    {
        var result = await Authenticate(_tokens.CreateValidator(), _tokens.External(key: _tokens.InternalKey));

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task Token_signed_with_unknown_key_is_rejected()
    {
        var attackerKey = new RsaSecurityKey(System.Security.Cryptography.RSA.Create(2048)) { KeyId = "internal-key" };

        var result = await Authenticate(_tokens.CreateValidator(), _tokens.Internal(key: attackerKey));

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task Unsigned_alg_none_token_is_rejected()
    {
        var token = Unsigned(InternalIssuer, InternalClientId, InternalTenantId);

        var result = await Authenticate(_tokens.CreateValidator(), token);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
    }

    [Fact]
    public async Task Tampered_payload_is_rejected()
    {
        var original = _tokens.Internal(claims => claims["scp"] = "other_scope").Split('.');
        var donor = _tokens.Internal().Split('.');
        var tampered = $"{original[0]}.{donor[1]}.{original[2]}";

        var result = await Authenticate(_tokens.CreateValidator(), tampered);

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task Expired_token_is_rejected()
    {
        var result = await Authenticate(
            _tokens.CreateValidator(),
            _tokens.Internal(expires: DateTime.UtcNow.AddMinutes(-10)));

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Fact]
    public async Task Tenant_claim_must_match_issuer_tenant()
    {
        var result = await Authenticate(
            _tokens.CreateValidator(),
            _tokens.Internal(claims => claims["tid"] = ExternalTenantId));

        Assert.Equal(ApiAuthenticationFailure.InvalidToken, result.Failure);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("User.Read")]
    [InlineData("access_as_user_extra")]
    [InlineData("ACCESS_AS_USER")]
    public async Task Missing_delegated_scope_is_403(string? scope)
    {
        var token = _tokens.External(claims =>
        {
            if (scope is null)
            {
                claims.Remove("scp");
                claims["roles"] = new[] { "access_as_user" };
            }
            else
            {
                claims["scp"] = scope;
            }
        });

        var result = await Authenticate(_tokens.CreateValidator(), token);

        Assert.Equal(ApiAuthenticationFailure.MissingScope, result.Failure);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
    }

    [Fact]
    public async Task Required_scope_among_others_is_accepted()
    {
        var result = await Authenticate(
            _tokens.CreateValidator(),
            _tokens.Internal(claims => claims["scp"] = "User.Read access_as_user"));

        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task Client_allowlist_is_enforced_per_issuer()
    {
        var validator = _tokens.CreateValidator(
            BothIssuersConfiguration(("Auth:External:AllowedClientAppIds", "22222222-2222-2222-2222-222222222222")));

        var external = await Authenticate(validator, _tokens.External());
        var @internal = await Authenticate(validator, _tokens.Internal());

        Assert.Equal(ApiAuthenticationFailure.ClientNotAllowed, external.Failure);
        Assert.Equal(HttpStatusCode.Forbidden, external.StatusCode);
        Assert.True(@internal.Succeeded);
    }

    [Fact]
    public async Task Client_allowlist_accepts_v1_appid()
    {
        var validator = _tokens.CreateValidator(
            BothIssuersConfiguration(("Auth:Internal:AllowedClientAppIds", CallerAppId)));

        var result = await Authenticate(validator, _tokens.Internal(claims =>
        {
            claims.Remove("azp");
            claims["appid"] = CallerAppId;
        }));

        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task Rotated_signing_key_is_picked_up_after_refresh()
    {
        var rotatedKey = new RsaSecurityKey(System.Security.Cryptography.RSA.Create(2048)) { KeyId = "rotated-key" };
        var keys = new RotatingKeys(_tokens.InternalKey, rotatedKey);
        var validator = _tokens.CreateValidator(internalKeys: keys);

        var result = await Authenticate(validator, _tokens.Internal(key: rotatedKey));

        Assert.True(result.Succeeded);
        Assert.Equal(1, keys.RefreshRequests);
    }

    [Fact]
    public async Task Unavailable_signing_keys_fail_closed_with_503()
    {
        var validator = _tokens.CreateValidator(externalKeys: new FailingKeys());

        var result = await Authenticate(validator, _tokens.External());

        Assert.Equal(ApiAuthenticationFailure.SigningKeysUnavailable, result.Failure);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
    }

    [Fact]
    public async Task Only_configured_issuers_are_trusted()
    {
        var internalOnly = _tokens.CreateValidator(Configuration(
            ("Auth:Internal:TenantId", InternalTenantId),
            ("Auth:Internal:ClientId", InternalClientId)));

        var result = await Authenticate(internalOnly, _tokens.External());

        Assert.Equal(ApiAuthenticationFailure.UntrustedIssuer, result.Failure);
    }

    private sealed class RotatingKeys(SecurityKey before, SecurityKey after) : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public int RefreshRequests { get; private set; }

        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
        {
            var configuration = new OpenIdConnectConfiguration();
            configuration.SigningKeys.Add(RefreshRequests == 0 ? before : after);
            return Task.FromResult(configuration);
        }

        public void RequestRefresh() => RefreshRequests++;
    }

    private sealed class FailingKeys : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
        {
            throw new InvalidOperationException("metadata endpoint unreachable");
        }

        public void RequestRefresh()
        {
        }
    }
}
