using System.Text.RegularExpressions;
using DemoAgent.Shared.Hosting;
using Microsoft.Extensions.Configuration;

namespace DemoAgent.Shared.Storage;

/// <summary>
/// Object store settings (07-infra-config.md section 2, ADR 0042). OBJECT_STORE_PROVIDER picks the adapter; when it is
/// unset the store is <c>s3</c> if OBJECT_STORE_ENDPOINT is set and <c>file</c> otherwise (the worker's rule). An empty
/// key and secret with <c>s3</c> means the SDK's default credential chain (workload identity / instance role).
/// </summary>
public sealed partial record ObjectStoreOptions(
    ObjectStoreProvider Provider,
    string FilePath,
    Uri? Endpoint,
    string Region,
    string? AccessKey,
    string? SecretKey,
    bool ForcePathStyle,
    string SessionsBucket,
    string KnowledgeBucket)
{
    public const string DefaultFilePath = "run/objects";
    public const string DefaultRegion = "us-east-1";

    public static ObjectStoreOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var endpointRaw = Value(configuration, "OBJECT_STORE_ENDPOINT");
        var provider = Value(configuration, "OBJECT_STORE_PROVIDER")?.ToLowerInvariant() switch
        {
            null => endpointRaw is null ? ObjectStoreProvider.File : ObjectStoreProvider.S3,
            "file" => ObjectStoreProvider.File,
            "s3" => ObjectStoreProvider.S3,
            _ => throw new InvalidOperationException("OBJECT_STORE_PROVIDER must be 'file' or 's3'."),
        };
        Uri? endpoint = null;
        if (endpointRaw is not null && (!Uri.TryCreate(endpointRaw, UriKind.Absolute, out endpoint)
                                        || endpoint.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(endpoint.UserInfo)))
        {
            throw new InvalidOperationException("OBJECT_STORE_ENDPOINT must be an http(s) URL without credentials.");
        }

        var key = Value(configuration, "OBJECT_STORE_KEY");
        var secret = Value(configuration, "OBJECT_STORE_SECRET");
        if (provider == ObjectStoreProvider.S3 && (key is null) != (secret is null))
        {
            throw new InvalidOperationException("Set both OBJECT_STORE_KEY and OBJECT_STORE_SECRET, or neither (default credential chain).");
        }

        return new ObjectStoreOptions(provider, Value(configuration, "OBJECT_STORE_PATH") ?? DefaultFilePath, endpoint,
            Value(configuration, "OBJECT_STORE_REGION") ?? DefaultRegion, key, secret,
            Flag(configuration, "OBJECT_STORE_FORCE_PATH_STYLE", defaultValue: true),
            Bucket(configuration, "OBJECT_STORE_SESSIONS_BUCKET", ObjectBuckets.Sessions),
            Bucket(configuration, "OBJECT_STORE_KNOWLEDGE_BUCKET", ObjectBuckets.Knowledge));
    }

    /// <summary>Outside local/dev/test: no file store and no plain-http endpoint (credentials would travel in clear).</summary>
    public ObjectStoreOptions RequireSafeFor(IConfiguration configuration)
    {
        if (DeploymentEnvironment.IsDevelopmentLike(configuration))
        {
            return this;
        }

        if (Provider == ObjectStoreProvider.File)
        {
            throw new InvalidOperationException(
                "The file object store is for local, dev and test only; set OBJECT_STORE_PROVIDER=s3 (and OBJECT_STORE_ENDPOINT for MinIO).");
        }

        if (Endpoint is { Scheme: "http" })
        {
            throw new InvalidOperationException("OBJECT_STORE_ENDPOINT must use https outside local, dev and test.");
        }

        return this;
    }

    /// <summary>The S3 bucket of a logical bucket (<see cref="ObjectBuckets"/>).</summary>
    public string BucketFor(string logicalBucket) => logicalBucket switch
    {
        ObjectBuckets.Sessions => SessionsBucket,
        ObjectBuckets.Knowledge => KnowledgeBucket,
        _ => throw new ArgumentOutOfRangeException(nameof(logicalBucket), logicalBucket, "Unknown bucket."),
    };

    /// <summary>
    /// The file store root of a logical bucket. Knowledge uploads stay at the root (the layout Core.Api and Ingestion
    /// already share); session artefacts are under <c>sessions/</c>, where the worker's file store writes them.
    /// </summary>
    public string FileRootFor(string logicalBucket) => logicalBucket switch
    {
        ObjectBuckets.Sessions => Path.Combine(FilePath, ObjectBuckets.Sessions),
        ObjectBuckets.Knowledge => FilePath,
        _ => throw new ArgumentOutOfRangeException(nameof(logicalBucket), logicalBucket, "Unknown bucket."),
    };

    // Secrets stay out of ToString (records print every property).
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Provider = ").Append(Provider).Append(", Endpoint = ").Append(Endpoint?.GetLeftPart(UriPartial.Authority))
            .Append(", Region = ").Append(Region).Append(", SessionsBucket = ").Append(SessionsBucket)
            .Append(", KnowledgeBucket = ").Append(KnowledgeBucket);
        return true;
    }

    private static string? Value(IConfiguration configuration, string key) =>
        configuration[key] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    private static bool Flag(IConfiguration configuration, string key, bool defaultValue) => Value(configuration, key) switch
    {
        null => defaultValue,
        var v when v is "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        var v when v is "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        _ => throw new InvalidOperationException($"{key} must be true or false."),
    };

    private static string Bucket(IConfiguration configuration, string key, string defaultValue)
    {
        var value = Value(configuration, key) ?? defaultValue;
        return BucketName().IsMatch(value) ? value : throw new InvalidOperationException($"{key} is not a valid bucket name.");
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketName();
}
