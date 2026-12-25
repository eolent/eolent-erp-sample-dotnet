# eolent-erp-sample-dotnet

A sales-invoicing and purchase-request application built on [Eolent](https://github.com/eolent/eolent): the kernel, the platform modules (tenants, identity, audit, localization, settings, jobs, mail) and the add-ons [Parties](https://github.com/eolent/eolent-parties-dotnet), [Invoicing](https://github.com/eolent/eolent-invoicing-dotnet), [Approvals](https://github.com/eolent/eolent-approvals-dotnet) and [CRM](https://github.com/eolent/eolent-crm-dotnet), all from their **released NuGet packages**, exactly as a customer's application would use them.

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

## Leads and deals that end in an invoice

The [CRM](https://github.com/eolent/eolent-crm-dotnet) add-on keeps the leads and the deals (opportunities, in the pipeline `sales`: new, qualified, proposal, negotiation, won, lost). The host seeds a small story in tenant Alpha: **Ada** is a lead that is still being worked, **Alan** was converted into a person, a company (both in Parties) and a deal that is in negotiation, and **Grace** was converted and her deal is **won**, which makes a **draft invoice** that the deal then names. Sign in with the token `tenant_a` (the administrator of Alpha) to see it through `/api/v1/crm/...` and `/api/v1/invoices`.

How the deal reaches the invoice, in [`Sales.cs`](src/Eolent.Samples.Erp/Sales.cs): the CRM keeps no quotes, prices or invoices and does not depend on Invoicing (an opportunity only *names* related documents of other modules), and Invoicing does not know the CRM. The glue is **the application's own**: a subscriber of the event `crm.opportunity.stage-changed` that, when the new stage is of the kind `won`, makes a draft invoice for the deal's company with one line of the deal's value and adds the invoice to the deal's related documents (module `invoicing`, entity type `Invoice`). A deal that names an invoice already is never invoiced again (reopen it and win it again: still one invoice).

**A sample-level handler, and it says so:** Invoicing's Contracts offer lookups only, no operation that creates a draft, so the handler calls Invoicing's application service (`InvoiceService`, which the released package ships). A Contracts operation would replace that call without changing the rest. The draft is not confirmed (confirming takes a number and is final, so a person does it), the handler needs a seller, a *standard* tax rate, a company and a value on the deal in the seller's currency (a deal with no currency gets no invoice), and the draft and the link are two commits, so a failure between them leaves a draft and a repeated event makes a second one for the deal. Two deliveries of the same event at the very same moment are not guarded against either. A real module makes the draft and the link one unit of work and keeps a unique claim per deal in its own table.

The module needs the **files** module (the bodies of logged e-mail are files): the host keeps them in the folder `EOLENT_SAMPLE_FILES` (default: a folder in the system's temp directory). `scripts/e2e-crm.sh` (it needs the tokens file) runs the story against a running host: the seeded data, convert, win, the draft invoice, winning again, and a second tenant that sees none of it.

## What CI checks

- the host builds from the released packages and the manifest operations of its modules match their code;
- it starts on a real PostgreSQL, and its OpenAPI description equals `openapi/erp.v1.json`, the file the frontend generates its types from (`node scripts/openapi-golden.mjs update` rewrites it);
- the host operator of the fixtures can act within a tenant and list the tenants;
- the purchase-request story above, end to end, against a mail catcher;
- the sales story above, end to end: a lead is converted, its deal is won, and the draft invoice appears.

Versions of the kernel and of each add-on are set in `Directory.Packages.props` (kernel and all add-ons, the CRM included, at `0.2.0-alpha.15`). The history of the sample from before it moved here (it began as `samples/erp` of eolent-dotnet) is kept.

## Licence

Apache-2.0. See [LICENSE](LICENSE).
