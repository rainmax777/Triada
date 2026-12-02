using System.Text.Json;
using Triada.Data;

namespace Triada.Data;

/// <summary>
/// Настройки подключения к серверу обновлений и результаты последней проверки.
/// Хранятся рядом с базой (release-settings.json), чтобы их видели и веб-сервер,
/// и менеджер на этой же машине.
/// </summary>
public sealed class ReleaseSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Адрес фида: https://host/releases/feed.json (или https://host/releases).</summary>
    public string FeedUrl { get; set; } = "";
    /// <summary>Дополнительные адреса фида: проверяются, если основной недоступен.</summary>
    public List<string> FeedUrls { get; set; } = new();
    /// <summary>Адрес, с которого фид прочитался последним: проверяется первым.</summary>
    public string LastGoodFeedUrl { get; set; } = "";
    /// <summary>Ключ доступа, выданный сервером обновлений.</summary>
    public string Token { get; set; } = "";
    public bool AutoCheck { get; set; } = true;
    public bool AutoInstall { get; set; } = false;
    public int CheckHours { get; set; } = 6;
    public string LastCheckedAt { get; set; } = "";
    public string LastResult { get; set; } = "";
    public string LastError { get; set; } = "";
    public string AvailableVersion { get; set; } = "";
    public string AvailableNotes { get; set; } = "";
    /// <summary>Релизы из последнего успешного ответа сервера обновлений.</summary>
    public List<ReleaseEntry> Cache { get; set; } = new();

    public int SafeCheckHours => CheckHours is >= 1 and <= 168 ? CheckHours : 6;

    public static string FileFor(string dataDir) => Path.Combine(dataDir, "release-settings.json");

    public static ReleaseSettings Load(string dataDir)
    {
        try
        {
            var path = FileFor(dataDir);
            if (!File.Exists(path)) return new();
            var loaded = JsonSerializer.Deserialize<ReleaseSettings>(File.ReadAllText(path), ReleaseJson.Options);
            if (loaded is null) return new();
            loaded.Cache ??= new List<ReleaseEntry>();
            loaded.FeedUrls ??= new List<string>();
            return loaded;
        }
        catch { return new(); }
    }

    public void Save(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            var path = FileFor(dataDir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, ReleaseJson.Options));
            File.Move(temp, path, true);
        }
        catch { }
    }
}
