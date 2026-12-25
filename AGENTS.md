# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository.

## What this repository is

A sample application on the released Eolent packages: the ERP host with Parties, Invoicing, the CRM and the purchase-request flow of Approvals (`src/Eolent.Samples.Erp`). It is the backend of `eolent-erp-sample-react`. It is an application, not a package: nothing here is published, and it must use only what a customer's application could use (released NuGet packages, no project references to the kernel or the add-ons).

## Layout

```
src/Eolent.Samples.Erp/   the host (Program.cs, Development.cs with the fixture grants, ErpContext.cs, ManifestTool.cs; Purchasing.cs the purchase request, its flow, endpoints and outcome subscriber; PurchasingSetup.cs its people, roles and mail settings; Sales.cs the subscriber that makes the draft invoice of a won deal; SalesSeeder.cs the seller, leads and deals of the story)
openapi/erp.v1.json       golden copy of the host's OpenAPI description; eolent-erp-sample-react takes its copy from here
scripts/                  openapi-golden.mjs (check|update), check-host-operator.mjs, e2e-purchasing.sh (the purchase-request story against a running host and a mail catcher), e2e-crm.sh (lead, deal and invoice story against a running host)
Directory.Packages.props  every package version, only here: the kernel (one version) and each add-on
```

## Rules

1. Warnings are errors; formatting follows `.editorconfig` (`dotnet format` before pushing).
2. A new NuGet dependency must be permissive (hub ADR 0005); `allowed-licenses.json` is the list.
3. Sign off every commit (`git commit -s`).
4. After a change of an endpoint, a module version or a package version, start the host (see README) and run `node scripts/openapi-golden.mjs update`; commit the golden file with the change.
5. Never commit secrets or personal data. Sample data uses invented names and the domains `example.com`, `*.example` and `*.test`.
6. Before you build a new feature, check the hub's [list of planned commercial add-ons](https://github.com/eolent/eolent/blob/main/docs/free-and-commercial.md#planned-commercial-add-ons). A feature on it is not added to the open-source repositories; tell the person you work for instead (hub [ADR 0028](https://github.com/eolent/eolent/blob/main/docs/adr/0028-commercial-features-and-contributions.md)).

## Checks before proposing a change

```bash
dotnet restore --locked-mode && dotnet build --no-restore -c Release
dotnet run --no-build -c Release --project src/Eolent.Samples.Erp -- --manifests=check
dotnet format Eolent.ErpSample.sln --verify-no-changes
```
