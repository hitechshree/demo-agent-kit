using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Shared.Integrations;
using FluentValidation;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>A connection as the console sees it: non-secret config only, and whether a secret is stored.</summary>
internal sealed record IntegrationResponse(
    Guid Id, string Type, string Status, JsonElement Config, bool HasSecret, string? LastError, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal sealed record InstallResponse(Uri AuthorizeUrl, DateTimeOffset ExpiresAt);

/// <summary>Freshsales uses an API key: <c>domain</c> is the bundle alias in <c>https://{domain}.myfreshworks.com</c>.</summary>
internal sealed record FreshsalesConnectRequest(string Domain, string ApiKey);

internal sealed record WebhookRequest(string Url, string[] Events, string? Description);

internal sealed record WebhookResponse(
    Guid Id, string Url, string[] Events, string? Description, string Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The signing secret appears only here, once (create and rotate).</summary>
internal sealed record WebhookSecretResponse(WebhookResponse Webhook, string SigningSecret);

internal sealed record DeliveryResponse(
    Guid Id, Guid IntegrationId, string IntegrationType, string Kind, string EventType, Guid EventId, Guid? SessionId, string Status,
    int Attempts, DateTimeOffset? NextAttemptAt, int? LastStatusCode, string? LastError, string? ExternalId, DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt, JsonElement? Payload);

internal sealed record DeliveryPage(IReadOnlyList<DeliveryResponse> Items, string? NextCursor);

internal sealed class FreshsalesConnectRequestValidator : AbstractValidator<FreshsalesConnectRequest>
{
    public FreshsalesConnectRequestValidator()
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Domain).NotEmpty().MaximumLength(63).Matches("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")
            .WithMessage("domain must be the Freshsales bundle alias, e.g. acme for acme.myfreshworks.com.");
        RuleFor(r => r.ApiKey).NotEmpty().MinimumLength(10).MaximumLength(200).Matches("^[A-Za-z0-9_-]+$");
    }
}

internal sealed class WebhookRequestValidator : AbstractValidator<WebhookRequest>
{
    public const int MaxUrlLength = 2000;

    public WebhookRequestValidator(UrlPolicy urls)
    {
        RuleLevelCascadeMode = CascadeMode.Stop;
        RuleFor(r => r.Url).NotEmpty().MaximumLength(MaxUrlLength).Must(urls.IsAllowed)
            .WithMessage(urls.AllowPrivate ? "url must be an http(s) URL." : "url must be a public https URL.");
        RuleFor(r => r.Events).NotEmpty().Must(e => e.Length <= WebhookEventNames.All.Count && e.Distinct().Count() == e.Length)
            .WithMessage("events must be distinct.");
        RuleForEach(r => r.Events).Must(WebhookEventNames.All.Contains)
            .WithMessage("Unknown event; use " + string.Join(", ", WebhookEventNames.All) + ".");
        RuleFor(r => r.Description).MaximumLength(200);
    }
}

/// <summary>Outbound webhook event types (03-api.md section 5), as the Integrations service sends them.</summary>
internal static class WebhookEventNames
{
    public static readonly IReadOnlyList<string> All =
        ["session.started", "session.ended", "brief.ready", "meeting.booked", "meeting.bot_state"];
}

/// <summary>OAuth settings Core.Api needs to start an install (the client secrets stay in Integrations).</summary>
internal sealed record CrmInstallSettings(Uri PublicBaseUrl, Uri SalesforceLogin, Uri ZohoAccounts, bool Fake,
    IReadOnlyDictionary<string, string?> ClientIds)
{
    public static CrmInstallSettings From(IConfiguration config, bool developmentLike)
    {
        ArgumentNullException.ThrowIfNull(config);
        var publicBase = config["PUBLIC_BASE_URL"] is { Length: > 0 } b ? b
            : developmentLike ? "http://localhost:8080"
            : throw new InvalidOperationException("PUBLIC_BASE_URL must be set outside local, dev and test.");
        var fake = !string.Equals(config["CRM_CONNECTORS"], "live", StringComparison.OrdinalIgnoreCase) && developmentLike;
        return new CrmInstallSettings(new Uri(publicBase.TrimEnd('/') + "/"),
            new Uri(config["SALESFORCE_LOGIN_URL"] is { Length: > 0 } s ? s : "https://login.salesforce.com"),
            new Uri(config["ZOHO_ACCOUNTS_URL"] is { Length: > 0 } z ? z : "https://accounts.zoho.com"), fake,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [OAuthProviders.HubSpot] = config["HUBSPOT_CLIENT_ID"],
                [OAuthProviders.Salesforce] = config["SALESFORCE_CLIENT_ID"],
                [OAuthProviders.Zoho] = config["ZOHO_CLIENT_ID"],
            });
    }
}
