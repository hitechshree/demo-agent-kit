namespace DemoAgent.Integrations.OAuth;

/// <summary>How an OAuth callback ended; shown to the admin as <c>?result=</c> on the console page.</summary>
public enum InstallOutcome
{
    Connected,
    Denied,
    Expired,
    Failed,
}
