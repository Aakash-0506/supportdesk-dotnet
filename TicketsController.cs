using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace SupportDesk;

public sealed record CreateTicket(
    [Required, StringLength(120, MinimumLength = 5)] string Title,
    [Required, StringLength(4000, MinimumLength = 12)] string Description);

public sealed class CreateTicketForm
{
    [Required, StringLength(120, MinimumLength = 5)]
    public string Title { get; init; } = "";

    [Required, StringLength(4000, MinimumLength = 12)]
    public string Description { get; init; } = "";

    public List<IFormFile> Evidence { get; init; } = [];
}

public sealed record UpdateTicket(
    [property: JsonRequired] Guid Revision,
    [property: JsonRequired] TicketStatus Status,
    [property: JsonRequired] TicketCategory Category,
    [property: JsonRequired] TicketPriority Priority,
    int? AssigneeId, bool ReviewSuggestion = false);

public sealed record RetryTriage([property: JsonRequired] Guid Revision);
public sealed record AddComment([Required, StringLength(2000)] string Body, bool IsInternalNote = false);
public enum TicketQueue { Mine, Unassigned, ManualReview }
public enum TicketSort { Updated, Priority }

public sealed record TicketRow(int Id, string Title, TicketStatus Status, TicketCategory Category,
    TicketPriority Priority, string Employee, string? Assignee, TriageStatus TriageStatus, DateTime UpdatedAt, SlaView Sla);

public sealed record TicketPage(IReadOnlyList<TicketRow> Items, int Total, int Page, int PageSize);
public sealed record TicketCounts(int Total, int Open, int InProgress, int Resolved);
public sealed record AgentView(int Id, string Name);
public sealed record ActivityView(string Actor, string Message, DateTime At);
public sealed record EvidenceView(int Id, string FileName, string ContentType, int SizeBytes);
public sealed record CommentView(int Id, string Author, string Body, bool IsInternalNote, DateTime At);
public sealed record SlaView(DateTime ResponseDueAt, DateTime ResolutionDueAt, DateTime? FirstResponseAt, DateTime? ResolvedAt);
public sealed record SuggestionView(TicketCategory Category, TicketPriority Priority, string Summary, TriageSource Source,
    string? LogFinding = null);
public sealed record SimilarTicketView(int Id, string Title, TicketCategory Category, string? ClosingReply);
public sealed record TicketDetail(int Id, string Title, string Description, TicketStatus Status,
    TicketCategory Category, TicketPriority Priority, string Employee, int? AssigneeId, string? Assignee,
    TriageStatus TriageStatus, SuggestionView? Suggestion, DateTime CreatedAt, DateTime UpdatedAt,
    Guid Revision, IReadOnlyList<ActivityView> Activity, IReadOnlyList<EvidenceView> Evidence,
    IReadOnlyList<CommentView> Comments, SlaView Sla, SuggestionDecision? SuggestionDecision);

