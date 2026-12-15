using System.Reflection;

namespace DemoAgent.Core.Api.Data;

/// <summary>Reads the SQL migration scripts embedded from Data/Migrations/Sql.</summary>
internal static class SqlScripts
{
    public static string Load(string fileName)
    {
        var assembly = typeof(SqlScripts).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .SingleOrDefault(n => n.EndsWith("." + fileName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Embedded SQL script {fileName} not found.");
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
