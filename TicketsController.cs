using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace SupportDesk;

public sealed record CreateTicket(
    [Required, StringLength(120, MinimumLength = 5)] string Title,
    [Required, StringLength(4000, MinimumLength = 12)] string Description);

public sealed record UpdateTicket(
    [property: JsonRequired] Guid Revision,
    [property: JsonRequired] TicketStatus Status,
    [property: JsonRequired] TicketCategory Category,
    [property: JsonRequired] TicketPriority Priority,
    int? AssigneeId);

public sealed record RetryTriage([property: JsonRequired] Guid Revision);

public sealed record TicketRow(int Id, string Title, TicketStatus Status, TicketCategory Category,
    TicketPriority Priority, string Employee, string? Assignee, TriageStatus TriageStatus, DateTime UpdatedAt);

public sealed record TicketPage(IReadOnlyList<TicketRow> Items, int Total, int Page, int PageSize);
public sealed record TicketCounts(int Total, int Open, int InProgress, int Resolved);
public sealed record AgentView(int Id, string Name);
public sealed record ActivityView(string Actor, string Message, DateTime At);
public sealed record SuggestionView(TicketCategory Category, TicketPriority Priority, string Summary, TriageSource Source);
public sealed record TicketDetail(int Id, string Title, string Description, TicketStatus Status,
    TicketCategory Category, TicketPriority Priority, string Employee, int? AssigneeId, string? Assignee,
    TriageStatus TriageStatus, SuggestionView? Suggestion, DateTime CreatedAt, DateTime UpdatedAt,
    Guid Revision, IReadOnlyList<ActivityView> Activity);

