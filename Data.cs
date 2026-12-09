using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace SupportDesk;

public enum TicketStatus { Open, InProgress, Resolved }
public enum TicketCategory { Access, Hardware, Network, Software, Other }
public enum TicketPriority { Low, Normal, High, Urgent }
public enum TriageStatus { Pending, Suggested, ManualReview }
public enum TriageSource { Demo, Ai }

public static class Roles
{
    public const string Employee = "Employee";
    public const string Agent = "Agent";
}

public sealed class DeskUser
{
    public int Id { get; set; }
    public required string Email { get; set; }
    public required string Name { get; set; }
    public required string Role { get; set; }
    public string PasswordHash { get; set; } = "";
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
    public TriageSource? TriageSource { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid Revision { get; set; } = Guid.NewGuid();
    public List<TicketActivity> Activity { get; set; } = [];
    public List<TicketEvidence> Evidence { get; set; } = [];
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

public sealed class DeskDb(DbContextOptions<DeskDb> options) : DbContext(options)
{
    public DbSet<DeskUser> Users => Set<DeskUser>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<TicketEvidence> Evidence => Set<TicketEvidence>();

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

        var ticket = modelBuilder.Entity<Ticket>();
        ticket.Property(item => item.Title).HasMaxLength(120);
        ticket.Property(item => item.Description).HasMaxLength(4000);
        ticket.Property(item => item.SuggestedSummary).HasMaxLength(360);
        ticket.Property(item => item.Revision).IsConcurrencyToken();
        ticket.HasOne(item => item.Employee).WithMany().HasForeignKey(item => item.EmployeeId)
            .OnDelete(DeleteBehavior.Restrict);
        ticket.HasOne(item => item.Assignee).WithMany().HasForeignKey(item => item.AssigneeId)
            .OnDelete(DeleteBehavior.Restrict);
        ticket.HasIndex(item => new { item.EmployeeId, item.UpdatedAt });
        ticket.HasIndex(item => new { item.Status, item.UpdatedAt });
        ticket.HasIndex(item => new { item.TriageStatus, item.Id });

        var activity = modelBuilder.Entity<TicketActivity>();
        activity.Property(item => item.Actor).HasMaxLength(80);
        activity.Property(item => item.Message).HasMaxLength(350);

        var evidence = modelBuilder.Entity<TicketEvidence>();
        evidence.ToTable("TicketEvidence", "dbo");
        evidence.Property(item => item.FileName).HasMaxLength(100);
        evidence.Property(item => item.ContentType).HasMaxLength(40);
        ticket.HasMany(item => item.Evidence).WithOne().HasForeignKey(item => item.TicketId);
    }
}

public sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
    value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

public static class DemoData
{
    public static async Task InitializeAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<DeskDb>();
        await db.Database.EnsureCreatedAsync();
        await EnsureEvidenceTableAsync(db);
        if (await db.Users.AnyAsync()) return;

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
            var user = new DeskUser { Email = email, Name = name, Role = role };
            user.PasswordHash = hasher.HashPassword(user, "SupportDesk!123");
            return user;
        }
    }

    private static async Task EnsureEvidenceTableAsync(DeskDb db)
    {
        // Databases initialized by the first release already contain the ticket tables.
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DECLARE @lockResult int;
            EXEC @lockResult = sys.sp_getapplock @Resource = N'SupportDesk.Schema',
                @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 10000;
            IF @lockResult < 0 THROW 50001, 'Could not lock the SupportDesk schema.', 1;

            IF OBJECT_ID(N'dbo.TicketEvidence', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.TicketEvidence (
                    Id int IDENTITY NOT NULL CONSTRAINT PK_TicketEvidence PRIMARY KEY,
                    TicketId int NOT NULL,
                    FileName nvarchar(100) NOT NULL,
                    ContentType nvarchar(40) NOT NULL,
                    Content varbinary(max) NOT NULL,
                    SizeBytes int NOT NULL,
                    CONSTRAINT FK_TicketEvidence_Tickets_TicketId
                        FOREIGN KEY (TicketId) REFERENCES dbo.Tickets (Id) ON DELETE CASCADE
                );
                CREATE INDEX IX_TicketEvidence_TicketId ON dbo.TicketEvidence (TicketId);
            END
            """);
        await transaction.CommitAsync();
    }

    private static Ticket Sample(string title, string description, DeskUser owner, DeskUser? assignee,
        TicketStatus status, TicketCategory category, TicketPriority priority, int minutes)
    {
        var at = DateTime.UtcNow.AddMinutes(-minutes);
        return new Ticket
        {
            Title = title, Description = description, Employee = owner, Assignee = assignee,
            Status = status, Category = category, Priority = priority, TriageStatus = TriageStatus.ManualReview,
            CreatedAt = at, UpdatedAt = at,
            Activity = [new TicketActivity { Actor = owner.Name, Message = "Submitted the ticket.", At = at }]
        };
    }
}
