using System.Text.RegularExpressions;

namespace DemoAgent.Core.Api.Maps;

/// <summary>
/// Import-time checks for forbidden-rule <c>name_regex</c> patterns (B-007, ADR 0040). The worker evaluates them with a
/// time limit anyway; this refuses the shapes known to backtrack catastrophically before they reach a session: patterns
/// over <see cref="MaxLength"/> characters, backreferences, a repeated group that itself contains a repetition or an
/// alternation (<c>(a+)+</c>, <c>(a|aa)*</c>, <c>(\w+\s?){2,}</c>), and patterns .NET cannot compile.
/// </summary>
internal static partial class RegexSafety
{
    /// <summary>Accessible names are short; a long pattern is a mistake or an attack.</summary>
    public const int MaxLength = 200;

    private static readonly TimeSpan CompileTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>Why <paramref name="pattern"/> is refused, or null when it is acceptable.</summary>
    public static string? Problem(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (pattern.Length > MaxLength)
        {
            return $"name_regex is longer than {MaxLength} characters.";
        }

        if (!Compiles(pattern))
        {
            return "name_regex is not a valid regular expression.";
        }

        return new Scanner(pattern).Scan();
    }

    private static bool Compiles(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.None, CompileTimeout);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>One pass over the pattern, tracking per open group whether it repeats or alternates inside.</summary>
    private sealed class Scanner(string pattern)
    {
        internal const string NestedMessage =
            "name_regex repeats a group that itself repeats or alternates (like (a+)+ or (a|b)*), which can take exponential time; simplify it.";

        internal const string BackreferenceMessage = "name_regex must not use backreferences.";

        private readonly Stack<GroupState> _groups = new([new GroupState()]);
        private int _i;

        public string? Scan()
        {
            while (_i < pattern.Length)
            {
                var problem = Step();
                if (problem is not null)
                {
                    return problem;
                }
            }

            return null;
        }

        private string? Step()
        {
            var c = pattern[_i++];
            switch (c)
            {
                case '\\':
                    return Escape();
                case '[':
                    SkipClass();
                    return Atom(inner: null);
                case '(':
                    _groups.Push(new GroupState());
                    return null;
                case ')':
                    return _groups.Count > 1 ? Atom(_groups.Pop()) : null;
                case '|':
                    _groups.Peek().Alternates = true;
                    return null;
                default:
                    return Atom(inner: null);
            }
        }

        private string? Escape()
        {
            if (_i >= pattern.Length)
            {
                return null;
            }

            var next = pattern[_i++];
            if (next is >= '1' and <= '9' or 'k')
            {
                return BackreferenceMessage;
            }

            return Atom(inner: null);
        }

        /// <summary>Reads the quantifier after an atom (a closed group when <paramref name="inner"/> is set).</summary>
        private string? Atom(GroupState? inner)
        {
            var repeats = ReadQuantifier();
            var group = _groups.Peek();
            if (inner is not null)
            {
                if (repeats && (inner.Repeats || inner.Alternates))
                {
                    return NestedMessage;
                }

                group.Repeats |= inner.Repeats;
            }

            group.Repeats |= repeats;
            return null;
        }

        /// <summary>True for <c>*</c>, <c>+</c>, <c>{n,}</c> and <c>{n,m}</c> with m &gt; 1; skips lazy/possessive marks.</summary>
        private bool ReadQuantifier()
        {
            if (_i >= pattern.Length)
            {
                return false;
            }

            bool repeats;
            switch (pattern[_i])
            {
                case '*' or '+':
                    repeats = true;
                    _i++;
                    break;
                case '?':
                    repeats = false;
                    _i++;
                    break;
                case '{' when TryReadBraces(out var max):
                    repeats = max is null or > 1;
                    break;
                default:
                    return false;
            }

            if (_i < pattern.Length && pattern[_i] is '?' or '+')
            {
                _i++;
            }

            return repeats;
        }

        /// <summary>Reads <c>{n}</c>, <c>{n,}</c> or <c>{n,m}</c>; <paramref name="max"/> is null when unbounded.</summary>
        private bool TryReadBraces(out int? max)
        {
            var match = Braces().Match(pattern, _i);
            max = null;
            if (!match.Success || match.Index != _i)
            {
                return false;
            }

            _i += match.Length;
            if (!match.Groups["comma"].Success)
            {
                max = int.Parse(match.Groups["min"].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (match.Groups["max"].Success)
            {
                max = int.Parse(match.Groups["max"].Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            return true;
        }

        private void SkipClass()
        {
            // A ']' right after '[' or '[^' is a literal.
            if (_i < pattern.Length && pattern[_i] == '^')
            {
                _i++;
            }

            if (_i < pattern.Length && pattern[_i] == ']')
            {
                _i++;
            }

            while (_i < pattern.Length && pattern[_i] != ']')
            {
                _i += pattern[_i] == '\\' ? 2 : 1;
            }

            _i++;
        }
    }

    private sealed class GroupState
    {
        public bool Repeats { get; set; }

        public bool Alternates { get; set; }
    }

    [GeneratedRegex(@"\{(?<min>\d{1,6})(?<comma>,(?<max>\d{1,6})?)?\}", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Braces();
}
