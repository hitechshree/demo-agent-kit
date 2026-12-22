namespace DemoAgent.Core.Api.Auth;

/// <summary>Admin roles of 03-api.md section 1, lowest to highest. Each policy admits its role and every higher one.</summary>
public static class Roles
{
    public const string Viewer = "viewer";
    public const string Editor = "editor";
    public const string Admin = "admin";
    public const string Owner = "owner";

    /// <summary>Every role, lowest first.</summary>
    public static readonly IReadOnlyList<string> All = [Viewer, Editor, Admin, Owner];

    /// <summary>Roles that satisfy <paramref name="minimum"/>.</summary>
    public static string[] AtLeast(string minimum)
    {
        var index = Rank(minimum);
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimum), minimum, "Unknown role.");
        }

        return [.. All.Skip(index)];
    }

    /// <summary>0 (viewer) to 3 (owner); -1 for an unknown role.</summary>
    public static int Rank(string? role) => role is null ? -1 : All.ToList().IndexOf(role);

    public static bool IsKnown(string? role) => Rank(role) >= 0;
}
