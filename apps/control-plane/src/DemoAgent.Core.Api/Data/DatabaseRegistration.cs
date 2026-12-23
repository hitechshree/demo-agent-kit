using DemoAgent.Core.Api.Audit;
using DemoAgent.Shared.Data;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DemoAgent.Core.Api.Data;

/// <summary>
/// Wires <see cref="DemoAgentDb"/> for the app role with the tenant interceptor (02-database.md section 2) and the
/// config-change audit interceptor (ADR 0045).
/// </summary>
public static class DatabaseRegistration
{
    /// <summary>History table for EF migrations; outside the dropped schemas so Down can run cleanly.</summary>
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static IServiceCollection AddDemoAgentDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<DatabaseOptions>().Bind(configuration);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<TenantConnectionInterceptor>();
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ConfigAuditInterceptor>();
        services.AddSingleton(sp => CreateDataSource(sp.GetRequiredService<IOptions<DatabaseOptions>>().Value.AppConnection));
        services.AddDbContext<DemoAgentDb>((sp, builder) =>
            Configure(builder, sp.GetRequiredService<NpgsqlDataSource>())
                .AddInterceptors(sp.GetRequiredService<TenantConnectionInterceptor>(), sp.GetRequiredService<ConfigAuditInterceptor>()));
        return services;
    }

    /// <summary>
    /// A data source with pgvector types registered. The tenant setting lives on the session (ADR 0011), so the pool
    /// must reset connections on return: settings that turn the reset off or share connections are refused.
    /// </summary>
    public static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Database connection string is not configured (see .env.example).");
        }

        var builder = new NpgsqlDataSourceBuilder(connectionString);
        if (builder.ConnectionStringBuilder.NoResetOnClose || builder.ConnectionStringBuilder.Multiplexing)
        {
            throw new InvalidOperationException(
                "No Reset On Close and Multiplexing are not allowed: the tenant setting could leak between requests.");
        }

        builder.UseVector();
        return builder.Build();
    }

    /// <summary>Provider settings shared by the app, the migrator, design time and tests.</summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .UseNpgsql(dataSource, npgsql => npgsql
                .UseVector()
                .MigrationsHistoryTable(MigrationsHistoryTable, "public"))
            .UseSnakeCaseNamingConvention();
    }
}
