using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Eolent.Approvals.Api;
using Eolent.Audit.Api;
using Eolent.Crm.Api;
using Eolent.Files.Api;
using Eolent.Files.Application;
using Eolent.Identity.Api;
using Eolent.Identity.Application;
using Eolent.Invoicing.Api;
using Eolent.Jobs.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Testing;
using Eolent.Localization.Api;
using Eolent.Mail.Api;
using Eolent.Parties.Api;
using Eolent.Samples.Erp;
using Eolent.Settings.Api;
using Eolent.Tenants.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

// The sales-invoicing host of the frontend kit: tenancy, permissions, Parties, Invoicing, the CRM, audit, localization and the OpenAPI description. It is the backend that the screens of @eolent/parties and
// @eolent/invoicing are generated against and tested with. Authentication is the test token issuer of the conformance fixtures: THIS SAMPLE IS NOT FOR PRODUCTION.
// Development: the identity module's seed and its pass-through issuer are refused in Production.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, EnvironmentName = SampleEnvironment.Name });
builder.Configuration.AddInMemoryCollection(Development.IdentitySettings());
// The mail relay is a local mail catcher on a loopback address: outgoing addresses of that kind are refused unless an operator exempts them (hub ADR 0025). Only this development host does.
builder.Configuration.AddInMemoryCollection(Development.OutgoingMailSettings(builder.Configuration));
var issuer = new TestTokenIssuer();
var connection = builder.Configuration["EOLENT_SAMPLE_CONNECTION"] ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=eolent_erp";
// The installation secret of the legacy-key hashes (Parties:TombstoneSecret) has no default: set it in the environment (Parties__TombstoneSecret) or the host fails when a record with a legacy id is erased.

builder.Services.AddEolent(modules =>
{
    modules.AddModule(new TenantsModule());
    modules.AddModule(new IdentityModule());
    modules.AddModule(new AuditModule());
    modules.AddModule(new LocalizationModule());
    modules.AddModule(new PartiesModule());
    modules.AddModule(new InvoicingModule());
    // Purchase requests with approvals: Approvals needs identity, settings and jobs; the mail module is optional for it (hub ADR 0023), without it no e-mail is sent.
    modules.AddModule(new SettingsModule());
    modules.AddModule(new JobsModule());
    modules.AddModule(new MailModule());
    modules.AddModule(new ApprovalsModule());
    // The CRM: leads, deals and their timeline. It needs identity and Parties, uses jobs and mail when they are there, and keeps the bodies of logged e-mail in the files module (here a folder).
    modules.AddModule(new FilesModule(new FilesOptions { Folder = builder.Configuration["EOLENT_SAMPLE_FILES"] ?? Path.Combine(Path.GetTempPath(), "eolent-erp-sample-files") }));
    modules.AddModule(new CrmModule());
});
builder.Services.AddEolentTenancy();
builder.Services.AddEolentAuthorization();
// A host principal that holds Tenants.Tenants.Switch may act within a tenant (X-Eolent-Tenant); the switches are audited (AddEolentAudit below).
builder.Services.AddEolentPermissionTenantSwitch();
// The grants of the tenants' principals are the roles of the identity module; the host operator of the fixtures is not registered there, so its grants come from memory.
builder.Services.AddScoped<IGrantStore>(provider => new Development.FixtureGrants(provider.GetRequiredService<IdentityGrantStore>(), Development.HostGrants()));
builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
builder.Services.AddEolentSettings();
builder.Services.AddEolentDataProtection(builder.Configuration);
builder.Services.AddEolentOutgoingAddresses(builder.Configuration);
builder.Services.AddEolentListQueries();
builder.Services.AddEolentData<ErpContext>((_, options) => options.UseEolentPostgreSql(connection));
builder.Services.AddEolentAudit();
builder.Services.AddEolentOutbox();
builder.Services.AddEolentJobs(options => options.PollInterval = TimeSpan.FromSeconds(2));
// The purchase-request part: its flow, its table, the subscriber that follows the outcome, and the people and roles of the story (after the identity module's own seed).
builder.Services.AddSingleton(Purchasing.Flow());
builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, PurchasingModel>());
builder.Services.AddScoped<IEventSubscriber, Purchasing.OutcomeSubscriber>();
builder.Services.AddHostedService(provider => new PurchasingSeeder(provider));
// The sales part: the subscriber that makes the draft invoice of a won deal, and the seller, leads and deals of the story (after the identity module's own seed).
builder.Services.AddScoped<IEventSubscriber, Sales.WonDealInvoicer>();
builder.Services.AddHostedService(provider => new SalesSeeder(provider));
builder.Services.AddEolentTestAuthentication(issuer);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins("http://localhost:5173", "http://127.0.0.1:5173").AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("ETag", "Location", "Retry-After")));

// The request path is not logged: a print link of Invoicing (PRD I12d) is in it.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

var app = builder.Build();

app.UseEolentProblemDetails();
app.UseCors();
app.UseRouting();
app.UseAuthentication();
app.UseEolentAuthenticationCheck();
app.UseEolentTenancy();
app.UseEolentAuthorization();
app.MapEolentTenants();
app.MapEolentIdentity();
app.MapEolentLocalization();
app.MapEolentAudit();
app.MapEolentSettings();
app.MapEolentJobs();
app.MapEolentApprovals();
app.MapPurchasing();
app.MapEolentParties();
app.MapEolentInvoicing();
app.MapEolentCrm();
app.MapEolentOpenApi(options => options.Title = "Eolent sales invoicing sample");

// `dotnet run -- --manifests=check` fails when the manifest of a module lists other operations than its endpoints declare (the modules of this host keep their manifests in their own projects).
if (args.FirstOrDefault(static a => a.StartsWith("--manifests=", StringComparison.Ordinal)) is { } mode)
{
    return ManifestTool.Run(mode["--manifests=".Length..], app);
}

// The sample creates its tables from the model, and only when asked to (EOLENT_SAMPLE_CREATE_SCHEMA=1): a real application owns migrations (docs/data-layer.md), and a connection string that points at a real
// database must not get tables from a sample by accident.
if (Environment.GetEnvironmentVariable("EOLENT_SAMPLE_CREATE_SCHEMA") != "1")
{
    Console.Error.WriteLine("EOLENT_SAMPLE_CREATE_SCHEMA is not 1: the schema is not created, it must exist already.");
}
else
{
    await using var scope = app.Services.CreateAsyncScope();
    var context = scope.ServiceProvider.GetRequiredService<ErpContext>();
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await context.Database.EnsureCreatedAsync();
            break;
        }
        catch (Exception exception) when (attempt < 30 && exception is not OperationCanceledException)
        {
            // The database may still be starting (a service container in CI).
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }
}

await Development.EnsureTenantsAsync(app.Services);
Development.WriteTokens(issuer);

await app.RunAsync();
return 0;
