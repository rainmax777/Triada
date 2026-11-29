using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Triada.Data;

namespace Triada.Manager;

/// <summary>Одно обновление в папке data\updates: пакет, резервная копия и результат.</summary>
internal sealed class LocalUpdateItem
{
    public string Stamp { get; set; } = "";
    public string Version { get; set; } = "";
    public string State { get; set; } = "empty";
    public string CreatedAt { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool HasPackage { get; set; }
    public bool HasBackup { get; set; }
    public string Error { get; set; } = "";
    public string LogTail { get; set; } = "";

    public string StateLabel => State switch
    {
        "installed" => "установлено",
        "staged" => "готово к установке",
        "ready" => "копия готова",
        "rolled_back" => "откат выполнен",
        "auto_rolled_back" => "откат после сбоя",
        "failed" => "ошибка установки",
        _ => "пусто"
    };
}

/// <summary>
/// Локальные обновления из менеджера: проверка ZIP, распаковка в data\updates,
/// резервная копия сборки и базы, установка и откат тем же кодом, что и у службы.
/// Формат папки совпадает с веб-разделом «Обновления», поэтому обе части видят одно и то же.
/// </summary>
internal static class UpdateCenter
{
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly string[] Required = UpdateApply.Required.Append("wwwroot/js/app.js").ToArray();
    private const long MaxUncompressedBytes = 800L * 1024 * 1024;

    // файлы конкретной установки: из пакета их не берём никогда
    private static readonly string[] KeepLocal =
    {
        "config.cmd", "owner-password.txt", "manager.settings.json", "server.cmd"
    };

    public static string UpdatesRoot => Path.Combine(AppPaths.DataDir, "updates");
    public static string StampDir(string stamp) => Path.Combine(UpdatesRoot, stamp);
    public static string PkgDir(string stamp) => Path.Combine(StampDir(stamp), "pkg");
    private static string BackupDir(string stamp) => Path.Combine(StampDir(stamp), "backup");
    private static string JobPath => Path.Combine(AppPaths.DataDir, "update-job.json");

    public static string CurrentVersion()
    {
        try
        {
            var path = Path.Combine(AppPaths.Dir, "build.json");
            if (!File.Exists(path)) return "—";
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("version", out var value)
                ? value.GetString() ?? "—"
                : "—";
        }
        catch { return "—"; }
    }

