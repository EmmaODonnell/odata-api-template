using System.Net;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ODataApi.FunctionApp.Services.OData;
using ODataApi.FunctionApp.Features.Health;
using ODataApi.FunctionApp.Operations;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Services;
using Xunit;
using ODataApi.FunctionApp.Config;

namespace ODataApi.FunctionApp.Tests;

/// <summary>DispatchStep picks what runs each operationId: service-config, a feature, or 501. Inconsistent wiring stops startup.</summary>
public sealed class DispatchStepTests
{
    [Fact]
    public void Shipped_operations_resolve_to_the_right_kind()
    {
        var dispatch = ShippedConfig.Services().GetRequiredService<DispatchStep>();

        Assert.IsType<ODataQueryService>(dispatch.Resolve("listAccounts"));
        Assert.IsType<GetHealth>(dispatch.Resolve("getHealth"));
        Assert.Same(NotImplementedOperation.Instance, dispatch.Resolve("getSomethingNotInTheContract"));
    }

    [Fact]
    public void A_feature_and_a_query_for_the_same_operation_stop_startup()
    {
        var services = ShippedConfig.Services();

        var exception = Assert.Throws<InvalidOperationException>(() => new DispatchStep(
            [new FakeFeature("listAccounts")],
            services.GetRequiredService<ServiceConfig>(),
            services.GetServices<IConfiguredService>(),
            NullLogger<DispatchStep>.Instance));
        Assert.Contains("both a feature and in Config/column-config.json", exception.Message);
    }

    [Fact]
    public void A_system_whose_service_is_not_in_the_basket_stops_startup()
    {
        var services = ShippedConfig.Services();

        var exception = Assert.Throws<InvalidOperationException>(() => new DispatchStep(
            [],
            services.GetRequiredService<ServiceConfig>(),
            [], // no AddODataService()
            NullLogger<DispatchStep>.Instance));
        Assert.Contains("system 'Dataverse' uses service 'OData', which isn't added", exception.Message);
    }

    [Fact]
    public void Two_features_for_one_operation_stop_startup()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new DispatchStep([new FakeFeature("getHealth"), new FakeFeature("getHealth")], NullLogger<DispatchStep>.Instance));
        Assert.Contains("More than one feature", exception.Message);
    }

    private sealed class FakeFeature(string operationId) : IFeature
    {
        public string OperationId => operationId;

        public string ContractHash => string.Empty;

        public Task<HttpResponseData> HandleAsync(ODataApiOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<HttpResponseData>(request.HttpRequest.CreateResponse(HttpStatusCode.OK));
    }
}
