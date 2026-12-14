using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Approvals.Contracts;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Events;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Eolent.Samples.Erp;

/// <summary>The states of a purchase request. <see cref="Submitted"/> is where a request stays when the Approvals module is not installed (hub ADR 0023).</summary>
internal static class PurchaseStatus
{
    public const string Submitted = "submitted";

    public const string Pending = "pending approval";

    public const string Approved = "approved";

    public const string Rejected = "rejected";

    public const string Withdrawn = "withdrawn";

    public const string Cancelled = "cancelled";
}

/// <summary>A purchase request: what a person wants to buy and what it costs. Approvals owns the decision; this record only follows the outcome.</summary>
internal sealed class PurchaseRequest : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Title { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public string Currency { get; set; } = "CZK";

    public string Status { get; set; } = PurchaseStatus.Submitted;

    public Guid RequestedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The table of the purchase requests. A host with its own tables adds them to the combined model like a module does; the host's migrations (here: the schema made from the model) create it.</summary>
internal sealed class PurchasingModel : IModuleModel
{
    public void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PurchaseRequest>(e =>
        {
            e.ToTable("purchasing_requests");
            e.HasKey(static x => x.Id);
            e.Property(static x => x.Id).ValueGeneratedNever();
            e.Property(static x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(static x => x.Amount).HasPrecision(18, 2);
            e.Property(static x => x.Currency).HasMaxLength(3).IsRequired();
            e.Property(static x => x.Status).HasMaxLength(30).IsRequired();
            e.HasIndex(static x => new { x.TenantId, x.CreatedAt });
        });
    }
}

internal sealed record NewPurchase(string? Title, decimal Amount);

internal sealed record PurchaseView(Guid Id, string Title, decimal Amount, string Currency, string Status, Guid RequestedBy, DateTimeOffset CreatedAt, Guid? ApprovalRequestId);

/// <summary>
/// The purchase-request part of the application: a flow of two steps declared in code, the endpoints that save a request and ask for its approval in one unit of work, and the subscriber that follows the outcome.
/// The application uses Approvals only through its Contracts (hub ADR 0009), and the dependency is optional (hub ADR 0023): <see cref="IApprovals"/> is asked for as an optional service, and without the module a request stays
/// <see cref="PurchaseStatus.Submitted"/>.
/// </summary>
internal static class Purchasing
{
    public const string FlowName = "purchase-request";

    public const string Module = "purchasing";

    public const string EntityType = "PurchaseRequest";

    /// <summary>The department head decides first; above this amount (in CZK) finance decides too. The director is the fallback when the head's deadline passes.</summary>
    public const decimal FinanceLimit = 50_000m;

    public static ApprovalFlow Flow() => new(FlowName, 1,
    [
        new ApprovalStepDefinition("Department head", StepApprovers.OfRoles("Department head"), DeadlineWorkingDays: 2, RemindBefore: TimeSpan.FromDays(1), RemindEvery: TimeSpan.FromDays(1), Escalation: StepApprovers.OfRoles("Director")),
        new ApprovalStepDefinition("Finance", StepApprovers.OfRoles("Finance"), ApproverRule.Any, SkipWhen: static data => data.TryGetProperty("amount", out var amount) && amount.GetDecimal() <= FinanceLimit),
    ]);

    private static readonly string[] Followed =
    [
        ApprovalEvents.RequestApproved,
        ApprovalEvents.RequestRejected,
        ApprovalEvents.RequestWithdrawn,
        ApprovalEvents.RequestCancelled,
    ];

    // The application's own operations, under /api/ and not /api/v1/: the versioned API is the modules' (each operation declared with EolentOperation in a module's manifest). A real application would make this a
    // module with `eolent add-module`, with its own manifest, permissions and OpenAPI entries; the sample keeps it a few lines, and its web part calls these paths directly.
    public static IEndpointRouteBuilder MapPurchasing(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/purchasing/requests", CreateAsync).RequireAuthenticatedCaller();
        endpoints.MapGet("/api/purchasing/requests", ListAsync).RequireAuthenticatedCaller();
        endpoints.MapGet("/api/purchasing/requests/{id:guid}", GetAsync).RequireAuthenticatedCaller();
        return endpoints;
    }

