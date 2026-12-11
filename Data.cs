using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace SupportDesk;

public enum TicketStatus { Open, InProgress, Resolved }
public enum TicketCategory { Access, Hardware, Network, Software, Other }
public enum TicketPriority { Low, Normal, High, Urgent }
public enum TriageStatus { Pending, Suggested, ManualReview }
public enum TriageSource { Demo, Ai }
public enum SuggestionDecision { Accepted, Overridden }

public static class Roles
{
    public const string Employee = "Employee";
    public const string Agent = "Agent";
    public const string Admin = "Admin";
    public const string TicketParticipants = Employee + "," + Agent;
}

public sealed class DeskUser
{
    public int Id { get; set; }
    public required string Email { get; set; }
    public required string Name { get; set; }
    public required string Role { get; set; }
    public string PasswordHash { get; set; } = "";
    public bool IsDemo { get; set; }
    public bool IsActive { get; set; } = true;
    public int FailedLoginCount { get; set; }
    public DateTime? LockedUntil { get; set; }
    public Guid SessionVersion { get; set; } = Guid.NewGuid();
    public string? ResetTokenHash { get; set; }
    public DateTime? ResetExpiresAt { get; set; }
}

public sealed class Ticket
{
    public int Id { get; set; }
    public required string Title { get; set; }
    public required string Description { get; set; }
    public TicketStatus Status { get; set; } = TicketStatus.Open;
    public TicketCategory Category { get; set; } = TicketCategory.Other;
    public TicketPriority Priority { get; set; } = TicketPriority.Normal;
    public int EmployeeId { get; set; }
    public DeskUser Employee { get; set; } = null!;
    public int? AssigneeId { get; set; }
    public DeskUser? Assignee { get; set; }
    public TriageStatus TriageStatus { get; set; } = TriageStatus.Pending;
    public TicketCategory? SuggestedCategory { get; set; }
    public TicketPriority? SuggestedPriority { get; set; }
    public string? SuggestedSummary { get; set; }
    public string? SuggestedLogFinding { get; set; }
    public TriageSource? TriageSource { get; set; }
    public SuggestionDecision? SuggestionDecision { get; set; }
    public DateTime? FirstResponseAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public double? ResolvedDurationSeconds { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid Revision { get; set; } = Guid.NewGuid();
    public List<TicketActivity> Activity { get; set; } = [];
    public List<TicketEvidence> Evidence { get; set; } = [];
    public List<TicketComment> Comments { get; set; } = [];
}

public sealed class TicketActivity
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public required string Actor { get; set; }
    public required string Message { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

public sealed class TicketEvidence
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public required byte[] Content { get; set; }
    public int SizeBytes { get; set; }
}

public sealed class TicketComment
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public required string Author { get; set; }
    public required string Body { get; set; }
    public bool IsInternalNote { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}

public sealed class DeskDb(DbContextOptions<DeskDb> options) : DbContext(options)
{
    public DbSet<DeskUser> Users => Set<DeskUser>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<TicketEvidence> Evidence => Set<TicketEvidence>();
    public DbSet<TicketComment> Comments => Set<TicketComment>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration) =>
        configuration.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var user = modelBuilder.Entity<DeskUser>();
        user.HasIndex(item => item.Email).IsUnique();
        user.Property(item => item.Email).HasMaxLength(200);
        user.Property(item => item.Name).HasMaxLength(80);
        user.Property(item => item.Role).HasMaxLength(20);
        user.Property(item => item.PasswordHash).HasMaxLength(300);
        user.Property(item => item.ResetTokenHash).HasMaxLength(64);
        user.Property(item => item.SessionVersion).IsConcurrencyToken();
        user.Property(item => item.IsActive).HasDefaultValue(true);

        var ticket = modelBuilder.Entity<Ticket>();
        ticket.Property(item => item.Title).HasMaxLength(120);
        ticket.Property(item => item.Description).HasMaxLength(4000);
        ticket.Property(item => item.SuggestedSummary).HasMaxLength(360);
        ticket.Property(item => item.SuggestedLogFinding).HasMaxLength(360);
        ticket.Property(item => item.Revision).IsConcurrencyToken();
        ticket.HasOne(item => item.Employee).WithMany().HasForeignKey(item => item.EmployeeId)
            .OnDelete(DeleteBehavior.Restrict);
        ticket.HasOne(item => item.Assignee).WithMany().HasForeignKey(item => item.AssigneeId)
            .OnDelete(DeleteBehavior.Restrict);
        ticket.HasIndex(item => new { item.EmployeeId, item.UpdatedAt });
        ticket.HasIndex(item => new { item.Status, item.UpdatedAt });
        ticket.HasIndex(item => new { item.TriageStatus, item.Id });
        ticket.HasIndex(item => new { item.AssigneeId, item.UpdatedAt });

