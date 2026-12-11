# eolent-erp-sample-dotnet

A sales-invoicing application built on [Eolent](https://github.com/eolent/eolent): the kernel, the platform modules (tenants, identity, audit, localization) and the add-ons [Parties](https://github.com/eolent/eolent-parties-dotnet) and [Invoicing](https://github.com/eolent/eolent-invoicing-dotnet), all from their **released NuGet packages**, exactly as a customer's application would use them.

It is the backend of [eolent-erp-sample-react](https://github.com/eolent/eolent-erp-sample-react), and the proof that the add-ons work together outside the kernel repository.

**This is a sample, not for production.** Authentication is the kernel's test token issuer, and the data is created at start-up.

## Run it

```bash
docker run -d -e POSTGRES_PASSWORD=postgres -e POSTGRES_DB=eolent_erp -p 5432:5432 postgres:17-alpine
EOLENT_SAMPLE_CREATE_SCHEMA=1 EOLENT_SAMPLE_TOKENS_FILE=tokens.env \
  Parties__TombstoneSecret=local ASPNETCORE_URLS=http://localhost:8080 \
  dotnet run --project src/Eolent.Samples.Erp
```

`EOLENT_SAMPLE_CONNECTION` sets the connection string; `tokens.env` receives one token per fixture principal.

## What CI checks

- the host builds from the released packages and the manifest operations of its modules match their code;
- it starts on a real PostgreSQL, and its OpenAPI description equals `openapi/erp.v1.json`, the file the frontend generates its types from (`node scripts/openapi-golden.mjs update` rewrites it);
- the host operator of the fixtures can act within a tenant and list the tenants.

Versions of the kernel and of each add-on are set in `Directory.Packages.props`. The history of the sample from before it moved here (it began as `samples/erp` of eolent-dotnet) is kept.

## Licence

Apache-2.0. See [LICENSE](LICENSE).
