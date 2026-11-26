using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Mapping;

/// <summary>
/// Step 7 of <see cref="ODataQueryService"/>: one Dataverse row → one contract item, using the operation's
/// <see cref="ODataResponseConfig.Select"/> and <see cref="ODataResponseConfig.Fallback"/> (column-config.json), its
/// <see cref="ODataResponseConfig.Transform"/> and <see cref="ODataResponseConfig.Default"/> and the operation's
/// <see cref="OperationConfig.Values"/> (mapping-config.json; <see cref="MapContractToOData"/> uses the same Values the
/// other way), shaped by the contract item (<see cref="OperationContractConfig.Response"/>). No code per operation:
/// the item is built from the contract's item shape, field by field.
/// <list type="bullet">
/// <item>A required field Dataverse returns empty, a value of the wrong JSON type, or a Dataverse value not listed under <c>Values</c>
/// → <see cref="JsonException"/> (the service answers 502, without echoing Dataverse values).</item>
/// <item>Empty fields and empty objects are left out; an object with only some of its required fields fails, unless it is
/// listed under <c>LeaveOutIfIncomplete</c>.</item>
/// </list>
/// The config was checked against the contract at startup (<see cref="ValidateConfig"/>), so this only reads it.
/// </summary>
public static class MapODataToContract
{
    /// <summary>One Dataverse row → one contract item.</summary>
    public static JsonObject Response(OperationConfig operation, JsonElement row) =>
        Build(operation, row, operation.Contract.Response.Item, prefix: "", leaveOutIfIncomplete: false)
            ?? throw new JsonException("Dataverse row has none of the mapped columns.");

    // An object with no values at all is absent (null): the caller decides whether that's allowed. An object with some
    // values must have all its required ones, so an optional object (e.g. an address Dataverse didn't expand) is left out,
    // while a half-filled one fails, or is left out too when the config says LeaveOutIfIncomplete.
    private static JsonObject? Build(OperationConfig operation, JsonElement row, ContractObjectShape shape, string prefix, bool leaveOutIfIncomplete)
    {
        var item = new JsonObject();
        string? missingRequired = null;
        foreach (var property in shape.Properties)
        {
            var path = prefix + property.Name;
            JsonNode? value = property.Object is { } child
                ? Build(operation, row, child, path + ".", operation.OData.Response.LeaveOutIfIncomplete.Contains(path, StringComparer.Ordinal))
                : operation.OData.Response.Select.ContainsKey(path) ? Read(row, operation, property, path) : null;

            if (value is null)
            {
                missingRequired ??= property.Required || operation.OData.Response.RequiredFields.Contains(path, StringComparer.Ordinal) ? path : null;
                continue;
            }

            item[property.Name] = value;
        }

        if (item.Count == 0 || (missingRequired is not null && leaveOutIfIncomplete))
        {
            return null;
        }

        return missingRequired is null
            ? item
            : throw new JsonException($"Dataverse row is missing '{missingRequired}', which is required.");
    }

    // Find the value (the Select column, then its Fallback columns) → convert it (Values, or Transform, or a type check) → else Default.
    private static JsonNode? Read(JsonElement row, OperationConfig operation, ContractProperty property, string path)
    {
        var value = FirstWithValue(row, ColumnsOf(operation, path));
        JsonNode? result = value is not { } found ? null
            : operation.Values.TryGetValue(path, out var values) ? JsonValue.Create(Translate(found, values, path))
            : operation.OData.Response.Transform.TryGetValue(path, out var transform) ? Transform(found, transform, path)
            : TypeChecked(found, property, path);

        return result ?? (operation.OData.Response.Default.TryGetValue(path, out var fallback) ? JsonValue.Create(fallback) : null);
    }

    private static IReadOnlyList<string> ColumnsOf(OperationConfig operation, string path) =>
        operation.OData.Response.Fallback.TryGetValue(path, out var fallback) ? [operation.OData.Response.Select[path], .. fallback] : [operation.OData.Response.Select[path]];

    // The first Dataverse field that has a value. Null, a missing field and a blank string all count as no value.
    private static JsonElement? FirstWithValue(JsonElement row, IReadOnlyList<string> columnPaths)
    {
        foreach (var columnPath in columnPaths)
        {
            var value = row;
            var found = true;
            foreach (var segment in columnPath.Split('/'))
            {
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
                {
                    found = false;
                    break;
                }
            }

            if (found &&
                value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
                !(value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())))
            {
                return value;
            }
        }

        return null;
    }

    // A Dataverse choice code → the API value whose codes include it (the Values table read backwards).
    private static string Translate(JsonElement value, IReadOnlyDictionary<string, int[]> values, string path)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var code))
        {
            throw new JsonException($"Dataverse value for '{path}' is not a choice code.");
        }

        foreach (var (apiValue, codes) in values)
        {
            if (codes.Contains(code))
            {
                return apiValue;
            }
        }

        throw new JsonException($"Dataverse value for '{path}' is not listed under its Values.");
    }

    private static JsonNode? Transform(JsonElement value, string transform, string path) => transform switch
    {
        ColumnTransforms.CountryCode when value.ValueKind == JsonValueKind.String =>
            CountryCodeFromName(value.GetString()) is { } code ? JsonValue.Create(code) : null,
        ColumnTransforms.CountryCode => throw new JsonException($"Dataverse value for '{path}' is not a country name."),
        _ => throw new JsonException($"'{path}' uses an unknown transform.")
    };

    private static JsonNode TypeChecked(JsonElement value, ContractProperty property, string path)
    {
        var matches = property.Type switch
        {
            "string" => value.ValueKind == JsonValueKind.String,
            "number" or "integer" => value.ValueKind == JsonValueKind.Number,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => true
        };

        return matches
            ? JsonValue.Create(value.Clone())!
            : throw new JsonException($"Dataverse value for '{path}' is not a contract {property.Type}.");
    }

    // ── Transform "CountryCode": country name → ISO 3166 two-letter code, from .NET's region data (English and native
    //    names). A name that two regions share, or no region has, gives null. ──
    private static readonly IReadOnlyDictionary<string, string> CountryCodesByName = BuildCountryCodes();

    private static string? CountryCodeFromName(string? countryName) =>
        !string.IsNullOrWhiteSpace(countryName) && CountryCodesByName.TryGetValue(countryName.Trim(), out var code) ? code : null;

    private static IReadOnlyDictionary<string, string> BuildCountryCodes()
    {
        var codesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguousNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            var region = new RegionInfo(culture.Name);
            foreach (var name in new[] { region.EnglishName, region.NativeName })
            {
                if (string.IsNullOrWhiteSpace(name) || ambiguousNames.Contains(name))
                {
                    continue;
                }

                if (codesByName.TryGetValue(name, out var existingCode) &&
                    !string.Equals(existingCode, region.TwoLetterISORegionName, StringComparison.OrdinalIgnoreCase))
                {
                    codesByName.Remove(name);
                    ambiguousNames.Add(name);
                    continue;
                }

                codesByName[name] = region.TwoLetterISORegionName;
            }
        }

        return codesByName;
    }
}