        var activity = modelBuilder.Entity<TicketActivity>();
        activity.Property(item => item.Actor).HasMaxLength(80);
        activity.Property(item => item.Message).HasMaxLength(350);

        var evidence = modelBuilder.Entity<TicketEvidence>();
        evidence.ToTable("TicketEvidence", "dbo");
        evidence.Property(item => item.FileName).HasMaxLength(100);
        evidence.Property(item => item.ContentType).HasMaxLength(40);
        ticket.HasMany(item => item.Evidence).WithOne().HasForeignKey(item => item.TicketId);

        var comment = modelBuilder.Entity<TicketComment>();
        comment.ToTable("TicketComments");
        comment.Property(item => item.Author).HasMaxLength(80);
        comment.Property(item => item.Body).HasMaxLength(2000);
        ticket.HasMany(item => item.Comments).WithOne().HasForeignKey(item => item.TicketId);
    }
}

public sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
    value => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc),
    value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

public static class DemoData
{
    public static async Task InitializeAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<DeskDb>();
        await DeskSchema.InitializeAsync(db);
        var settings = services.GetRequiredService<DeskSettings>();
        await AccountAdministration.BootstrapAsync(services, db);
        if (!settings.DemoEnabled || await db.Users.AnyAsync(user => user.IsDemo)) return;

        var hasher = services.GetRequiredService<IPasswordHasher<DeskUser>>();
        var employee = User("employee@supportdesk.local", "Aarav Mehta", Roles.Employee);
        var secondEmployee = User("employee2@supportdesk.local", "Meera Patel", Roles.Employee);
        var agent = User("agent@supportdesk.local", "Neha Rao", Roles.Agent);
        var secondAgent = User("agent2@supportdesk.local", "Vikram Shah", Roles.Agent);
        db.Users.AddRange(employee, secondEmployee, agent, secondAgent);
        db.Tickets.AddRange(
            Sample("VPN disconnects every few minutes", "The VPN reconnects repeatedly while opening the company file share.",
                employee, null, TicketStatus.Open, TicketCategory.Network, TicketPriority.High, 5),
            Sample("Cannot sign in to the HR portal", "The HR portal rejects my password even after a reset.",
                employee, agent, TicketStatus.InProgress, TicketCategory.Access, TicketPriority.Normal, 29),
            Sample("External monitor is flickering", "The monitor flickers when it is connected to the docking station.",
                secondEmployee, secondAgent, TicketStatus.InProgress, TicketCategory.Hardware, TicketPriority.Normal, 55),
            Sample("Need access to the finance printer", "The shared printer is missing from my list of devices.",
                employee, secondAgent, TicketStatus.Resolved, TicketCategory.Hardware, TicketPriority.Low, 108));
        await db.SaveChangesAsync();

        DeskUser User(string email, string name, string role)
        {
            var user = new DeskUser { Email = email, Name = name, Role = role, IsDemo = true };
            user.PasswordHash = hasher.HashPassword(user, "SupportDesk!123");
            return user;
        }
    }

    private static Ticket Sample(string title, string description, DeskUser owner, DeskUser? assignee,
        TicketStatus status, TicketCategory category, TicketPriority priority, int minutes)
    {
        var at = DateTime.UtcNow.AddMinutes(-minutes);
        return new Ticket
        {
            Title = title, Description = description, Employee = owner, Assignee = assignee,
            Status = status, Category = category, Priority = priority, TriageStatus = TriageStatus.Suggested,
            SuggestedCategory = category, SuggestedPriority = priority, SuggestedSummary = title, TriageSource = TriageSource.Demo,
            FirstResponseAt = status == TicketStatus.Open ? null : at.AddMinutes(1),
            ResolvedAt = status == TicketStatus.Resolved ? at.AddMinutes(20) : null,
            ResolvedDurationSeconds = status == TicketStatus.Resolved ? 20 * 60 : null,
            CreatedAt = at, UpdatedAt = at,
            Activity = [new TicketActivity { Actor = owner.Name, Message = "Submitted the ticket.", At = at }]
        };
    }
}
