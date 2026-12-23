using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Triada.Data;

/// <summary>Ежедневные резервные копии SQLite с проверкой восстановления.</summary>
public static class BackupStore
{
    private const int DefaultKeep = 14;
    private const int DefaultHour = 3;
    private static readonly string[] CheckedTables =
        { "users", "students", "lessons", "attendance", "subscriptions", "payments", "settings" };

    public static string DirectoryFor(Db db)
    {
        return DirectoryForPath(db.FilePath);
    }

    public static string DirectoryForPath(string dbPath)
    {
        var configured = Db.Env("TRIADA_BACKUP_DIR", "");
        var dir = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Path.GetDirectoryName(dbPath) ?? ".", "backups")
            : configured;
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Архив фото и видео лежит рядом с копией базы: triada-….media.zip.</summary>
    public static string MediaZipPathFor(string dbBackupPath)
        => Path.ChangeExtension(dbBackupPath, ".media.zip");

    public static string MediaDirectoryFor(string dbPath)
        => Path.Combine(Path.GetDirectoryName(dbPath) ?? ".", "media");

    /// <summary>Создаёт ZIP с файлами из папки media. Пустая папка даёт пустой архив.</summary>
    public static bool CreateMediaArchive(string mediaDir, string archivePath, out string error)
    {
        var tempPath = archivePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(archivePath) ?? ".");
            TryDelete(tempPath);
            using (var zip = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                if (Directory.Exists(mediaDir))
                {
                    foreach (var path in Directory.EnumerateFiles(mediaDir))
                    {
                        var name = Path.GetFileName(path);
                        if (name.Length == 0) continue;
                        zip.CreateEntryFromFile(path, name, CompressionLevel.Optimal);
                    }
                }
            }
            File.Move(tempPath, archivePath, true);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Заменяет папку media содержимым архива: файлов без записей не остаётся.</summary>
    public static bool RestoreMediaArchive(string archivePath, string mediaDir, out string error)
    {
        var tempDir = mediaDir + ".restore-tmp";
        try
        {
            if (!File.Exists(archivePath)) { error = "Архив фото и видео не найден"; return false; }
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            Directory.CreateDirectory(tempDir);
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in zip.Entries)
                {
                    var name = Path.GetFileName(entry.FullName);
                    if (string.IsNullOrEmpty(name) || name != entry.FullName) continue;
                    entry.ExtractToFile(Path.Combine(tempDir, name), true);
                }
            }
            Directory.CreateDirectory(mediaDir);
            foreach (var old in Directory.EnumerateFiles(mediaDir)) TryDelete(old);
            foreach (var file in Directory.EnumerateFiles(tempDir))
                File.Move(file, Path.Combine(mediaDir, Path.GetFileName(file)), true);
            Directory.Delete(tempDir, true);
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            return false;
        }
    }

    public static int Keep => ReadInt("TRIADA_BACKUP_KEEP", DefaultKeep, 3, 90);
    public static int Hour => ReadInt("TRIADA_BACKUP_HOUR", DefaultHour, 0, 23);

    public static string StatusPath(Db db) => Path.Combine(DirectoryFor(db), "backup-status.json");

    public static BackupStatus ReadStatus(Db db)
    {
        try
        {
            var path = StatusPath(db);
            if (File.Exists(path))
                return JsonSerializer.Deserialize<BackupStatus>(File.ReadAllText(path)) ?? new BackupStatus();
        }
        catch { }
        return new BackupStatus();
    }

    public static bool HasVerifiedBackupToday(Db db)
    {
        var status = ReadStatus(db);
        if (!status.LastVerified ||
            !DateTime.TryParse(status.LastSuccessAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            return false;
        if (at.Date != DateTime.Today) return false;
        return status.LastFileName.Length > 0 && File.Exists(Path.Combine(DirectoryFor(db), status.LastFileName));
    }

    public static List<BackupFile> List(Db db)
    {
        var dir = DirectoryFor(db);
        return Directory.EnumerateFiles(dir, "triada-*.db")
            .Select(path => new FileInfo(path))
            .Where(f => f.Exists)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new BackupFile(f.Name, f.Length, f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")))
            .ToList();
    }

    /// <summary>Находит копию строго внутри папки автобэкапов.</summary>
    public static string? Find(Db db, string fileName)
        => Find(DirectoryFor(db), fileName);

    public static string? Find(string dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName)) return null;
        if (!fileName.StartsWith("triada-", StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase)) return null;
        var path = Path.Combine(dir, fileName);
        return File.Exists(path) ? path : null;
    }

    public static (bool ok, string error) Validate(string path)
    {
        var result = Verify(path);
        return (result.ok, result.error);
    }

    /// <summary>Копия с произвольным префиксом (например, перед восстановлением).</summary>
    public static string CreateSnapshot(string sourcePath, string dir, string prefix, ILogger logger)
    {
        Directory.CreateDirectory(dir);
        var finalPath = Path.Combine(dir, $"{prefix}-{DateTime.Now:yyyy-MM-dd_HHmmss}.db");
        if (File.Exists(finalPath))
            finalPath = Path.Combine(dir, $"{prefix}-{DateTime.Now:yyyy-MM-dd_HHmmss}-{Guid.NewGuid():N}.db");
        var tempPath = finalPath + ".tmp";
        try
        {
            if (!CopyDatabase(sourcePath, tempPath, out var error)) throw new InvalidOperationException(error);
            File.Move(tempPath, finalPath, true);
            return Path.GetFileName(finalPath);
        }
        catch (Exception ex)
        {
            TryDeleteDatabase(tempPath);
            logger.LogError(ex, "Could not create backup snapshot {Prefix}", prefix);
            throw;
        }
    }

    /// <summary>Согласованная копия через SQLite backup; результат — один автономный файл.</summary>
    public static bool CopyDatabase(string sourcePath, string destinationPath, out string error)
    {
        try
        {
            TryDeleteDatabase(destinationPath);
            using (var destination = Open(destinationPath, SqliteOpenMode.ReadWriteCreate))
            // ReadWrite, а не ReadOnly: рабочая база в WAL, и для чтения её журнала
            // SQLite может понадобиться доступ к -shm.
            using (var source = Open(sourcePath, SqliteOpenMode.ReadWrite))
                source.BackupDatabase(destination);
            Normalize(destinationPath);
            var check = Verify(destinationPath);
            if (!check.ok)
            {
                error = check.error;
                TryDeleteDatabase(destinationPath);
                return false;
            }
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            TryDeleteDatabase(destinationPath);
            return false;
        }
    }

    public static bool Create(Db db, ILogger logger)
    {
        var dir = DirectoryFor(db);
        var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
        var finalPath = Path.Combine(dir, $"triada-{stamp}.db");
        var tempPath = finalPath + ".tmp";
        var status = ReadStatus(db);

        try
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            if (File.Exists(finalPath)) finalPath = Path.Combine(dir, $"triada-{stamp}-{Guid.NewGuid():N}.db");

            using (var destination = Open(tempPath, SqliteOpenMode.ReadWriteCreate))
            using (var source = db.Open())
                source.BackupDatabase(destination);

            Normalize(tempPath);
            var backupCheck = Verify(tempPath);
            if (!backupCheck.ok) throw new InvalidOperationException(backupCheck.error);

            // Настоящая проверка восстановления: разворачиваем копию в отдельную БД
            // и повторно проверяем её целостность и число записей.
            var restorePath = finalPath + ".restore-check";
            try
            {
                TryDelete(restorePath);
                using (var source = Open(tempPath, SqliteOpenMode.ReadOnly))
                using (var destination = Open(restorePath, SqliteOpenMode.ReadWriteCreate))
                    source.BackupDatabase(destination);

                Normalize(restorePath);
                var restoreCheck = Verify(restorePath);
                if (!restoreCheck.ok) throw new InvalidOperationException("Проверка восстановления: " + restoreCheck.error);
                if (restoreCheck.signature != backupCheck.signature)
                    throw new InvalidOperationException("Проверка восстановления: число записей не совпало");
            }
            finally
            {
                TryDeleteDatabase(restorePath);
            }

            File.Move(tempPath, finalPath, true);

            // фото и видео учеников хранятся рядом с базой в папке media — кладём их в архив к копии
            var mediaArchive = MediaZipPathFor(finalPath);
            if (!CreateMediaArchive(MediaDirectoryFor(db.FilePath), mediaArchive, out var mediaError))
            {
                logger.LogWarning("Backup media archive failed: {Error}", mediaError);
                Notify.Staff(db, "alert", "Фото и видео не попали в копию",
                    "Копия базы создана, но архив фото и видео не создан: " + mediaError,
                    "#/settings", "backup-media:" + DateTime.Today.ToString("yyyy-MM-dd"), "backup");
            }
            Trim(dir, Keep, logger);

            var file = new FileInfo(finalPath);
            status = new BackupStatus
            {
                LastSuccessAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                LastFileName = file.Name,
                LastSizeBytes = file.Length,
                LastVerified = true,
                LastError = "",
                Kept = List(db).Count
            };
            CopyExternal(db, finalPath, status, logger);
            WriteStatus(db, status);
            logger.LogInformation("Backup created and verified: {File} ({Size} bytes), kept={Kept}",
                file.Name, file.Length, status.Kept);
            return true;
        }
        catch (Exception ex)
        {
            TryDeleteDatabase(tempPath);
            status.LastError = ex.Message;
            status.LastVerified = false;
            WriteStatus(db, status);
            logger.LogError(ex, "Backup failed");
            Notify.Staff(db, "alert", "Резервная копия не создана",
                "Автоматическая копия базы завершилась ошибкой: " + ex.Message,
                "#/monitoring", "backup-failed:" + DateTime.Today.ToString("yyyy-MM-dd"), "backup");
            return false;
        }
    }

    /// <summary>Копия на внешний диск/сетевую папку; при заданном ключе — зашифрованная.</summary>
    private static void CopyExternal(Db db, string localPath, BackupStatus status, ILogger logger)
    {
        var target = Db.Env("TRIADA_BACKUP_EXTERNAL_DIR", "");
        status.ExternalDir = target;
        status.ExternalFile = "";
        status.ExternalError = "";
        status.ExternalEncrypted = false;
        status.ExternalAt = "";
        if (target.Length == 0) return;

        var mediaSource = MediaZipPathFor(localPath);
        try
        {
            Directory.CreateDirectory(target);
            var key = BackupCipher.Key;
            if (!CopyFileToDir(localPath, target, key, out var name, out var copyError))
                throw new InvalidOperationException(copyError);
            if (File.Exists(mediaSource) && !CopyFileToDir(mediaSource, target, key, out _, out var mediaCopyError))
                throw new InvalidOperationException("фото и видео: " + mediaCopyError);
            TrimExternal(target, Keep, logger);
            status.ExternalFile = name;
            status.ExternalEncrypted = key is not null;
            status.ExternalAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            logger.LogInformation("External backup copied: {File} encrypted={Encrypted}", name, key is not null);
        }
        catch (Exception ex)
        {
            var mediaName = Path.GetFileName(mediaSource);
            TryDelete(Path.Combine(target, Path.GetFileName(localPath) + ".enc.tmp"));
            TryDelete(Path.Combine(target, Path.GetFileName(localPath) + ".tmp"));
            TryDelete(Path.Combine(target, mediaName + ".enc.tmp"));
            TryDelete(Path.Combine(target, mediaName + ".tmp"));
            status.ExternalError = ex.Message;
            logger.LogError(ex, "External backup copy failed");
            Notify.Staff(db, "alert", "Внешняя копия не создана",
                "Локальная копия готова, но копирование в " + target + " не удалось: " + ex.Message,
                "#/monitoring", "backup-external:" + DateTime.Today.ToString("yyyy-MM-dd"), "backup");
        }
    }

    /// <summary>Копирует один файл во внешнюю папку; при ключе — шифрует и проверяет расшифровкой.</summary>
    private static bool CopyFileToDir(string source, string targetDir, string? key, out string finalName, out string error)
    {
        finalName = "";
        error = "";
        Directory.CreateDirectory(targetDir);
        var name = Path.GetFileName(source) + (key is null ? "" : ".enc");
        var finalPath = Path.Combine(targetDir, name);
        var tempPath = finalPath + ".tmp";
        TryDelete(tempPath);
        try
        {
            var sourceHash = BackupCipher.Sha256(source);
            if (key is null)
            {
                File.Copy(source, tempPath, true);
                if (!string.Equals(BackupCipher.Sha256(tempPath), sourceHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("контрольная сумма внешней копии не совпала");
            }
            else
            {
                if (!BackupCipher.Encrypt(source, tempPath, key, out var encryptError))
                    throw new InvalidOperationException(encryptError);
                var checkPath = tempPath + ".check";
                try
                {
                    if (!BackupCipher.Decrypt(tempPath, checkPath, key, out var decryptError))
                        throw new InvalidOperationException("проверка расшифровки: " + decryptError);
                    if (!string.Equals(BackupCipher.Sha256(checkPath), sourceHash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("проверка расшифровки: данные не совпали");
                }
                finally { TryDeleteDatabase(checkPath); }
            }
            File.Move(tempPath, finalPath, true);
            finalName = name;
            return true;
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            error = ex.Message;
            return false;
        }
    }

    private static void TrimExternal(string dir, int keep, ILogger logger)
    {
        foreach (var old in Directory.EnumerateFiles(dir, "triada-*")
                     .Where(p => p.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                                 p.EndsWith(".db.enc", StringComparison.OrdinalIgnoreCase))
                     .Select(path => new FileInfo(path))
                     .OrderByDescending(f => f.LastWriteTimeUtc)
                     .Skip(keep))
        {
            try
            {
                old.Delete();
                var baseName = old.Name.EndsWith(".enc", StringComparison.OrdinalIgnoreCase) ? old.Name[..^4] : old.Name;
                var mediaName = Path.GetFileName(MediaZipPathFor(baseName));
                TryDelete(Path.Combine(dir, mediaName));
                TryDelete(Path.Combine(dir, mediaName + ".enc"));
            }
            catch (Exception ex) { logger.LogWarning(ex, "Could not delete old external backup {File}", old.Name); }
        }
    }

    private static (bool ok, string error, string signature) Verify(string path)
    {
        try
        {
            using var c = Open(path, SqliteOpenMode.ReadOnly);
            using var integrity = c.CreateCommand();
            integrity.CommandText = "PRAGMA integrity_check";
            var result = Convert.ToString(integrity.ExecuteScalar()) ?? "";
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                return (false, "integrity_check: " + result, "");

            var counts = new List<string>();
            foreach (var table in CheckedTables)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
                counts.Add(Convert.ToInt64(cmd.ExecuteScalar()).ToString(CultureInfo.InvariantCulture));
            }
            return (true, "", string.Join(",", counts));
        }
        catch (Exception ex)
        {
            return (false, ex.Message, "");
        }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());
        c.Open();
        return c;
    }

    /// <summary>Убирает WAL/SHM рядом с копией: резервная версия должна быть одним файлом.</summary>
    private static void Normalize(string path)
    {
        using (var c = Open(path, SqliteOpenMode.ReadWrite))
        {
            using (var checkpoint = c.CreateCommand())
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                checkpoint.ExecuteNonQuery();
            }
            using (var journal = c.CreateCommand())
            {
                journal.CommandText = "PRAGMA journal_mode=DELETE";
                journal.ExecuteNonQuery();
            }
        }
        TryDelete(path + "-wal");
        TryDelete(path + "-shm");
    }

    private static void Trim(string dir, int keep, ILogger logger)
    {
        foreach (var old in Directory.EnumerateFiles(dir, "triada-*.db")
                     .Where(p => !p.EndsWith(".restore-check", StringComparison.OrdinalIgnoreCase))
                     .Select(path => new FileInfo(path))
                     .OrderByDescending(f => f.LastWriteTimeUtc)
                     .Skip(keep))
        {
            try
            {
                old.Delete();
                TryDelete(old.FullName + "-wal");
                TryDelete(old.FullName + "-shm");
                TryDelete(MediaZipPathFor(old.FullName));
            }
            catch (Exception ex) { logger.LogWarning(ex, "Could not delete old backup {File}", old.Name); }
        }
    }

    private static void WriteStatus(Db db, BackupStatus status)
    {
        try
        {
            var path = StatusPath(db);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, true);
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDatabase(string path)
    {
        TryDelete(path);
        TryDelete(path + "-wal");
        TryDelete(path + "-shm");
    }

    private static int ReadInt(string key, int fallback, int min, int max)
    {
        var raw = Db.Env(key, "");
        return int.TryParse(raw, out var n) ? Math.Clamp(n, min, max) : fallback;
    }
}

public sealed class BackupStatus
{
    public string LastSuccessAt { get; set; } = "";
    public string LastFileName { get; set; } = "";
    public long LastSizeBytes { get; set; }
    public bool LastVerified { get; set; }
    public string LastError { get; set; } = "";
    public int Kept { get; set; }
    public string ExternalDir { get; set; } = "";
    public string ExternalFile { get; set; } = "";
    public string ExternalAt { get; set; } = "";
    public bool ExternalEncrypted { get; set; }
    public string ExternalError { get; set; } = "";
}

public sealed record BackupFile(string FileName, long SizeBytes, string CreatedAt);

/// <summary>Раз в сутки после заданного часа делает проверенную копию базы.</summary>
public sealed class BackupWorker : BackgroundService
{
    private readonly Db _db;
    private readonly ILogger<BackupWorker> _logger;
    private DateTime _lastAttempt = DateTime.MinValue;

    public BackupWorker(Db db, ILogger<BackupWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.Now;
                var due = now.Hour >= BackupStore.Hour && !BackupStore.HasVerifiedBackupToday(_db)
                          && now - _lastAttempt >= TimeSpan.FromMinutes(30);
                if (due)
                {
                    _lastAttempt = now;
                    BackupStore.Create(_db, _logger);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Backup worker error");
            }

            try { await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}