using DemoAgent.Shared.Contracts;

namespace DemoAgent.PostProcessing.Sessions;

/// <summary>A tenant's connected integrations that receive a brief: email recipients, Slack webhook secrets, CRMs.</summary>
public sealed record DeliveryTargets(IReadOnlyList<string> EmailRecipients, IReadOnlyList<string> SlackSecretRefs,
    IReadOnlyList<Crm_targets> CrmTargets)
{
    public static DeliveryTargets None { get; } = new([], [], []);
}
