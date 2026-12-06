using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Обращения об ошибках. Автор видит свои обращения и ответы; разработчик
/// и владелец видят все обращения, могут отвечать, отмечать решёнными и
/// удалять в корзину. Скриншот хранится вне wwwroot и отдаётся только после
/// проверки прав; из корзины обращение можно восстановить.
/// </summary>
public static class FeedbackApi
{
    private const long MaxScreenshotBytes = 5 * 1024 * 1024;
    private static readonly string[] AllowedExtensions = [".png", ".jpg", ".jpeg", ".webp"];

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/feedback", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            if (!ctx.Request.HasFormContentType) throw new ApiException("Ожидается форма с сообщением", 415);

            var form = await ctx.Request.ReadFormAsync();
            var message = form["message"].ToString().Trim();
            var page = AuthService.Cut(form["page"].ToString().Trim(), 300);
            if (message.Length < 5) return Api.Fail("Опишите ошибку подробнее");
            if (message.Length > 4000) return Api.Fail("Сообщение слишком длинное (до 4000 символов)");

            var file = form.Files.GetFile("screenshot");
            var screenshotFile = "";
            var screenshotName = "";
            var screenshotType = "";
            if (file is not null && file.Length > 0)
            {
                if (file.Length > MaxScreenshotBytes) return Api.Fail("Скриншот больше 5 МБ");
                var originalName = Path.GetFileName(file.FileName);
                var ext = Path.GetExtension(originalName).ToLowerInvariant();
                if (!AllowedExtensions.Contains(ext)) return Api.Fail("Скриншот должен быть PNG, JPEG или WebP");

                await using (var probe = file.OpenReadStream())
                {
                    var head = new byte[12];
                    var read = await probe.ReadAsync(head.AsMemory(0, 12));
                    if (!LooksLikeImage(head, read, ext)) return Api.Fail("Файл не похож на изображение");
                }

                var dir = Path.Combine(Path.GetDirectoryName(db.FilePath) ?? ".", "feedback");
                Directory.CreateDirectory(dir);
                screenshotFile = Guid.NewGuid().ToString("N") + ext;
                await using (var target = File.Create(Path.Combine(dir, screenshotFile)))
                    await file.CopyToAsync(target);
                screenshotName = AuthService.Cut(originalName, 180);
                screenshotType = ext switch
                {
                    ".png" => "image/png",
                    ".webp" => "image/webp",
                    _ => "image/jpeg"
                };
            }

