using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Triada.Data;

public sealed class UpdatePackageCheck
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string Version { get; set; } = "";
    public long UncompressedBytes { get; set; }
    public List<string> Files { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public sealed class UpdateResult
{
    public string Kind { get; set; } = "";
    public string Stamp { get; set; } = "";
    public bool Ok { get; set; }
    public bool RolledBack { get; set; }
    public string Error { get; set; } = "";
    public string FinishedAt { get; set; } = "";
    public string Version { get; set; } = "";
}

public sealed class UpdateItem
{
    public string Stamp { get; set; } = "";
    public string State { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public long PackageBytes { get; set; }
    public string PackageSha256 { get; set; } = "";
    public string Version { get; set; } = "";
    public long BackupBytes { get; set; }
    public bool HasBackup { get; set; }
    public bool HasPackage { get; set; }
    public UpdateResult? Result { get; set; }
    public string LogTail { get; set; } = "";
}

/// <summary>
/// Пакеты обновлений и бэкапы перед установкой. Сервер только проверяет пакет,
/// готовит резервную копию и пишет задание; замену файлов выполняет служба-супервизор,
/// потому что работающий процесс не может перезаписать собственные сборки.
/// </summary>
public static class UpdateStore
{
    public const string JobFileName = UpdateJobFile.FileName;
    public const string PackageName = "package.zip";
    public const string PackageFileName = "package.json";
    public const string ResultFileName = "result.json";
    public const string LogFileName = "install.log";

    // проверка пакета строже, чем у службы: без интерфейса сборка не нужна
    private static readonly string[] Required = UpdateApply.Required.Append("wwwroot/js/app.js").ToArray();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Keep => ReadInt("TRIADA_UPDATE_KEEP", 2, 1, 20);

    public static string RootDir(string dataDir) => UpdateJobFile.RootDir(dataDir);
    public static string StampDir(string dataDir, string stamp) => UpdateJobFile.StampDir(dataDir, stamp);
    public static string JobPath(string dataDir) => UpdateJobFile.PathIn(dataDir);

    public static bool IsSafeStamp(string stamp) => UpdateJobFile.IsSafeStamp(stamp);

    public static string NewStamp() => "update-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // ---------- проверка и распаковка пакета ----------

    /// <summary>
    /// Проверяет структуру ZIP: обязательные файлы self-contained сборки, отсутствие
    /// выхода за пределы папки распаковки и вложенной корневой папки.
    /// </summary>
    public static UpdatePackageCheck Validate(string zipPath)
    {
        var check = new UpdatePackageCheck();
        if (!File.Exists(zipPath))
        {
            check.Error = "Файл пакета не найден";
            return check;
        }

        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                var raw = entry.FullName.Replace('\\', '/');
                if (raw.Length == 0) continue;
                if (raw.EndsWith("/", StringComparison.Ordinal)) continue;

                var path = raw.TrimStart('/');
                var segments = path.Split('/');
                if (segments.Any(s => s is "" or "." or "..") || (path.Length > 1 && path[1] == ':'))
                {
                    check.Error = "Пакет содержит недопустимый путь: " + raw;
                    return check;
                }
                if (!files.TryAdd(path, entry.Length))
                {
                    check.Error = "Пакет содержит повторяющиеся файлы: " + path;
                    return check;
                }
                total += entry.Length;
            }

            if (files.Count == 0)
            {
                check.Error = "Пакет пустой";
                return check;
            }
            if (total > 800L * 1024 * 1024)
            {
                check.Error = "Пакет слишком большой (больше 800 МБ после распаковки)";
                return check;
            }

            var dlls = files.Keys
                .Where(p => p.Equals("Triada.dll", StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith("/Triada.dll", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (dlls.Count == 0) check.Error = "В пакете нет Triada.dll — это не сборка Триады";
            else if (dlls.Count > 1) check.Error = "В пакете несколько Triada.dll — не понятно, какую ставить";
            if (check.Error.Length > 0) return check;

            var prefix = dlls[0].Length > "Triada.dll".Length
                ? dlls[0][..^"Triada.dll".Length].TrimEnd('/')
                : "";
            var missing = Required
                .Where(name => !files.ContainsKey(prefix.Length > 0 ? prefix + "/" + name : name))
                .ToList();
            if (missing.Count > 0)
            {
                check.Error = "В пакете не хватает файлов: " + string.Join(", ", missing);
                return check;
            }

            check.Version = ReadVersion(zip, prefix);
            check.UncompressedBytes = total;
            check.Files = files.Keys.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            if (!files.Keys.Any(p => EndsWithName(p, prefix, "server.cmd")))
                check.Warnings.Add("В пакете нет server.cmd — служба продолжит использовать существующий файл запуска.");
            if (!files.Keys.Any(p => EndsWithName(p, prefix, "appsettings.json")))
                check.Warnings.Add("В пакете нет appsettings.json — останутся текущие настройки.");
            check.Ok = true;
            return check;
        }
        catch (InvalidDataException ex)
        {
            check.Error = "Файл повреждён или это не ZIP: " + ex.Message;
            return check;
        }
        catch (Exception ex)
        {
            check.Error = "Не удалось прочитать пакет: " + ex.Message;
            return check;
        }
    }

    /// <summary>Проверяет уже распакованную сборку (после повторной распаковки или при установке).</summary>
    public static (bool ok, string error) ValidateStaged(string pkgDir)
    {
        if (!Directory.Exists(pkgDir)) return (false, "Пакет не распакован");
        var missing = Required.Where(name => !File.Exists(Path.Combine(pkgDir, name))).ToList();
        return missing.Count == 0
            ? (true, "")
            : (false, "В пакете не хватает файлов: " + string.Join(", ", missing));
    }

    // ---------- свободное место ----------

    /// <summary>Запас сверх расчётного размера: журналы, временные файлы, фрагментация.</summary>
    public static long ReserveBytes => ReadInt("TRIADA_UPDATE_RESERVE_MB", 200, 0, 10240) * 1024L * 1024L;

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / 1024d / 1024 / 1024).ToString("0.#") + " ГБ";
        if (bytes >= 1024L * 1024) return Math.Round(bytes / 1024d / 1024).ToString("0") + " МБ";
        return Math.Max(1, Math.Round(bytes / 1024d)).ToString("0") + " КБ";
    }

    /// <summary>Свободно на диске, где лежит путь; -1 — определить не удалось.</summary>
    public static long FreeBytes(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "C:\\";
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    /// <summary>Сравнивает свободное место с нужным; -1 означает, что диск не определён.</summary>
    public static (bool ok, string error) EnsureSpace(long freeBytes, long requiredBytes, string what)
    {
        if (freeBytes < 0 || requiredBytes <= 0 || freeBytes >= requiredBytes) return (true, "");
        return (false, $"Недостаточно свободного места {what}: нужно {FormatBytes(requiredBytes)}, " +
                       $"свободно {FormatBytes(freeBytes)}. Освободите место на диске или удалите старые обновления.");
    }

    /// <summary>Проверка места перед распаковкой загруженного ZIP.</summary>
    public static (bool ok, string error) CheckExtractSpace(string dataDir, long uncompressedBytes)
        => EnsureSpace(FreeBytes(dataDir), uncompressedBytes + ReserveBytes,
            "для распаковки пакета обновления");

    /// <summary>
    /// Проверка места перед установкой: резервная копия кода и базы и замена файлов
    /// новой сборкой. Если оба каталога на одном диске — требования складываются.
    /// </summary>
    public static (bool ok, string error) CheckInstallSpace(string dataDir, string appDir, string stamp)
    {
        if (!IsSafeStamp(stamp)) return (false, "Некорректный номер обновления");
        var dir = StampDir(dataDir, stamp);
        if (!Directory.Exists(dir)) return (false, "Пакет не найден");

        var appBytes = DirSize(appDir, "data");
        var dbPath = Path.Combine(dataDir, "triada.db");
        var dbBytes = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
        var pkgBytes = DirSize(Path.Combine(dir, "pkg"));
        var reserve = ReserveBytes;

        var dataRoot = Path.GetPathRoot(Path.GetFullPath(dataDir)) ?? "";
        var appRoot = Path.GetPathRoot(Path.GetFullPath(appDir)) ?? "";
        if (string.Equals(dataRoot, appRoot, StringComparison.OrdinalIgnoreCase))
            return EnsureSpace(FreeBytes(dataDir), appBytes + dbBytes + pkgBytes + reserve,
                "для резервной копии кода и базы и новой сборки");

        var backup = EnsureSpace(FreeBytes(dataDir), appBytes + dbBytes + reserve,
            "для резервной копии кода и базы");
        if (!backup.ok) return backup;
        return EnsureSpace(FreeBytes(appDir), pkgBytes + reserve, "для новой сборки");
    }

    /// <summary>Распаковывает пакет в папку сборки, отбрасывая служебные папки данных.</summary>
    public static (bool ok, string error) Extract(string zipPath, string pkgDir)
    {
        var check = Validate(zipPath);
        if (!check.Ok) return (false, check.Error);

        try
        {
            if (Directory.Exists(pkgDir)) Directory.Delete(pkgDir, true);
            Directory.CreateDirectory(pkgDir);
            var root = Path.GetFullPath(pkgDir) + Path.DirectorySeparatorChar;

            using var zip = ZipFile.OpenRead(zipPath);
            var names = zip.Entries
                .Select(e => e.FullName.Replace('\\', '/'))
                .Where(n => n.Length > 1 && !n.EndsWith("/", StringComparison.Ordinal))
                .ToList();
            var dll = names.First(n => n.TrimStart('/').EndsWith("Triada.dll", StringComparison.OrdinalIgnoreCase));
            var normalizedDll = dll.TrimStart('/');
            var prefix = normalizedDll.Length > "Triada.dll".Length
                ? normalizedDll[..^"Triada.dll".Length].TrimEnd('/')
                : "";

            foreach (var entry in zip.Entries)
            {
                var path = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (path.Length == 0 || path.EndsWith("/", StringComparison.Ordinal)) continue;
                if (prefix.Length > 0)
                {
                    if (!path.StartsWith(prefix + "/", StringComparison.Ordinal)) continue;
                    path = path[(prefix.Length + 1)..];
                }
                // данные работы школы и пароли никогда не берём из пакета
                if (path.Equals("data", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("data/", StringComparison.OrdinalIgnoreCase)) continue;
                // файлы конкретной установки (config.cmd с внешним адресом, server.cmd,
                // owner-password.txt, настройки менеджера) тоже не берём из пакета
                if (UpdateApply.IsLocalFile(path)) continue;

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

    /// <summary>Принимает ZIP: сохраняет в папку обновления и сразу распаковывает.</summary>
    public static (UpdateItem? item, string error) Import(Stream source, string originalName, string dataDir)
    {
        var stamp = NewStamp();
        var dir = StampDir(dataDir, stamp);
        var suffix = 1;
        while (Directory.Exists(dir))
            dir = StampDir(dataDir, stamp + "-" + suffix++);
        stamp = Path.GetFileName(dir);

        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, PackageName);
        try
        {
            using (var output = File.Create(zipPath))
                source.CopyTo(output);

            var check = Validate(zipPath);
            if (!check.Ok)
            {
                TryDeleteDirectory(dir);
                return (null, check.Error);
            }

            var space = CheckExtractSpace(dataDir, check.UncompressedBytes);
            if (!space.ok)
            {
                TryDeleteDirectory(dir);
                return (null, space.error);
            }

            var (extracted, extractError) = Extract(zipPath, Path.Combine(dir, "pkg"));
            if (!extracted)
            {
                TryDeleteDirectory(dir);
                return (null, extractError);
            }

            var size = new FileInfo(zipPath).Length;
            var meta = new
            {
                stamp,
                source_name = Path.GetFileName(originalName ?? ""),
                size_bytes = size,
                sha256 = Sha256File(zipPath),
                version = check.Version,
                imported_at = Db.Now(),
                files = check.Files.Count,
                warnings = check.Warnings
            };
            File.WriteAllText(Path.Combine(dir, PackageFileName), JsonSerializer.Serialize(meta, Json));
            return (ReadInfo(dataDir, stamp), "");
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(dir);
            return (null, "Не удалось сохранить пакет: " + ex.Message);
        }
    }

    // ---------- резервная копия перед установкой ----------

    /// <summary>
    /// Копирует работающую сборку (кроме папки data) и проверенную копию базы
    /// в папку обновления. Используется для отката.
    /// </summary>
    private static (bool ok, string error) CreateBackup(string dataDir, string appDir, string stamp)
    {
        if (!IsSafeStamp(stamp)) return (false, "Некорректный номер обновления");
        var dir = StampDir(dataDir, stamp);
        if (!Directory.Exists(dir)) return (false, "Пакет не найден");

        var backupDir = Path.Combine(dir, "backup");
        var appBackup = Path.Combine(backupDir, "app");
        var dbBackup = Path.Combine(backupDir, "db");
        try
        {
            if (Directory.Exists(appBackup)) Directory.Delete(appBackup, true);
            Directory.CreateDirectory(appBackup);
            CopyTree(appDir, appBackup, "data");

            var dbPath = Path.Combine(dataDir, "triada.db");
            if (!File.Exists(dbPath)) return (false, "Рабочая база не найдена");
            Directory.CreateDirectory(dbBackup);
            if (!BackupStore.CopyDatabase(dbPath, Path.Combine(dbBackup, "triada.db"), out var dbError))
                return (false, "Не удалось сохранить копию базы: " + dbError);

            var meta = new
            {
                created_at = Db.Now(),
                app_bytes = DirSize(appBackup),
                db_bytes = new FileInfo(Path.Combine(dbBackup, "triada.db")).Length,
                dll_sha256 = File.Exists(Path.Combine(appBackup, "Triada.dll"))
                    ? Sha256File(Path.Combine(appBackup, "Triada.dll"))
                    : ""
            };
            File.WriteAllText(Path.Combine(backupDir, "backup.json"), JsonSerializer.Serialize(meta, Json));
            return (true, "");
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(backupDir);
            return (false, "Не удалось создать резервную копию: " + ex.Message);
        }
    }

    // ---------- задания и результаты ----------

    public static UpdateJob? ReadJob(string dataDir) => UpdateJobFile.Read(dataDir);


    /// <summary>
    /// Готовит установку целиком: проверяет распакованную сборку и место, сохраняет копию
    /// кода и базы и только потом пишет задание службе. Любая ошибка — до изменения сервера.
    /// </summary>
    public static (bool ok, string error) PrepareInstall(string dataDir, string appDir, string stamp, string user)
    {
        if (!IsSafeStamp(stamp)) return (false, "Некорректный номер обновления");
        var busy = EnsureIdle(dataDir);
        if (!busy.ok) return busy;

        var staged = ValidateStaged(Path.Combine(StampDir(dataDir, stamp), "pkg"));
        if (!staged.ok) return staged;

        var space = CheckInstallSpace(dataDir, appDir, stamp);
        if (!space.ok) return space;

        var backup = CreateBackup(dataDir, appDir, stamp);
        if (!backup.ok) return backup;

        return WriteJob(dataDir, new UpdateJob { Kind = "install", Stamp = stamp, RequestedBy = user });
    }

    public static (bool ok, string error) RequestRollback(string dataDir, string stamp, string user)
    {
        if (!IsSafeStamp(stamp)) return (false, "Некорректный номер обновления");
        var backup = Path.Combine(StampDir(dataDir, stamp), "backup");
        if (!File.Exists(Path.Combine(backup, "app", "Triada.dll")))
            return (false, "Нет резервной копии сборки для отката");
        if (!File.Exists(Path.Combine(backup, "db", "triada.db")))
            return (false, "Нет резервной копии базы для отката");
        return WriteJob(dataDir, new UpdateJob { Kind = "rollback", Stamp = stamp, RequestedBy = user });
    }

    private static (bool ok, string error) EnsureIdle(string dataDir)
    {
        var pending = ReadJob(dataDir);
        return pending is null
            ? (true, "")
            : (false, "Уже выполняется другое обновление: " + pending.Kind + " " + pending.Stamp);
    }

    private static (bool ok, string error) WriteJob(string dataDir, UpdateJob job)
    {
        if (!IsSafeStamp(job.Stamp)) return (false, "Некорректный номер обновления");
        var busy = EnsureIdle(dataDir);
        if (!busy.ok) return busy;

        try
        {
            job.RequestedAt = Db.Now();
            Directory.CreateDirectory(RootDir(dataDir));
            var path = JobPath(dataDir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(job, Json));
            File.Move(temp, path, true);
            AppendLog(dataDir, job.Stamp, $"{Db.Now()} запрошено: {job.Kind}, пользователь {job.RequestedBy}");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, "Не удалось создать задание: " + ex.Message);
        }
    }

    public static void ClearJob(string dataDir) => TryDelete(JobPath(dataDir));

    // ---------- зависшее задание ----------

    /// <summary>
    /// Задание службе глазами раздела «Обновления». Снять его можно только
    /// когда сервер уже работает на версии задания; само правило — в UpdateJobFile.
    /// </summary>
    public static UpdateJobState? ReadJobState(string dataDir, string appDir) =>
        UpdateJobFile.State(dataDir, appDir);

    /// <summary>Снимает только файл задания: пакет и резервная копия остаются на месте.</summary>
    public static (bool ok, string error) CancelJob(string dataDir, string appDir, string stamp, string user)
    {
        var (ok, error, job) = UpdateJobFile.Cancel(dataDir, appDir, stamp);
        if (!ok || job is null) return (ok, error);

        AppendLog(dataDir, job.Stamp,
            $"{Db.Now()} задание {job.Kind} снято: сервер уже работает на версии {job.RunningVersion}, пользователь {user}");
        return (true, "");
    }

    public static UpdateResult? ReadResult(string dataDir, string stamp)
    {
        try
        {
            var path = Path.Combine(StampDir(dataDir, stamp), ResultFileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(path), Json);
        }
        catch { return null; }
    }

    public static void WriteResult(string dataDir, string stamp, UpdateResult result)
    {
        try
        {
            var dir = StampDir(dataDir, stamp);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, ResultFileName);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(result, Json));
            File.Move(temp, path, true);
        }
        catch { }
    }

    public static string ReadLog(string dataDir, string stamp, int maxChars = 8000)
    {
        try
        {
            var path = Path.Combine(StampDir(dataDir, stamp), LogFileName);
            if (!File.Exists(path)) return "";
            var text = File.ReadAllText(path);
            return text.Length <= maxChars ? text : text[^maxChars..];
        }
        catch { return ""; }
    }

    public static void AppendLog(string dataDir, string stamp, string line)
    {
        try
        {
            var dir = StampDir(dataDir, stamp);
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, LogFileName), line + Environment.NewLine);
        }
        catch { }
    }

    // ---------- список ----------

    public static List<UpdateItem> List(string dataDir)
    {
        var root = RootDir(dataDir);
        if (!Directory.Exists(root)) return new List<UpdateItem>();

        return Directory.EnumerateDirectories(root)
            .Select(Path.GetFileName)
            .Where(name => name is not null && IsSafeStamp(name!))
            .Select(name => ReadInfo(dataDir, name!))
            .Where(item => item is not null)
            .Select(item => item!)
            .OrderByDescending(item => item.CreatedAt, StringComparer.Ordinal)
            .ToList();
    }

    public static UpdateItem? ReadInfo(string dataDir, string stamp)
    {
        if (!IsSafeStamp(stamp)) return null;
        var dir = StampDir(dataDir, stamp);
        if (!Directory.Exists(dir)) return null;

        var item = new UpdateItem { Stamp = stamp };
        try
        {
            var metaPath = Path.Combine(dir, PackageFileName);
            if (File.Exists(metaPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                var root = doc.RootElement;
                item.PackageBytes = root.TryGetProperty("size_bytes", out var size) ? size.GetInt64() : 0;
                item.PackageSha256 = root.TryGetProperty("sha256", out var sha) ? sha.GetString() ?? "" : "";
                item.Version = root.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
                item.CreatedAt = root.TryGetProperty("imported_at", out var at) ? at.GetString() ?? "" : "";
            }
            // версия из result.json — это версия действительно установленной сборки,
            // поэтому она важнее версии загруженного пакета и не зависит от package.json
            var metaVersion = item.Version;
            item.Result = ReadResult(dataDir, stamp);
            var resultVersion = (item.Result?.Version ?? "").Trim();
            item.Version = resultVersion.Length > 0 ? resultVersion
                : metaVersion.Length > 0 ? metaVersion
                : DetectVersion(dataDir, dir, stamp);
            item.HasPackage = Directory.Exists(Path.Combine(dir, "pkg"));
            item.HasBackup = File.Exists(Path.Combine(dir, "backup", "app", "Triada.dll"));
            item.BackupBytes = item.HasBackup ? DirSize(Path.Combine(dir, "backup")) : 0;
            if (item.CreatedAt.Length == 0)
                item.CreatedAt = new DirectoryInfo(dir).CreationTime.ToString("yyyy-MM-dd HH:mm:ss");
            item.LogTail = ReadLog(dataDir, stamp, 2500);
            item.State = item.Result switch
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

    /// <summary>
    /// Версия сборки в папке приложения: build.json, затем метаданные Triada.dll.
    /// Не зависит от пакета и package.json.
    /// </summary>
    public static string ReadAppVersion(string appDir)
    {
        var version = ReadVersionFile(Path.Combine(appDir, "build.json"));
        if (version.Length > 0) return version;
        try
        {
            var dll = Path.Combine(appDir, "Triada.dll");
            if (!File.Exists(dll)) return "";
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(dll);
            return (info.ProductVersion ?? info.FileVersion ?? "").Trim();
        }
        catch { return ""; }
    }

    /// <summary>
    /// Дописывает версию в result.json последней успешной установки, если служба записала
    /// результат без неё (процесс службы старше правки). Сборка из этой записи и запущена.
    /// </summary>
    public static bool RepairResultVersion(string dataDir, string version)
    {
        version = (version ?? "").Trim();
        if (version.Length == 0) return false;

        // Идёт установка: новая сборка уже запускается, а result.json ещё не записан.
        // Дописывать сейчас нельзя — версия попала бы в предыдущую (ещё установленную)
        // запись, и при переходе 1.1.7 -> 1.1.8 она показала бы новую версию.
        if (File.Exists(JobPath(dataDir))) return false;

        // Версия принадлежит только последней записи: у более старых установок своя,
        // и трогать их нельзя.
        var item = List(dataDir).FirstOrDefault();
        if (item?.Result is not { Ok: true }) return false;
        if ((item.Result.Version ?? "").Trim().Length > 0) return false;
        var result = item.Result;
        result.Version = version;
        WriteResult(dataDir, item.Stamp, result);
        return true;
    }

    /// <summary>Оставляет последние keep завершённых обновлений, остальные удаляет вместе с бэкапами.</summary>
    public static void Prune(string dataDir)
    {
        var finished = List(dataDir)
            .Where(item => item.Result is not null)
            .OrderByDescending(item => item.CreatedAt, StringComparer.Ordinal)
            .Skip(Keep)
            .ToList();
        foreach (var item in finished)
        {
            if (ReadJob(dataDir)?.Stamp == item.Stamp) continue;
            TryDeleteDirectory(StampDir(dataDir, item.Stamp));
        }
    }

    /// <summary>
    /// Успешно установленное обновление больше не нуждается в пакете и распакованной
    /// сборке: для отката достаточно backup. Убираем package.zip и pkg, чтобы
    /// папка обновлений не росла на сотни мегабайт.
    /// Без backup (backup/app/Triada.dll) пакет не трогаем: иначе потеря бэкапа
    /// забрала бы и единственный способ вернуть сборку.
    /// </summary>
    public static int CleanupPackages(string dataDir)
    {
        var job = ReadJob(dataDir);
        var removed = 0;
        foreach (var item in List(dataDir))
        {
            if (item.Result is not { Ok: true }) continue;
            if (job?.Stamp == item.Stamp) continue;
            if (!item.HasBackup) continue;
            var dir = StampDir(dataDir, item.Stamp);
            try
            {
                var package = Path.Combine(dir, PackageName);
                if (File.Exists(package))
                {
                    File.Delete(package);
                    removed++;
                }
                var pkg = Path.Combine(dir, "pkg");
                if (Directory.Exists(pkg))
                {
                    Directory.Delete(pkg, true);
                    removed++;
                }
            }
            catch { }
        }
        return removed;
    }

    /// <summary>Размер папки без одной верхней подпапки (data не копируется и не считается).</summary>
    /// <summary>Размер папки; папка skipTopLevel в расчёт не входит (данные не копируются).</summary>
    public static long DirSize(string dir, string? skipTopLevel = null)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(path => skipTopLevel is null || !string.Equals(
                    Path.GetRelativePath(dir, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0],
                    skipTopLevel, StringComparison.OrdinalIgnoreCase))
                .Sum(path => new FileInfo(path).Length);
        }
        catch { return 0; }
    }

    // ---------- помощники ----------

    private static void CopyTree(string source, string target, string skipTopLevel)
    {
        var sourceRoot = Path.GetFullPath(source);
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceRoot, file);
            var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (string.Equals(first, skipTopLevel, StringComparison.OrdinalIgnoreCase)) continue;
            // каталог релизов сервера обновлений — не часть сборки, в копию не входит
            if (first.Equals("releases", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileName(relative);
            // журналы и служебные файлы запуска не входят в копию сборки:
            // иначе откат затирал бы журнал попытки обновления и причину сбоя
            if (name.Contains(".old-", StringComparison.OrdinalIgnoreCase)) continue;
            if (name is "manager.log" or "manager.log.1" or "server.log" or "server.log.1" or "stop.flag"
                || name.Equals(UpdateApply.PendingManagerName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(UpdateApply.PendingManagerTempName, StringComparison.OrdinalIgnoreCase)) continue;

            var dest = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            // запущенные сборки нельзя перезаписать, но прочитать для копии можно
            File.Copy(file, dest, true);
        }
    }

    /// <summary>
    /// Версия записи, когда package.json удалён: сначала новая сборка в pkg,
    /// затем result.json, затем журнал установки (супервизор пишет версию
    /// запущенного процесса) и в конце сборка из бэкапа — для отката это
    /// как раз восстановленная версия.
    /// </summary>
    private static string DetectVersion(string dataDir, string dir, string stamp)
    {
        var version = ReadVersionFile(Path.Combine(dir, "pkg", "build.json"));
        if (version.Length > 0) return version;

        version = (ReadResult(dataDir, stamp)?.Version ?? "").Trim();
        if (version.Length > 0) return version;

        version = ReadVersionFromLog(Path.Combine(dir, LogFileName));
        if (version.Length > 0) return version;

        return ReadVersionFile(Path.Combine(dir, "backup", "app", "build.json"));
    }

    private static string ReadVersionFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var key in new[] { "version", "Version", "build" })
                if (doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    return (value.GetString() ?? "").Trim();
        }
        catch { }
        return "";
    }

    private static string ReadVersionFromLog(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            var found = "";
            foreach (var line in File.ReadLines(path))
            {
                var marker = "версия ";
                var index = line.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (index < 0)
                {
                    marker = "version ";
                    index = line.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                }
                if (index < 0) continue;
                var token = line[(index + marker.Length)..].Trim().Split(' ', ',', ';', ')')[0];
                if (token.Length > 0 && token.Contains('.') && token.All(ch => char.IsDigit(ch) || ch == '.'))
                    found = token;
            }
            return found;
        }
        catch { return ""; }
    }

    private static string ReadVersion(ZipArchive zip, string prefix)
    {
        foreach (var name in new[] { "build.json", "version.json" })
        {
            var path = prefix.Length > 0 ? prefix + "/" + name : name;
            // Compress-Archive на Windows может писать пути с обратными слэшами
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

    private static bool EndsWithName(string path, string prefix, string name) =>
        path.Equals(prefix.Length > 0 ? prefix + "/" + name : name, StringComparison.OrdinalIgnoreCase);

    private static int ReadInt(string key, int fallback, int min, int max)
    {
        var raw = Db.Env(key, "");
        return int.TryParse(raw, out var n) ? Math.Clamp(n, min, max) : fallback;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}

/// <summary>
/// Чистит пакеты успешно установленных обновлений: сразу после старта (когда
/// супервизор уже записал result.json) и далее раз в час.
/// </summary>
public sealed class UpdatePackageCleanupWorker : BackgroundService
{
    private readonly Db _db;
    private readonly ILogger<UpdatePackageCleanupWorker> _logger;

    public UpdatePackageCleanupWorker(Db db, ILogger<UpdatePackageCleanupWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // result.json пишется службой уже после ответа /api/health, даём ей время
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var dataDir = Path.GetDirectoryName(_db.FilePath) ?? ".";
            // при старте Prune не видит ещё не записанный result.json новой установки,
            // поэтому лишний бэкап убираем здесь, когда результат уже на месте
            try { UpdateStore.Prune(dataDir); }
            catch (Exception ex) { _logger.LogWarning(ex, "Update prune failed"); }

            try { UpdateStore.CleanupPackages(dataDir); }
            catch (Exception ex) { _logger.LogWarning(ex, "Update package cleanup failed"); }

            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
