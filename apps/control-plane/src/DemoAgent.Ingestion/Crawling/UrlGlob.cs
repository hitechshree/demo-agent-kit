using System.Text;
using System.Text.RegularExpressions;

namespace DemoAgent.Ingestion.Crawling;

/// <summary>
/// A source's include/exclude glob: <c>**</c> matches anything, <c>*</c> anything but <c>/</c>; other characters are
/// literal. A glob that starts with <c>/</c> matches the path and query; otherwise the absolute URL. Case-insensitive.
/// </summary>
internal sealed class UrlGlob
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);
    private readonly Regex _regex;
    private readonly bool _pathOnly;

    public UrlGlob(string glob)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(glob);
        _pathOnly = glob.StartsWith('/');
        var pattern = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            if (glob[i] == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                pattern.Append(".*");
                i++;
            }
            else if (glob[i] == '*')
            {
                pattern.Append("[^/]*");
            }
            else
            {
                pattern.Append(Regex.Escape(glob[i].ToString()));
            }
        }

        _regex = new Regex(pattern.Append('$').ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, MatchTimeout);
    }

    public bool IsMatch(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return _regex.IsMatch(_pathOnly ? uri.PathAndQuery : uri.AbsoluteUri);
    }
}