    // A sample: every signed-in person of the tenant lists every request. A real module scopes the list (the requester's own, the approvers', or a permission).
    private static async Task<IResult> ListAsync(EolentDbContext context, CancellationToken cancellationToken)
    {
        var items = await context.Set<PurchaseRequest>().OrderByDescending(static x => x.CreatedAt).Take(200).ToListAsync(cancellationToken);
        return Results.Ok(items.Select(static x => View(x, null)));
    }

    private static async Task<IResult> GetAsync(Guid id, EolentDbContext context, IApprovals? approvals, CancellationToken cancellationToken)
    {
        var item = await context.Set<PurchaseRequest>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (item is null)
        {
            return Results.NotFound();
        }

        Guid? approvalId = null;
        if (approvals is not null)
        {
            var requests = await approvals.GetForSubjectAsync(new ApprovalSubjectKey(Module, EntityType, id.ToString()), cancellationToken);
            approvalId = requests.Count > 0 ? requests[0].Id : null;
        }

        return Results.Ok(View(item, approvalId));
    }

    private static async Task<IResult> CreateAsync(NewPurchase body, EolentDbContext context, IUnitOfWork unit, ICallerAccessor callers, IApprovals? approvals, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(body.Title) || body.Title.Trim().Length > 200 || body.Amount <= 0)
        {
            throw new BadHttpRequestException("A title of at most 200 characters and a positive amount are needed.");
        }

        // Two decimals, as the column has them: the amount the flow's skip rule sees is the amount that is saved.
        var amount = Math.Round(body.Amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0)
        {
            throw new BadHttpRequestException("A title of at most 200 characters and a positive amount are needed.");
        }

        var item = new PurchaseRequest
        {
            Id = Guid.CreateVersion7(),
            Title = body.Title.Trim(),
            Amount = amount,
            RequestedBy = callers.Current!.Id,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        context.Set<PurchaseRequest>().Add(item);
        Guid? approvalId = null;
        if (approvals is not null)
        {
            // The request and the approval request are saved together or not at all: Approvals works in the caller's unit of work (and its e-mails go out through the outbox only after it commits).
            var view = await approvals.SubmitAsync(
                new SubmitApproval(
                    FlowName,
                    new ApprovalSubject(Module, EntityType, item.Id.ToString(), $"{item.Title}, {item.Amount:0.##} {item.Currency}", "/purchase-requests/" + item.Id),
                    JsonSerializer.SerializeToElement(new { amount = item.Amount }),
                    item.Id.ToString()),
                cancellationToken);
            approvalId = view.Id;
            item.Status = view.State switch
            {
                ApprovalState.Approved => PurchaseStatus.Approved,
                ApprovalState.Pending => PurchaseStatus.Pending,
                _ => PurchaseStatus.Submitted,
            };
        }

        await unit.CommitAsync(cancellationToken);
        return Results.Created("/api/purchasing/requests/" + item.Id, View(item, approvalId));
    }

    private static PurchaseView View(PurchaseRequest x, Guid? approvalId) => new(x.Id, x.Title, x.Amount, x.Currency, x.Status, x.RequestedBy, x.CreatedAt, approvalId);

    /// <summary>The application learns the outcome from the events of Approvals, never from its tables. It handles each event of its own subject only, and a repeat of an event changes nothing.</summary>
    internal sealed class OutcomeSubscriber(EolentDbContext context, IUnitOfWork unit) : IEventSubscriber
    {
        public IReadOnlyCollection<string> EventTypes { get; } = Followed;

        public async Task HandleAsync(EventEnvelope envelope, CancellationToken cancellationToken)
        {
            using var data = JsonDocument.Parse(envelope.Data.GetRawText());
            var subject = data.RootElement.GetProperty("subject");
            if (subject.GetProperty("module").GetString() != Module || !Guid.TryParse(subject.GetProperty("entityId").GetString(), out var id))
            {
                return;
            }

            var item = await context.Set<PurchaseRequest>().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (item is null)
            {
                return;
            }

            // Only a request that still waits takes an outcome: a stale or repeated event never overwrites a final state.
            if (item.Status is not (PurchaseStatus.Submitted or PurchaseStatus.Pending))
            {
                return;
            }

            item.Status = envelope.Type switch
            {
                ApprovalEvents.RequestApproved => PurchaseStatus.Approved,
                ApprovalEvents.RequestRejected => PurchaseStatus.Rejected,
                ApprovalEvents.RequestWithdrawn => PurchaseStatus.Withdrawn,
                _ => PurchaseStatus.Cancelled,
            };
            await unit.CommitAsync(cancellationToken);
        }
    }
}
