using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace SupportDesk.Tests;

public sealed class ConnectionStringTests
{
    [Fact]
    public void SeparateContainerPasswordIsEscapedBySqlClient()
    {
        const string fixturePassword = "fixture;'\"&password";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:SqlServer"] = "Server=database;Database=SupportDesk;User ID=sa;Encrypt=True",
            ["SqlServer:Password"] = fixturePassword
        }).Build();
        var parsed = new SqlConnectionStringBuilder(DeskSchema.ConnectionString(config));
        Assert.Equal(fixturePassword, parsed.Password);
        Assert.Equal("database", parsed.DataSource);
    }
}