[Authorize(Roles = Roles.TicketParticipants)]
[ApiController]
[Route("api/tickets")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TicketsController(DeskDb db, TicketEvents events, IOptions<TriageOptions> triage, DeskSettings settings) : ControllerBase
{
    private IQueryable<Ticket> VisibleTickets()
    {
        var query = db.Tickets.AsNoTracking();
        if (User.IsInRole(Roles.Agent)) return query;

        var userId = User.UserId();
        return query.Where(ticket => ticket.EmployeeId == userId);
    }

    [HttpGet]
    public async Task<ActionResult<TicketPage>> List(CancellationToken ct, TicketStatus? status = null,
        TicketPriority? priority = null, [StringLength(120)] string? q = null,
        TicketQueue? queue = null, TicketSort sort = TicketSort.Updated,
        [Range(1, 10000)] int page = 1, [Range(1, 50)] int pageSize = 10)
    {
        var query = VisibleTickets();
        if (status.HasValue) query = query.Where(ticket => ticket.Status == status);
        if (priority.HasValue) query = query.Where(ticket => ticket.Priority == priority);
        if (queue.HasValue)
        {
            if (!User.IsInRole(Roles.Agent)) return Forbid();
            var agentId = User.UserId();
            query = queue switch
            {
                TicketQueue.Mine => query.Where(ticket => ticket.AssigneeId == agentId),
                TicketQueue.Unassigned => query.Where(ticket => ticket.AssigneeId == null),
                TicketQueue.ManualReview => query.Where(ticket => ticket.TriageStatus == TriageStatus.ManualReview),
                _ => query
            };
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            if (term.StartsWith('#') && int.TryParse(term.AsSpan(1), out var id) && id > 0)
                query = query.Where(ticket => ticket.Id == id);
            else
            {
                var numericMatch = int.TryParse(term, out var number) && number > 0;
                query = query.Where(ticket => (numericMatch && ticket.Id == number) || ticket.Title.Contains(term) ||
                    ticket.Description.Contains(term) || ticket.Employee.Name.Contains(term));
            }
        }

        var total = await query.CountAsync(ct);
        var ordered = sort == TicketSort.Priority ? query.OrderByDescending(ticket => ticket.Priority)
            .ThenByDescending(ticket => ticket.UpdatedAt) : query.OrderByDescending(ticket => ticket.UpdatedAt);
        var rows = await ordered.ThenByDescending(ticket => ticket.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(ticket => new TicketRow(ticket.Id, ticket.Title, ticket.Status, ticket.Category, ticket.Priority,
                ticket.Employee.Name, ticket.Assignee == null ? null : ticket.Assignee.Name,
                ticket.TriageStatus, ticket.UpdatedAt,
                ComputeSla(ticket.Priority, ticket.CreatedAt, ticket.FirstResponseAt, ticket.ResolvedAt))).ToListAsync(ct);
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
        .Where(user => user.IsActive && user.Role == Roles.Agent && (settings.DemoEnabled || !user.IsDemo)).OrderBy(user => user.Name)
        .Select(user => new AgentView(user.Id, user.Name)).ToListAsync(ct);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<TicketDetail>> Get(int id, CancellationToken ct)
    {
        var detail = await ReadDetail(id, ct);
        if (detail is null) return NotFound();
        return detail;
    }

    [HttpPost("{id:int}/ai-draft")]
    [Authorize(Roles = Roles.Agent)]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("DraftRequests")]
    public async Task<ActionResult<DraftReplyView>> Draft(int id, [FromServices] TriageEngine engine, CancellationToken ct)
    {
        var ticket = await VisibleTickets().Where(item => item.Id == id)
            .Select(item => new { item.Title, item.Description }).SingleOrDefaultAsync(ct);
        if (ticket is null) return NotFound();
        if (triage.Value.Mode == "Manual") return Problem(statusCode: 409, title: "Draft replies are disabled in Manual mode.");

        var replies = await db.Comments.AsNoTracking().Where(item => item.TicketId == id && !item.IsInternalNote)
            .OrderByDescending(item => item.Id).Take(12).Select(item => item.Body).ToListAsync(ct);
        replies.Reverse();
        var result = await engine.DraftReplyAsync(ticket.Title, ticket.Description, replies, ct);
        return result is null ? Problem(statusCode: 503, title: "A draft could not be generated. You can still write a reply.") : result;
    }

    [HttpGet("{id:int}/similar")]
    [Authorize(Roles = Roles.Agent)]
    public async Task<ActionResult<IReadOnlyList<SimilarTicketView>>> Similar(int id, CancellationToken ct)
    {
        var ticket = await VisibleTickets().Where(item => item.Id == id)
            .Select(item => new { item.Title, item.Category }).SingleOrDefaultAsync(ct);
        if (ticket is null) return NotFound();

        var terms = Regex.Matches(ticket.Title.ToLowerInvariant(), @"[\p{L}\p{N}]{3,}").Select(match => match.Value)
            .Where(term => term is not ("the" or "and" or "with" or "from" or "issue" or "error" or "ticket" or "when" or "for"))
            .Distinct().OrderByDescending(term => term.Length).Take(5).ToArray();
        var candidates = await db.Tickets.AsNoTracking().Where(item => item.Id != id && item.Status == TicketStatus.Resolved &&
                ((ticket.Category != TicketCategory.Other && item.Category == ticket.Category) ||
                 terms.Any(term => item.Title.ToLower().Contains(term))))
            .OrderByDescending(item => item.UpdatedAt).ThenByDescending(item => item.Id).Take(40)
            .Select(item => new { item.Id, item.Title, item.Category }).ToListAsync(ct);
        var ranked = candidates.OrderByDescending(item => terms.Count(term =>
                item.Title.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(item => item.Category == ticket.Category)
            .Take(5).Select(item => item.Id).ToArray();
        if (ranked.Length == 0) return Ok(Array.Empty<SimilarTicketView>());

        var results = await db.Tickets.AsNoTracking().Where(item => ranked.Contains(item.Id))
            .Select(item => new SimilarTicketView(item.Id, item.Title, item.Category,
                item.Comments.Where(comment => !comment.IsInternalNote && (item.ResolvedAt == null || comment.At <= item.ResolvedAt))
                    .OrderByDescending(comment => comment.At).ThenByDescending(comment => comment.Id)
                    .Select(comment => comment.Body).FirstOrDefault())).ToDictionaryAsync(item => item.Id, ct);
        return Ok(ranked.Where(results.ContainsKey).Select(id => results[id]).ToArray());
    }

    [HttpPost("{id:int}/comments")]
    [Consumes("application/json")]
    [RequestSizeLimit(16 * 1024)]
    public async Task<ActionResult<CommentView>> Comment(int id, AddComment input, CancellationToken ct)
    {
        var isAgent = User.IsInRole(Roles.Agent);
        if (input.IsInternalNote && !isAgent) return Forbid();
        var body = input.Body.Trim();
        if (body.Length == 0) return Problem(statusCode: 400, title: "Enter a reply or note.");
        var ticket = await VisibleTickets().AsTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
        if (ticket is null) return NotFound();

        var comment = new TicketComment { TicketId = id, Author = User.Identity!.Name!, Body = body, IsInternalNote = input.IsInternalNote };
        db.Comments.Add(comment);
        // Internal notes must not change employee-visible timestamps or activity.
        if (!comment.IsInternalNote)
        {
            ticket.UpdatedAt = comment.At;
            ticket.Revision = Guid.NewGuid();
            if (isAgent) ticket.FirstResponseAt ??= comment.At;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Stale(); }
        await events.ChangedAsync(ticket, comment.IsInternalNote);
        return StatusCode(201, new CommentView(comment.Id, comment.Author, comment.Body, comment.IsInternalNote, comment.At));
    }

    [HttpGet("metrics")]
    [Authorize(Roles = Roles.Agent)]
    public async Task<IActionResult> Metrics(CancellationToken ct)
    {
        var query = VisibleTickets();
        var average = await query.AverageAsync(ticket => ticket.ResolvedDurationSeconds / 60.0, ct);
        var categories = await query.GroupBy(ticket => ticket.Category)
            .Select(group => new { category = group.Key, count = group.Count() }).ToListAsync(ct);
        var decisions = await query.Where(ticket => ticket.SuggestionDecision != null).GroupBy(ticket => ticket.SuggestionDecision)
            .Select(group => new { decision = group.Key, count = group.Count() }).ToListAsync(ct);
        return Ok(new { averageResolutionMinutes = average, categories,
            accepted = decisions.Where(item => item.decision == SuggestionDecision.Accepted).Sum(item => item.count),
            reviewed = decisions.Sum(item => item.count) });
    }

    [HttpPost]
    [Consumes("application/json")]
    [RequestSizeLimit(32 * 1024)]
    public Task<ActionResult<TicketDetail>> Create(CreateTicket input, CancellationToken ct) =>
        CreateCore(input.Title, input.Description, [], ct);

    [HttpPost]
    [Consumes("multipart/form-data")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(EvidenceLimits.UploadPolicy)]
    [RequestSizeLimit(EvidenceLimits.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = EvidenceLimits.MaxRequestBytes, ValueLengthLimit = 16000, ValueCountLimit = 8)]
    public Task<ActionResult<TicketDetail>> CreateWithEvidence([FromForm] CreateTicketForm input, CancellationToken ct) =>
        CreateCore(input.Title, input.Description, input.Evidence, ct);

    [HttpGet("{id:int}/evidence/{evidenceId:int}")]
    [EnableRateLimiting(EvidenceLimits.ReadPolicy)]
    public async Task<IActionResult> GetEvidence(int id, int evidenceId, [FromQuery] bool download, CancellationToken ct)
    {
        var evidence = await VisibleTickets().Where(ticket => ticket.Id == id).SelectMany(ticket => ticket.Evidence)
            .Where(item => item.Id == evidenceId)
            .Select(item => new { item.Content, item.ContentType, item.FileName }).SingleOrDefaultAsync(ct);
        if (evidence is null) return NotFound();
        if (download) return File(evidence.Content, evidence.ContentType, evidence.FileName);
        var disposition = new ContentDispositionHeaderValue("inline");
        disposition.SetHttpFileName(evidence.FileName);
        Response.GetTypedHeaders().ContentDisposition = disposition;
        return File(evidence.Content, evidence.ContentType);
    }

    private async Task<ActionResult<TicketDetail>> CreateCore(string title, string description,
        IReadOnlyList<IFormFile> evidence, CancellationToken ct)
    {
        title = title.Trim();
        description = description.Trim();
        if (title.Length < 5 || description.Length < 12)
        {
            return Problem(statusCode: 400, title: "Enter a title of at least 5 characters and a description of at least 12 characters.");
        }

        if (evidence.Count > EvidenceLimits.MaxFiles)
        {
            return Problem(statusCode: 400, title: "Attach at most three files to a ticket.");
        }

        var ticket = new Ticket { Title = title, Description = description, EmployeeId = User.UserId() };
        try
        {
            foreach (var file in evidence)
            {
                ticket.Evidence.Add(await EvidenceLimits.ReadAsync(file, ct));
            }
        }
        catch (EvidenceException exception)
        {
            return Problem(statusCode: 400, title: exception.Message);
        }

        if (triage.Value.Mode == "Manual") ticket.TriageStatus = TriageStatus.ManualReview;
        ticket.Activity.Add(new TicketActivity { Actor = User.Identity!.Name!, Message = "Submitted the ticket." });
        db.Tickets.Add(ticket);
        await db.SaveChangesAsync(ct);
        var detail = await ReadDetail(ticket.Id, ct);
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
                assignee = await db.Users.SingleOrDefaultAsync(user => user.Id == assigneeId && user.IsActive && user.Role == Roles.Agent &&
                    (settings.DemoEnabled || !user.IsDemo), ct);
                if (assignee is null) return Problem(statusCode: 400, title: "The assignee must be a support agent.");
            }
            ticket.Assignee = assignee;
            ticket.AssigneeId = assignee?.Id;
            changes.Add(assignee is null ? "Unassigned" : $"Assigned to {assignee.Name}");
        }

        if (ticket.SuggestedCategory.HasValue && (input.ReviewSuggestion || ticket.Category != input.Category || ticket.Priority != input.Priority))
        {
            var decision = ticket.SuggestedCategory == input.Category && ticket.SuggestedPriority == input.Priority
                ? SuggestionDecision.Accepted : SuggestionDecision.Overridden;
            if (ticket.SuggestionDecision != decision)
            {
                ticket.SuggestionDecision = decision;
                changes.Add($"Triage suggestion: {decision}");
            }
        }
        if (changes.Count == 0) return (await ReadDetail(id, ct))!;
        if (ticket.Status != input.Status)
        {
            ticket.ResolvedAt = input.Status == TicketStatus.Resolved ? DateTime.UtcNow : null;
            ticket.ResolvedDurationSeconds = (ticket.ResolvedAt - ticket.CreatedAt)?.TotalSeconds;
        }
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
        ticket.SuggestionDecision = null;
        RecordEdit(ticket, "Requested another triage attempt.");
        return await SaveEdit(ticket, ct);
    }

    private async Task<ActionResult<TicketDetail>> SaveEdit(Ticket ticket, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Stale(); }
        var detail = await ReadDetail(ticket.Id, ct);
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

    private async Task<TicketDetail?> ReadDetail(int id, CancellationToken ct)
    {
        var ticket = await VisibleTickets().Include(item => item.Employee).Include(item => item.Assignee)
            .Include(item => item.Activity).SingleOrDefaultAsync(item => item.Id == id, ct);
        if (ticket is null) return null;
        var evidence = await db.Evidence.AsNoTracking().Where(item => item.TicketId == id).OrderBy(item => item.Id)
            .Select(item => new EvidenceView(item.Id, item.FileName, item.ContentType, item.SizeBytes)).ToListAsync(ct);
        var isAgent = User.IsInRole(Roles.Agent);
        var comments = await db.Comments.AsNoTracking().Where(item => item.TicketId == id && (isAgent || !item.IsInternalNote))
            .OrderBy(item => item.Id).Select(item => new CommentView(item.Id, item.Author, item.Body, item.IsInternalNote, item.At)).ToListAsync(ct);
        var suggestion = isAgent && ticket.SuggestedCategory is TicketCategory category &&
            ticket.SuggestedPriority is TicketPriority priority && ticket.TriageSource is TriageSource source
            ? new SuggestionView(category, priority, ticket.SuggestedSummary!, source, ticket.SuggestedLogFinding)
            : null;
        return new TicketDetail(ticket.Id, ticket.Title, ticket.Description, ticket.Status, ticket.Category,
            ticket.Priority, ticket.Employee.Name, ticket.AssigneeId, ticket.Assignee?.Name, ticket.TriageStatus,
            suggestion, ticket.CreatedAt, ticket.UpdatedAt, ticket.Revision, ticket.Activity
                .OrderByDescending(item => item.Id).Select(item => new ActivityView(item.Actor, item.Message, item.At)).ToList(),
            evidence, comments, ComputeSla(ticket.Priority, ticket.CreatedAt, ticket.FirstResponseAt, ticket.ResolvedAt),
            isAgent ? ticket.SuggestionDecision : null);
    }

    private static SlaView ComputeSla(TicketPriority priority, DateTime createdAt, DateTime? responseAt, DateTime? resolvedAt)
    {
        var (responseHours, resolutionHours) = priority switch
        {
            TicketPriority.Urgent => (1, 4), TicketPriority.High => (4, 12), TicketPriority.Low => (48, 120), _ => (24, 72)
        };
        return new SlaView(createdAt.AddHours(responseHours), createdAt.AddHours(resolutionHours), responseAt, resolvedAt);
    }
}
