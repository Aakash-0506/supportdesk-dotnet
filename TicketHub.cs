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
    public static string OwnerGroup(int id) => $"ticket-owner:{id}";

    public override async Task OnConnectedAsync()
    {
        if (Context.User!.IsInRole(Roles.Agent))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, AgentGroup);
        }
        else if (Context.User.IsInRole(Roles.Employee))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, OwnerGroup(Context.User.UserId()));
        }
        await base.OnConnectedAsync();
    }
}

public sealed class TicketEvents(IHubContext<TicketHub, ITicketClient> hub, ILogger<TicketEvents> logger)
{
    public async Task ChangedAsync(Ticket ticket, bool agentsOnly = false)
    {
        try
        {
            var audience = agentsOnly ? hub.Clients.Group(TicketHub.AgentGroup) :
                hub.Clients.Groups([TicketHub.AgentGroup, TicketHub.OwnerGroup(ticket.EmployeeId)]);
            await audience.TicketChanged(ticket.Id);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Ticket {TicketId} was saved but its live notification failed", ticket.Id);
        }
    }
}
