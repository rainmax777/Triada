using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Triada.Data;

/// <summary>Один релиз в каталоге сервера обновлений.</summary>
public sealed class ReleaseEntry
{
    public string Version { get; set; } = "";
    public string ReleasedAt { get; set; } = "";
    public string Notes { get; set; } = "";
    public string File { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string Url { get; set; } = "";
}

/// <summary>Ответ сервера обновлений: последняя версия и полный список изменений.</summary>
public sealed class ReleaseFeed
{
    public string Name { get; set; } = "Triada";
    public string GeneratedAt { get; set; } = "";
    public string Latest { get; set; } = "";
    public List<ReleaseEntry> Releases { get; set; } = new();
}

public static class ReleaseJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>Сравнение версий вида 1.2.3; «1.2» считается как 1.2.0.</summary>
public static class ReleaseVersion
{
    private static readonly Comparer<string> Descending =
        Comparer<string>.Create((a, b) => Compare(b, a));

    public static int[] Parts(string? value)
    {
        var text = (value ?? "").Trim().TrimStart('v', 'V');
        var parts = text.Split('.', '-', '+');
        var result = new int[3];
        for (var i = 0; i < 3 && i < parts.Length; i++)
        {
            var digits = new string(parts[i].TakeWhile(char.IsDigit).ToArray());
            int.TryParse(digits, out result[i]);
        }
        return result;
    }

    public static int Compare(string? a, string? b)
    {
        var x = Parts(a);
        var y = Parts(b);
        for (var i = 0; i < 3; i++)
        {
            var c = x[i].CompareTo(y[i]);
            if (c != 0) return c;
        }
        return 0;
    }

    public static bool IsValid(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0) return false;
        var parts = text.Split('.');
        if (parts.Length is < 2 or > 4) return false;
        return parts.All(p => p.Length is > 0 and <= 6 && p.All(char.IsDigit));
    }

    public static bool Newer(string? candidate, string? current)
        => IsValid(candidate) && (current ?? "").Trim().Length == 0 || IsValid(candidate) && Compare(candidate, current) > 0;

    public static string Max(IEnumerable<ReleaseEntry> releases)
        => releases.Select(r => r.Version).Where(IsValid).OrderBy(v => v, Descending).FirstOrDefault() ?? "";

    /// <summary>Релизы от новых к старым.</summary>
    public static List<ReleaseEntry> Sort(IEnumerable<ReleaseEntry> releases)
        => releases.OrderBy(r => r.Version, Descending).ToList();
}

/// <summary>Полный список изменений по всем релизам одним текстом.</summary>
public static class ReleaseChangelog
{
    public static string Text(ReleaseFeed feed)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Триада — список изменений");
        sb.AppendLine("(новые релизы сверху)");
        sb.AppendLine();
        foreach (var release in ReleaseVersion.Sort(feed.Releases))
        {
            sb.Append(release.Version);
            if (!string.IsNullOrWhiteSpace(release.ReleasedAt)) sb.Append(" · ").Append(release.ReleasedAt);
            sb.AppendLine();
            var notes = (release.Notes ?? "").Replace("\r\n", "\n").Trim();
            if (notes.Length == 0) sb.AppendLine("  — изменения не указаны");
            else foreach (var line in notes.Split('\n')) sb.Append("  ").AppendLine(line);
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd() + Environment.NewLine;
    }
}
