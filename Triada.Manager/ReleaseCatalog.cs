using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Triada.Data;

namespace Triada.Manager;

/// <summary>
/// Каталог релизов сервера обновлений: ZIP-пакеты и releases.json с версиями,
/// контрольными суммами и списком изменений. Папку и каталог правит менеджер.
/// </summary>
internal static class ReleaseCatalog
{
    public const string CatalogFileName = "releases.json";

    /// <summary>Каталог релизов по умолчанию: <папка данных>/releases (TRIADA_DATA_DIR).</summary>
    public static string DefaultDir => Path.Combine(AppPaths.DataDir, "releases");

    private static bool _legacyChecked;

    public static string Dir(string configured)
    {
        var dir = Resolve(configured);
        if (!_legacyChecked)
        {
            _legacyChecked = true;
            MoveLegacy(dir);
        }
        return dir;
    }

    private static string Resolve(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return DefaultDir;
        var path = configured.Trim();
        // относительный путь считается от папки программы, а не от текущего каталога
        if (!Path.IsPathRooted(path)) path = Path.Combine(AppPaths.Dir, path);
        return Path.GetFullPath(path);
    }

    /// <summary>
    /// Раньше релизы лежали рядом с Triada.dll и попадали в копию при откате.
    /// Переносим старый каталог в data/releases один раз при первом обращении.
    /// </summary>
    private static void MoveLegacy(string target)
    {
        try
        {
            var legacy = Path.Combine(AppPaths.Dir, "releases");
            if (!Directory.Exists(legacy)) return;
            if (string.Equals(Path.GetFullPath(legacy).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase)) return;

            Directory.CreateDirectory(AppPaths.DataDir);
            if (!Directory.Exists(target))
            {
                Directory.Move(legacy, target);
                ManagerLog.Write("releases: каталог перенесён в " + target);
                return;
            }

            // в data/releases уже есть релизы: докладываем недостающие файлы и записи
            var legacyFeed = Load(legacy);
            var files = FilesDir(target);
            Directory.CreateDirectory(files);
            foreach (var item in legacyFeed.Releases)
            {
                var name = item.File ?? "";
                if (!SafeName(name)) continue;
                var source = Path.Combine(FilesDir(legacy), name);
                var dest = Path.Combine(files, name);
                if (File.Exists(source) && !File.Exists(dest)) File.Copy(source, dest, false);
            }

            var feed = Load(target);
            foreach (var item in legacyFeed.Releases)
            {
                if (!File.Exists(Path.Combine(files, item.File ?? ""))) continue;
                if (feed.Releases.Any(r => r.Version == item.Version)) continue;
                feed.Releases.Add(item);
            }
            Save(target, feed);
            try { Directory.Delete(legacy, true); } catch { }
            ManagerLog.Write("releases: старый каталог объединён с " + target);
        }
        catch (Exception ex)
        {
            ManagerLog.Write("releases: не удалось перенести старый каталог: " + ex.Message);
        }
    }

    public static string FilesDir(string dir) => Path.Combine(dir, "files");
    public static string CatalogPath(string dir) => Path.Combine(dir, CatalogFileName);

    public static bool SafeName(string name) =>
        name.Length is > 4 and <= 120 &&
        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
        name.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_');

    public static ReleaseFeed Load(string dir)
    {
        var feed = new ReleaseFeed();
        try
        {
            var path = CatalogPath(dir);
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<ReleaseFeed>(File.ReadAllText(path), ReleaseJson.Options);
                if (loaded is not null) feed = loaded;
            }
        }
        catch { }

        feed.Releases ??= new List<ReleaseEntry>();
        // в каталоге остаются только записи, у которых есть файл
        feed.Releases = feed.Releases
            .Where(r => SafeName(r.File ?? "") && File.Exists(Path.Combine(FilesDir(dir), r.File ?? "")))
            .ToList();
        Normalize(feed);
        return feed;
    }

    public static void Save(string dir, ReleaseFeed feed)
    {
        Directory.CreateDirectory(dir);
        Normalize(feed);
        feed.GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var path = CatalogPath(dir);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(feed, ReleaseJson.Options));
        File.Move(temp, path, true);
    }

    private static void Normalize(ReleaseFeed feed)
    {
        feed.Releases = ReleaseVersion.Sort(feed.Releases);
        feed.Latest = feed.Releases.Count > 0 ? feed.Releases[0].Version : "";
    }

    /// <summary>Добавляет ZIP в каталог; версия берётся из build.json или из имени файла.</summary>
    public static (bool ok, string version, string error) Publish(string dir, string zipPath, string notes)
    {
        if (!File.Exists(zipPath)) return (false, "", "Файл не найден: " + zipPath);
        var version = ReadVersion(zipPath);
        if (!ReleaseVersion.IsValid(version))
            return (false, "", "Не удалось определить версию: в ZIP нет build.json, а имя не вида Triada-1.2.3.zip");

        var fileName = "Triada-" + version + ".zip";
        var files = FilesDir(dir);
        Directory.CreateDirectory(files);
        var dest = Path.Combine(files, fileName);
        File.Copy(zipPath, dest, true);

        var feed = Load(dir);
        var existing = feed.Releases.FirstOrDefault(r => r.Version == version);
        feed.Releases.RemoveAll(r => r.Version == version);
        var entry = existing ?? new ReleaseEntry
        {
            Version = version,
            ReleasedAt = DateTime.Now.ToString("yyyy-MM-dd")
        };
        entry.File = fileName;
        entry.SizeBytes = new FileInfo(dest).Length;
        entry.Sha256 = Sha256(dest);
        entry.Url = "";
        if (notes.Trim().Length > 0) entry.Notes = notes.Trim();
        feed.Releases.Add(entry);
        Save(dir, feed);
        return (true, version, "");
    }

    public static (bool ok, string error) SetNotes(string dir, string version, string notes)
    {
        var feed = Load(dir);
        var entry = feed.Releases.FirstOrDefault(r => r.Version == version);
        if (entry is null) return (false, "Релиз не найден");
        entry.Notes = (notes ?? "").Trim();
        Save(dir, feed);
        return (true, "");
    }

    public static (bool ok, string error) Remove(string dir, string version)
    {
        var feed = Load(dir);
        var entry = feed.Releases.FirstOrDefault(r => r.Version == version);
        if (entry is null) return (false, "Релиз не найден");
        feed.Releases.Remove(entry);
        Save(dir, feed);
        try
        {
            var file = Path.Combine(FilesDir(dir), entry.File);
            if (File.Exists(file)) File.Delete(file);
        }
        catch { }
        return (true, "");
    }

    public static string FormatBytes(long bytes) => UpdateCenter.FormatBytes(bytes);

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string ReadVersion(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var name in new[] { "build.json", "version.json" })
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.Replace('\\', '/').TrimStart('/')
                        .Equals(name, StringComparison.OrdinalIgnoreCase));
                if (entry is null) continue;
                using var stream = entry.Open();
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("version", out var value) &&
                    value.ValueKind == JsonValueKind.String)
                    return (value.GetString() ?? "").Trim();
            }
        }
        catch { }

        var match = System.Text.RegularExpressions.Regex.Match(
            Path.GetFileNameWithoutExtension(zipPath), @"(\d+\.\d+\.\d+)");
        return match.Success ? match.Groups[1].Value : "";
    }
}
