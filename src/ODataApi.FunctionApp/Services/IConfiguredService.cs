using ODataApi.FunctionApp.Operations;

namespace ODataApi.FunctionApp.Services;

/// <summary>
/// A service of service-config: generic code that runs operations from the config, one per protocol (e.g.
/// <see cref="OData.ODataQueryService"/>). A system picks its service by name in <c>Config/OData/request-config.json</c>
/// (<c>Systems:&lt;system&gt;:Service</c>); <see cref="Pipeline.DispatchStep"/> routes each operation in
/// <c>Config/OData/column-config.json</c> to the service its system names. Each service is added in Program.cs (the basket).
/// </summary>
public interface IConfiguredService : IOperation
{
    /// <summary>The name systems use for this service, e.g. <c>OData</c>.</summary>
    string ServiceName { get; }
}
