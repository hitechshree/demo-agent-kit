using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// <c>POST /internal/v1/explore-assignments</c> on the Orchestrator (bearer ORCHESTRATOR_API_TOKEN, ADR 0043). Returns
/// the worker id, or null when no explore worker took the job: 204, 5xx or the Orchestrator unreachable (the job stays
/// queued and is offered again). A 4xx is a bug on this side and is thrown.
/// </summary>
public sealed class OrchestratorExploreClient(HttpClient http, string apiToken)
{
    public const string AssignPath = "/internal/v1/explore-assignments";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public async Task<string?> AssignAsync(Job job, string region, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        using var message = new HttpRequestMessage(HttpMethod.Post, AssignPath)
        {
            Content = JsonContent.Create(new AssignBody(job.Id, job.TenantId, job.AppId, job.Kind, region), options: Json),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            return null;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // HttpClient timeout
        }

        using var _ = response;
        if (response.StatusCode == HttpStatusCode.NoContent || (int)response.StatusCode >= 500)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AssignResultBody>(Json, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(result?.WorkerId) ? null : result.WorkerId;
    }

    private sealed record AssignBody(Guid JobId, Guid TenantId, Guid AppId, string Kind, string Region);

    private sealed record AssignResultBody(string WorkerId);
}
