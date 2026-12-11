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
    public async Task ChangedAsync(Ticket ticket, bool agentsOnly = false)
    {
        try
        {
            var users = await db.Users.AsNoTracking().Where(user => user.IsActive && (settings.DemoEnabled || !user.IsDemo) &&
                (user.Role == Roles.Agent || (!agentsOnly && user.Id == ticket.EmployeeId && user.Role == Roles.Employee)))
                .Select(user => new { user.Id, user.SessionVersion }).ToListAsync();
            await hub.Clients.Groups(users.Select(user => TicketHub.SessionGroup(user.Id, user.SessionVersion)).ToArray())
                .TicketChanged(ticket.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Ticket {TicketId} was saved but its live notification failed", ticket.Id);
        }
    }

    public async Task SessionEndedAsync(int id, Guid oldVersion)
    {
        try { await hub.Clients.Group(TicketHub.SessionGroup(id, oldVersion)).SessionEnded(); }
        catch (Exception exception) { logger.LogWarning(exception, "Could not notify user {UserId} of a session change", id); }
    }
}
