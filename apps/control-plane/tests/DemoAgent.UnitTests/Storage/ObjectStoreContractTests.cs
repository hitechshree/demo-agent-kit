using System.Text;
using DemoAgent.Shared.Storage;

namespace DemoAgent.UnitTests.Storage;

/// <summary>The behaviour every <see cref="IObjectStore"/> shares, run against the file store and the in-memory fake.</summary>
public sealed class ObjectStoreContractTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "da-objects-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    public static TheoryData<string> Kinds => new() { "file", "memory" };

    private IObjectStore Create(string kind) => kind == "file" ? new FileObjectStore(_root) : new InMemoryObjectStore();

    private static MemoryStream Bytes(string s) => new(Encoding.UTF8.GetBytes(s));

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Put_get_list_and_delete_prefix(string kind)
    {
        var store = Create(kind);
        await store.PutAsync("tenants/t/sessions/s1/a.json", Bytes("one"), "application/json", default);
        await store.PutAsync("tenants/t/sessions/s1/screens/b.jpg", Bytes("two!"), "image/jpeg", default);
        await store.PutAsync("tenants/t/sessions/s2/c.json", Bytes("x"), "application/json", default);

        await using (var read = await store.GetAsync("tenants/t/sessions/s1/a.json", default))
        {
            Assert.Equal("one", await new StreamReader(read!).ReadToEndAsync());
        }

        var listed = new List<StoredObject>();
        await foreach (var item in store.ListAsync("tenants/t/sessions/s1/", default))
        {
            listed.Add(item);
        }

        Assert.Equal(["tenants/t/sessions/s1/a.json", "tenants/t/sessions/s1/screens/b.jpg"], listed.Select(o => o.Key).Order());
        Assert.Contains(listed, o => o.Size == 4);
        Assert.All(listed, o => Assert.True(o.LastModified > DateTimeOffset.UtcNow.AddMinutes(-5)));

        Assert.Equal(2, await store.DeletePrefixAsync("tenants/t/sessions/s1/", default));
        Assert.Equal(0, await store.DeletePrefixAsync("tenants/t/sessions/s1/", default));
        Assert.Null(await store.GetAsync("tenants/t/sessions/s1/a.json", default));
        await using var other = await store.GetAsync("tenants/t/sessions/s2/c.json", default);
        Assert.NotNull(other);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Missing_objects_and_folders_are_not_errors(string kind)
    {
        var store = Create(kind);
        await store.DeleteAsync("tenants/t/missing/x.json", default);
        Assert.Null(await store.GetAsync("tenants/t/missing/x.json", default));
        await foreach (var _ in store.ListAsync("tenants/none/", default))
        {
            Assert.Fail("nothing to list");
        }

        Assert.Equal(0, await store.DeletePrefixAsync("tenants/none/", default));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Prefixes_must_be_folders(string kind)
    {
        var store = Create(kind);
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeletePrefixAsync("tenants", default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeletePrefixAsync("/", default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeletePrefixAsync("../", default));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await foreach (var _ in store.ListAsync("", default))
            {
            }
        });
    }

    [Fact]
    public async Task The_fake_fails_on_demand()
    {
        var store = new InMemoryObjectStore { FailOn = "bad" };
        await Assert.ThrowsAsync<ObjectStoreException>(() => store.DeleteAsync("tenants/bad/x", default));
        await Assert.ThrowsAsync<ObjectStoreException>(() => store.PutAsync("bad/x", Bytes("x"), "text/plain", default));
        await store.DeleteAsync("tenants/good/x", default);
    }

    [Theory]
    [InlineData("tenants/{t}/sessions/{s}/a.json", true)]
    [InlineData("tenants/{t}/sessions/{s}", false)]
    [InlineData("tenants/{t}/sessions/not-a-guid/a.json", false)]
    [InlineData("tenants/other/sessions/{s}/a.json", false)]
    public void Session_id_of_a_key(string pattern, bool found)
    {
        var t = Guid.CreateVersion7();
        var s = Guid.CreateVersion7();
        var key = pattern.Replace("{t}", t.ToString("D"), StringComparison.Ordinal).Replace("{s}", s.ToString("D"), StringComparison.Ordinal);
        Assert.Equal(found ? s : null, ObjectKeys.SessionIdOf(key, t));
        Assert.Equal($"tenants/{t:D}/sessions/{s:D}/", ObjectKeys.SessionFolder(t, s));
    }

    [Theory]
    [InlineData("C:/x")]
    [InlineData("a/../../b")]
    [InlineData(" ")]
    public void Bad_keys_are_rejected(string key) => Assert.Throws<ArgumentException>(() => ObjectKeys.RequireKey(key));
}
