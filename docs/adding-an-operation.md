# Adding an operation

## Pick the pattern

| The operation… | Pattern |
| --- | --- |
| Reads a list of rows from one OData entity set | **Service-config**: JSON only |
| Writes, calls another system, or has several steps | **Feature**: a class implementing `IFeature` in `Features/<Name>/` |

An operation is one or the other. The host refuses to start if it is both.

## Service-config: a list operation

1. **Contract.** Add the path, parameters and item schema to `openapi/odata-api.yaml`, then run:

   ```bash
   npm run functions:generate
   ```

   The new endpoint exists now and answers 501 (or its example, in demo mode).

2. **Rows**: `Config/OData/request-config.json`

   ```json
   "listPhoneCalls": {
     "System": "Dataverse",
     "Scope": { "Account": "_regardingobjectid_value" },
     "Permissions": [ "phonecalls.read" ],
     "OData": { "Request": {
       "EntitySet": "phonecalls",
       "Filter": { "accountIds": "_regardingobjectid_value eq {guid}", "search": "contains(subject,{text})" },
       "OrderBy": [ "createdon desc", "activityid asc" ]
     } }
   }
   ```

   Every contract query parameter needs a `Filter` entry (paging excepted).

3. **Columns**: `Config/OData/column-config.json`. Copy `ContractHash` from `Generated/operations.json`.

   ```json
   "listPhoneCalls": {
     "ContractHash": "sha256:…",
     "OData": { "Response": {
       "Select": { "callId": "activityid", "subject": "subject", "number": "phonenumber", "owner.name": "owninguser/fullname" },
       "Unmapped": [ "recordingUrl" ]
     } }
   }
   ```

   Every contract field is either in `Select` or `Unmapped`. A navigation path (`owninguser/fullname`) becomes `$expand` automatically.

4. **Values** (optional): `Config/OData/mapping-config.json` for choice codes (`Values`), transforms (`Transform`) and defaults (`Default`).

5. **Prove it.**

   ```bash
   npm run validate
   ```

   The startup proofs run against the shipped config, so a mismatch with the contract fails here.

## Feature

The shipped example is `Features/Health/GetHealth.cs`. A write is the usual reason for a feature; in pseudocode, a `createTask` operation looks like this:

```text
class CreateTask : IFeature
  OperationId  = "createTask"
  ContractHash = "sha256:…"                       # from Generated/operations.json

  HandleAsync(request):
    body = read JSON body                          # shape from the contract's requestBody
    if body invalid: return 400 INVALID_REQUEST_BODY
    if request.AuthorizationScope does not include body.accountId: return 403

    POST {DataverseUrl}tasks
      { "subject": body.subject,
        "scheduledend": body.dueAt,
        "regardingobjectid_account_task@odata.bind": "/accounts(" + body.accountId + ")" }
    header Prefer: return=representation

    return 201 with the created row mapped to the contract's Task shape
```

Register it in a `Features/<Name>/<Name>Feature.cs` with an `Add…Feature()` method, and call that from `Operations/OperationServiceCollectionExtensions.AddODataApiFeatures`. Reuse the token and HTTP handling from `ODataQueryService` rather than writing a second Dataverse client.

## When the contract changes

| Change | Result |
| --- | --- |
| New operation | New endpoint, 501 until configured |
| Removed operation | Endpoint removed; config still naming it fails the check |
| Shape changed | Hash changes; build fails until reviewed and the hash updated |
