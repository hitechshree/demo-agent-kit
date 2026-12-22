using DemoAgent.Shared.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.UnitTests.Storage;

public sealed class ObjectStoreOptionsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Defaults_to_the_file_store_without_an_endpoint()
    {
        var options = ObjectStoreOptions.FromConfiguration(Config());
        Assert.Equal(ObjectStoreProvider.File, options.Provider);
        Assert.Equal(ObjectStoreOptions.DefaultFilePath, options.FilePath);
        Assert.Equal(Path.Combine("run/objects", "sessions"), options.FileRootFor(ObjectBuckets.Sessions));
        Assert.Equal("run/objects", options.FileRootFor(ObjectBuckets.Knowledge));
    }

    [Fact]
    public void An_endpoint_selects_s3_with_path_style_and_the_configured_buckets()
    {
        var options = ObjectStoreOptions.FromConfiguration(Config(("OBJECT_STORE_ENDPOINT", "http://minio:9000"),
            ("OBJECT_STORE_KEY", "k"), ("OBJECT_STORE_SECRET", "s"), ("OBJECT_STORE_SESSIONS_BUCKET", "acme-sessions"),
            ("OBJECT_STORE_REGION", "eu-west-1")));
        Assert.Equal(ObjectStoreProvider.S3, options.Provider);
        Assert.True(options.ForcePathStyle);
        Assert.Equal("acme-sessions", options.BucketFor(ObjectBuckets.Sessions));
        Assert.Equal("knowledge", options.BucketFor(ObjectBuckets.Knowledge));
        Assert.Equal("eu-west-1", options.Region);
        Assert.DoesNotContain("k, ", options.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SecretKey", options.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_provider_setting_wins_over_the_endpoint()
    {
        Assert.Equal(ObjectStoreProvider.File, ObjectStoreOptions.FromConfiguration(Config(
            ("OBJECT_STORE_PROVIDER", "FILE"), ("OBJECT_STORE_ENDPOINT", "http://minio:9000"))).Provider);
        var aws = ObjectStoreOptions.FromConfiguration(Config(("OBJECT_STORE_PROVIDER", "s3"), ("OBJECT_STORE_FORCE_PATH_STYLE", "false")));
        Assert.Equal(ObjectStoreProvider.S3, aws.Provider);
        Assert.Null(aws.Endpoint);
        Assert.Null(aws.AccessKey);
        Assert.False(aws.ForcePathStyle);
    }

    [Theory]
    [InlineData("OBJECT_STORE_PROVIDER", "azure")]
    [InlineData("OBJECT_STORE_ENDPOINT", "minio:9000")]
    [InlineData("OBJECT_STORE_ENDPOINT", "http://user:pw@minio:9000")]
    [InlineData("OBJECT_STORE_FORCE_PATH_STYLE", "maybe")]
    [InlineData("OBJECT_STORE_SESSIONS_BUCKET", "Bad_Bucket")]
    [InlineData("OBJECT_STORE_KEY", "only-key")]
    public void Rejects_bad_settings(string key, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ObjectStoreOptions.FromConfiguration(key == "OBJECT_STORE_PROVIDER"
                ? Config((key, value))
                : Config(("OBJECT_STORE_PROVIDER", "s3"), (key, value))));
        Assert.Contains(key == "OBJECT_STORE_KEY" ? "OBJECT_STORE_SECRET" : key, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "OBJECT_STORE_ENDPOINT")]
    [InlineData("http://minio:9000", "https")]
    public void Production_refuses_the_file_store_and_plain_http(string? endpoint, string message)
    {
        var config = Config(("DEPLOYMENT_ENVIRONMENT", "production"), ("OBJECT_STORE_ENDPOINT", endpoint));
        var error = Assert.Throws<InvalidOperationException>(() => ObjectStoreOptions.FromConfiguration(config).RequireSafeFor(config));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        var safe = Config(("DEPLOYMENT_ENVIRONMENT", "production"), ("OBJECT_STORE_ENDPOINT", "https://s3.example.test"));
        Assert.Equal(ObjectStoreProvider.S3, ObjectStoreOptions.FromConfiguration(safe).RequireSafeFor(safe).Provider);
    }

    [Fact]
    public void Unknown_logical_buckets_are_rejected()
    {
        var options = ObjectStoreOptions.FromConfiguration(Config());
        Assert.Throws<ArgumentOutOfRangeException>(() => options.BucketFor("assets"));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.FileRootFor("assets"));
    }

    [Fact]
    public async Task Registration_wires_keyed_file_stores_and_the_default_bucket()
    {
        var root = Path.Combine(Path.GetTempPath(), "da-reg-" + Guid.NewGuid().ToString("N"));
        var services = new ServiceCollection().AddDemoAgentObjectStores(
            Config(("DEPLOYMENT_ENVIRONMENT", "test"), ("OBJECT_STORE_PATH", root)), ObjectBuckets.Sessions);
        await using var provider = services.BuildServiceProvider();

        var sessions = provider.GetRequiredKeyedService<IObjectStore>(ObjectBuckets.Sessions);
        await sessions.PutAsync("tenants/t/sessions/s/a.json", new MemoryStream([1]), "application/json", default);

        Assert.Same(sessions, provider.GetRequiredService<IObjectStore>());
        Assert.IsType<FileObjectStore>(provider.GetRequiredKeyedService<IObjectStore>(ObjectBuckets.Knowledge));
        Assert.True(File.Exists(Path.Combine(root, "sessions", "tenants", "t", "sessions", "s", "a.json")));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Registration_wires_s3_stores_on_one_client()
    {
        var services = new ServiceCollection().AddDemoAgentObjectStores(Config(("DEPLOYMENT_ENVIRONMENT", "production"),
            ("OBJECT_STORE_ENDPOINT", "https://minio.example.test"), ("OBJECT_STORE_KEY", "k"), ("OBJECT_STORE_SECRET", "s"),
            ("OBJECT_STORE_KNOWLEDGE_BUCKET", "acme-docs")), ObjectBuckets.Knowledge);
        await using var provider = services.BuildServiceProvider();

        var knowledge = Assert.IsType<S3ObjectStore>(provider.GetRequiredService<IObjectStore>());
        var sessions = Assert.IsType<S3ObjectStore>(provider.GetRequiredKeyedService<IObjectStore>(ObjectBuckets.Sessions));
        Assert.Equal("acme-docs", knowledge.Bucket);
        Assert.Equal("sessions", sessions.Bucket);
        using var aws = ObjectStoreRegistration.CreateS3Client(ObjectStoreOptions.FromConfiguration(Config(("OBJECT_STORE_PROVIDER", "s3"))));
        Assert.Equal("us-east-1", aws.Config.RegionEndpoint?.SystemName);
    }
}
