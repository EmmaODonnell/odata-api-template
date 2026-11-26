using System.Text.Json.Nodes;

namespace ODataApi.FunctionApp.Config;

/// <summary>
/// Reads an operation's two contract sides from <c>Generated/openapi.json</c> (written by <c>npm run functions:generate</c>),
/// with <c>$ref</c> and <c>allOf</c> resolved. They become <c>OperationConfig.Contract</c>:
/// <see cref="ReadRequest"/> → <c>Contract.Request</c>, <see cref="ReadResponse"/> (<c>responses.200 → data → items</c>) → <c>Contract.Response</c>.
/// Everything that reads openapi.json goes through here.
/// </summary>
public static class OpenApiReader
{
    private const int MaxDepth = 8;

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "Generated", "openapi.json");

    public static JsonObject Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"'{path}' (openapi.json) was not found. Run npm run functions:generate.");
        }

        return JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidOperationException($"'{path}' (openapi.json) is not a JSON object.");
    }

    /// <summary>The item shape of <paramref name="operationId"/>'s 200 response (<c>{ data: [ item ] }</c>).</summary>
    public static ContractResponseConfig ReadResponse(JsonObject openApi, string operationId) => new() { Item = ListItem(openApi, operationId) };

    private static ContractObjectShape ListItem(JsonObject openApi, string operationId)
    {
        var operation = FindOperation(openApi, operationId)
            ?? throw Invalid(operationId, "is not an operation in the openApi.");

        var schema = operation["responses"]?["200"]?["content"]?["application/json"]?["schema"] as JsonObject
            ?? throw Invalid(operationId, "has no application/json 200 response in the openApi.");

        var response = Resolve(openApi, schema, operationId);
        var items = Resolve(openApi, response, operationId)["properties"]?["data"]?["items"] as JsonObject
            ?? throw Invalid(operationId, "200 response has no data array of items in the openApi.");

        return ObjectShape(openApi, Resolve(openApi, items, operationId), operationId, depth: 0);
    }

    /// <summary>The query parameters of <paramref name="operationId"/>, by name, with <c>$ref</c>s resolved.</summary>
    public static ContractRequestConfig ReadRequest(JsonObject openApi, string operationId) => new() { Parameters = QueryParameters(openApi, operationId) };

    private static IReadOnlyDictionary<string, ContractParameter> QueryParameters(JsonObject openApi, string operationId)
    {
        var operation = FindOperation(openApi, operationId)
            ?? throw Invalid(operationId, "is not an operation in the openApi.");

        var result = new Dictionary<string, ContractParameter>(StringComparer.Ordinal);
        foreach (var item in operation["parameters"] as JsonArray ?? [])
        {
            if (item is not JsonObject parameter)
            {
                continue;
            }

            if (parameter["$ref"]?.GetValue<string>() is { } reference)
            {
                const string prefix = "#/components/parameters/";
                parameter = reference.StartsWith(prefix, StringComparison.Ordinal) &&
                    openApi["components"]?["parameters"]?[reference[prefix.Length..]] is JsonObject shared
                        ? shared
                        : throw Invalid(operationId, $"references a missing parameter '{reference}'.");
            }

            if (parameter["in"]?.GetValue<string>() != "query" || parameter["name"]?.GetValue<string>() is not { } name)
            {
                continue;
            }

            var schema = parameter["schema"] is JsonObject declared ? Resolve(openApi, declared, operationId) : [];
            result[name] = new ContractParameter(
                name,
                parameter["required"]?.GetValue<bool>() == true,
                TypeOf(schema) == "array",
                (schema["enum"] as JsonArray)?
                    .Select(value => value?.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null)
                    .OfType<string>()
                    .ToArray());
        }

        return result;
    }

    private static JsonObject? FindOperation(JsonObject openApi, string operationId)
    {
        foreach (var (_, pathItem) in openApi["paths"] as JsonObject ?? [])
        {
            foreach (var (_, operation) in pathItem as JsonObject ?? [])
            {
                if (operation is JsonObject candidate &&
                    string.Equals(candidate["operationId"]?.GetValue<string>(), operationId, StringComparison.Ordinal))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static ContractObjectShape ObjectShape(JsonObject openApi, JsonObject schema, string operationId, int depth)
    {
        if (depth > MaxDepth)
        {
            throw Invalid(operationId, $"response schema is nested deeper than {MaxDepth} levels.");
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        var properties = new List<(string Name, JsonObject Schema)>();
        Collect(openApi, schema, operationId, required, properties, depth);

        return new ContractObjectShape(properties
            .Select(property =>
            {
                var type = TypeOf(property.Schema);
                var isObject = type == "object" || property.Schema["properties"] is JsonObject || property.Schema["allOf"] is JsonArray;
                return new ContractProperty(
                    property.Name,
                    required.Contains(property.Name),
                    isObject ? "object" : type,
                    isObject ? ObjectShape(openApi, property.Schema, operationId, depth + 1) : null,
                    type == "array")
                {
                    Enum = (property.Schema["enum"] as JsonArray)?
                        .Select(value => value?.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null)
                        .OfType<string>()
                        .ToArray()
                };
            })
            .ToArray());
    }

    // An object's own properties plus those of each allOf part, in order. A later duplicate name is ignored.
    private static void Collect(
        JsonObject openApi,
        JsonObject schema,
        string operationId,
        HashSet<string> required,
        List<(string Name, JsonObject Schema)> properties,
        int depth)
    {
        schema = Resolve(openApi, schema, operationId);
        foreach (var name in schema["required"] as JsonArray ?? [])
        {
            if (name?.GetValue<string>() is { } value)
            {
                required.Add(value);
            }
        }

        foreach (var (name, propertySchema) in schema["properties"] as JsonObject ?? [])
        {
            if (propertySchema is JsonObject property && properties.TrueForAll(existing => existing.Name != name))
            {
                properties.Add((name, Resolve(openApi, property, operationId)));
            }
        }

        foreach (var part in schema["allOf"] as JsonArray ?? [])
        {
            if (part is JsonObject partSchema && depth <= MaxDepth)
            {
                Collect(openApi, partSchema, operationId, required, properties, depth + 1);
            }
        }
    }

    private static JsonObject Resolve(JsonObject openApi, JsonObject schema, string operationId)
    {
        for (var hops = 0; schema["$ref"]?.GetValue<string>() is { } reference; hops++)
        {
            const string prefix = "#/components/schemas/";
            if (hops > MaxDepth || !reference.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw Invalid(operationId, $"uses an unsupported schema reference '{reference}'.");
            }

            schema = openApi["components"]?["schemas"]?[reference[prefix.Length..]] as JsonObject
                ?? throw Invalid(operationId, $"references a missing schema '{reference}'.");
        }

        return schema;
    }

    // "type": "string" or "type": ["string", "null"] → "string". No type → null (any value accepted).
    private static string? TypeOf(JsonObject schema) => schema["type"] switch
    {
        JsonValue value => value.GetValue<string>(),
        JsonArray values => values.Select(value => value?.GetValue<string>()).FirstOrDefault(value => value is not null and not "null"),
        _ => null
    };

    private static InvalidOperationException Invalid(string operationId, string message) =>
        new($"column-config.json: Operations:{operationId}: '{operationId}' {message}");
}
