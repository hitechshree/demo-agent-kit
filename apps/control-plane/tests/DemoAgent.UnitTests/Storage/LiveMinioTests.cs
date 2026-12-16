using System.Text;
using DemoAgent.Shared.Storage;
using Microsoft.Extensions.Configuration;

namespace DemoAgent.UnitTests.Storage;

/// <summary>
/// Round trip against a real MinIO (or any S3-compatible store). Runs only with LIVE_TESTS=1 (hard rule 11); settings
/// from the usual OBJECT_STORE_* variables (default endpoint http://127.0.0.1:9000, bucket <c>sessions</c>, which must
/// exist: <c>make up</c> creates it). Writes and deletes only under <c>live-tests/&lt;random&gt;/</c>.
/// </summary>
[Trait("Category", "Live")]
public sealed class LiveMinioTests
{
    [Fact]
    public async Task Put_list_get_and_delete_prefix_against_minio()
    {
        if (Environment.GetEnvironmentVariable("LIVE_TESTS") != "1")
        {
            return;
        }

        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["OBJECT_STORE_PROVIDER"] = "s3",
                ["OBJECT_STORE_ENDPOINT"] = Environment.GetEnvironmentVariable("OBJECT_STORE_ENDPOINT") is { Length: > 0 } e
                    ? e.Replace("minio:", "127.0.0.1:", StringComparison.Ordinal) : "http://127.0.0.1:9000",
            }).Build();
        var options = ObjectStoreOptions.FromConfiguration(configuration);
        using var client = ObjectStoreRegistration.CreateS3Client(options);
        var store = new S3ObjectStore(client, options.SessionsBucket);
        var prefix = $"live-tests/{Guid.NewGuid():N}/";

        await store.PutAsync(prefix + "a.json", new MemoryStream(Encoding.UTF8.GetBytes("{}")), "application/json", default);
        await store.PutAsync(prefix + "screens/b.jpg", new MemoryStream([1, 2, 3]), "image/jpeg", default);
        var listed = new List<StoredObject>();
        await foreach (var item in store.ListAsync(prefix, default))
        {
            listed.Add(item);
        }

        await using (var read = await store.GetAsync(prefix + "a.json", default))
        {
            Assert.Equal("{}", await new StreamReader(read!).ReadToEndAsync());
        }

        Assert.Equal(2, listed.Count);
        Assert.Equal(2, await store.DeletePrefixAsync(prefix, default));
        Assert.Null(await store.GetAsync(prefix + "a.json", default));
        await store.DeleteAsync(prefix + "a.json", default);
    }
}
