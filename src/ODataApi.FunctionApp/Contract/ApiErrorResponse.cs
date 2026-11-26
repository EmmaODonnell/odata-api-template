using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker.Http;
using ODataApi.FunctionApp.Pipeline;

namespace ODataApi.FunctionApp.Contract;

/// <summary>Writes the contract's error body <c>{ code, message, correlationId }</c>. Used by every step and executor.</summary>
public static class ApiErrorResponse
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<HttpResponseData> CreateAsync(
        HttpRequestData request,
        string correlationId,
        HttpStatusCode statusCode,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        var response = request.CreateResponse(statusCode);
        response.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await JsonSerializer.SerializeAsync(response.Body, new ODataApiError(code, message, correlationId), JsonOptions, cancellationToken);
        return response;
    }

    public static Task<HttpResponseData> CreateAsync(
        ODataApiOperationRequest request,
        HttpStatusCode statusCode,
        string code,
        string message,
        CancellationToken cancellationToken) =>
        CreateAsync(request.HttpRequest, request.CorrelationId, statusCode, code, message, cancellationToken);
}