            using var c = db.Open();
            var id = c.Insert("bug_reports", new Dictionary<string, object?>
            {
                ["user_id"] = user.RealId,
                ["role"] = user.IsDeveloper ? "developer" : user.Role,
                ["page"] = page,
                ["message"] = message,
                ["screenshot_file"] = screenshotFile,
                ["screenshot_name"] = screenshotName,
                ["screenshot_type"] = screenshotType,
                ["status"] = "new",
                ["app_version"] = AppVersion(),
                ["created_at"] = Db.Now()
            });
            return Api.Ok(new { ok = true, id });
        }).AllowDeveloperWrite();

        app.MapGet("/api/feedback", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            var all = IsStaff(user) && ctx.Request.Query["mine"] != "1";
            var status = ctx.Request.Query["status"].ToString().Trim();
            var q = ctx.Request.Query["q"].ToString().Trim();
            var trash = ctx.Request.Query["deleted"].ToString() == "1";

            using var c = db.Open();
            var where = new List<string> { trash ? "f.deleted_at<>''" : "f.deleted_at=''" };
            var args = new List<(string, object?)>();
            if (!all)
            {
                where.Add("f.user_id=@u");
                args.Add(("@u", user.RealId));
            }
            if (status.Length > 0)
            {
                where.Add("f.status=@status");
                args.Add(("@status", status));
            }
            if (q.Length > 0)
            {
                where.Add("(f.message LIKE @like OR f.page LIKE @like OR u.full_name LIKE @like)");
                args.Add(("@like", "%" + q + "%"));
            }

            var rows = c.Rows($"""
                SELECT f.*, u.full_name AS user_name, u.role AS user_role,
                       ru.full_name AS reply_author, xu.full_name AS resolved_by_name,
                       du.full_name AS deleted_by_name
                FROM bug_reports f
                JOIN users u ON u.id=f.user_id
                LEFT JOIN users ru ON ru.id=f.replied_by
                LEFT JOIN users xu ON xu.id=f.resolved_by
                LEFT JOIN users du ON du.id=f.deleted_by
                WHERE {string.Join(" AND ", where)}
                ORDER BY f.created_at DESC, f.id DESC
                """, args.ToArray());
            return Api.Ok(rows.Select(r => new
            {
                id = r["id"],
                role = r["role"],
                page = r["page"],
                message = r["message"],
                status = r["status"],
                reply = r["reply"],
                created_at = r["created_at"],
                replied_at = r["replied_at"],
                app_version = r["app_version"],
                resolved_at = r["resolved_at"],
                resolved_by_name = r["resolved_by_name"],
                deleted_at = r["deleted_at"],
                deleted_by_name = r["deleted_by_name"],
                screenshot_name = r["screenshot_name"],
                reply_author = r["reply_author"],
                user_name = r["user_name"],
                user_role = r["user_role"],
                has_screenshot = !string.IsNullOrEmpty((string?)r["screenshot_file"])
            }));
        });

        app.MapPost("/api/feedback/{id:long}/reply", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require();
            if (!IsStaff(user)) return Api.Fail("Ответить может только разработчик или владелец", 403);
            var body = await Api.Body(ctx);
            var reply = body.Str("reply").Trim();
            if (reply.Length < 2) return Api.Fail("Напишите ответ");
            if (reply.Length > 4000) return Api.Fail("Ответ слишком длинный (до 4000 символов)");

            using var c = db.Open();
            var changed = c.Exec("""
                UPDATE bug_reports
                SET reply=@r, status=CASE WHEN status='resolved' THEN 'resolved' ELSE 'answered' END,
                    replied_by=@u, replied_at=@at
                WHERE id=@id AND deleted_at=''
                """, ("@r", reply), ("@u", user.RealId), ("@at", Db.Now()), ("@id", id));
            if (changed == 0) return Api.Fail("Обращение не найдено", 404);
            Audit.Write(c, user.RealId, "bug_reply", "bug_report", id, "");
            return Api.Ok(new { ok = true });
        }).AllowDeveloperWrite();

        // Отметка «решено» отдельно от ответа: ответ можно написать, но ещё проверять.
        app.MapPost("/api/feedback/{id:long}/resolve", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require();
            if (!IsStaff(user)) return Api.Fail("Отметить решение может только разработчик или владелец", 403);
            var body = await Api.Body(ctx);
            var resolved = body.Bool("resolved", true);

            using var c = db.Open();
            var row = c.Row("SELECT reply FROM bug_reports WHERE id=@id AND deleted_at=''", ("@id", id));
            if (row is null) return Api.Fail("Обращение не найдено", 404);

            if (resolved)
                c.Exec("""
                    UPDATE bug_reports SET status='resolved', resolved_by=@u, resolved_at=@at WHERE id=@id
                    """, ("@u", user.RealId), ("@at", Db.Now()), ("@id", id));
            else
                c.Exec("""
                    UPDATE bug_reports
                    SET status=CASE WHEN reply<>'' THEN 'answered' ELSE 'new' END,
                        resolved_by=NULL, resolved_at=''
                    WHERE id=@id
                    """, ("@id", id));
            Audit.Write(c, user.RealId, resolved ? "bug_resolve" : "bug_reopen", "bug_report", id, "");
            return Api.Ok(new { ok = true, status = resolved ? "resolved" : "open" });
        }).AllowDeveloperWrite();

        // Мягкое удаление: обращение уходит в корзину и может быть восстановлено.
        app.MapDelete("/api/feedback/{id:long}", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            var row = c.Row("SELECT user_id FROM bug_reports WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Обращение не найдено", 404);
            if (!IsStaff(user) && user.RealId != Convert.ToInt64(row["user_id"]))
                return Api.Fail("Нет прав на удаление этого обращения", 403);

            var changed = c.Exec("""
                UPDATE bug_reports SET deleted_at=@at, deleted_by=@u
                WHERE id=@id AND deleted_at=''
                """, ("@at", Db.Now()), ("@u", user.RealId), ("@id", id));
            if (changed == 0) return Api.Fail("Обращение уже удалено", 404);
            Audit.Write(c, user.RealId, "bug_delete", "bug_report", id, "");
            return Api.Ok(new { ok = true });
        }).AllowDeveloperWrite();

        app.MapPost("/api/feedback/{id:long}/restore", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            var row = c.Row("SELECT user_id FROM bug_reports WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Обращение не найдено", 404);
            if (!IsStaff(user) && user.RealId != Convert.ToInt64(row["user_id"]))
                return Api.Fail("Нет прав на восстановление этого обращения", 403);

            var changed = c.Exec("""
                UPDATE bug_reports SET deleted_at='', deleted_by=NULL
                WHERE id=@id AND deleted_at<>''
                """, ("@id", id));
            if (changed == 0) return Api.Fail("Обращение не находится в корзине", 404);
            Audit.Write(c, user.RealId, "bug_restore", "bug_report", id, "");
            return Api.Ok(new { ok = true });
        }).AllowDeveloperWrite();

        // Окончательное удаление вместе со скриншотом — только разработчик/владелец.
        app.MapDelete("/api/feedback/{id:long}/purge", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require();
            if (!IsStaff(user)) return Api.Fail("Удалить навсегда может только разработчик или владелец", 403);
            using var c = db.Open();
            var row = c.Row("SELECT screenshot_file, message FROM bug_reports WHERE id=@id", ("@id", id));
            if (row is null) return Api.Fail("Обращение не найдено", 404);

            c.Exec("DELETE FROM bug_reports WHERE id=@id", ("@id", id));
            DeleteScreenshot(db, (string?)row["screenshot_file"]);
            Audit.Write(c, user.RealId, "bug_purge", "bug_report", id,
                AuthService.Cut((string?)row["message"] ?? "", 120));
            return Api.Ok(new { ok = true });
        }).AllowDeveloperWrite();

        app.MapGet("/api/feedback/{id:long}/screenshot", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            var row = c.Row("SELECT user_id, screenshot_file, screenshot_name, screenshot_type FROM bug_reports WHERE id=@id",
                ("@id", id));
            if (row is null) return Api.Fail("Обращение не найдено", 404);
            if (!IsStaff(user) && Convert.ToInt64(row["user_id"]) != user.RealId)
                return Api.Fail("Нет доступа к этому файлу", 403);

            var file = (string?)row["screenshot_file"];
            if (string.IsNullOrWhiteSpace(file)) return Api.Fail("Скриншот не прикреплён", 404);
            var dir = Path.Combine(Path.GetDirectoryName(db.FilePath) ?? ".", "feedback");
            var path = Path.Combine(dir, Path.GetFileName(file));
            if (!File.Exists(path)) return Api.Fail("Файл не найден", 404);
            var name = (string?)row["screenshot_name"];
            var type = (string?)row["screenshot_type"];
            return Results.File(path, string.IsNullOrWhiteSpace(type) ? "application/octet-stream" : type,
                string.IsNullOrWhiteSpace(name) ? "screenshot" : name);
        });
    }

    /// <summary>
    /// Хранение скриншотов ограничено: старые файлы удаляются, текст обращения
    /// и ответ остаются. Возвращает число очищенных файлов.
    /// </summary>
    public static int CleanupScreenshots(Db db, int days)
    {
        if (days <= 0) return 0;
        var cutoff = DateTime.Now.AddDays(-days).ToString("yyyy-MM-dd HH:mm:ss");
        using var c = db.Open();
        var rows = c.Rows("""
            SELECT id, screenshot_file FROM bug_reports
            WHERE screenshot_file<>'' AND created_at < @cut
            LIMIT 500
            """, ("@cut", cutoff));
        var removed = 0;
        foreach (var row in rows)
        {
            DeleteScreenshot(db, (string?)row["screenshot_file"]);
            c.Exec("""
                UPDATE bug_reports
                SET screenshot_file='', screenshot_name='', screenshot_type=''
                WHERE id=@id
                """, ("@id", row["id"]));
            removed++;
        }
        return removed;
    }

    private static void DeleteScreenshot(Db db, string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return;
        try
        {
            var dir = Path.Combine(Path.GetDirectoryName(db.FilePath) ?? ".", "feedback");
            var path = Path.Combine(dir, Path.GetFileName(file));
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* файл мог быть уже удалён — запись важнее */ }
    }

    private static bool IsStaff(CurrentUser user) => user.IsDeveloper || user.IsOwner;

    private static string AppVersion()
    {
        try
        {
            var manifest = Path.Combine(AppContext.BaseDirectory, "build.json");
            if (!File.Exists(manifest)) return "";
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
            return doc.RootElement.TryGetProperty("version", out var value)
                ? AuthService.Cut(value.GetString() ?? "", 40)
                : "";
        }
        catch { return ""; }
    }

    private static bool LooksLikeImage(byte[] head, int read, string ext)
    {
        if (read < 4) return false;
        return ext switch
        {
            ".png" => read >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47,
            ".jpg" or ".jpeg" => head[0] == 0xFF && head[1] == 0xD8,
            ".webp" => read >= 12 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
                       && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P',
            _ => false
        };
    }
}
