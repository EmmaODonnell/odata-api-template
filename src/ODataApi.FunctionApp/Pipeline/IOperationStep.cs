using Microsoft.Azure.Functions.Worker.Http;

namespace ODataApi.FunctionApp.Pipeline;

/// <summary>Runs the rest of the pipeline.</summary>
public delegate Task<HttpResponseData> OperationStepDelegate(ODataApiOperationRequest request, CancellationToken cancellationToken);

/// <summary>
/// One rule every request passes through. A step either answers the request itself (e.g. 401)
/// or calls <c>next</c>. Steps share state only through the request (principal, authorization scope).
/// </summary>
public interface IOperationStep
{
    Task<HttpResponseData> InvokeAsync(ODataApiOperationRequest request, OperationStepDelegate next, CancellationToken cancellationToken);
}