    public static bool IsSafeStamp(string stamp) =>
        stamp.Length is > 0 and <= 48 && stamp.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_');

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024d / 1024 / 1024).ToString("0.#") + " ГБ";
        if (bytes >= 1024L * 1024) return Math.Round(bytes / 1024d / 1024).ToString("0") + " МБ";
        return Math.Max(1, Math.Round(bytes / 1024d)).ToString("0") + " КБ";
    }

    // ---------- импорт пакета ----------

    /// <summary>Проверяет ZIP и распаковывает сборку в новую папку обновления.</summary>
    public static (string stamp, string version, string error) Import(string zipPath)
    {
        var check = Validate(zipPath);
        if (!check.ok) return ("", "", check.error);

        var stamp = "update-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var dir = StampDir(stamp);
        var suffix = 1;
        while (Directory.Exists(dir)) dir = StampDir(stamp + "-" + suffix++);
        stamp = Path.GetFileName(dir);

        try
        {
            Directory.CreateDirectory(dir);
            var localZip = Path.Combine(dir, "package.zip");
            File.Copy(zipPath, localZip, true);

            var (extracted, extractError) = Extract(localZip, PkgDir(stamp), check.prefix);
            if (!extracted)
            {
                TryDeleteDirectory(dir);
                return ("", "", extractError);
            }

            var meta = new
            {
                stamp,
                source_name = Path.GetFileName(zipPath),
                size_bytes = new FileInfo(localZip).Length,
                sha256 = Sha256File(localZip),
                version = check.version,
                imported_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                files = check.files,
                warnings = check.warnings
            };
            File.WriteAllText(Path.Combine(dir, "package.json"), JsonSerializer.Serialize(meta, Json));
            AppendLog(stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} пакет проверен и распакован (версия {check.version})");
            return (stamp, check.version, "");
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(dir);
            return ("", "", "Не удалось сохранить пакет: " + ex.Message);
        }
    }

    private static (bool ok, string error, string version, string prefix, int files, List<string> warnings)
        Validate(string zipPath)
    {
        var warnings = new List<string>();
        if (!File.Exists(zipPath)) return (false, "Файл пакета не найден", "", "", 0, warnings);

        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            long total = 0;

            foreach (var entry in zip.Entries)
            {
                var raw = entry.FullName.Replace('\\', '/');
                if (raw.Length == 0 || raw.EndsWith("/", StringComparison.Ordinal)) continue;

                var path = raw.TrimStart('/');
                var segments = path.Split('/');
                if (segments.Any(s => s is "" or "." or "..") || (path.Length > 1 && path[1] == ':'))
                    return (false, "Пакет содержит недопустимый путь: " + raw, "", "", 0, warnings);
                if (!files.TryAdd(path, entry.Length))
                    return (false, "Пакет содержит повторяющиеся файлы: " + path, "", "", 0, warnings);
                total += entry.Length;
            }

            if (files.Count == 0) return (false, "Пакет пустой", "", "", 0, warnings);
            if (total > MaxUncompressedBytes)
                return (false, "Пакет слишком большой (больше 800 МБ после распаковки)", "", "", 0, warnings);

            var dlls = files.Keys
                .Where(p => p.Equals("Triada.dll", StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith("/Triada.dll", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (dlls.Count == 0) return (false, "В пакете нет Triada.dll — это не сборка Триады", "", "", 0, warnings);
            if (dlls.Count > 1) return (false, "В пакете несколько Triada.dll — не понятно, какую ставить", "", "", 0, warnings);

            var prefix = dlls[0].Length > "Triada.dll".Length
                ? dlls[0][..^"Triada.dll".Length].TrimEnd('/')
                : "";
            var missing = Required
                .Where(name => !files.ContainsKey(prefix.Length > 0 ? prefix + "/" + name : name))
                .ToList();
            if (missing.Count > 0)
                return (false, "В пакете не хватает файлов: " + string.Join(", ", missing), "", "", 0, warnings);

            if (!files.Keys.Any(p => Name(p, prefix) == "server.cmd"))
                warnings.Add("В пакете нет server.cmd — останется существующий файл запуска.");
            if (!files.Keys.Any(p => Name(p, prefix) == "appsettings.json"))
                warnings.Add("В пакете нет appsettings.json — останутся текущие настройки.");

            return (true, "", ReadVersion(zip, prefix), prefix, files.Count, warnings);
        }
        catch (InvalidDataException ex)
        {
            return (false, "Файл повреждён или это не ZIP: " + ex.Message, "", "", 0, warnings);
        }
        catch (Exception ex)
        {
            return (false, "Не удалось прочитать пакет: " + ex.Message, "", "", 0, warnings);
        }
    }

    private static (bool ok, string error) Extract(string zipPath, string pkgDir, string prefix)
    {
        try
        {
            if (Directory.Exists(pkgDir)) Directory.Delete(pkgDir, true);
            Directory.CreateDirectory(pkgDir);
            var root = Path.GetFullPath(pkgDir) + Path.DirectorySeparatorChar;

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                var path = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (path.Length == 0 || path.EndsWith("/", StringComparison.Ordinal)) continue;
                if (prefix.Length > 0)
                {
                    if (!path.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
                    path = path[(prefix.Length + 1)..];
                }

                // данные школы и файлы конкретной установки из пакета не берём
                if (path.Equals("data", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("data/", StringComparison.OrdinalIgnoreCase)) continue;
                if (KeepLocal.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)) continue;

                var dest = Path.GetFullPath(Path.Combine(pkgDir, path));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return (false, "Пакет содержит путь за пределами папки обновления: " + path);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, true);
            }
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, "Не удалось распаковать пакет: " + ex.Message);
        }
    }

    // ---------- установка и откат ----------

    /// <summary>Копирует сборку (без data) и базу: сервер должен быть остановлен.</summary>
    public static (bool ok, string error) PrepareBackup(string stamp)
    {
        if (!IsSafeStamp(stamp)) return (false, "Некорректный номер обновления");
        if (!Directory.Exists(PkgDir(stamp))) return (false, "Пакет не найден");
        if (ServerControl.ProcessRunning()) return (false, "Сервер ещё работает — сначала остановите его");

        var backupDir = BackupDir(stamp);
        var appBackup = Path.Combine(backupDir, "app");
        var dbBackup = Path.Combine(backupDir, "db");
        try
        {
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, true);
            Directory.CreateDirectory(appBackup);

            var appRoot = Path.GetFullPath(AppPaths.Dir);
            foreach (var file in Directory.EnumerateFiles(appRoot, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(appRoot, file);
                var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (string.Equals(first, "data", StringComparison.OrdinalIgnoreCase)) continue;
                // релизы сервера обновлений не копируем: это не сборка, а раздача пакетов
                if (string.Equals(first, "releases", StringComparison.OrdinalIgnoreCase)) continue;
                var name = Path.GetFileName(relative);
                if (name.Contains(".old-", StringComparison.Ordinal)) continue;
                // журналы запуска в копию не входят: откат не должен их затирать
                if (name is "manager.log" or "manager.log.1" or "server.log" or "server.log.1" or "stop.flag"
                    || name.Equals(UpdateApply.PendingManagerName, StringComparison.OrdinalIgnoreCase)) continue;

                var dest = Path.Combine(appBackup, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, true);
            }

            var dbPath = Path.Combine(AppPaths.DataDir, "triada.db");
            if (!File.Exists(dbPath)) return (false, "Рабочая база не найдена: " + dbPath);
            Directory.CreateDirectory(dbBackup);
            File.Copy(dbPath, Path.Combine(dbBackup, "triada.db"), true);

            AppendLog(stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} резервная копия готова");
            return (true, "");
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(backupDir);
            return (false, "Не удалось создать резервную копию: " + ex.Message);
        }
    }

    public static UpdateApplyOutcome ApplyInstall(string stamp, out string error, out bool restored)
    {
        error = "";
        restored = false;
        if (!IsSafeStamp(stamp))
        {
            error = "Некорректный номер обновления";
            return UpdateApplyOutcome.Failed;
        }
        AppendLog(stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} копирую новую сборку");
        var outcome = UpdateApply.Install(PkgDir(stamp), AppPaths.Dir, AppPaths.DataDir,
            StampDir(stamp), stamp, out error, out restored,
            message => AppendLog(stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} менеджер: {message}"));
        AppendLog(stamp, outcome == UpdateApplyOutcome.Ok
            ? $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} новая сборка скопирована"
            : $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} ошибка: {error}" + (restored ? " (прежняя сборка возвращена)" : ""));
        return outcome;
    }

    public static UpdateApplyOutcome ApplyRollback(string stamp, out string error)
    {
        error = "";
        if (!IsSafeStamp(stamp))
        {
            error = "Некорректный номер обновления";
            return UpdateApplyOutcome.Failed;
        }
        AppendLog(stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} возвращаю сборку и базу из копии");
        var outcome = UpdateApply.Rollback(
            Path.Combine(BackupDir(stamp), "app"),
            Path.Combine(BackupDir(stamp), "db", "triada.db"),
            AppPaths.Dir, AppPaths.DataDir, stamp, out error);
        AppendLog(stamp, outcome == UpdateApplyOutcome.Ok
            ? $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} сборка и база возвращены из копии"
            : $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} ошибка отката: {error}");
        return outcome;
    }

    public static void WriteResult(string stamp, string kind, bool ok, bool rolledBack, string error)
    {
        try
        {
            var dir = StampDir(stamp);
            Directory.CreateDirectory(dir);
            var result = new UpdateResultData
            {
                Kind = kind,
                Stamp = stamp,
                Ok = ok,
                RolledBack = rolledBack,
                Error = error,
                FinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Version = CurrentVersion()
            };
            var path = Path.Combine(dir, "result.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(result, Json));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception ex)
        {
            ManagerLog.Write("update: cannot write result: " + ex.Message);
        }
    }

    // ---------- список ----------

    public static List<LocalUpdateItem> List()
    {
        if (!Directory.Exists(UpdatesRoot)) return new List<LocalUpdateItem>();

        return Directory.EnumerateDirectories(UpdatesRoot)
            .Select(Path.GetFileName)
            .Where(name => name is not null && IsSafeStamp(name!))
            .Select(name => ReadItem(name!))
            .Where(item => item is not null)
            .Select(item => item!)
            .OrderByDescending(item => item.CreatedAt, StringComparer.Ordinal)
            .ToList();
    }

    private static LocalUpdateItem? ReadItem(string stamp)
    {
        var dir = StampDir(stamp);
        if (!Directory.Exists(dir)) return null;

        var item = new LocalUpdateItem { Stamp = stamp };
        try
        {
            var metaPath = Path.Combine(dir, "package.json");
            if (File.Exists(metaPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                var root = doc.RootElement;
                item.SizeBytes = root.TryGetProperty("size_bytes", out var size) ? size.GetInt64() : 0;
                item.Version = root.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
                item.CreatedAt = root.TryGetProperty("imported_at", out var at) ? at.GetString() ?? "" : "";
            }

            item.HasPackage = Directory.Exists(PkgDir(stamp));
            item.HasBackup = File.Exists(Path.Combine(BackupDir(stamp), "app", "Triada.dll"));
            if (item.CreatedAt.Length == 0)
                item.CreatedAt = new DirectoryInfo(dir).CreationTime.ToString("yyyy-MM-dd HH:mm:ss");
            item.LogTail = ReadLog(stamp, 4000);

            var resultPath = Path.Combine(dir, "result.json");
            UpdateResultData? result = null;
            if (File.Exists(resultPath))
            {
                try
                {
                    result = JsonSerializer.Deserialize<UpdateResultData>(File.ReadAllText(resultPath), Json);
                }
                catch { }
            }
            item.Error = result?.Error ?? "";
            item.State = result switch
            {
                { Kind: "rollback", Ok: true } => "rolled_back",
                { Ok: true } => "installed",
                { Ok: false, RolledBack: true } => "auto_rolled_back",
                { Ok: false } => "failed",
                _ => item.HasBackup ? "ready" : item.HasPackage ? "staged" : "empty"
            };
        }
        catch { }
        return item;
    }

    public static (bool ok, string error) Delete(string stamp)
    {
        if (!IsSafeStamp(stamp)) return (false, "Некорректный номер обновления");
        if (ReadJobStamp() == stamp) return (false, "Это обновление сейчас устанавливается службой");
        var dir = StampDir(stamp);
        if (!Directory.Exists(dir)) return (false, "Обновление не найдено");
        try
        {
            Directory.Delete(dir, true);
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, "Не удалось удалить пакет: " + ex.Message);
        }
    }

    /// <summary>Оставляет последние keep завершённых обновлений (как веб-раздел).</summary>
    public static void Prune(int keep = 3)
    {
        var finished = List()
            .Where(item => item.State is "installed" or "rolled_back" or "auto_rolled_back" or "failed")
            .OrderByDescending(item => item.CreatedAt, StringComparer.Ordinal)
            .Skip(keep)
            .ToList();
        foreach (var item in finished)
        {
            if (ReadJobStamp() == item.Stamp) continue;
            TryDeleteDirectory(StampDir(item.Stamp));
        }
    }

    // ---------- зависшее задание ----------

    /// <summary>
    /// Задание службе глазами менеджера. Правило то же, что у сервера (UpdateJobFile):
    /// снять можно только зависшее задание, когда сервер уже работает на его версии.
    /// </summary>
    public static UpdateJobState? ReadPendingJob() => UpdateJobFile.State(AppPaths.DataDir, AppPaths.Dir);

    public static string KindLabel(string kind) => kind == "rollback" ? "откат" : "установка";

    /// <summary>Снимает только файл задания: пакет и резервная копия не удаляются.</summary>
    public static (bool ok, string error) CancelPendingJob(string stamp)
    {
        var (ok, error, job) = UpdateJobFile.Cancel(AppPaths.DataDir, AppPaths.Dir, stamp);
        if (!ok || job is null) return (ok, error);

        AppendLog(job.Stamp,
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} менеджер: снято зависшее задание {job.Kind} " +
            $"(сервер уже работает на версии {job.RunningVersion})");
        ManagerLog.Write($"update: cancelled stale job {job.Kind} {job.Stamp}");
        return (true, "");
    }

    // ---------- журнал ----------

    public static void AppendLog(string stamp, string line)
    {
        try
        {
            var dir = StampDir(stamp);
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "install.log"), line + Environment.NewLine);
        }
        catch { }
    }

    public static string ReadLog(string stamp, int maxChars = 8000)
    {
        try
        {
            var path = Path.Combine(StampDir(stamp), "install.log");
            if (!File.Exists(path)) return "";
            var text = File.ReadAllText(path);
            return text.Length <= maxChars ? text : text[^maxChars..];
        }
        catch { return ""; }
    }

    // ---------- помощники ----------

    private static string? ReadJobStamp()
    {
        try
        {
            if (!File.Exists(JobPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(JobPath));
            return doc.RootElement.TryGetProperty("stamp", out var value) ? value.GetString() : null;
        }
        catch { return null; }
    }

    private static string Name(string path, string prefix) =>
        prefix.Length > 0 && path.StartsWith(prefix + "/", StringComparison.Ordinal)
            ? path[(prefix.Length + 1)..]
            : path;

    private static string ReadVersion(ZipArchive zip, string prefix)
    {
        foreach (var name in new[] { "build.json", "version.json" })
        {
            var path = prefix.Length > 0 ? prefix + "/" + name : name;
            var entry = zip.Entries.FirstOrDefault(e => string.Equals(
                e.FullName.Replace('\\', '/').TrimStart('/'), path, StringComparison.OrdinalIgnoreCase));
            if (entry is null) continue;
            try
            {
                using var stream = entry.Open();
                using var doc = JsonDocument.Parse(stream);
                foreach (var key in new[] { "version", "Version", "build" })
                    if (doc.RootElement.TryGetProperty(key, out var value) &&
                        value.ValueKind == JsonValueKind.String)
                        return value.GetString() ?? "";
            }
            catch { }
        }
        return "";
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
