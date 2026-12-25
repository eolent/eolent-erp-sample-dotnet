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
/// It runs after the identity module has seeded the people, as the tenant's administrator, and does nothing when the tenant has a lead already, so a restart changes nothing.
/// </summary>
internal sealed class SalesSeeder(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var tenantId = ConformanceFixture.TenantA;
        using var tenant = AmbientTenantContext.Use(tenantId);
        using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, ConformanceFixture.UserA.Subject, tenantId));
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var leads = provider.GetRequiredService<LeadService>();
        if (await leads.CountAsync(new LeadFilter(null, null, false, null, null), cancellationToken) > 0)
        {
            return;
        }

        await EnsureSellerAsync(provider, cancellationToken);
        await leads.CreateAsync(new NewLead("Ada Lovelace", "ada@analytical.example", CompanyName: "Analytical Engines Ltd", Country: "GB", Source: "web", Note: "Asked for a demo."), cancellationToken);

        var pipelines = provider.GetRequiredService<PipelineService>();
        await pipelines.EnsureInstalledAsync(cancellationToken);
        var sales = (await pipelines.ListAsync(false, cancellationToken))[0];
        var stages = sales.Stages.ToList();
        Guid Stage(string name) => stages.Find(s => s.Name == name)!.Id;
        var won = stages.Find(static s => s.Kind == StageKinds.Won)!.Id;

        var alan = await leads.CreateAsync(new NewLead("Alan Turing", "alan@enigma.example", CompanyName: "Enigma Solutions s.r.o.", Country: "CZ", Source: "referral"), cancellationToken);
        var conversion = provider.GetRequiredService<LeadConversionService>();
        await conversion.ConvertAsync(alan, new ConvertLead(Company: new ConvertCompanyInput(), Opportunity: new ConvertOpportunityInput("Enigma Solutions: support contract", sales.Pipeline.Id, Stage("negotiation"), 48_000m, "CZK")), cancellationToken);

        var grace = await leads.CreateAsync(new NewLead("Grace Hopper", "grace@compiler.example", CompanyName: "Compiler Works s.r.o.", Country: "CZ", Source: "event"), cancellationToken);
        var converted = await conversion.ConvertAsync(grace, new ConvertLead(Company: new ConvertCompanyInput(), Opportunity: new ConvertOpportunityInput("Compiler Works: annual licence", sales.Pipeline.Id, Stage("proposal"), 150_000m, "CZK")), cancellationToken);
        var opportunities = provider.GetRequiredService<OpportunityService>();
        var deal = await opportunities.GetRequiredAsync(converted.ConvertedOpportunityId!.Value, cancellationToken);
        await opportunities.SetStageAsync(deal, won, null, cancellationToken);
    }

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
        var seller = await sellers.CreateAsync(new CreateSeller(company.Id, "CZK", DefaultPaymentTermDays: 14), cancellationToken);
        await sellers.AddSeriesAsync(seller, new CreateSeries("{yyyy}{counter:0000}", 1), cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
