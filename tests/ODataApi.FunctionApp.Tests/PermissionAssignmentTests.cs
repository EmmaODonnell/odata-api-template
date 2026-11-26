using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using static ODataApi.FunctionApp.Tests.TestAuthorization;

namespace ODataApi.FunctionApp.Tests;

/// <summary>Step 1: the claim is parsed into typed assignments while the principal is built.</summary>
public sealed class PermissionAssignmentTests
{
    private readonly TestTokens _tokens = new();

    [Fact]
    public void Valid_assignment_is_parsed()
    {
        Assert.True(PermissionAssignment.TryParse($"Dataverse|Account|{AccountA.ToUpperInvariant()}|appointments.read", out var assignment));
        Assert.Equal(new PermissionAssignment("Dataverse", "Account", Guid.Parse(AccountA), "appointments.read"), assignment);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Dataverse|Account|appointments.read")]
    [InlineData("Dataverse|Account|2057255e-9550-e511-80c6-0050569d45ae|appointments.read|extra")]
    [InlineData("Dataverse|Account|not-a-guid|appointments.read")]
    [InlineData("Dataverse|Account|00000000-0000-0000-0000-000000000000|appointments.read")]
    [InlineData("Dataverse||2057255e-9550-e511-80c6-0050569d45ae|appointments.read")]
    [InlineData("Dataverse|Account|2057255e-9550-e511-80c6-0050569d45ae|appointments read")]
    [InlineData("Dataverse|Account') or (1 eq 1|2057255e-9550-e511-80c6-0050569d45ae|appointments.read")]
    public void Malformed_assignment_is_rejected(string? value)
    {
        Assert.False(PermissionAssignment.TryParse(value, out _));
    }

    [Theory]
    [InlineData("permissionAssignments")]
    [InlineData("PermissionAssignments")]
    public async Task External_token_assignments_are_parsed_and_malformed_ones_dropped(string claimName)
    {
        var token = _tokens.External(claims => claims[claimName] = new[]
        {
            $"Dataverse|Account|{AccountA}|appointments.read",
            $"Dataverse|Account|{AccountB}|appointments.read",
            "garbage",
        });

        var result = await _tokens.CreateValidator().AuthenticateAsync([$"Bearer {token}"], CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(
            [Guid.Parse(AccountA), Guid.Parse(AccountB)],
            result.Principal!.PermissionAssignments.Select(assignment => assignment.ResourceId).ToArray());
    }

    [Fact]
    public async Task Single_assignment_claim_is_parsed()
    {
        var token = _tokens.External(claims => claims["permissionAssignments"] = $"Dataverse|Account|{AccountA}|appointments.read");

        var result = await _tokens.CreateValidator().AuthenticateAsync([$"Bearer {token}"], CancellationToken.None);

        Assert.Single(result.Principal!.PermissionAssignments);
    }

    [Fact]
    public async Task Staff_token_assignments_are_ignored()
    {
        var token = _tokens.Internal(claims => claims["permissionAssignments"] = new[] { $"Dataverse|Account|{AccountA}|appointments.read" });

        var result = await _tokens.CreateValidator().AuthenticateAsync([$"Bearer {token}"], CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Empty(result.Principal!.PermissionAssignments);
    }
}
