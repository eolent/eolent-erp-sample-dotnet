using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Identity.Application;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eolent.Samples.Erp;

/// <summary>
/// The people of the purchase-request story in tenant Alpha, none of it fit for production: Ann asks, Bob is the department head, Carol is from finance, Erin is the director (the fallback of the head's step).
/// Their roles are the names the flow lists as approvers. The permissions are the ones a person needs to use the screens of the module; deciding needs none (being an approver is enough).
/// </summary>
internal static class PurchasingPeople
{
    // The ids are of a family of their own: the fixtures of the kernel use a0.., b0.., c0.. and d0.., and a person with the id of a fixture is that fixture's principal.
    internal sealed record Person(TestPrincipal Principal, string Email, string[] Roles);

    private static readonly Guid Tenant = ConformanceFixture.TenantA;

    public static readonly IReadOnlyList<Person> All =
    [
        new(new TestPrincipal("ann", Guid.Parse("5a000000-0000-4000-8000-000000000001"), Tenant), "ann@alpha.example", []),
        new(new TestPrincipal("bob", Guid.Parse("5b000000-0000-4000-8000-000000000002"), Tenant), "bob@alpha.example", ["Department head"]),
        new(new TestPrincipal("carol", Guid.Parse("5c000000-0000-4000-8000-000000000003"), Tenant), "carol@alpha.example", ["Finance"]),
        new(new TestPrincipal("erin", Guid.Parse("5e000000-0000-4000-8000-000000000005"), Tenant), "erin@alpha.example", ["Director"]),
    ];

    private static readonly string[] Permissions = ["Approvals.Requests", "Approvals.Requests.Submit", "Approvals.Flows", "Approvals.Flows.Read", "Approvals.Delegations", "Jobs.Runs.Read"];

    /// <summary>The seeded people, for the identity module's settings.</summary>
    public static IEnumerable<(TestPrincipal Principal, string Email, bool Administrator, IReadOnlyCollection<string> Permissions)> Seed()
        => All.Select(static p => (p.Principal, p.Email, false, (IReadOnlyCollection<string>)Permissions));

    /// <summary>The tokens of these people as <c>EOLENT_TOKEN_NAME=token</c> lines, next to the fixtures' own.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Tokens(TestTokenIssuer issuer)
        => All.Select(p => new KeyValuePair<string, string>("EOLENT_TOKEN_" + p.Principal.Name.ToUpperInvariant(), issuer.Issue(p.Principal)));
}

/// <summary>
/// Gives the people their roles and sets the mail relay. It runs after the identity module has seeded the people (hosted services start in the order they were added), as the tenant's administrator,
/// because granting a role needs the permissions the administrator holds. Every step looks first, so a restart changes nothing.
/// </summary>
internal sealed class PurchasingSeeder(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var tenantId = ConformanceFixture.TenantA;
        using var tenant = AmbientTenantContext.Use(tenantId);
        using var caller = AmbientCaller.Use(new Caller(PrincipalKind.User, ConformanceFixture.UserA.Subject, tenantId));
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityService>();
        foreach (var roleName in PurchasingPeople.All.SelectMany(static p => p.Roles).Distinct(StringComparer.Ordinal))
        {
            Eolent.Identity.Domain.Role? role = null;
            foreach (var existing in (await identity.ListRolesAsync(200, null, cancellationToken)).Items)
            {
                if (existing.Name == roleName)
                {
                    role = existing;
                }
            }

            role ??= await identity.CreateRoleAsync(new CreateRole(roleName), cancellationToken);
            foreach (var person in PurchasingPeople.All.Where(p => p.Roles.Contains(roleName)))
            {
                var user = await identity.GetUserAsync(person.Principal.Subject, cancellationToken);
                if (!(await identity.RoleIdsOfAsync([user.Id], cancellationToken)).GetValueOrDefault(user.Id, []).Contains(role.Id))
                {
                    await identity.AssignAsync(user, role, cancellationToken);
                }
            }
        }

        // The mail relay is the operator's (global settings): a local mail catcher on port 1025 without TLS, which only a development host may use. The sender address and the link base are the tenant's.
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        await settings.SetAsync("Mail.Smtp.Host", SettingLevel.Global, configuration["EOLENT_SAMPLE_SMTP_HOST"] ?? "127.0.0.1", null, cancellationToken);
        await settings.SetAsync("Mail.Smtp.Port", SettingLevel.Global, 1025, null, cancellationToken);
        await settings.SetAsync("Mail.Smtp.Security", SettingLevel.Global, "none", null, cancellationToken);
        await settings.SetAsync("Mail.Sender.TenantDomains", SettingLevel.Global, "alpha.example", null, cancellationToken);
        await settings.SetAsync("Mail.Sender.Address", SettingLevel.Tenant, "purchasing@alpha.example", new SettingContext(tenantId), cancellationToken);
        await settings.SetAsync("Approvals.BaseUrl", SettingLevel.Tenant, "http://localhost:5174", new SettingContext(tenantId), cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
