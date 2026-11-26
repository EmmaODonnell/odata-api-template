# OData API Template

A contract-first template for REST APIs over **Dynamics 365 / Dataverse** (or any OData v4 source), on .NET 10 isolated Azure Functions.

You write two things, and the template does the rest:

1. **The contract**: `openapi/odata-api.yaml`, the API your callers see.
2. **The config**: three JSON files that say which OData rows, columns and values answer each operation.

No per-endpoint controllers, DTOs or mappers. A list endpoint is about 30 lines of JSON, and the app refuses to start if that JSON doesn't fit the contract.

```text
openapi/odata-api.yaml ──npm run functions:generate──► Generated/  (openapi.json · operations.json · OperationFunctions.g.cs)
                                                           │
request ─► Function (generated) ─► Pipeline: Authenticate → Authorize → Dispatch
                                                                          ├─ service-config ─► ODataQueryService ─► Dataverse
                                                                          ├─ feature        ─► your hand-written class
                                                                          └─ neither        ─► 501 (or the contract example in demo mode)
```

## Three ideas

| Idea | What it means here | Where |
| --- | --- | --- |
| **Contract-first** | The OpenAPI file is the single source of truth. Endpoints, routes and response shapes are generated or read from it, never restated. | `openapi/`, `Generated/` |
| **Pipeline** | Every operation runs the same steps: authenticate, authorize, dispatch. Cross-cutting rules live in one place. | `Pipeline/` |
| **Service-config** | Read operations are data, not code: config says which entity, filters, columns and value maps; one generic service runs them all. | `Config/`, `Services/OData/` |

More: [how it works](docs/how-it-works.md) · [adding an operation](docs/adding-an-operation.md).

## Quick start

```bash
npm install
npm run functions:generate     # contract → Generated/
npm run validate               # contract check + all tests; no Azure needed
```

To run it (`cd src/ODataApi.FunctionApp && func start`), first fill `local.settings.json`:

| Settings | What | Needed for |
| --- | --- | --- |
| `Auth__Internal__TenantId`, `Auth__Internal__ClientId` (and/or `Auth__External__*`) | Your API's Entra app registration, exposing `access_as_user` | Starting the host: it refuses to start with no issuer |
| `DataverseUrl` (`https://<org>.crm.dynamics.com/api/data/v9.2/`), `DataverseScope` (`https://<org>.crm.dynamics.com/.default`), `DataverseTenantId`, `DataverseClientId`, `DataverseClientSecret` | An app registration added to the environment as an application user with a read role | Live rows from Dataverse |
| `ODATA_API_DEMO_MODE=true` | Unconfigured operations return their contract example instead of 501 | Trying a contract before it is configured |

Requires .NET 10 SDK, Node 20+, and Azure Functions Core Tools v4 for `func start`.

## Layout

```text
openapi/odata-api.yaml              the contract (edit this)
src/ODataApi.FunctionApp/
  Generated/                        written by the generator; never hand-edit
  Config/                           startup only: load, join and prove both sides
    Contract/                       the API's side, read from Generated/openapi.json
    OData/                          the OData side: request-, column-, mapping-config.json
  Mapping/                          per call: query string → OData values, OData row → contract item
  Services/OData/                   the generic query service and URL builder
  Pipeline/                         authenticate → authorize → dispatch
  Features/                         hand-written operations (e.g. Health)
  Security/                         token validation, permission and scope policy
tests/ODataApi.FunctionApp.Tests/   unit tests, including startup proofs against the shipped config
scripts/                            generator entry point, docs site build
```

## Sample

The sample uses only tables and columns that every Dataverse environment has, so it runs against any org with no customisation:

| Operation | Pattern | Table | Shows |
| --- | --- | --- | --- |
| `getHealth` | feature | none | a hand-written operation, no token |
| `listAccounts` | service-config | `accounts` | optional filters, the `CountryCode` transform |
| `listContacts` | service-config | `contacts` | `$expand` of the parent account, `LeaveOutIfIncomplete`, `Unmapped` |
| `listTasks` | service-config | `tasks` | choice values (`statecode`, `prioritycode`), date filters, `Fallback` to `_ownerid_value`, `Default` |

Replace them with your own. Custom columns (`<prefix>_name`) work the same way.
