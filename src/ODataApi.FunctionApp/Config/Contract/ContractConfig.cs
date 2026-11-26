namespace ODataApi.FunctionApp.Config;

// The contract side of an operation: what the API promises, read from Generated/openapi.json at startup by
// OpenApiReader. Never written in config. Mirrors ODataConfig.cs: a request record, a response record, and the
// operation record that holds both.

/// <summary>One property of a contract response object, as the OpenAPI schema defines it.</summary>
public sealed record ContractProperty(string Name, bool Required, string? Type, ContractObjectShape? Object, bool IsArray)
{
    public bool IsLeaf => Object is null && !IsArray;

    /// <summary>The allowed values, when the schema has an <c>enum</c>.</summary>
    public IReadOnlyList<string>? Enum { get; init; }
}

/// <summary>The properties of a contract response object, in schema order.</summary>
public sealed record ContractObjectShape(IReadOnlyList<ContractProperty> Properties);

/// <summary>
/// One query parameter of a contract operation: whether the caller must send it, whether it takes several values
/// (<c>type: array</c>, <c>?accountIds=a&amp;accountIds=b</c>), and its allowed values when the schema has an <c>enum</c>.
/// </summary>
public sealed record ContractParameter(string Name, bool Required, bool IsArray, IReadOnlyList<string>? Enum);

/// <summary>
/// The contract request: the operation's query parameters, by name (required, single or repeated, allowed values).
/// From openapi.json (<see cref="OpenApiReader.ReadRequest"/>).
/// </summary>
public sealed record ContractRequestConfig
{
    public IReadOnlyDictionary<string, ContractParameter> Parameters { get; init; } = new Dictionary<string, ContractParameter>();
}

/// <summary>
/// The contract response: the shape of one item of the 200 response's <c>data</c> array.
/// From openapi.json (<see cref="OpenApiReader.ReadResponse"/>).
/// </summary>
public sealed record ContractResponseConfig
{
    public ContractObjectShape Item { get; init; } = new([]);
}

/// <summary>
/// The contract side of an operation, from openapi.json at startup. Never in JSON config.
/// <see cref="Request"/> → <see cref="ContractRequestConfig"/>, <see cref="Response"/> → <see cref="ContractResponseConfig"/>.
/// </summary>
public sealed record OperationContractConfig
{
    public ContractRequestConfig Request { get; init; } = new();
    public ContractResponseConfig Response { get; init; } = new();
}
