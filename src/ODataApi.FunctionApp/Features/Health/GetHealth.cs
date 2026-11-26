using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.DependencyInjection;
using ODataApi.FunctionApp.Operations;
using ODataApi.FunctionApp.Pipeline;

namespace ODataApi.FunctionApp.Features.Health;

public sealed class GetHealth : IFeature
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string OperationId => "getHealth";

    public string ContractHash => "sha256:2f647c0ec8b8b9933e0aa060bb30748e9f448aaa4eaf1202100b2bef758618f8";

    public async Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken)
    {
        var response = request.HttpRequest.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", "application/json; charset=utf-8");

        await JsonSerializer.SerializeAsync(response.Body, new { status = "ok" }, JsonOptions, cancellationToken);
        return response;
    }
}

public static class HealthFeature
{
    /// <summary>Feature: <c>getHealth</c> answers without calling any backend (and without a token).</summary>
    public static IServiceCollection AddHealthFeature(this IServiceCollection services) =>
        services.AddSingleton<IFeature, GetHealth>();
}
