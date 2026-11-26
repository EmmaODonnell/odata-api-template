# ODataApi.FunctionApp

The Azure Functions app. See the [repo README](../../README.md), [how it works](../../docs/how-it-works.md) and [adding an operation](../../docs/adding-an-operation.md).

| Folder | Holds | Owner |
| --- | --- | --- |
| `Generated/` | `openapi.json` → `operations.json` → `OperationFunctions.g.cs` | The generator. Never hand-edit. |
| `Config/` | Startup: `ServiceConfig.cs` joins the two sides, `ValidateConfig.cs` proves them. `Contract/` = the API's side (read from openapi.json); `OData/` = the OData side (three JSON files and their records) | People |
| `Mapping/` | Per call: `MapContractToOData` (query string → OData values), `MapODataToContract` (OData row → contract item) | People |
| `Services/OData/` | `ODataQueryService` (runs a configured operation), `ODataQueryBuilder` (builds the URL) | People |
| `Pipeline/` | `OperationPipeline` and its steps | People |
| `Operations/` | `IOperation`, `IFeature`, the 501 answer, feature registration | People |
| `Features/` | Hand-written operations, one folder each | People |
| `Security/` | Authentication and authorization | People |
| `Contract/` | Response and error shapes the contract defines | People |

```bash
npm run functions:generate   # refresh Generated/ from openapi/odata-api.yaml
npm run functions:check      # Generated/ matches the contract; hashes match
dotnet build                 # also runs the check
```
