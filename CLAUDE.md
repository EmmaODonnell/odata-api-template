# Working in this repo with an AI assistant

## Structure is fixed; don't add to it without a reason

- The contract (`openapi/odata-api.yaml`) is the only source of the API's shape. Never restate it in JSON or C#.
- `Config/` runs at startup only. Per-call code lives in `Mapping/`, `Services/`, `Pipeline/`.
- Request and response, contract and OData: keep the two sides symmetrical in names and shape.
- No `Utils`, `Shared`, `Helper` or `Manager`. A name says what it does and where its data comes from.
- Prefer config to code for reads. A new list endpoint should be JSON only.

## Before adding an abstraction, answer

1. What breaks without it? Name the test.
2. Does it restate something another file owns?
3. Is it for a need we have now?

## Every change

- Run `npm run validate` (contract check + all tests). Green before and after.
- Small steps. Delete the old version in the same step as adding the new one.
- Update `docs/` in the same change when behaviour or structure changes.
- Source code wins: if docs and code disagree, report it.
