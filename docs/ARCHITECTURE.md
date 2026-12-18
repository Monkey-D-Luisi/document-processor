# Architecture

## Goal

This demo proves a reusable backend pattern:

```text
PDF / image
    |
    v
API boundary
    |
    v
Application use case
    |
    +--> Document aggregate lifecycle
    |
    +--> IDocumentAnalyzer port
             |
             v
        IDocumentAnalysisProviderFactory
             |
             v
        IDocumentAnalysisProvider
             |
             v
        OpenAI Responses API
        + file/image input
        + strict JSON Schema
             |
             v
     untrusted extraction candidate
             |
             v
 normalize candidate in Application, then check amounts in Domain
             |
             v
 validated domain analysis
             |
             v
         PostgreSQL
```

## Dependency direction

```text
API ------------> Application ------------> Domain
  \                   ^
   \                  |
    ----> Infrastructure
              |
              +-------> Application
              +-------> Domain
```

- `Domain` owns lifecycle and monetary reconciliation. It has no external package dependencies.
- `Application` owns use cases, the `IDocumentAnalyzer` and provider ports,
  provider factory, validation and deterministic analysis policy.
- `Infrastructure` implements persistence, IoC scanning and the OpenAI provider.
- `API` owns HTTP concerns only.
- Raw uploaded document bytes are **not persisted**.
- Model output is not trusted as domain state until deterministic validation is applied.

## Feature-oriented layout

The four projects remain the Clean Architecture boundaries. Within them, document code is grouped by feature and use case:

- `Application/Documents/Commands/ProcessDocument` and `Application/Documents/Queries/GetDocument` contain the corresponding use cases.
- `Application/Documents/Analysis` contains analysis ports, models, exceptions and services; `Application/Documents/Files` contains document upload type and signature validation.
- `Domain/Documents` contains the document model and its repository port.
- `Infrastructure/Documents/Analysis` contains the OpenAI adapter and its request/response helpers.
- `API/Documents/Endpoints` contains the document HTTP endpoints. Test projects mirror these feature and use-case folders.

`Application/Common` is reserved for cross-cutting validation behavior, IoC declarations and generic `Error`/`Result` types. `Infrastructure/Persistence` remains the EF Core boundary for the database context and migration history; keeping its generated migrations in place avoids unrelated migration metadata changes.

## Why the OpenAI output is a candidate, not a domain object

Structured Outputs constrain the shape of the response, but they do not prove that
the extracted values are semantically correct.

`DocumentAnalysisCandidate` is therefore an integration/application model.

`DocumentAnalysisPolicy` checks the extraction contract, parses dates, normalizes
the document type and currency, and records missing fields and model warnings.
It maps provider values to domain records once.

`DocumentFinancialRules.Check` works only with those domain records. It verifies
quantity, unit price, discounts, VAT bases, surcharges, withholdings and payable
totals using the currency's minor units. It returns review issues without changing
the input. If an invoice-wide discount changes a line's taxable base, the aggregate
tax is still checked against the line taxes and VAT breakdown.

Only after that step is a `DocumentAnalysis` attached to the aggregate.

## Human review

The demo deliberately avoids an invented "AI confidence percentage".

`RequiresReview` is derived from observable signals:

- unknown document type;
- missing expected fields;
- model-declared uncertainty;
- model warnings;
- deterministic arithmetic inconsistencies.

This is easier to explain and safer than treating self-reported model confidence
as a calibrated probability.

## Provider boundary and cost telemetry

`DocumentAnalysisProviderType` is a stable typed identity whose external ID is
`openai`. `DocumentAnalysis:Provider` selects that identity independently from
`OpenAI:Model`. Configuration is validated at startup; only the OpenAI
provider is implemented. The Application use case continues to depend only on
`IDocumentAnalyzer`.

When another provider is added, make OpenAI options validation and SDK client
construction conditional on selecting `openai`. The current host validates
OpenAI configuration at startup even when a different provider is selected;
that should not become a requirement for other providers.

The Infrastructure adapter sends PDF/image input through the Responses API and
requests a strict JSON Schema result. Provider output is parsed as a candidate;
it does not bypass application policy. Provider failures are mapped to stable
failure kinds, and logs avoid source filenames, document contents, extracted
business values, API keys and raw exception messages.

Both `gpt-5.6-luna` and `gpt-6-luna` have configuration profiles. `gpt-6-luna`
is the default after a five-document synthetic comparison returned 108/108
exact checks for each model. It had 50.9% lower estimated cost and 16.4% higher
median latency in that small sample. This does not establish general quality
superiority. The reported USD amount is an estimate based on response token
counters and rates in `appsettings.json`, including cached and cache-write
tokens and the configured long-context threshold. It can differ from the final
provider charge if the pricing configuration, region or account terms change;
see [`MODEL-EVALUATION-2026-10-21.md`](MODEL-EVALUATION-2026-10-21.md).

## Verification boundary

Unit and API TestServer tests use synthetic documents and fake provider or
repository dependencies. PostgreSQL migrations, persistence and both live
model integrations were also exercised locally with synthetic documents.
Results are limited to the small evaluation set; see
[`DEMO-CHECKLIST.md`](DEMO-CHECKLIST.md).

The GitHub Actions workflow runs .NET 10 restore, Release build, the full test
suite and a NuGet vulnerability audit on pull requests and pushes to `main`.
It does not use OpenAI credentials or make provider calls.

The UI uses antiforgery for browser uploads, but the demo has no user
authentication or authorization. Keep it on a trusted local machine until
those access controls and customer-data retention requirements are addressed.

## Production extensions

The current synchronous HTTP flow is deliberate for a portfolio demo.

For high-volume production, the same use case can evolve to:

```text
upload -> persist metadata -> queue -> worker -> IDocumentAnalyzer -> persist result
```

without moving OpenAI concerns into the domain or API layers.

Other likely production additions:

- tenant/auth boundary;
- encrypted object storage when raw documents must be retained;
- malware scanning before persistence;
- idempotency policy chosen per client workflow;
- retry policy for transient provider errors;
- retention/deletion policy;
- audit trail;
- ERP/CRM connector;
- manual-review queue;
- field-level correction history.
