using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Services.OData;
using Xunit;
using ODataApi.FunctionApp.Operations;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Config;
using ODataApi.FunctionApp.Mapping;

namespace ODataApi.FunctionApp.Tests;

/// <summary>Keeps request-config.json and column-config.json valid and consistent with each other, the contract and the handlers.</summary>
public sealed class QueryConfigContractTests
{
    [Fact]
    public void Shipped_query_config_is_valid()
    {
        var config = ShippedConfig.Load();

        Assert.Equal(["listAccounts", "listContacts", "listTasks"], config.ServiceOperations.Select(pair => pair.Key).Order());
    }

    [Fact]
    public void Every_configured_parameter_is_a_contract_query_parameter_of_its_operation()
    {
        var contractParameters = ContractQueryParameters();

        Assert.All(ShippedConfig.Load().Operations, query =>
        {
            Assert.True(contractParameters.TryGetValue(query.Key, out var parameters), $"{query.Key} is not a contract operation.");
            Assert.All(query.Value.OData.Request.Filter.Keys, name => Assert.True(
                parameters!.Contains(name),
                $"{query.Key} configures '{name}', which the contract doesn't define."));
        });
    }

    [Fact]
    public void Every_contract_parameter_marked_required_is_required_of_callers()
    {
        // Required comes from the contract (OperationConfig.Parameters), not from config.
        var required = ContractQueryParameters(requiredOnly: true);

        Assert.All(ShippedConfig.Load().ServiceOperations, query =>
            Assert.All(required[query.Key], name => Assert.Equal(
                $"{name} is required.",
                MapContractToOData.Request(query.Value, new System.Collections.Specialized.NameValueCollection()).Problem)));
    }

    [Fact]
    public void Every_configured_query_runs_as_a_dataverse_query_that_applies_the_scope()
    {
        var dispatch = ShippedConfig.Services().GetRequiredService<DispatchStep>();

        Assert.All(ShippedConfig.Load().ServiceOperations, configured =>
        {
            var operation = dispatch.Resolve(configured.Key);
            Assert.IsType<ODataQueryService>(operation);
            Assert.IsAssignableFrom<IAppliesAuthorizationScope>(operation);
        });
    }

    [Fact]
    public void Every_configured_query_declares_its_contract_hash()
    {
        Assert.All(ShippedConfig.Load().ServiceOperations, columns => Assert.False(
            string.IsNullOrEmpty(columns.Value.ContractHash),
            $"{columns.Key} has no ContractHash in Config/OData/column-config.json."));
    }

