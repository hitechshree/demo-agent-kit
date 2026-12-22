using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DemoAgent.Core.Api.Data;

/// <summary>Lets <c>dotnet ef migrations add</c> build the model without a database or the web host.</summary>
internal sealed class DesignTimeDbFactory : IDesignTimeDbContextFactory<DemoAgentDb>
{
    public DemoAgentDb CreateDbContext(string[] args)
    {
        var dataSource = DatabaseRegistration.CreateDataSource("Host=localhost;Database=design_time_only");
        var builder = new DbContextOptionsBuilder<DemoAgentDb>();
        DatabaseRegistration.Configure(builder, dataSource);
        return new DemoAgentDb(builder.Options);
    }
}
