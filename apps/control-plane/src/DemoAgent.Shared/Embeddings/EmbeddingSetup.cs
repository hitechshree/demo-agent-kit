using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Sarvam;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// Registers <see cref="IEmbeddingProvider"/> from EMBEDDING_MODEL: <c>ollama/&lt;model&gt;</c> (OLLAMA_BASE_URL, no
/// key), <c>openai/&lt;model&gt;</c> (OPENAI_API_KEY required), <c>sarvam/&lt;model&gt;</c> (SARVAM_API_KEY required,
/// EMBEDDING_DIM=768; ADR 0037) or <c>fake/hash</c>. Unset means fake in local/dev/test and is an error elsewhere.
/// </summary>
public static class EmbeddingSetup
{
    public const string HttpClientName = "embeddings";
    public const string OpenAiBaseUrl = "https://api.openai.com";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public static IServiceCollection AddDemoAgentEmbeddings(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new EmbeddingOptions();
        configuration.Bind(options);
        if (options.Dimensions is < 1 or > EmbeddingVectors.StoredDimensions)
        {
            throw new InvalidOperationException($"EMBEDDING_DIM must be between 1 and {EmbeddingVectors.StoredDimensions}.");
        }

        var model = string.IsNullOrWhiteSpace(options.Model)
            ? DeploymentEnvironment.IsDevelopmentLike(configuration)
                ? "fake/hash"
                : throw new InvalidOperationException("EMBEDDING_MODEL is required outside local, dev and test.")
            : options.Model.Trim();
        var slash = model.IndexOf('/', StringComparison.Ordinal);
        var provider = slash > 0 ? model[..slash] : string.Empty;
        var apiModel = slash > 0 ? model[(slash + 1)..] : string.Empty;
        switch (provider)
        {
            case "fake":
                if (!DeploymentEnvironment.IsDevelopmentLike(configuration))
                {
                    throw new InvalidOperationException("Fake embeddings are for local, dev and test only.");
                }

                services.AddSingleton<IEmbeddingProvider>(new FakeEmbeddingProvider(options.Dimensions));
                return services;
            case "ollama":
                AddHttp(services, options.OllamaBaseUrl, model, apiModel, options.Dimensions, apiKey: null);
                return services;
            case "openai":
                var key = string.IsNullOrWhiteSpace(options.OpenAiApiKey)
                    ? throw new InvalidOperationException("OPENAI_API_KEY is required for openai embeddings.")
                    : options.OpenAiApiKey;
                AddHttp(services, OpenAiBaseUrl, model, apiModel, options.Dimensions, key);
                return services;
            case "sarvam":
                AddSarvam(services, options, apiModel);
                return services;
            default:
                throw new InvalidOperationException(
                    "EMBEDDING_MODEL must be ollama/<model>, openai/<model>, sarvam/<model> or fake/hash.");
        }
    }

    private static void AddSarvam(IServiceCollection services, EmbeddingOptions options, string apiModel)
    {
        var key = SarvamApi.RequireKey(options.SarvamApiKey, "sarvam embeddings");
        var baseUri = SarvamApi.BaseUri(options.SarvamBaseUrl);
        if (string.IsNullOrWhiteSpace(apiModel))
        {
            throw new InvalidOperationException("EMBEDDING_MODEL must name the Sarvam model, e.g. sarvam/embeddinggemma-2.");
        }

        if (options.Dimensions != SarvamEmbeddingProvider.NativeDimensions)
        {
            throw new InvalidOperationException(
                $"Sarvam embeddings have {SarvamEmbeddingProvider.NativeDimensions} dimensions; set EMBEDDING_DIM={SarvamEmbeddingProvider.NativeDimensions}.");
        }

        if (options.SarvamMaxRetries is < 0 or > 10)
        {
            throw new InvalidOperationException("SARVAM_MAX_RETRIES must be between 0 and 10.");
        }

        services.AddHttpClient(HttpClientName, http =>
        {
            http.BaseAddress = baseUri;
            http.Timeout = Timeout;
        });
        services.AddSingleton<IEmbeddingProvider>(sp => new SarvamEmbeddingProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), apiModel, options.Dimensions, key,
            options.SarvamMaxRetries));
    }

    private static void AddHttp(IServiceCollection services, string baseUrl, string model, string apiModel, int dimensions,
        string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiModel) || !Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            throw new InvalidOperationException("The embedding model name or base URL is not valid.");
        }

        services.AddHttpClient(HttpClientName, http =>
        {
            http.BaseAddress = baseUri;
            http.Timeout = Timeout;
        });
        services.AddSingleton<IEmbeddingProvider>(sp => new OpenAiCompatibleEmbeddingProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), model, apiModel, dimensions, apiKey));
    }
}
