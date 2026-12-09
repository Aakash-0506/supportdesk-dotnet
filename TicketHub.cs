using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace SupportDesk;

public interface ITicketClient
{
    Task TicketChanged(int ticketId);
}

[Authorize]
public sealed class TicketHub : Hub<ITicketClient>
{
    public const string AgentGroup = "support-agents";

    public override async Task OnConnectedAsync()
    {
        if (Context.User!.IsInRole(Roles.Agent))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, AgentGroup);
        }
        await base.OnConnectedAsync();
    }
}

public sealed class TicketEvents(IHubContext<TicketHub, ITicketClient> hub, ILogger<TicketEvents> logger)
{
    public async Task ChangedAsync(Ticket ticket)
    {
        try
        {
            await Task.WhenAll(hub.Clients.Group(TicketHub.AgentGroup).TicketChanged(ticket.Id),
                hub.Clients.User(ticket.EmployeeId.ToString()).TicketChanged(ticket.Id));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Ticket {TicketId} was saved but its live notification failed", ticket.Id);
        }
    }
}
