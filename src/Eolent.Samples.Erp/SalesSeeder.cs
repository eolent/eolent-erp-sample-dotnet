using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Crm.Application;
using Eolent.Crm.Contracts;
using Eolent.Crm.Domain;
using Eolent.Invoicing.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Parties.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Samples.Erp;

/// <summary>
/// The sales story of tenant Alpha, none of it fit for production: the seller and tax rate that an invoice needs, and three leads. Ada is still being worked; Alan was converted into a person, a company and a deal that is
/// in negotiation; Grace was converted and her deal is won, which makes the draft invoice that the deal then names (<see cref="Sales.WonDealInvoicer"/>, a moment after the start: events are delivered through the outbox).
/// It runs after the identity module has seeded the people, as the tenant's administrator, and looks before each step, so a restart changes nothing.
/// </summary>
internal sealed class SalesSeeder(IServiceProvider services) : IHostedService
{
    // The seller's currency and the currency of the seeded deals: one value, because a deal in another currency than the seller's gets no invoice (Sales.cs).
    private const string Currency = "CZK";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var tenantId = ConformanceFixture.TenantA;
        using var tenant = AmbientTenantContext.Use(tenantId);
        using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, ConformanceFixture.UserA.Subject, tenantId));
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var leads = provider.GetRequiredService<LeadService>();
        await EnsureSellerAsync(provider, cancellationToken);
        var pipelines = provider.GetRequiredService<PipelineService>();
        await pipelines.EnsureInstalledAsync(cancellationToken);
        var sales = (await pipelines.ListAsync(false, cancellationToken)).Single(static p => p.Pipeline.Name == "sales");
        var stages = sales.Stages.ToList();
        Guid Stage(string name) => stages.Find(s => s.Name == name)!.Id;
        var won = stages.Find(static s => s.Kind == StageKinds.Won)!.Id;
        var conversion = provider.GetRequiredService<LeadConversionService>();

        // Every step looks first, so a start that stopped half way is finished by the next one and a restart changes nothing: a lead is found by its address (open, then converted), a conversion that stopped is repeated
        // (it finishes what it began, hub PRD X3), and a deal is moved to won only when it is not there.
        if (await FindAsync(leads, "ada@analytical.example", cancellationToken) is null)
        {
            await leads.CreateAsync(new NewLead("Ada Lovelace", "ada@analytical.example", CompanyName: "Analytical Engines Ltd", Country: "GB", Source: "web", Note: "Asked for a demo."), cancellationToken);
        }

        var alan = await EnsureLeadAsync(leads, new NewLead("Alan Turing", "alan@enigma.example", CompanyName: "Enigma Solutions s.r.o.", Country: "CZ", Source: "referral"), cancellationToken);
        await ConvertAsync(conversion, alan, "Enigma Solutions: support contract", Stage("negotiation"), 48_000m, sales.Pipeline.Id, cancellationToken);

        var grace = await EnsureLeadAsync(leads, new NewLead("Grace Hopper", "grace@compiler.example", CompanyName: "Compiler Works s.r.o.", Country: "CZ", Source: "event"), cancellationToken);
        var converted = await ConvertAsync(conversion, grace, "Compiler Works: annual licence", Stage("proposal"), 150_000m, sales.Pipeline.Id, cancellationToken);
        var opportunities = provider.GetRequiredService<OpportunityService>();
        var deal = await opportunities.GetRequiredAsync(converted.ConvertedOpportunityId!.Value, cancellationToken);
        if (deal.StageId != won)
        {
            await opportunities.SetStageAsync(deal, won, null, cancellationToken);
        }
    }

    private static async Task<Lead?> FindAsync(LeadService leads, string email, CancellationToken cancellationToken)
    {
        foreach (var status in new string?[] { null, LeadStatuses.Converted })
        {
            var page = await leads.ListAsync(new LeadFilter(status, null, false, null, email), 10, null, cancellationToken);
            if (page.Items.FirstOrDefault(l => l.Email == email) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static async Task<Lead> EnsureLeadAsync(LeadService leads, NewLead lead, CancellationToken cancellationToken)
        => await FindAsync(leads, lead.Email!, cancellationToken) ?? await leads.CreateAsync(lead, cancellationToken);

    private static async Task<Lead> ConvertAsync(LeadConversionService conversion, Lead lead, string deal, Guid stage, decimal value, Guid pipeline, CancellationToken cancellationToken)
        => lead.Status == LeadStatuses.Converted
            ? lead
            : await conversion.ConvertAsync(lead, new ConvertLead(Company: new ConvertCompanyInput(), Opportunity: new ConvertOpportunityInput(deal, pipeline, stage, value, Currency)), cancellationToken);

    // The seller is a company of Parties with a seller's record, a number series and the standard tax rate; each step looks first.
    private static async Task EnsureSellerAsync(IServiceProvider provider, CancellationToken cancellationToken)
    {
        var rates = provider.GetRequiredService<TaxRateService>();
        if (!(await rates.ListAsync(true, cancellationToken)).Any())
        {
            await rates.CreateAsync(new CreateTaxRate("Standard 21 %", 21m, IsStandard: true), cancellationToken);
        }

        var sellers = provider.GetRequiredService<SellerService>();
        if ((await sellers.ListAsync(true, cancellationToken)).Any())
        {
            return;
        }

        var company = await provider.GetRequiredService<IPartyWriter>().CreateCompanyAsync(Guid.NewGuid(), new NewCompany("Alpha Trading s.r.o.", "legalEntity", "12345678", "CZ12345678", "CZ"), cancellationToken);
        var seller = await sellers.CreateAsync(new CreateSeller(company.Id, Currency, DefaultPaymentTermDays: 14), cancellationToken);
        await sellers.AddSeriesAsync(seller, new CreateSeries("{yyyy}{counter:0000}", 1), cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
