using DemoAgent.Shared.Sarvam;

namespace DemoAgent.Ingestion.DocAi;

/// <summary>Document parser selection and Sarvam Document AI settings (docs/build/07-infra-config.md, ADR 0037).</summary>
public sealed class DocParserOptions
{
    /// <summary><c>local</c> (default: in-process parsers only) or <c>sarvam</c> (scans, images, non-Latin PDFs to Sarvam).</summary>
    [ConfigurationKeyName("DOC_PARSER_PROVIDER")]
    public string Provider { get; set; } = "local";

    /// <summary>A PDF whose local text averages fewer characters per page than this is treated as a scan.</summary>
    [ConfigurationKeyName("DOC_PARSER_MIN_CHARS_PER_PAGE")]
    public int MinCharsPerPage { get; set; } = 100;

    /// <summary>A PDF whose local text has at least this percentage of non-Latin letters goes to Sarvam (Indic fonts often extract badly).</summary>
    [ConfigurationKeyName("DOC_PARSER_NON_LATIN_PERCENT")]
    public int NonLatinPercent { get; set; } = 30;

    [ConfigurationKeyName("SARVAM_API_KEY")]
    public string? SarvamApiKey { get; set; }

    [ConfigurationKeyName("SARVAM_BASE_URL")]
    public string SarvamBaseUrl { get; set; } = SarvamApi.DefaultBaseUrl;

    [ConfigurationKeyName("SARVAM_MAX_RETRIES")]
    public int MaxRetries { get; set; } = 3;

    /// <summary>BCP-47 code such as <c>hi-IN</c>; empty means detect from the PDF's text (images: Sarvam's Indic default).</summary>
    [ConfigurationKeyName("SARVAM_DOC_LANGUAGE")]
    public string? Language { get; set; }

    /// <summary>Longest wait for one Sarvam parse job (submit to download).</summary>
    [ConfigurationKeyName("SARVAM_DOC_TIMEOUT_SECONDS")]
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>Files with more pages are not sent to Sarvam (₹0.50 per page).</summary>
    [ConfigurationKeyName("SARVAM_DOC_MAX_PAGES_PER_FILE")]
    public int MaxPagesPerFile { get; set; } = 100;

    /// <summary>Pages each tenant may send to Sarvam per calendar month (UTC); 0 disables Sarvam parsing.</summary>
    [ConfigurationKeyName("SARVAM_DOC_MONTHLY_PAGE_CAP")]
    public int MonthlyPageCap { get; set; } = 1000;

    /// <summary>First status poll delay; it grows by half each poll up to <see cref="PollMax"/>. Tests shrink both.</summary>
    public TimeSpan PollInitial { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan PollMax { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Base delay of the Polly retry backoff.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    public bool UseSarvam => string.Equals(Provider?.Trim(), "sarvam", StringComparison.OrdinalIgnoreCase);

    /// <summary>Startup check of the settings; the key is required only when Sarvam is selected.</summary>
    public void Validate()
    {
        var provider = Provider?.Trim().ToLowerInvariant();
        if (provider is not ("local" or "sarvam"))
        {
            throw new InvalidOperationException("DOC_PARSER_PROVIDER must be local or sarvam.");
        }

        if (!UseSarvam)
        {
            return;
        }

        SarvamApi.RequireKey(SarvamApiKey, "DOC_PARSER_PROVIDER=sarvam");
        SarvamApi.BaseUri(SarvamBaseUrl);
        Check(MinCharsPerPage, 0, 10_000, "DOC_PARSER_MIN_CHARS_PER_PAGE");
        Check(NonLatinPercent, 1, 101, "DOC_PARSER_NON_LATIN_PERCENT");
        Check(MaxRetries, 0, 10, "SARVAM_MAX_RETRIES");
        Check(TimeoutSeconds, 30, 3600, "SARVAM_DOC_TIMEOUT_SECONDS");
        Check(MaxPagesPerFile, 1, 2000, "SARVAM_DOC_MAX_PAGES_PER_FILE");
        Check(MonthlyPageCap, 0, 10_000_000, "SARVAM_DOC_MONTHLY_PAGE_CAP");
    }

    private static void Check(int value, int min, int max, string name)
    {
        if (value < min || value > max)
        {
            throw new InvalidOperationException($"{name} must be between {min} and {max}.");
        }
    }
}