    [Theory]
    [InlineData("ServiceConfig:Operations:listX:System", "missing", "request-config.json: Operations:listX:System 'missing' is not defined under Systems")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:OrderBy:0", "createdon sideways", "must be '<field>'")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:MaxRows", "6000", "MaxRows must be between")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:Filter:page", "subject eq {text}", "page and pageSize are built in")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:Filter:q", "name eq {regex}", "must use exactly one of {guid}, {text}, {day}, {nextDay}, {code}")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:Filter:q", "a eq {guid} or b eq {text}", "must use exactly one of")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:Filter:q", "name eq 'x'", "must use exactly one of")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:Filter:q", " name eq {text}", "spaces before or after")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:Filter:q", "statecode eq {code}", "mapping-config.json: Operations:listX:Values: 'q' uses {code}")]
    [InlineData("ServiceConfig:Operations:listX:Values:nope:a:0", "1", "'nope' is not a Filter parameter or a Select field")]
    [InlineData("ServiceConfig:Operations:listX:OData:Response:Fallback:nope:0", "x", "'nope' is not under Select")]
    [InlineData("ServiceConfig:Operations:listX:OData:Request:Filter:q", "name eq '{text}'", "write {text} without quotes")]
    [InlineData("ServiceConfig:Operations:listX:Filtr:q", "name eq {text}", "'Filtr'")] // a typo: unknown keys are errors
    [InlineData("ServiceConfig:Operations:listX:OData:Response:Select:subject", "name; drop", "must be an OData field name")]
    [InlineData("ServiceConfig:Operations:listX:OData:Response:Select:subject", "", "must name a Dataverse field")]
    [InlineData("ServiceConfig:Operations:listX:Expand", "owninguser($select=fullname)", "'Expand'")]
    [InlineData("ServiceConfig:Operations:listX:Contract:Request:q:Name", "q", "Contract comes from openapi.json")] // loaded, never written
    [InlineData("ServiceConfig:Operations:listY:OData:Response:Select:subject", "subject", "request-config.json: Operations:listY:System is required. Is listY in request-config.json?")]
    public void Invalid_config_stops_startup(string key, string value, string expectedMessage)
    {
        var configuration = TestAuthorization.Configuration(
        [
            ("ServiceConfig:Operations:listX:System", "Dataverse"),
            ("ServiceConfig:Operations:listX:OData:Request:EntitySet", "appointments"),
            ("ServiceConfig:Operations:listX:Scope:Account", "_regardingobjectid_value"),
            ("ServiceConfig:Operations:listX:OData:Response:Select:subject", "subject"),
            (key, value),
        ]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ServiceConfig.Load(configuration, ShippedConfig.OpenApiPath));
        Assert.Contains(expectedMessage, exception.Message);
    }

    [Theory]
    [InlineData("ServiceConfig:Operations:listTasks:Values:state:done:0", "1", "code 1 is listed under both 'closed' and 'done'")]
    [InlineData("ServiceConfig:Operations:listTasks:Values:state:done:0", "9", "'state' produces 'done', which the contract doesn't allow")]
    [InlineData("ServiceConfig:Operations:listTasks:OData:Request:Filter:sort", "statecode eq {code}", "'sort' uses {code}")]
    [InlineData("ServiceConfig:Operations:listTasks:OData:Request:Filter:colour", "x eq {text}", "'colour' is not a query parameter of listTasks in the contract")]
    [InlineData("ServiceConfig:Operations:listTasks:OData:Response:Transform:taskId", "Upper", "is not one of CountryCode")]
    [InlineData("ServiceConfig:Operations:listTasks:OData:Response:Default:nope", "x", "OData:Response:Default: 'nope' is not under Select")]
    [InlineData("ServiceConfig:Operations:listTasks:OData:Response:RequiredFields:0", "nope", "OData:Response:RequiredFields: 'nope' is not under Select")]
    public void A_mapping_that_does_not_fit_stops_startup(string key, string value, string expectedMessage)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ShippedConfig.Load((key, value)));
        Assert.Contains(expectedMessage, exception.Message);
    }

    [Fact]
    public void Filter_for_an_operation_without_select_is_a_config_error()
    {
        // TestAuthorization's listAppointments has Permissions but no Select: a filter on it would never run.
        var configuration = TestAuthorization.Configuration([("ServiceConfig:Operations:listAppointments:OData:Request:OrderBy:0", "subject")]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ServiceConfig.Load(configuration, ShippedConfig.OpenApiPath));
        Assert.Contains("listAppointments has Filter or OrderBy, but no Select in column-config.json", exception.Message);
    }

    private static Dictionary<string, HashSet<string>> ContractQueryParameters(bool requiredOnly = false)
    {
        using var contract = JsonDocument.Parse(File.ReadAllText(Path.Combine(ShippedConfig.TemplateDirectory, "Generated", "openapi.json")));
        var shared = contract.RootElement.GetProperty("components").GetProperty("parameters");
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in contract.RootElement.GetProperty("paths").EnumerateObject())
        {
            foreach (var operation in path.Value.EnumerateObject().Where(o => o.Value.ValueKind == JsonValueKind.Object && o.Value.TryGetProperty("operationId", out _)))
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                if (operation.Value.TryGetProperty("parameters", out var parameters))
                {
                    foreach (var reference in parameters.EnumerateArray())
                    {
                        var parameter = reference.TryGetProperty("$ref", out var refValue)
                            ? shared.GetProperty(refValue.GetString()!.Split('/')[^1])
                            : reference;
                        var isRequired = parameter.TryGetProperty("required", out var requiredValue) && requiredValue.GetBoolean();
                        if (parameter.GetProperty("in").GetString() == "query" && (!requiredOnly || isRequired))
                        {
                            names.Add(parameter.GetProperty("name").GetString()!);
                        }
                    }
                }

                result[operation.Value.GetProperty("operationId").GetString()!] = names;
            }
        }

        return result;
    }
}

/// <summary>The configuration files shipped in the Function package.</summary>
internal static class ShippedConfig
{
    public static readonly string TemplateDirectory = FindTemplateDirectory();

    public static readonly string OpenApiPath = Path.Combine(TemplateDirectory, "Generated", "openapi.json");

    /// <summary>The shipped JSON (all three files) with changes: a value sets that key, null removes it.</summary>
    public static IConfiguration Configuration(params (string Key, string? Value)[] extra)
    {
        var builder = new ConfigurationBuilder();
        foreach (var file in ServiceConfig.FileNames)
        {
            builder.AddJsonFile(Path.Combine(TemplateDirectory, ServiceConfig.FileFolder, file));
        }

        var values = builder
            .Build()
            .AsEnumerable()
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in extra)
        {
            if (value is null)
            {
                values.Remove(key);
            }
            else
            {
                values[key] = value;
            }
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    /// <summary>The services as Program.cs wires them, over the shipped config.</summary>
    public static ServiceProvider Services()
    {
        var configuration = Configuration(
            ("Auth:Internal:TenantId", "11111111-1111-1111-1111-111111111111"),
            ("Auth:Internal:ClientId", "22222222-2222-2222-2222-222222222222"));
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(configuration)
            .AddSingleton<HttpClient>()
            .AddODataApiConfig(configuration, OpenApiPath)
            .AddODataApiAuthentication(configuration)
            .AddODataApiAuthorization()
            .AddODataService()
            .AddODataApiFeatures()
            .AddODataApiPipeline()
            .BuildServiceProvider();
    }

    /// <summary>The shipped service config (the three files, merged), with changes.</summary>
    public static ServiceConfig Load(params (string Key, string? Value)[] extra) => ServiceConfig.Load(Configuration(extra), OpenApiPath);

    private static string FindTemplateDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "ODataApi.FunctionApp");
            if (File.Exists(Path.Combine(candidate, ServiceConfig.FileFolder, ServiceConfig.ColumnFileName)))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("src/ODataApi.FunctionApp was not found above the test output directory.");
    }
}
