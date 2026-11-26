namespace ODataApi.FunctionApp.Contract;

/// <summary>The contract's list envelope, shared by every list operation: <c>{ data, pagination }</c>.</summary>
public sealed class ListResponse<TItem>
{
    public required IReadOnlyList<TItem> Data { get; init; }

    public required ListPagination Pagination { get; init; }
}

public sealed class ListPagination
{
    public required int Page { get; init; }

    public required int PageSize { get; init; }

    public required int TotalItems { get; init; }

    public required int TotalPages { get; init; }
}
