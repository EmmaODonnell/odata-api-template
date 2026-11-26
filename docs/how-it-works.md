# How it works

## 1. Two moments: startup and per call

```text
STARTUP (once)                                      PER CALL
Config/ServiceConfig.Load                           Generated Function
  1 ContractNotInConfig   contract can't be in JSON   └─ OperationPipeline
  2 ConfigReader.Bind     3 JSON files → records         1 AuthenticateStep   token → ApiPrincipal
  3 ValidateConfig        proves every rule              2 AuthorizeStep      permissions + customer scope
  4 OpenApiReader.Load    Generated/openapi.json         3 DispatchStep       operationId → service | feature | 501
  5 per operation: WithOpenApiContract, check                 └─ ODataQueryService
     columns, mappings, dry-run the OData query                  MapContractToOData.Request   query → OData values
  6 freeze into a singleton                                      ODataQueryBuilder            → $filter/$select/$expand/$orderby
                                                                 HTTP to Dataverse
                                                                 MapODataToContract.Response  row → contract item
```

- Everything under `Config/` runs at startup. A config mistake stops the host instead of failing a request.
- Everything per call reads the frozen `ServiceConfig`; nothing re-reads files.

## 2. Two sides, two directions

Each operation joins the API's side to the OData side, for the request and the response.

|  | Contract (from `openapi.json`) | OData (from `Config/OData/*.json`) |
| --- | --- | --- |
| **Request** | `Contract.Request.Parameters` | `OData.Request`: `EntitySet`, `Filter`, `OrderBy`, `MaxRows` |
| **Response** | `Contract.Response.Item` | `OData.Response`: `Select`, `Fallback`, `Unmapped`, `LeaveOutIfIncomplete`, `RequiredFields`, `Transform`, `Default` |

`Values` (API value ↔ OData codes) sits on the operation because it is used in both directions.

The contract side is never written in JSON: it is read from the generated `openapi.json`, so it can't drift.

## 3. The three config files

| File | Answers | Example |
| --- | --- | --- |
| `request-config.json` | Which rows? Who may ask? | `"EntitySet": "contacts"`, `"Filter": { "email": "emailaddress1 eq {text}" }`, `Permissions`, `Scope` |
| `column-config.json` | Which fields? | `"Select": { "account.name": "parentcustomerid_account/name" }`, `ContractHash` |
| `mapping-config.json` | Which values? | `"Values": { "state": { "open": [0], "closed": [1, 2] } }`, `Transform`, `Default` |

Filter placeholders: `{guid}`, `{text}`, `{day}`, `{nextDay}`, `{code}`. A bad caller value is a 400 `INVALID_QUERY_PARAMETER`, checked before any OData call.

## 4. The contract hash guard

The generator hashes each operation's shape (method, path, security, parameters, body, responses, referenced schemas). Each implementation records the hash it was reviewed against, in `column-config.json` or on the feature class. If the contract changes, the build fails until someone reviews it and updates the hash.

## 5. Security

- **Authenticate:** Entra ID bearer tokens. Two issuers are supported: a workforce tenant (`internal`) and an External ID tenant (`external`), plus an optional API gateway managed identity.
- **Authorize:** an operation's `Permissions` must be granted. For issuers listed in `EnforcedIssuers`, the operation's `Scope` (e.g. `Account` → `_parentcustomerid_value`) is ANDed into the OData filter, so callers only see their own rows.

How a permission reaches the token is up to you (app roles, a claims provider, a group lookup). The template only reads it, as one claim per grant:

```text
claim "permissionAssignments" = "<system>|<scope>|<resourceId>|<permission>"
                      e.g. Dataverse|Account|43c90f66-…|contacts.read

AuthorizeStep (pseudocode):
  grants   = token.permissions where system = operation.System
  required = operation.Permissions                     # e.g. [contacts.read]
  if issuer not in EnforcedIssuers: allow, no scope     # e.g. staff
  ids      = grants where permission in required → resourceId
  scope    = operation.Scope.Account in ids             # → "(_parentcustomerid_value eq A or … eq B)"
  if ids empty: return an empty page, never call Dataverse
```

## 6. Calling Dataverse

`ODataQueryService` gets an app-only token for `DataverseScope` (client secret from the `DataverseTenantId`, `DataverseClientId` and `DataverseClientSecret` settings), then sends one GET. In outline:

```text
GET {DataverseUrl}{EntitySet}
    ?$select=…&$expand=…            from Select
    &$filter=(caller filters) and (scope)
    &$orderby=…&$count=true&$top=page*pageSize     no $skip: earlier rows are skipped in memory
header: Prefer: odata.include-annotations="*"

settings missing        → 500 ODATA_CONFIGURATION_MISSING
token fails             → 502 ODATA_AUTHENTICATION_FAILED
429                     → wait Retry-After, retry; still 429 → 503 ODATA_THROTTLED
other non-success       → 502 ODATA_REQUEST_FAILED
unreadable rows         → 502 ODATA_RESPONSE_INVALID
rows → MapODataToContract.Response → { data, pagination }
```

To use a managed identity instead of a secret, change the credential in `ODataQueryService` (pseudocode):

```text
credential = secret settings present ? ClientSecretCredential(tenant, client, secret)
                                     : ManagedIdentityCredential()      # instead of null
```
