using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace SupportDesk;

public interface ITicketClient
{
    Task TicketChanged(int ticketId);
    Task SessionEnded();
}

[Authorize(Roles = Roles.TicketParticipants)]
public sealed class TicketHub : Hub<ITicketClient>
{
    internal static string SessionGroup(int id, Guid version) => $"ticket-session:{id}:{version:N}";

    public override async Task OnConnectedAsync()
    {
        var user = Context.User!;
        if (user.SessionVersion() is Guid version)
            await Groups.AddToGroupAsync(Context.ConnectionId, SessionGroup(user.UserId(), version));
        await base.OnConnectedAsync();
    }
}

public sealed class TicketEvents(IHubContext<TicketHub, ITicketClient> hub, DeskDb db, DeskSettings settings, ILogger<TicketEvents> logger)
{
    public Task ChangedAsync(Ticket ticket, bool agentsOnly = false) => ChangedAsync([ticket], agentsOnly);

    public async Task ChangedAsync(IReadOnlyCollection<Ticket> tickets, bool agentsOnly = false)
    {
        if (tickets.Count == 0) return;
        try
        {
            var owners = agentsOnly ? Array.Empty<int>() : tickets.Select(ticket => ticket.EmployeeId).Distinct().ToArray();
            var users = await db.Users.AsNoTracking().Where(user => user.IsActive && (settings.DemoEnabled || !user.IsDemo) &&
                (user.Role == Roles.Agent || (user.Role == Roles.Employee && owners.Contains(user.Id))))
                .Select(user => new { user.Id, user.SessionVersion, user.Role }).ToListAsync();
            var agents = users.Where(user => user.Role == Roles.Agent)
                .Select(user => TicketHub.SessionGroup(user.Id, user.SessionVersion)).ToArray();
            var employees = users.Where(user => user.Role == Roles.Employee)
                .ToDictionary(user => user.Id, user => TicketHub.SessionGroup(user.Id, user.SessionVersion));
            foreach (var ticket in tickets)
            {
                string[] audience = employees.TryGetValue(ticket.EmployeeId, out var owner) ? [.. agents, owner] : agents;
                if (audience.Length > 0) await hub.Clients.Groups(audience).TicketChanged(ticket.Id);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Live notification failed for a batch of {Count} saved tickets", tickets.Count);
        }
    }

    public async Task SessionEndedAsync(int id, Guid oldVersion)
    {
        try { await hub.Clients.Group(TicketHub.SessionGroup(id, oldVersion)).SessionEnded(); }
        catch (Exception exception) { logger.LogWarning(exception, "Could not notify user {UserId} of a session change", id); }
    }
}
