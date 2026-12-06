using Microsoft.AspNetCore.Http.Features;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Раздел «Обновления»: загрузка ZIP-сборки, проверка структуры, установка с бэкапом
/// и откат. Замену файлов и перезапуск выполняет служба-супервизор
/// (Triada.Manager.exe --service) по заданию update-job.json.
/// </summary>
public static class UpdateApi
{
    private const long MaxPackageBytes = 400L * 1024 * 1024;

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/admin/update", (HttpContext ctx, Db db, IWebHostEnvironment env) =>
        {
            ctx.Require("owner");
            var dataDir = DataDir(db);
            var appDir = env.ContentRootPath;
            var dll = Path.Combine(appDir, "Triada.dll");
            var drive = new DriveInfo(Path.GetPathRoot(appDir) ?? "C:\\");

            return Api.Ok(new
            {
                app_dir = appDir,
                updates_dir = UpdateStore.RootDir(dataDir),
                keep = UpdateStore.Keep,
                running = ReadRunningBuild(appDir),
                package_name = UpdateStore.PackageName,
                max_package_bytes = MaxPackageBytes,
                free_bytes = drive.AvailableFreeSpace,
                total_bytes = drive.TotalSize,
                updates_bytes = UpdateStore.DirSize(UpdateStore.RootDir(dataDir)),
                job = UpdateStore.ReadJobState(dataDir, appDir),
                current_dll_sha256 = File.Exists(dll) ? UpdateStore.Sha256File(dll) : "",
                items = UpdateStore.List(dataDir)
            });
        });

        app.MapPost("/api/admin/update/upload", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            if (!ctx.Request.HasFormContentType) return Api.Fail("Выберите ZIP-пакет со сборкой", 415);

            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = MaxPackageBytes + 8L * 1024 * 1024;

            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return Api.Fail("Выберите ZIP-пакет со сборкой");
            if (file.Length > MaxPackageBytes)
                return Api.Fail($"Пакет слишком большой (максимум {MaxPackageBytes / 1024 / 1024} МБ)");
            if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return Api.Fail("Нужен файл с расширением .zip");

            var dataDir = DataDir(db);
            await using var stream = file.OpenReadStream();
            var (item, error) = UpdateStore.Import(stream, file.FileName, dataDir);
            if (item is null) return Api.Fail(error);

            return Api.Ok(new
            {
                ok = true,
                stamp = item.Stamp,
                version = item.Version,
                size_bytes = item.PackageBytes,
                sha256 = item.PackageSha256,
                files = item.HasPackage,
                item
            });
        }).AllowDeveloperWrite();

        app.MapPost("/api/admin/update/install", async (HttpContext ctx, Db db, IWebHostEnvironment env,
            IHostApplicationLifetime lifetime) =>
        {
            var user = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var stamp = body.Str("stamp");
            if (!string.Equals(body.Str("confirm"), "UPDATE", StringComparison.Ordinal))
                return Api.Fail("Для установки введите слово UPDATE");

            var dataDir = DataDir(db);
            var (ok, error) = UpdateStore.PrepareInstall(dataDir, env.ContentRootPath, stamp, user.Login);
            if (!ok) return Api.Fail(error);

            var version = UpdateStore.ReadInfo(dataDir, stamp)?.Version ?? "";
            MaintenanceAuditStore.Write(dataDir, user.RealId, user.Name, user.Login,
                "update_install", "update", version.Length > 0 ? $"{stamp} · версия {version}" : stamp);
            UpdateStore.AppendLog(dataDir, stamp, $"{Db.Now()} резервная копия готова, сервер перезапускается");
            ScheduleRestart(lifetime);
            return Api.Ok(new
            {
                ok = true,
                restart_required = true,
                stamp,
                message = "Сборка проверена, копия сохранена. Сервер переключается на новую версию…"
            });
        }).AllowDeveloperWrite();

        app.MapPost("/api/admin/update/rollback", async (HttpContext ctx, Db db,
            IHostApplicationLifetime lifetime) =>
        {
            var user = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var stamp = body.Str("stamp");
            if (!string.Equals(body.Str("confirm"), "ROLLBACK", StringComparison.Ordinal))
                return Api.Fail("Для отката введите слово ROLLBACK");

            var dataDir = DataDir(db);
            var (ok, error) = UpdateStore.RequestRollback(dataDir, stamp, user.Login);
            if (!ok) return Api.Fail(error);

            var version = UpdateStore.ReadInfo(dataDir, stamp)?.Version ?? "";
            MaintenanceAuditStore.Write(dataDir, user.RealId, user.Name, user.Login,
                "update_rollback", "update", version.Length > 0 ? $"{stamp} · версия {version}" : stamp);
            ScheduleRestart(lifetime);
            return Api.Ok(new
            {
                ok = true,
                restart_required = true,
                stamp,
                message = "Откат запущен: сборка и база вернутся к сохранённой копии, сервер перезапускается…"
            });
        }).AllowDeveloperWrite();

        app.MapPost("/api/admin/update/cancel", async (HttpContext ctx, Db db, IWebHostEnvironment env) =>
        {
            var user = ctx.Require("owner");
            var body = await Api.Body(ctx);
            if (!string.Equals(body.Str("confirm"), "CANCEL", StringComparison.Ordinal))
                return Api.Fail("Для снятия зависшего задания введите слово CANCEL");

            var stamp = body.Str("stamp");
            var dataDir = DataDir(db);
            var (ok, error) = UpdateStore.CancelJob(dataDir, env.ContentRootPath, stamp, user.Login);
            if (!ok) return Api.Fail(error);

            MaintenanceAuditStore.Write(dataDir, user.RealId, user.Name, user.Login,
                "update_cancel", "update", stamp);
            return Api.Ok(new
            {
                ok = true,
                stamp,
                message = "Зависшее задание снято, пакет и резервная копия не тронуты. Установка снова доступна."
            });
        });

        app.MapPost("/api/admin/update/delete", async (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            var body = await Api.Body(ctx);
            var stamp = body.Str("stamp");
            if (!UpdateStore.IsSafeStamp(stamp)) return Api.Fail("Некорректный номер обновления");
            if (!string.Equals(body.Str("confirm"), "DELETE", StringComparison.Ordinal))
                return Api.Fail("Для удаления введите слово DELETE");

            var dataDir = DataDir(db);
            var job = UpdateStore.ReadJob(dataDir);
            if (job?.Stamp == stamp) return Api.Fail("Это обновление сейчас устанавливается");

            var dir = UpdateStore.StampDir(dataDir, stamp);
            if (!Directory.Exists(dir)) return Api.Fail("Обновление не найдено", 404);
            try
            {
                Directory.Delete(dir, true);
                return Api.Ok(new { ok = true });
            }
            catch (Exception ex)
            {
                return Api.Fail("Не удалось удалить пакет: " + ex.Message);
            }
        }).AllowDeveloperWrite();

        app.MapGet("/api/admin/update/log", (HttpContext ctx, Db db) =>
        {
            ctx.Require("owner");
            var stamp = ctx.Request.Query["stamp"].ToString();
            if (!UpdateStore.IsSafeStamp(stamp)) return Api.Fail("Некорректный номер обновления");
            var dataDir = DataDir(db);
            return Api.Ok(new
            {
                stamp,
                log = UpdateStore.ReadLog(dataDir, stamp),
                result = UpdateStore.ReadResult(dataDir, stamp)
            });
        });
    }

    private static string DataDir(Db db) => Path.GetDirectoryName(db.FilePath) ?? ".";

    private static object ReadRunningBuild(string appDir)
    {
        var dll = Path.Combine(appDir, "Triada.dll");
        var info = new FileInfo(dll);
        string version = "";
        try
        {
            var manifest = Path.Combine(appDir, "build.json");
            if (File.Exists(manifest))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
                if (doc.RootElement.TryGetProperty("version", out var value))
                    version = value.GetString() ?? "";
            }
        }
        catch { }

        return new
        {
            version,
            built_at = info.Exists ? info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") : "",
            size_bytes = info.Exists ? info.Length : 0,
            sha256 = info.Exists ? UpdateStore.Sha256File(dll) : ""
        };
    }

    private static void ScheduleRestart(IHostApplicationLifetime lifetime)
    {
        // ответ успевает уйти клиенту; служба-супервизор применит задание и поднимет сервер
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            lifetime.StopApplication();
        });
    }

    public sealed class UpdateApiMarker { }
}
