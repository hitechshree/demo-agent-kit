using DemoAgent.Core.Api.Cli;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.UnitTests.Data;

public sealed class DatabaseModelTests
{
    private static DemoAgentDb OfflineDb()
    {
        var dataSource = DatabaseRegistration.CreateDataSource("Host=localhost;Database=none;Username=none");
        var builder = new DbContextOptionsBuilder<DemoAgentDb>();
        DatabaseRegistration.Configure(builder, dataSource);
        return new DemoAgentDb(builder.Options);
    }

    [Fact]
    public void Model_has_no_changes_missing_from_the_migrations()
    {
        using var db = OfflineDb();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Every_entity_maps_to_core_or_knowledge_with_snake_case_columns()
    {
        using var db = OfflineDb();
        var entities = db.Model.GetEntityTypes().ToList();
        Assert.Equal(24, entities.Count); // + Job (ADR 0031), knowledge.decks and knowledge.deck_slides (ADR 0032), OAuthState and IntegrationDelivery (ADR 0026)
        Assert.All(entities, e => Assert.True(e.GetSchema() is "core" or "knowledge", e.Name));
        Assert.All(entities.SelectMany(e => e.GetProperties()),
            p => Assert.Equal(p.GetColumnName().ToLowerInvariant(), p.GetColumnName()));
    }

    [Fact]
    public void Migration_sql_scripts_are_embedded()
    {
        Assert.Contains("ENABLE ROW LEVEL SECURITY", SqlScripts.Load("0001_initial_up.sql"), StringComparison.Ordinal);
        Assert.Contains("DROP SCHEMA", SqlScripts.Load("0001_initial_down.sql"), StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => SqlScripts.Load("missing.sql"));
    }

    [Fact]
    public void Empty_connection_string_is_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => DatabaseRegistration.CreateDataSource(" "));
    }

    [Theory]
    [InlineData("Host=localhost;Database=none;Username=none;No Reset On Close=true")]
    [InlineData("Host=localhost;Database=none;Username=none;Multiplexing=true")]
    public void Pool_settings_that_could_leak_the_tenant_are_rejected(string connection)
    {
        Assert.Throws<InvalidOperationException>(() => DatabaseRegistration.CreateDataSource(connection));
    }

    [Fact]
    public void Registration_wires_tenant_context_and_db()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["POSTGRES_CONNECTION"] = "Host=localhost;Database=none;Username=none",
        }).Build();
        using var provider = new ServiceCollection().AddLogging().AddDemoAgentDatabase(config).BuildServiceProvider();
        using var scope = provider.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<TenantContext>();
        Assert.Same(tenant, scope.ServiceProvider.GetRequiredService<ITenantContext>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<DemoAgentDb>());
    }

    [Theory]
    [InlineData(new[] { "migrate" }, true)]
    [InlineData(new[] { "seed" }, true)]
    [InlineData(new[] { "serve" }, false)]
    [InlineData(new string[0], false)]
    public void Database_commands_are_recognised(string[] args, bool expected)
    {
        Assert.Equal(expected, DatabaseCommands.IsCommand(args));
    }

    [Fact]
    public void Seed_file_matches_the_fixture_app()
    {
        var seed = SeedFile.Load("http://fixture-app:4000");
        Assert.Equal(13, seed.Pages.Count);
        Assert.Equal(5, seed.Features.Count);
        Assert.Equal(5, seed.Playbooks.Count);
        Assert.Equal(3, seed.ForbiddenRules.Count);
        Assert.Equal(["http://fixture-app:4000/login**"], seed.LoginUrlGlobs);
        Assert.Equal("Dashboard", seed.HomeMarker);
        Assert.All(seed.Playbooks, p => Assert.True(p.Steps.GetArrayLength() > 0));
        // Hard rule 1: playbook steps name elements by role and name, never by selector or coordinates.
        var json = string.Join("\n", seed.Playbooks.Select(p => p.Steps.GetRawText()));
        Assert.DoesNotContain("selector", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("xpath", json, StringComparison.OrdinalIgnoreCase);
    }
}
