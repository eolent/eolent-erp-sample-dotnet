using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Crm.Domain;
using Eolent.Invoicing.Application;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Microsoft.Extensions.Logging;

namespace Eolent.Samples.Erp;

/// <summary>
/// The deal that ends in an invoice, the glue between two add-ons that know nothing of each other (hub PRD of the CRM, O5: the CRM keeps no quotes, prices or invoices, and has no dependency on Invoicing; an opportunity
/// only names related documents of other modules). When an opportunity moves to a stage of the kind <c>won</c>, this application makes a draft invoice for the opportunity's company with one line of the deal's
/// value, and names the invoice among the opportunity's related documents (module <c>invoicing</c>, entity type <c>Invoice</c>), so the record page of the deal links to it.
/// <para>
/// This is a sample-level handler and says so: Invoicing's Contracts offer lookups only, no operation that creates a draft, so the handler uses Invoicing's application service, which the released package ships.
/// A Contracts operation for it would replace the call without changing the rest. The draft is not confirmed (a number is taken and the invoice is final at confirmation, so a person does that), the invoice is only made
/// when there is a seller and a standard tax rate, a company on the deal, a value, and a currency that is the seller's default one (a deal with no currency gets none), and a deal that names an invoice already is never invoiced again (two deliveries of the same event at the very same moment are not guarded against: that needs a unique claim in the database).
/// </para>
/// </summary>
internal static partial class Sales
{
    public const string DocumentModule = "invoicing";

    public const string DocumentEntityType = "Invoice";

    /// <summary>Makes the draft invoice of a won deal. It follows the event of the stage change, never the tables of the CRM, and a repeat of the event changes nothing.</summary>
    internal sealed partial class WonDealInvoicer(
        IPipelineStore pipelines,
        OpportunityService opportunities,
        SellerService sellers,
        TaxRateService taxRates,
        InvoiceService invoices,
        TimeProvider time,
        ILogger<WonDealInvoicer> logger) : IEventSubscriber
    {
        public IReadOnlyCollection<string> EventTypes { get; } = [CrmEvents.OpportunityStageChanged];

        public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            using var data = JsonDocument.Parse(envelope.Data.GetRawText());
            if (!data.RootElement.TryGetProperty("toStageId", out var to) || !data.RootElement.TryGetProperty("opportunityId", out var id))
            {
                return;
            }

            var stage = await pipelines.FindStageAsync(to.GetGuid(), cancellationToken);
            if (stage is null || stage.Kind != StageKinds.Won)
            {
                return;
            }

            var opportunity = await opportunities.GetRequiredAsync(id.GetGuid(), cancellationToken);
            var view = await opportunities.ViewAsync(opportunity, cancellationToken);
            if (view.Documents.Any(static d => d.Module == DocumentModule && d.EntityType == DocumentEntityType))
            {
                return;
            }

            var seller = (await sellers.ListAsync(false, cancellationToken)).OrderBy(static s => s.CreatedAt).FirstOrDefault();
            var rates = await taxRates.ListAsync(false, cancellationToken);
            var rate = rates.FirstOrDefault(static r => r.IsStandard);
            if (opportunity.CompanyId is not { } customer || opportunity.Value is not > 0 || seller is null || rate is null
                || opportunity.Currency != seller.DefaultCurrency)
            {
                LogNoInvoice(logger, opportunity.Id);
                return;
            }

            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            var invoice = await invoices.CreateAsync(new CreateInvoice(seller.Id, customer, today), cancellationToken);
            await invoices.AddLineAsync(invoice, new CreateLine(rate.Id, opportunity.Name, 1, opportunity.Value), cancellationToken);
            // Read again just before the save: the invoice took a moment, and the deal may have been edited meanwhile (its save checks the version).
            opportunity = await opportunities.GetRequiredAsync(opportunity.Id, cancellationToken);
            view = await opportunities.ViewAsync(opportunity, cancellationToken);
            var documents = view.Documents.Select(static d => new DocumentInput(d.Module, d.EntityType, d.EntityId, d.Title)).ToList();
            documents.Add(new DocumentInput(DocumentModule, DocumentEntityType, invoice.Id.ToString(), "Invoice for " + opportunity.Name));
            await opportunities.ReplaceDocumentsAsync(opportunity, documents, cancellationToken);
        }

        [LoggerMessage(Level = LogLevel.Information, Message = "The won deal {OpportunityId} gets no invoice: it needs a company, a value in the seller's currency, a seller and a standard tax rate.")]
        private static partial void LogNoInvoice(ILogger logger, Guid opportunityId);
    }
}
