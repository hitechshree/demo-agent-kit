using System.Net;
using System.Text;
using DemoAgent.Shared.Storage;

namespace DemoAgent.UnitTests.Storage;

public sealed class S3ObjectStoreTests
{
    private const string Endpoint = "http://minio.test:9000";

    private static (S3ObjectStore Store, FakeS3Handler Http) Create(bool pathStyle = true)
    {
        var http = new FakeS3Handler();
        var options = new ObjectStoreOptions(ObjectStoreProvider.S3, "unused", new Uri(Endpoint), "us-east-1", "test-key",
            "test-secret", pathStyle, "sessions", "knowledge");
        var client = ObjectStoreRegistration.CreateS3Client(options, new FakeS3Handler.Factory(http));
        return (new S3ObjectStore(client, "sessions"), http);
    }

    private static MemoryStream Text(string s) => new(Encoding.UTF8.GetBytes(s));

    [Fact]
    public async Task Put_get_and_delete_round_trip_with_path_style_requests()
    {
        var (store, http) = Create();

        await store.PutAsync("tenants/t/sessions/s/transcript.json", Text("{\"turns\":[]}"), "application/json", default);
        await using (var read = await store.GetAsync("tenants/t/sessions/s/transcript.json", default))
        {
            using var reader = new StreamReader(read!);
            Assert.Equal("{\"turns\":[]}", await reader.ReadToEndAsync());
        }

        await store.DeleteAsync("tenants/t/sessions/s/transcript.json", default);
        await store.DeleteAsync("tenants/t/sessions/s/transcript.json", default);   // idempotent

        Assert.Empty(http.Objects);
        Assert.All(http.Requests, r =>
        {
            Assert.Equal("minio.test", r.RequestUri!.Host);
            Assert.StartsWith("/sessions/", r.RequestUri.AbsolutePath, StringComparison.Ordinal);
            Assert.True(r.Headers.Contains("Authorization"));
        });
    }

    [Fact]
    public async Task Get_of_a_missing_key_returns_null()
    {
        var (store, _) = Create();
        Assert.Null(await store.GetAsync("tenants/t/none.json", default));
    }

    [Fact]
    public async Task List_follows_continuation_tokens_and_delete_prefix_removes_only_that_folder()
    {
        var (store, http) = Create();
        http.PageLimit = 2;
        foreach (var name in new[] { "a", "b", "c", "d", "e" })
        {
            http.Objects[$"tenants/t/sessions/s1/{name}.jpg"] = [1, 2, 3];
        }

        http.Objects["tenants/t/sessions/s2/keep.jpg"] = [1];

        var listed = new List<StoredObject>();
        await foreach (var item in store.ListAsync("tenants/t/sessions/s1/", default))
        {
            listed.Add(item);
        }

        var deleted = await store.DeletePrefixAsync("tenants/t/sessions/s1/", default);

        Assert.Equal(5, listed.Count);
        Assert.All(listed, o => Assert.Equal(3, o.Size));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), listed[0].LastModified);
        Assert.Equal(5, deleted);
        Assert.Equal(["tenants/t/sessions/s2/keep.jpg"], http.Objects.Keys);
        Assert.Equal(0, await store.DeletePrefixAsync("tenants/t/sessions/s1/", default));
    }

    [Fact]
    public async Task Delete_prefix_batches_at_the_s3_limit()
    {
        var (store, http) = Create();
        for (var i = 0; i < S3ObjectStore.PageSize + 1; i++)
        {
            http.Objects[$"tenants/t/sessions/s/{i:D5}.jpg"] = [];
        }

        Assert.Equal(S3ObjectStore.PageSize + 1, await store.DeletePrefixAsync("tenants/t/sessions/s/", default));
        Assert.Equal(2, http.Requests.Count(r => r.Method == HttpMethod.Post));
        Assert.Empty(http.Objects);
    }

    [Fact]
    public async Task Partial_batch_failures_throw_without_naming_keys()
    {
        var (store, http) = Create();
        http.Objects["tenants/t/sessions/s/a.jpg"] = [];
        http.DenyDelete.Add("tenants/t/sessions/s/a.jpg");

        var error = await Assert.ThrowsAsync<ObjectStoreException>(() => store.DeletePrefixAsync("tenants/t/sessions/s/", default));

        Assert.Contains("AccessDenied", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("a.jpg", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_with_start_after_resumes_after_that_key_across_pages()
    {
        var (store, http) = Create();
        http.PageLimit = 2;
        foreach (var name in new[] { "a", "b", "c", "d", "e" })
        {
            http.Objects[$"tenants/t/sessions/s1/{name}.jpg"] = [1];
        }

        var listed = new List<string>();
        await foreach (var item in store.ListAsync("tenants/t/sessions/", "tenants/t/sessions/s1/b.jpg", default))
        {
            listed.Add(item.Key);
        }

        Assert.Equal(["tenants/t/sessions/s1/c.jpg", "tenants/t/sessions/s1/d.jpg", "tenants/t/sessions/s1/e.jpg"], listed);
        Assert.Contains(http.Requests, r => r.RequestUri!.Query.Contains("start-after=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Timeouts_become_object_store_exceptions_but_caller_cancellation_does_not()
    {
        var (store, http) = Create();
        http.ThrowTimeout = true;

        var timeout = await Assert.ThrowsAsync<ObjectStoreException>(() => store.DeletePrefixAsync("tenants/t/sessions/s/", default));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var cancel = await Record.ExceptionAsync(() => store.DeleteAsync("tenants/t/x.json", cancelled.Token));

        Assert.IsAssignableFrom<IOException>(timeout);
        Assert.IsAssignableFrom<OperationCanceledException>(cancel);
    }

    [Fact]
    public async Task Service_and_network_errors_become_object_store_exceptions_without_secrets()
    {
        var (store, http) = Create();
        http.FailWith = HttpStatusCode.InternalServerError;
        var service = await Assert.ThrowsAsync<ObjectStoreException>(() => store.DeleteAsync("tenants/t/x.json", default));
        http.FailWith = null;
        http.ThrowNetworkError = true;
        var network = await Assert.ThrowsAsync<ObjectStoreException>(() =>
            store.PutAsync("tenants/t/x.json", Text("x"), "text/plain", default));

        Assert.Contains("HTTP 500", service.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<IOException>(network);
        foreach (var message in new[] { service.Message, network.Message })
        {
            Assert.DoesNotContain("test-secret", message, StringComparison.Ordinal);
            Assert.DoesNotContain("minio.test", message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/abs")]
    [InlineData("a/../b")]
    [InlineData("a\\b")]
    public async Task Bad_keys_are_rejected_before_any_request(string key)
    {
        var (store, http) = Create();
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(key, default));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Virtual_host_style_puts_the_bucket_in_the_host()
    {
        var (store, http) = Create(pathStyle: false);
        await store.DeleteAsync("tenants/t/x.json", default);
        Assert.StartsWith("sessions.", http.Requests.Single().RequestUri!.Host, StringComparison.Ordinal);
    }
}
