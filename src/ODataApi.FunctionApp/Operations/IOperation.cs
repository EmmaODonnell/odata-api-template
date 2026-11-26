using Microsoft.Azure.Functions.Worker.Http;
using ODataApi.FunctionApp.Pipeline;

namespace ODataApi.FunctionApp.Operations;

/// <summary>What dispatch runs for one operationId. <see cref="Pipeline.DispatchStep"/> decides which one.</summary>
public interface IOperation
{
    Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// A hand-written operation: a feature with its own logic (calls another app, several steps, writes).
/// The other kind is service-config: an operation in <c>Config/OData/column-config.json</c> (columns) and <c>Config/OData/request-config.json</c> (request shape), run by the one generic <see cref="Services.OData.ODataQueryService"/>.
/// </summary>
public interface IFeature : IOperation
{
    string OperationId { get; }

    /// <summary>The contract version this code was reviewed against. <c>npm run functions:check</c> fails when the contract changes.</summary>
    string ContractHash { get; }
}
