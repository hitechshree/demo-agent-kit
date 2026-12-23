using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.Shared.Storage;

/// <summary>Registers the object stores of a service from <see cref="ObjectStoreOptions"/> (ADR 0042).</summary>
public static class ObjectStoreRegistration
{
    /// <summary>
    /// One <see cref="IObjectStore"/> per logical bucket, keyed by its <see cref="ObjectBuckets"/> name, plus the
    /// un-keyed <see cref="IObjectStore"/> = <paramref name="defaultBucket"/>. With <c>s3</c> all of them share one
    /// <see cref="IAmazonS3"/> client.
    /// </summary>
    public static IServiceCollection AddDemoAgentObjectStores(this IServiceCollection services, IConfiguration configuration,
        string defaultBucket)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = ObjectStoreOptions.FromConfiguration(configuration).RequireSafeFor(configuration);
        options.BucketFor(defaultBucket);
        services.AddSingleton(options);
        if (options.Provider == ObjectStoreProvider.S3)
        {
            services.AddSingleton<IAmazonS3>(_ => CreateS3Client(options));
        }

        foreach (var bucket in new[] { ObjectBuckets.Sessions, ObjectBuckets.Knowledge })
        {
            services.AddKeyedSingleton<IObjectStore>(bucket, (sp, _) => options.Provider == ObjectStoreProvider.S3
                ? new S3ObjectStore(sp.GetRequiredService<IAmazonS3>(), options.BucketFor(bucket))
                : new FileObjectStore(options.FileRootFor(bucket)));
        }

        services.AddSingleton(sp => sp.GetRequiredKeyedService<IObjectStore>(defaultBucket));
        return services;
    }

    /// <summary>The S3 client: path-style for MinIO, checksums only where S3 requires them (S3-compatible stores).</summary>
    public static AmazonS3Client CreateS3Client(ObjectStoreOptions options, HttpClientFactory? httpClientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.ForcePathStyle,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            Timeout = TimeSpan.FromSeconds(30),
            MaxErrorRetry = 3,
        };
        if (options.Endpoint is { } endpoint)
        {
            config.ServiceURL = endpoint.ToString();
            config.AuthenticationRegion = options.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }

        if (httpClientFactory is not null)
        {
            config.HttpClientFactory = httpClientFactory;
            config.MaxErrorRetry = 0;
        }

        return options.AccessKey is { } key && options.SecretKey is { } secret
            ? new AmazonS3Client(new BasicAWSCredentials(key, secret), config)
            : new AmazonS3Client(config);
    }
}