[Authorize]
[ApiController]
[Route("api/tickets")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TicketsController(DeskDb db, TicketEvents events, IOptions<TriageOptions> triage) : ControllerBase
{
    private IQueryable<Ticket> VisibleTickets()
    {
        var query = db.Tickets.AsNoTracking();
        if (User.IsInRole(Roles.Agent)) return query;

        var userId = User.UserId();
        return query.Where(ticket => ticket.EmployeeId == userId);
    }

    [HttpGet]
    public async Task<TicketPage> List(CancellationToken ct, TicketStatus? status = null,
        TicketPriority? priority = null, [StringLength(120)] string? q = null,
        [Range(1, 10000)] int page = 1, [Range(1, 50)] int pageSize = 10)
    {
        var query = VisibleTickets();
        if (status.HasValue) query = query.Where(ticket => ticket.Status == status);
        if (priority.HasValue) query = query.Where(ticket => ticket.Priority == priority);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim().ToUpperInvariant();
            query = query.Where(ticket => ticket.Title.ToUpper().Contains(term) ||
                ticket.Description.ToUpper().Contains(term));
        }

        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(ticket => ticket.UpdatedAt).ThenByDescending(ticket => ticket.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(ticket => new TicketRow(ticket.Id, ticket.Title, ticket.Status, ticket.Category, ticket.Priority,
                ticket.Employee.Name, ticket.Assignee == null ? null : ticket.Assignee.Name,
                ticket.TriageStatus, ticket.UpdatedAt)).ToListAsync(ct);
        return new TicketPage(rows, total, page, pageSize);
    }

    [HttpGet("counts")]
    public async Task<TicketCounts> Counts(CancellationToken ct)
    {
        var counts = await VisibleTickets().GroupBy(ticket => ticket.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Status, item => item.Count, ct);
        return new TicketCounts(counts.Values.Sum(), counts.GetValueOrDefault(TicketStatus.Open),
            counts.GetValueOrDefault(TicketStatus.InProgress), counts.GetValueOrDefault(TicketStatus.Resolved));
    }

    [HttpGet("agents")]
    [Authorize(Roles = Roles.Agent)]
    public async Task<List<AgentView>> Agents(CancellationToken ct) => await db.Users.AsNoTracking()
        .Where(user => user.Role == Roles.Agent).OrderBy(user => user.Name)
        .Select(user => new AgentView(user.Id, user.Name)).ToListAsync(ct);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<TicketDetail>> Get(int id, CancellationToken ct)
    {
        var detail = await ReadDetail(VisibleTickets(), id, User.IsInRole(Roles.Agent), ct);
        if (detail is null) return NotFound();
        return detail;
    }

    [HttpPost]
    public async Task<ActionResult<TicketDetail>> Create(CreateTicket input, CancellationToken ct)
    {
        var title = input.Title.Trim();
        var description = input.Description.Trim();
        if (title.Length < 5 || description.Length < 12)
        {
            return Problem(statusCode: 400, title: "Enter a title of at least 5 characters and a description of at least 12 characters.");
        }

        var ticket = new Ticket { Title = title, Description = description, EmployeeId = User.UserId() };
        if (triage.Value.Mode == "Manual") ticket.TriageStatus = TriageStatus.ManualReview;
        ticket.Activity.Add(new TicketActivity { Actor = User.Identity!.Name!, Message = "Submitted the ticket." });
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync(ct);
        var detail = await ReadDetail(VisibleTickets(), ticket.Id, User.IsInRole(Roles.Agent), ct);
        await events.ChangedAsync(ticket);
        return CreatedAtAction(nameof(Get), new { id = ticket.Id }, detail);
    }

    [HttpPut("{id:int}")]
    [Authorize(Roles = Roles.Agent)]
    public async Task<ActionResult<TicketDetail>> Update(int id, UpdateTicket input, CancellationToken ct)
    {
        var ticket = await db.Tickets.Include(item => item.Assignee)
            .SingleOrDefaultAsync(item => item.Id == id, ct);
        if (ticket is null) return NotFound();
        if (ticket.Revision != input.Revision) return Stale();

        var changes = new List<string>();
        if (ticket.Status != input.Status) changes.Add($"Status: {Display(input.Status)}");
        if (ticket.Priority != input.Priority) changes.Add($"Priority: {input.Priority}");
        if (ticket.Category != input.Category) changes.Add($"Category: {input.Category}");
        if (ticket.AssigneeId != input.AssigneeId)
        {
            DeskUser? assignee = null;
            if (input.AssigneeId is int assigneeId)
            {
                assignee = await db.Users.SingleOrDefaultAsync(user => user.Id == assigneeId && user.Role == Roles.Agent, ct);
                if (assignee is null) return Problem(statusCode: 400, title: "The assignee must be a support agent.");
            }
            ticket.Assignee = assignee;
            ticket.AssigneeId = assignee?.Id;
            changes.Add(assignee is null ? "Unassigned" : $"Assigned to {assignee.Name}");
        }

        if (changes.Count == 0) return (await ReadDetail(VisibleTickets(), id, true, ct))!;
        ticket.Status = input.Status;
        ticket.Priority = input.Priority;
        ticket.Category = input.Category;
        RecordEdit(ticket, string.Join(" · ", changes));
        return await SaveEdit(ticket, ct);
    }

    [HttpPost("{id:int}/triage/retry")]
    [Authorize(Roles = Roles.Agent)]
    public async Task<ActionResult<TicketDetail>> Retry(int id, RetryTriage input, CancellationToken ct)
    {
        var ticket = await db.Tickets.FindAsync([id], ct);
        if (ticket is null) return NotFound();
        if (ticket.Revision != input.Revision) return Stale();
        if (ticket.TriageStatus != TriageStatus.ManualReview || triage.Value.Mode == "Manual")
        {
            return Problem(statusCode: 409, title: "Triage can be retried after manual review is requested and a triage provider is enabled.");
        }

        ticket.TriageStatus = TriageStatus.Pending;
        RecordEdit(ticket, "Requested another triage attempt.");
        return await SaveEdit(ticket, ct);
    }

    private async Task<ActionResult<TicketDetail>> SaveEdit(Ticket ticket, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Stale(); }
        var detail = await ReadDetail(VisibleTickets(), ticket.Id, true, ct);
        await events.ChangedAsync(ticket);
        return detail!;
    }

    private void RecordEdit(Ticket ticket, string message)
    {
        ticket.Revision = Guid.NewGuid();
        ticket.UpdatedAt = DateTime.UtcNow;
        ticket.Activity.Add(new TicketActivity { Actor = User.Identity!.Name!, Message = message });
    }

    private ObjectResult Stale() => Problem(statusCode: 409, title: "This ticket changed. Reload it before saving.");

    private static string Display(TicketStatus status) => status == TicketStatus.InProgress ? "In progress" : status.ToString();

    private static async Task<TicketDetail?> ReadDetail(IQueryable<Ticket> query, int id, bool agent, CancellationToken ct)
    {
        var ticket = await query.Include(item => item.Employee).Include(item => item.Assignee)
            .Include(item => item.Activity).SingleOrDefaultAsync(item => item.Id == id, ct);
        if (ticket is null) return null;
        var suggestion = agent && ticket.SuggestedCategory is TicketCategory category &&
            ticket.SuggestedPriority is TicketPriority priority && ticket.TriageSource is TriageSource source
            ? new SuggestionView(category, priority, ticket.SuggestedSummary!, source)
            : null;
        return new TicketDetail(ticket.Id, ticket.Title, ticket.Description, ticket.Status, ticket.Category,
            ticket.Priority, ticket.Employee.Name, ticket.AssigneeId, ticket.Assignee?.Name, ticket.TriageStatus,
            suggestion, ticket.CreatedAt, ticket.UpdatedAt, ticket.Revision, ticket.Activity
                .OrderByDescending(item => item.Id).Select(item => new ActivityView(item.Actor, item.Message, item.At)).ToList());
    }
}
