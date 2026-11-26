using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authorization;
using Xunit;
using ODataApi.FunctionApp.Operations;
using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Tests;

/// <summary>Keeps the shipped request-config.json consistent with the contract and the handlers.</summary>
public sealed class AuthorizationConfigContractTests
{
    private static readonly string TemplateDirectory = ShippedConfig.TemplateDirectory;

    private static ServiceConfig LoadShippedSettings() => ShippedConfig.Load();

    [Fact]
    public void Shipped_authorization_config_is_valid()
    {
        var settings = LoadShippedSettings();

        Assert.Contains("external", settings.EnforcedIssuers);
        Assert.NotEmpty(settings.Operations);
    }

    [Fact]
    public void Every_policy_names_a_contract_operation()
    {
        using var contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(TemplateDirectory, "Generated", "openapi.json")));
        var operationIds = contract.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(operation => operation.Value.ValueKind == JsonValueKind.Object && operation.Value.TryGetProperty("operationId", out _))
            .Select(operation => operation.Value.GetProperty("operationId").GetString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.All(LoadShippedSettings().Operations.Keys, operationId => Assert.Contains(operationId, operationIds));
    }

    [Fact]
    public void Every_policy_operation_applies_the_scope()
    {
        var dispatch = ShippedConfig.Services().GetRequiredService<DispatchStep>();

        var withPermissions = LoadShippedSettings().Operations.Where(pair => pair.Value.Permissions.Length > 0).Select(pair => pair.Key);

        Assert.All(withPermissions, operationId => Assert.True(
            dispatch.Resolve(operationId) is IAppliesAuthorizationScope,
            $"{operationId} has an authorization policy, but what runs it does not apply the scope."));
    }
}
