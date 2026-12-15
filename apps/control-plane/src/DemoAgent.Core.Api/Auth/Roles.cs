namespace DemoAgent.Core.Api.Auth;

/// <summary>Admin roles of 03-api.md section 1, lowest to highest. Each policy admits its role and every higher one.</summary>
public static class Roles
{
    public const string Viewer = "viewer";
    public const string Editor = "editor";
    public const string Admin = "admin";
    public const string Owner = "owner";

    private static readonly string[] Ordered = [Viewer, Editor, Admin, Owner];

    /// <summary>Roles that satisfy <paramref name="minimum"/>.</summary>
    public static string[] AtLeast(string minimum)
    {
        var index = Array.IndexOf(Ordered, minimum);
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimum), minimum, "Unknown role.");
        }

        return Ordered[index..];
    }
}
