# eolent-erp-sample-dotnet

A sales-invoicing and purchase-request application built on [Eolent](https://github.com/eolent/eolent): the kernel, the platform modules (tenants, identity, audit, localization, settings, jobs, mail) and the add-ons [Parties](https://github.com/eolent/eolent-parties-dotnet), [Invoicing](https://github.com/eolent/eolent-invoicing-dotnet) and [Approvals](https://github.com/eolent/eolent-approvals-dotnet), all from their **released NuGet packages**, exactly as a customer's application would use them.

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

## Purchase requests with approvals

A person asks for a purchase (`POST /api/purchasing/requests`, a title and an amount in CZK). The head of the department decides first; above 50 000 CZK finance decides too. Everyone who is asked, and the requester at the end, gets an e-mail. The requester can take the request back while it waits, and nobody can approve their own request (four-eyes).

What it shows of the add-on, in [`Purchasing.cs`](src/Eolent.Samples.Erp/Purchasing.cs):

- **a flow declared in code** (`Purchasing.Flow()`): two steps, roles as approvers, a deadline in working days with reminders and a fallback approver, and a step skipped for small amounts;
- **`IApprovals.SubmitAsync` in the same unit of work** as the application's own record, so a request that cannot be submitted leaves nothing behind;
- **the outcome from the events** `approvals.request.approved`, `.rejected`, `.withdrawn` and `.cancelled` (`Purchasing.OutcomeSubscriber`), never from the tables of Approvals;
- **an optional dependency** (hub [ADR 0023](https://github.com/eolent/eolent/blob/main/docs/adr/0023-optional-module-dependencies.md)): `IApprovals` is asked for as an optional service, and without the module a request stays `submitted`;
- **e-mail** through the kernel's mail module, to a local mail catcher in the sample.

**Not for production:** the list of purchase requests is intentionally unscoped (every signed-in person of the tenant sees every request, with the requester's id); a real module scopes it to the requester's own and the approvers', or to a permission.

The people are Ann (asks), Bob (the role Department head), Carol (Finance) and Erin (Director) in tenant Alpha, with test tokens named `ann`, `bob`, `carol` and `erin` in the tokens file. Approvals' own API (`/api/v1/approvals/inbox`, `.../requests/{id}/actions/decide`, `.../withdraw`) is what the screens of [`@eolent/approvals`](https://github.com/eolent/eolent-approvals-react) call.

The host needs a mail catcher on SMTP port 1025 (`EOLENT_SAMPLE_SMTP_HOST` names another host). The hub's `conformance/mail-catcher/server.mjs --smtp-port 1025 --http-port 8097` is one, and shows what arrived at `GET /received`. Then `scripts/e2e-purchasing.sh` (it needs the tokens file) runs the whole story: submit, My approvals, the four-eyes refusal, approve in two steps, reject, withdraw, the e-mails, and a second tenant that sees none of it.

## What CI checks

- the host builds from the released packages and the manifest operations of its modules match their code;
- it starts on a real PostgreSQL, and its OpenAPI description equals `openapi/erp.v1.json`, the file the frontend generates its types from (`node scripts/openapi-golden.mjs update` rewrites it);
- the host operator of the fixtures can act within a tenant and list the tenants;
- the purchase-request story above, end to end, against a mail catcher.

Versions of the kernel and of each add-on are set in `Directory.Packages.props` (Invoicing is released at `0.2.0-alpha.8`, the rest at `0.2.0-alpha.9`). The history of the sample from before it moved here (it began as `samples/erp` of eolent-dotnet) is kept.

## Licence

Apache-2.0. See [LICENSE](LICENSE).
