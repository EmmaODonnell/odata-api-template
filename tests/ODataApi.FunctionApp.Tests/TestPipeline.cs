using Microsoft.Extensions.Logging.Abstractions;
using ODataApi.FunctionApp.Security.Authentication;
using ODataApi.FunctionApp.Security.Authorization;
using ODataApi.FunctionApp.Pipeline;
using ODataApi.FunctionApp.Operations;

namespace ODataApi.FunctionApp.Tests;

/// <summary>Builds the real pipeline (authenticate → authorize → dispatch) around test handlers.</summary>
internal static class TestPipeline
{
    public static OperationPipeline Create(
        IEnumerable<IFeature> features,
        ApiTokenValidator tokenValidator,
        ApiAuthorizationPolicy authorization) =>
        new(
            new AuthenticateStep(tokenValidator, NullLogger<AuthenticateStep>.Instance),
            new AuthorizeStep(authorization, NullLogger<AuthorizeStep>.Instance),
            new DispatchStep(features, NullLogger<DispatchStep>.Instance));
}
