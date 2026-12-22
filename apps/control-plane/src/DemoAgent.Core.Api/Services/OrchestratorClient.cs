using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace DemoAgent.Core.Api.Services;

/// <summary>
/// <see cref="IWorkerAssigner"/> over the Orchestrator's internal API (<c>POST /internal/v1/assignments</c>, bearer
/// ORCHESTRATOR_API_TOKEN; ADR 0014). 204 means no worker became ready in time; an Orchestrator that cannot be
/// reached or answers 5xx also means no capacity (Core.Api answers 503 with Retry-After), while a 4xx is a bug here and
/// surfaces as an error.
/// </summary>
internal sealed class OrchestratorClient(HttpClient http, string apiToken) : IWorkerAssigner, ITestJobDispatcher
{
    public const string AssignPath = "/internal/v1/assignments";
    public const string TestJobPath = "/internal/v1/test-jobs";

    public bool Available => true;

    /// <summary><c>POST /internal/v1/test-jobs</c>: 202 means a worker took the job; 204, 5xx or no answer means none could.</summary>
    public async Task<bool> DispatchAsync(TestJobRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, TestJobPath)
        {
            Content = JsonContent.Create(new TestJobBody(request.JobId, request.TenantId, request.AppId, request.Kind, request.Region,
                request.Spec), options: Json),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
        try
        {
            using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                return true;
            }

            if (response.StatusCode == HttpStatusCode.NoContent || (int)response.StatusCode >= 500)
            {
                return false;
            }

            response.EnsureSuccessStatusCode();
            return false;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            return false;
        }
    }

    private sealed record TestJobBody(Guid JobId, Guid TenantId, Guid AppId, string Kind, string Region, JsonElement Spec);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public async Task<WorkerAssignment?> AssignAsync(WorkerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = new AssignBody(request.SessionId, request.TenantId, request.Region, request.AppId, request.MapVersionId,
            request.PersonaId, request.Channel, request.Language,
            new AssignVisitorBody(request.Visitor.VisitorId, request.Visitor.Name, request.Visitor.Email, request.Visitor.Company),
            request.MaxMinutes, request.CredentialRef, request.UrlAllowlist);
        using var message = new HttpRequestMessage(HttpMethod.Post, AssignPath) { Content = JsonContent.Create(body, options: Json) };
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

        using var _ = response;
        if (response.StatusCode == HttpStatusCode.NoContent || (int)response.StatusCode >= 500)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AssignResultBody>(Json, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The Orchestrator answered without an assignment.");
        return new WorkerAssignment(result.WorkerId, result.LivekitUrl, result.VisitorToken);
    }

    private sealed record AssignBody(Guid SessionId, Guid TenantId, string Region, Guid AppId, Guid MapVersionId, Guid PersonaId,
        string Channel, string Language, AssignVisitorBody Visitor, int MaxMinutes, string CredentialRef,
        IReadOnlyList<string> UrlAllowlist);

    private sealed record AssignVisitorBody(Guid? VisitorId, string? Name, string? Email, string? Company);

    private sealed record AssignResultBody(string WorkerId, string LivekitUrl, string VisitorToken);
}
