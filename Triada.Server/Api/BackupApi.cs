using Triada.Data;
using Microsoft.AspNetCore.Http.Features;

namespace Triada.Api;

public static class BackupApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/admin/backups", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            var status = BackupStore.ReadStatus(db);
            var dataDir = Path.GetDirectoryName(db.FilePath) ?? ".";
            var restore = RestoreStore.ReadStatus(dataDir);
            return Api.Ok(new
            {
                directory = BackupStore.DirectoryFor(db),
                keep = BackupStore.Keep,
                hour = BackupStore.Hour,
                last_success_at = status.LastSuccessAt,
                last_file_name = status.LastFileName,
                last_size_bytes = status.LastSizeBytes,
                last_verified = status.LastVerified,
                last_error = status.LastError,
                external_dir = status.ExternalDir,
                external_file = status.ExternalFile,
                external_at = status.ExternalAt,
                external_encrypted = status.ExternalEncrypted,
                external_error = status.ExternalError,
                encryption_key_set = BackupCipher.Key is not null,
                encryption_fingerprint = BackupCipher.Key is { } key ? BackupCipher.Fingerprint(key) : "",
                alert = BuildAlert(status),
                last_restore = restore.CompletedAt.Length > 0 ? new
                {
                    completed_at = restore.CompletedAt,
                    restored_from = restore.RestoredFrom,
                    safety_file = restore.SafetyFile,
                    ok = restore.Ok,
                    error = restore.Error
                } : null,
                items = BackupStore.List(db).Select(f =>
                {
                    var mediaPath = BackupStore.MediaZipPathFor(Path.Combine(BackupStore.DirectoryFor(db), f.FileName));
                    return new
                    {
                        name = f.FileName,
                        size_bytes = f.SizeBytes,
                        created_at = f.CreatedAt,
                        has_media = File.Exists(mediaPath),
                        media_size_bytes = File.Exists(mediaPath) ? new FileInfo(mediaPath).Length : 0
                    };
                })
            });
        });

        app.MapPost("/api/admin/backups/run", (HttpContext ctx, Db db, ILogger<BackupStoreMarker> logger) =>
        {
            var user = ctx.Require("owner");
            var ok = BackupStore.Create(db, logger);
            var status = BackupStore.ReadStatus(db);
            MaintenanceAuditStore.Write(DataDir(db), user.RealId, user.Name, user.Login,
                "backup_create", "backup", ok
                    ? status.LastFileName + (status.LastVerified ? " · проверена" : "")
                    : "ошибка: " + status.LastError);
            return Api.Ok(new
            {
                ok,
                file_name = status.LastFileName,
                verified = status.LastVerified,
                size_bytes = status.LastSizeBytes,
                error = status.LastError,
                external_file = status.ExternalFile,
                external_encrypted = status.ExternalEncrypted,
                external_error = status.ExternalError
            });
        }).AllowDeveloperWrite();

        // Скачивание внешней копии: зашифрованная расшифровывается на сервере для владельца.
        app.MapGet("/api/admin/backups/external/download", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            var name = ctx.Request.Query["name"].ToString();
            var dir = Db.Env("TRIADA_BACKUP_EXTERNAL_DIR", "");
            if (dir.Length == 0) return Api.Fail("Внешняя папка не настроена", 404);
            if (name.Length == 0 || name != Path.GetFileName(name) ||
                !(name.StartsWith("triada-", StringComparison.OrdinalIgnoreCase)))
                return Api.Fail("Копия не найдена", 404);
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) return Api.Fail("Копия не найдена", 404);

            if (!name.EndsWith(".enc", StringComparison.OrdinalIgnoreCase))
                return Results.File(path, "application/octet-stream", name);

            var key = BackupCipher.Key;
            if (key is null) return Api.Fail("Для расшифровки задайте TRIADA_BACKUP_KEY");
            var temp = Path.Combine(Path.GetTempPath(), $"triada-decrypt-{Guid.NewGuid():N}.db");
            try
            {
                if (!BackupCipher.Decrypt(path, temp, key, out var error))
                    return Api.Fail("Не удалось расшифровать копию: " + error);
                return Results.File(File.ReadAllBytes(temp), "application/octet-stream",
                    Path.GetFileNameWithoutExtension(name));
            }
            finally { TryDelete(temp); }
        });

        app.MapGet("/api/admin/backups/download", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            var name = ctx.Request.Query["name"].ToString();
            var path = BackupStore.Find(db, name);
            if (path is null) return Api.Fail("Копия не найдена", 404);
            return Results.File(path, "application/octet-stream", name);
        });

        // Скачивание фото и видео, сохранённых вместе с этой копией базы.
        app.MapGet("/api/admin/backups/download-media", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            var name = ctx.Request.Query["name"].ToString();
            var path = BackupStore.Find(db, name);
            if (path is null) return Api.Fail("Копия не найдена", 404);
            var media = BackupStore.MediaZipPathFor(path);
            if (!File.Exists(media)) return Api.Fail("В этой копии нет фото и видео", 404);
            return Results.File(media, "application/zip", Path.GetFileName(media));
        });

        app.MapPost("/api/admin/backups/upload", async (HttpContext ctx, Db db,
            IHostApplicationLifetime lifetime, ILogger<BackupStoreMarker> logger) =>
        {
            var user = ctx.Require("owner");
            if (!ctx.Request.HasFormContentType) return Api.Fail("Выберите файл базы данных", 415);

            // Общий лимит Kestrel рассчитан на скриншоты; для копии базы нужен запас.
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = 64L * 1024 * 1024;

            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return Api.Fail("Выберите файл базы данных");
            if (file.Length > 64L * 1024 * 1024) return Api.Fail("Файл слишком большой (максимум 64 МБ)");

            var tempPath = Path.Combine(Path.GetTempPath(), $"triada-upload-{Guid.NewGuid():N}.db");
            var encrypted = file.FileName.EndsWith(".enc", StringComparison.OrdinalIgnoreCase);
            var rawPath = encrypted ? tempPath + ".enc" : tempPath;
            var dir = BackupStore.DirectoryFor(db);
            var finalName = $"triada-upload-{DateTime.Now:yyyy-MM-dd_HHmmss}.db";
            var finalPath = Path.Combine(dir, finalName);
            if (File.Exists(finalPath))
            {
                finalName = $"triada-upload-{DateTime.Now:yyyy-MM-dd_HHmmss}-{Guid.NewGuid():N}.db";
                finalPath = Path.Combine(dir, finalName);
            }
            try
            {
                await using (var output = File.Create(rawPath))
                    await file.CopyToAsync(output, ctx.RequestAborted);

                if (encrypted)
                {
                    var key = BackupCipher.Key;
                    if (key is null) return Api.Fail("Для зашифрованной копии задайте TRIADA_BACKUP_KEY");
                    if (!BackupCipher.Decrypt(rawPath, tempPath, key, out var decryptError))
                        return Api.Fail("Не удалось расшифровать копию: " + decryptError);
                }
                else if (rawPath != tempPath)
                    File.Move(rawPath, tempPath, true);

                if (!BackupStore.CopyDatabase(tempPath, finalPath, out var error))
                    return Api.Fail("Файл не является корректной базой Triada: " + error);

                var result = RestoreStore.Request(db, finalName, user.Login, logger);
                if (result.error.Length > 0)
                {
                    TryDelete(finalPath);
                    return Api.Fail(result.error);
                }

                MaintenanceAuditStore.Write(DataDir(db), user.RealId, user.Name, user.Login,
                    "backup_restore", "backup", "из файла " + finalName);
                ScheduleRestart(lifetime);
                return Api.Ok(new
                {
                    ok = true,
                    restart_required = true,
                    uploaded_file = finalName,
                    safety_file = result.safetyFile,
                    message = "Файл проверен. Сервер перезапускается; восстановление выполнится при запуске."
                });
            }
            finally
            {
                TryDelete(tempPath);
                TryDelete(rawPath);
            }
        }).AllowDeveloperWrite();

        app.MapPost("/api/admin/backups/restore", async (HttpContext ctx, Db db,
            IHostApplicationLifetime lifetime, ILogger<BackupStoreMarker> logger) =>
        {
            var user = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var name = body.Str("name");
            var result = RestoreStore.Request(db, name, user.Login, logger);
            if (result.error.Length > 0) return Api.Fail(result.error);

            MaintenanceAuditStore.Write(DataDir(db), user.RealId, user.Name, user.Login,
                "backup_restore", "backup", "из копии " + name);
            ScheduleRestart(lifetime);

            return Api.Ok(new
            {
                ok = true,
                restart_required = true,
                safety_file = result.safetyFile,
                message = "Заявка создана. Сервер перезапускается; восстановление выполнится при запуске."
            });
        }).AllowDeveloperWrite();
    }

    private static string BuildAlert(BackupStatus status)
    {
        if (status.LastError.Length > 0)
            return "Последняя копия не создана: " + status.LastError;
        if (status.LastSuccessAt.Length == 0)
            return "Проверенных копий ещё нет";
        if (!DateTime.TryParse(status.LastSuccessAt, out var at))
            return "Не удалось прочитать дату последней копии";
        var hours = Math.Max(0, (DateTime.Now - at).TotalHours);
        if (hours > 36) return $"Последняя копия была {Math.Round(hours)} ч назад — проверьте планировщик";
        if (status.ExternalDir.Length > 0 && status.ExternalError.Length > 0)
            return "Внешняя копия не создана: " + status.ExternalError;
        if (status.ExternalDir.Length == 0)
            return "Внешняя копия не настроена (TRIADA_BACKUP_EXTERNAL_DIR)";
        if (!status.ExternalEncrypted)
            return "Внешняя копия не зашифрована: задайте TRIADA_BACKUP_KEY";
        return "";
    }

    private static string DataDir(Db db) => Path.GetDirectoryName(db.FilePath) ?? ".";

    private static void ScheduleRestart(IHostApplicationLifetime lifetime)
    {
        // Ответ успевает уйти клиенту; служба-супервизор поднимет сервер снова,
        // и восстановление применится до открытия базы.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            lifetime.StopApplication();
        });
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    // нужен только как типовой параметр для ILogger в minimal API
    public sealed class BackupStoreMarker { }
}
