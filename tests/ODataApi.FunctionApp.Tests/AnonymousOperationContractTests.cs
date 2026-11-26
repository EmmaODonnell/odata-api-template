using System.Text.Json;
using ODataApi.FunctionApp.Pipeline;
using Xunit;

namespace ODataApi.FunctionApp.Tests;

public sealed class AnonymousOperationContractTests
{
    private static readonly string[] HttpMethods = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

    [Fact]
    public void Anonymous_operations_match_contract_security()
    {
        using var contract = JsonDocument.Parse(File.ReadAllText(FindContract()));
        var root = contract.RootElement;
        var defaultIsAnonymous = !root.TryGetProperty("security", out var defaultSecurity) ||
            defaultSecurity.GetArrayLength() == 0;

        var anonymous = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in root.GetProperty("paths").EnumerateObject())
        {
            foreach (var operation in path.Value.EnumerateObject().Where(item => HttpMethods.Contains(item.Name)))
            {
                var isAnonymous = operation.Value.TryGetProperty("security", out var security)
                    ? security.GetArrayLength() == 0
                    : defaultIsAnonymous;
                if (isAnonymous)
                {
                    anonymous.Add(operation.Value.GetProperty("operationId").GetString()!);
                }
            }
        }

        Assert.Equal(anonymous, new SortedSet<string>(AuthenticateStep.AnonymousOperationIds, StringComparer.OrdinalIgnoreCase));
    }

    private static string FindContract()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "src",
                "ODataApi.FunctionApp",
                "Generated",
                "openapi.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("Generated/openapi.json was not found above the test output directory.");
    }
}
