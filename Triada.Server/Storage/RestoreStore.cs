using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Triada.Data;

public sealed class RestoreRequest
{
    public string Name { get; set; } = "";
    public string RequestedAt { get; set; } = "";
    public string RequestedBy { get; set; } = "";
    public string SafetyFile { get; set; } = "";
}

public sealed class RestoreStatus
{
    public string CompletedAt { get; set; } = "";
    public string RestoredFrom { get; set; } = "";
    public string SafetyFile { get; set; } = "";
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
}

/// <summary>
/// Восстановление из копии выполняется при следующем запуске, до открытия рабочей базы.
/// Заявка и копия текущей базы создаются сразу, поэтому данные не теряются.
/// </summary>
public static class RestoreStore
{
    private const string RequestName = "restore-request.json";
    private const string StatusName = "restore-status.json";

    public static string RequestPath(string dataDir) => Path.Combine(dataDir, RequestName);
    public static string StatusPath(string dataDir) => Path.Combine(dataDir, StatusName);

    public static RestoreStatus ReadStatus(string dataDir)
    {
        try
        {
            var path = StatusPath(dataDir);
            if (File.Exists(path))
                return JsonSerializer.Deserialize<RestoreStatus>(File.ReadAllText(path)) ?? new RestoreStatus();
        }
        catch { }
        return new RestoreStatus();
    }

    /// <summary>Создаёт защитную копию текущей базы и заявку на восстановление.</summary>
    public static (string safetyFile, string error) Request(Db db, string fileName, string requestedBy, ILogger logger)
    {
        var backupPath = BackupStore.Find(db, fileName);
        if (backupPath is null) return ("", "Копия не найдена");

        var check = BackupStore.Validate(backupPath);
        if (!check.ok) return ("", "Копия повреждена: " + check.error);

        string safetyFile;
        try
        {
            safetyFile = BackupStore.CreateSnapshot(db.FilePath, BackupStore.DirectoryFor(db),
                "triada-pre-restore", logger);
            SaveSafetyMedia(db, safetyFile, BackupStore.DirectoryFor(db), logger);
        }
        catch (Exception ex)
        {
            return ("", "Не удалось сохранить текущую базу перед восстановлением: " + ex.Message);
        }

        try
        {
            var dataDir = Path.GetDirectoryName(db.FilePath) ?? ".";
            var request = new RestoreRequest
            {
                Name = fileName,
                RequestedAt = Db.Now(),
                RequestedBy = requestedBy,
                SafetyFile = safetyFile
            };
            var path = RequestPath(dataDir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(request, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, true);
            return (safetyFile, "");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not write restore request");
            return ("", "Не удалось создать заявку на восстановление: " + ex.Message);
        }
    }

    /// <summary>Применяет заявку до открытия базы. Ошибка не мешает серверу запуститься.</summary>
    public static RestoreStatus? ApplyPending(string dataDir, ILogger logger)
    {
        var requestPath = RequestPath(dataDir);
        if (!File.Exists(requestPath)) return null;

        RestoreRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<RestoreRequest>(File.ReadAllText(requestPath));
            if (request is null || string.IsNullOrWhiteSpace(request.Name))
                throw new InvalidOperationException("Пустая заявка на восстановление");

            var dbPath = Path.Combine(dataDir, "triada.db");
            var backupDir = BackupStore.DirectoryForPath(dbPath);
            var sourcePath = BackupStore.Find(backupDir, request.Name)
                             ?? throw new InvalidOperationException("Выбранная копия больше не существует");
            var check = BackupStore.Validate(sourcePath);
            if (!check.ok) throw new InvalidOperationException("Копия повреждена: " + check.error);

            var safetyFile = "";
            if (File.Exists(dbPath))
            {
                safetyFile = BackupStore.CreateSnapshot(dbPath, backupDir, "triada-pre-restore-startup", logger);
                BackupStore.CreateMediaArchive(BackupStore.MediaDirectoryFor(dbPath),
                    BackupStore.MediaZipPathFor(Path.Combine(backupDir, safetyFile)), out _);
                Checkpoint(dbPath);
                TryDelete(dbPath + "-wal");
                TryDelete(dbPath + "-shm");
            }

            var tempPath = dbPath + ".restore-tmp";
            if (!BackupStore.CopyDatabase(sourcePath, tempPath, out var copyError))
                throw new InvalidOperationException("Не удалось подготовить копию: " + copyError);

            File.Move(tempPath, dbPath, true);

            // фото и видео восстанавливаем из парного архива рядом с копией базы
            var mediaWarning = "";
            var mediaArchive = BackupStore.MediaZipPathFor(sourcePath);
            if (File.Exists(mediaArchive))
            {
                if (!BackupStore.RestoreMediaArchive(mediaArchive, BackupStore.MediaDirectoryFor(dbPath), out var mediaError))
                {
                    mediaWarning = "Фото и видео не восстановлены: " + mediaError;
                    logger.LogWarning("Media restore failed: {Error}", mediaError);
                }
            }
            else
            {
                mediaWarning = "В копии нет архива фото и видео — файлы в папке media не менялись";
                logger.LogWarning("Backup {File} has no media archive", request.Name);
            }

            var status = new RestoreStatus
            {
                CompletedAt = Db.Now(),
                RestoredFrom = request.Name,
                SafetyFile = safetyFile,
                Ok = true,
                Error = mediaWarning
            };
            WriteStatus(dataDir, status);
            TryDelete(requestPath);
            logger.LogInformation("Database restored from {File}; safety copy: {Safety}", request.Name, safetyFile);
            return status;
        }
        catch (Exception ex)
        {
            TryDelete(Path.Combine(dataDir, "triada.db") + ".restore-tmp");
            var status = new RestoreStatus
            {
                CompletedAt = Db.Now(),
                RestoredFrom = request?.Name ?? "",
                SafetyFile = request?.SafetyFile ?? "",
                Ok = false,
                Error = ex.Message
            };
            WriteStatus(dataDir, status);
            TryDelete(requestPath);
            logger.LogError(ex, "Database restore failed; current database was kept");
            return status;
        }
    }

    /// <summary>Защитная копия текущих фото и видео перед восстановлением: best-effort.</summary>
    private static void SaveSafetyMedia(Db db, string safetyFile, string backupDir, ILogger logger)
    {
        try
        {
            var archive = BackupStore.MediaZipPathFor(Path.Combine(backupDir, safetyFile));
            if (!BackupStore.CreateMediaArchive(BackupStore.MediaDirectoryFor(db.FilePath), archive, out var error))
                logger.LogWarning("Safety media archive failed: {Error}", error);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Safety media archive failed"); }
    }

    private static void Checkpoint(string dbPath)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    private static void WriteStatus(string dataDir, RestoreStatus status)
    {
        try
        {
            var path = StatusPath(dataDir);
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
}
