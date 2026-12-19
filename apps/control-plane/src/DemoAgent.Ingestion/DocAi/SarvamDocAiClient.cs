using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DemoAgent.Ingestion.Fetching;
using DemoAgent.Ingestion.Parsing;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Sarvam;
using Polly;

namespace DemoAgent.Ingestion.DocAi;

/// <summary>
/// Sarvam Document AI parse jobs (docs.sarvam.ai, read 2026-12-16; ADR 0037): <c>POST doc-ai/v1/job/parse</c>
/// (multipart <c>file</c>, <c>language</c>, <c>output_format=md</c>, with an <c>Idempotency-Key</c> so a retried
/// submit never creates a second job), poll <c>GET doc-ai/v1/job/{id}/status</c> with growing delays until a terminal
/// state or the timeout, <c>GET doc-ai/v1/job/{id}/download-url</c>, then fetch the ZIP through the crawler's fetcher
/// (SSRF rules, size cap, no API key: the link is pre-signed). Transient failures are retried (Polly); 402 is not.
/// </summary>
internal sealed partial class SarvamDocAiClient(HttpClient http, IResourceFetcher fetcher, DocParserOptions options,
    TimeProvider time, ILogger<SarvamDocAiClient> logger) : ISarvamDocAiClient
{
    public const string JobsPath = "doc-ai/v1/job/";
    public const int MaxPagesPerJob = 20;
    private readonly ResiliencePipeline<HttpResponseMessage> _retry = TransientHttpRetry.Create(options.MaxRetries, options.RetryBaseDelay);
    private readonly string _apiKey = SarvamApi.RequireKey(options.SarvamApiKey, "the Sarvam document parser");

    public async Task<DocAiResult> ParseAsync(byte[] file, string fileName, string? language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var limit = TimeSpan.FromSeconds(options.TimeoutSeconds);
        using var timeout = new CancellationTokenSource(limit, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var jobId = await SubmitAsync(file, fileName, language, linked.Token).ConfigureAwait(false);
            var status = await WaitAsync(jobId, linked.Token).ConfigureAwait(false);
            var link = await DownloadUrlAsync(jobId, linked.Token).ConfigureAwait(false);
            var zip = await fetcher.FetchAsync(link, u => u.Scheme == Uri.UriSchemeHttps && u.Host == link.Host, linked.Token)
                .ConfigureAwait(false);
            var pages = status.Usage?.PagesTotal ?? 0;
            LogParsed(jobId, pages, status.Status ?? string.Empty);
            return new DocAiResult(DocAiOutput.Markdown(zip.Body), pages);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new DocAiException($"Sarvam did not finish reading the document within {options.TimeoutSeconds} s.");
        }
        catch (IngestionException ex)
        {
            throw new DocAiException("Sarvam's result could not be downloaded: " + ex.Message, ex);
        }
    }

    private async Task<string> SubmitAsync(byte[] file, string fileName, string? language, CancellationToken ct)
    {
        var idempotencyKey = Guid.CreateVersion7().ToString();
        var body = await SendAsync(() =>
        {
            var form = new MultipartFormDataContent();
            var content = new ByteArrayContent(file);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(DocumentKinds.MediaTypeOf(fileName));
            form.Add(content, "file", SafeFileName(fileName));
            if (!string.IsNullOrWhiteSpace(language))
            {
                form.Add(new StringContent(language.Trim()), "language");
            }

            form.Add(new StringContent("md"), "output_format");
            var request = new HttpRequestMessage(HttpMethod.Post, JobsPath + "parse") { Content = form };
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            return request;
        }, ct).ConfigureAwait(false);
        var job = Deserialize<JobResponse>(body);
        return job?.JobId is { Length: > 0 } id && Uri.EscapeDataString(id) == id
            ? id
            : throw new DocAiException("Sarvam did not return a usable job id.");
    }

    private async Task<JobResponse> WaitAsync(string jobId, CancellationToken ct)
    {
        var delay = options.PollInitial;
        while (true)
        {
            var status = Deserialize<JobResponse>(await SendAsync(
                () => new HttpRequestMessage(HttpMethod.Get, $"{JobsPath}{jobId}/status"), ct).ConfigureAwait(false))
                ?? throw new DocAiException("Sarvam returned an empty job status.");
            switch (status.Status)
            {
                case "completed" or "partially_completed":
                    return status;
                case "failed" or "rejected" or "cancelled":
                    throw new DocAiException($"Sarvam could not read the document (job {status.Status}).");
            }

            await Task.Delay(delay, time, ct).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min((long)(delay.Ticks * 1.5), options.PollMax.Ticks));
        }
    }

    private async Task<Uri> DownloadUrlAsync(string jobId, CancellationToken ct)
    {
        var body = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{JobsPath}{jobId}/download-url"), ct)
            .ConfigureAwait(false);
        var link = Deserialize<DownloadResponse>(body)?.Url;
        return Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : throw new DocAiException("Sarvam returned no https download link.");
    }

    /// <summary>One API call with retries; the key is added per request (never a default header shared with other hosts).</summary>
    private async Task<string> SendAsync(Func<HttpRequestMessage> create, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _retry.ExecuteAsync(async token =>
            {
                using var request = create();
                SarvamApi.AddKey(request.Headers, _apiKey);
                return await http.SendAsync(request, token).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new DocAiException($"Sarvam could not be reached ({ex.GetType().Name}).", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                throw new DocAiException(SarvamApi.CreditsExhaustedMessage);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new DocAiException(string.Create(CultureInfo.InvariantCulture,
                    $"Sarvam answered HTTP {(int)response.StatusCode}{Hint(response.StatusCode)}."));
            }

            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
    }

    private static string Hint(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => " (check SARVAM_API_KEY and plan access)",
        HttpStatusCode.RequestEntityTooLarge => " (file too large)",
        HttpStatusCode.BadRequest => " (file type or content not accepted)",
        _ => string.Empty,
    };

    /// <summary>Sarvam names the result folder after the file; only the object key's own name is sent.</summary>
    private static string SafeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        return name.Length is > 0 and <= 200 ? name : "document" + Path.GetExtension(fileName);
    }

    private static T? Deserialize<T>(string body)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body);
        }
        catch (JsonException ex)
        {
            throw new DocAiException("Sarvam returned an unexpected response.", ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sarvam parse job {JobId} finished: {Status}, {Pages} pages")]
    private partial void LogParsed(string jobId, int pages, string status);

    private sealed record JobResponse(
        [property: JsonPropertyName("job_id")] string? JobId,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("usage")] JobUsage? Usage);

    private sealed record JobUsage([property: JsonPropertyName("pages_total")] int? PagesTotal);

    private sealed record DownloadResponse([property: JsonPropertyName("url")] string? Url);
}
