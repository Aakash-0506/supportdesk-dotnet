using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace SupportDesk;

public sealed class DesignFactory : IDesignTimeDbContextFactory<DeskDb>
{
    public DeskDb CreateDbContext(string[] args)
    {
        var config = new ConfigurationBuilder().AddJsonFile("appsettings.json").AddEnvironmentVariables().Build();
        return new DeskDb(new DbContextOptionsBuilder<DeskDb>()
            .UseSqlServer(DeskSchema.ConnectionString(config)).Options);
    }
}
