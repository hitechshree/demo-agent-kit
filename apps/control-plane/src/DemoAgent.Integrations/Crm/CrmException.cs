namespace DemoAgent.Integrations.Crm;

/// <summary>
/// A failed CRM call. The message names the vendor, the operation and the HTTP status only: never a response body,
/// which can echo the lead's personal data or tokens (hard rule 12).
/// </summary>
public sealed class CrmException : Exception
{
    public CrmException(CrmFailure failure, string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        StatusCode = statusCode;
    }

    public CrmException()
        : this(CrmFailure.Permanent, "CRM call failed")
    {
    }

    public CrmException(string message)
        : this(CrmFailure.Permanent, message)
    {
    }

    public CrmException(string message, Exception innerException)
        : this(CrmFailure.Permanent, message, null, innerException)
    {
    }

    public CrmFailure Failure { get; }

    public int? StatusCode { get; }
}
