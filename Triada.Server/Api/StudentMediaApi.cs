using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Triada.Auth;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Фото и видео ученика для карточки: файлы лежат в папке media рядом с базой
/// и отдаются только после проверки прав. Сотрудник видит только тех учеников,
/// к которым у него есть доступ: владелец — всех, администратор — по площадкам,
/// преподаватель — своих учеников.
/// </summary>
public static class StudentMediaApi
{
    private const long MaxPhotoBytes = 15 * 1024 * 1024;
    private const long MaxVideoBytes = 60 * 1024 * 1024;
    private const int DefaultMaxFiles = 50;
    private const int DefaultMaxMb = 500;

    /// <summary>Лимит числа файлов ученика из настроек школы; 0 — без ограничения.</summary>
    public static int MaxFiles(SqliteConnection c) => SettingInt(c, "media_max_files", DefaultMaxFiles);

    /// <summary>Лимит общего объёма фото и видео ученика из настроек школы; 0 — без ограничения.</summary>
    public static long MaxBytes(SqliteConnection c)
        => SettingInt(c, "media_max_mb", DefaultMaxMb) * 1024L * 1024L;

    private static int SettingInt(SqliteConnection c, string key, int fallback)
    {
        var raw = Notify.Value(c, key, "");
        return int.TryParse(raw, out var n) && n >= 0 ? n : fallback;
    }

    /// <summary>Почему файл нельзя добавить ученику; пустая строка — можно.</summary>
    public static string LimitError(SqliteConnection c, long studentId, long addBytes)
    {
        var row = c.Row("""
            SELECT COUNT(*) AS n, COALESCE(SUM(size),0) AS sz FROM student_media WHERE student_id=@s
            """, ("@s", studentId));
        var count = row is null ? 0 : Convert.ToInt64(row["n"]);
        var size = row is null ? 0L : Convert.ToInt64(row["sz"]);
        var maxFiles = MaxFiles(c);
        if (maxFiles > 0 && count >= maxFiles)
            return $"У ученика уже {count} файлов. Лимит: {maxFiles}.";
        var maxBytes = MaxBytes(c);
        if (maxBytes > 0 && size + addBytes > maxBytes)
            return $"Фото и видео ученика превысят лимит {maxBytes / 1024 / 1024} МБ.";
        return "";
    }

    /// <summary>Удалять файл может тот, кто его загрузил, а также владелец и администратор.</summary>
    public static bool CanDelete(CurrentUser user, object? uploadedBy)
        => user.IsOwner || user.IsAdmin || (uploadedBy is not null
            && long.TryParse(Convert.ToString(uploadedBy), out var id) && id == user.Id);

    private static readonly Dictionary<string, (string Mime, string Kind)> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = ("image/png", "photo"),
        [".jpg"] = ("image/jpeg", "photo"),
        [".jpeg"] = ("image/jpeg", "photo"),
        [".webp"] = ("image/webp", "photo"),
        [".gif"] = ("image/gif", "photo"),
        [".mp4"] = ("video/mp4", "video"),
        [".webm"] = ("video/webm", "video"),
        [".mov"] = ("video/quicktime", "video")
    };

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/students/{id:long}/media", (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin", "trainer");
            using var c = db.Open();
            if (!SearchApi.CanSeeStudent(user, c, id))
                return Api.Fail("Ученик недоступен", 403);
            var rows = c.Rows("""
                SELECT m.id, m.student_id, m.kind, m.title, m.comment, m.original_name, m.mime, m.size,
                       m.uploaded_by, m.created_at, u.full_name AS uploaded_by_name
                FROM student_media m LEFT JOIN users u ON u.id=m.uploaded_by
                WHERE m.student_id=@s ORDER BY m.id DESC
                """, ("@s", id));
            foreach (var row in rows) row["can_delete"] = CanDelete(user, row["uploaded_by"]) ? 1 : 0;
            return Api.Ok(rows);
        });

        app.MapPost("/api/students/{id:long}/media", async (HttpContext ctx, Db db, long id) =>
        {
            var user = ctx.Require("owner", "admin", "trainer");
            using var c = db.Open();
            if (!SearchApi.CanSeeStudent(user, c, id))
                return Api.Fail("Ученик недоступен", 403);
            if (!ctx.Request.HasFormContentType) throw new ApiException("Ожидается форма с файлом", 415);

            // видео может быть больше обычного предела запроса
            var sizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = MaxVideoBytes + 1024 * 1024;

            var form = await ctx.Request.ReadFormAsync();
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0) return Api.Fail("Выберите файл");
            var originalName = Path.GetFileName(file.FileName);
            var ext = Path.GetExtension(originalName).ToLowerInvariant();
            if (!Types.TryGetValue(ext, out var type))
                return Api.Fail("Можно прикрепить фото (JPG, PNG, WebP, GIF) или видео (MP4, WebM, MOV)");
            var kind = type.Kind;
            if (file.Length > (kind == "photo" ? MaxPhotoBytes : MaxVideoBytes))
                return Api.Fail(kind == "photo" ? "Фото больше 15 МБ" : "Видео больше 60 МБ");
            var limitError = LimitError(c, id, file.Length);
            if (limitError.Length > 0) return Api.Fail(limitError);

            await using (var probe = file.OpenReadStream())
            {
                var head = new byte[12];
                var read = await probe.ReadAsync(head.AsMemory(0, 12));
                if (!LooksLikeMedia(head, read, ext)) return Api.Fail("Файл не похож на фото или видео");
            }

            var dir = MediaDir(db);
            Directory.CreateDirectory(dir);
            var stored = Guid.NewGuid().ToString("N") + ext;
            await using (var target = File.Create(Path.Combine(dir, stored)))
                await file.CopyToAsync(target);

            var title = AuthService.Cut(form["title"].ToString().Trim(), 150);
            var comment = AuthService.Cut(form["comment"].ToString().Trim(), 500);
            if (title.Length == 0) title = originalName;
            long mediaId;
            try
            {
                mediaId = c.Insert("student_media", new Dictionary<string, object?>
                {
                    ["student_id"] = id,
                    ["kind"] = kind,
                    ["title"] = title,
                    ["comment"] = comment,
                    ["file_name"] = stored,
                    ["original_name"] = AuthService.Cut(originalName, 180),
                    ["mime"] = type.Mime,
                    ["size"] = file.Length,
                    ["uploaded_by"] = user.Id,
                    ["created_at"] = Db.Now()
                });
            }
            catch
            {
                DeleteFile(db, stored);
                throw;
            }
            Audit.Write(c, user.Id, "student_media_add", "student", id, $"{kind}: {title}");
            return Api.Ok(new { id = mediaId });
        });

        app.MapGet("/api/students/{id:long}/media/{mediaId:long}", (HttpContext ctx, Db db, long id, long mediaId) =>
        {
            var user = ctx.Require("owner", "admin", "trainer");
            using var c = db.Open();
            if (!SearchApi.CanSeeStudent(user, c, id))
                return Api.Fail("Ученик недоступен", 403);
            var row = c.Row("SELECT file_name, original_name, mime FROM student_media WHERE id=@m AND student_id=@s",
                ("@m", mediaId), ("@s", id));
            if (row is null) return Api.Fail("Файл не найден", 404);
            var path = MediaPath(db, (string?)row["file_name"]);
            if (!File.Exists(path)) return Api.Fail("Файл не найден", 404);
            var name = Convert.ToString(row["original_name"]);
            var mime = Convert.ToString(row["mime"]);
            return Results.File(path, string.IsNullOrWhiteSpace(mime) ? "application/octet-stream" : mime,
                string.IsNullOrWhiteSpace(name) ? Path.GetFileName(path) : name, enableRangeProcessing: true);
        });

        app.MapDelete("/api/students/{id:long}/media/{mediaId:long}", (HttpContext ctx, Db db, long id, long mediaId) =>
        {
            var user = ctx.Require("owner", "admin", "trainer");
            using var c = db.Open();
            if (!SearchApi.CanSeeStudent(user, c, id))
                return Api.Fail("Ученик недоступен", 403);
            var row = c.Row("SELECT file_name, title, uploaded_by FROM student_media WHERE id=@m AND student_id=@s",
                ("@m", mediaId), ("@s", id));
            if (row is null) return Api.Fail("Файл не найден", 404);
            if (!CanDelete(user, row["uploaded_by"]))
                return Api.Fail("Удалить файл может тот, кто его загрузил, или владелец и администратор", 403);
            c.Exec("DELETE FROM student_media WHERE id=@m", ("@m", mediaId));
            DeleteFile(db, (string?)row["file_name"]);
            Audit.Write(c, user.Id, "student_media_delete", "student", id, (string?)row["title"] ?? "");
            return Api.Ok(new { ok = true });
        });
    }

    /// <summary>Удаляет все фото и видео ученика вместе с файлами (удаление и обезличивание).</summary>
    public static void DeleteAllForStudent(SqliteConnection c, Db db, long studentId)
    {
        var files = c.Rows("SELECT file_name FROM student_media WHERE student_id=@s", ("@s", studentId))
            .Select(r => (string?)r["file_name"] ?? "").Where(f => f.Length > 0).ToList();
        c.Exec("DELETE FROM student_media WHERE student_id=@s", ("@s", studentId));
        foreach (var file in files) DeleteFile(db, file);
    }

    private static string MediaDir(Db db) => Path.Combine(Path.GetDirectoryName(db.FilePath) ?? ".", "media");

    private static string MediaPath(Db db, string? file) => Path.Combine(MediaDir(db), Path.GetFileName(file ?? ""));

    private static void DeleteFile(Db db, string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return;
        try
        {
            var path = MediaPath(db, file);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* файл мог быть уже удалён — запись важнее */ }
    }

    private static bool LooksLikeMedia(byte[] head, int read, string ext)
    {
        if (read < 4) return false;
        return ext switch
        {
            ".png" => read >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47,
            ".jpg" or ".jpeg" => head[0] == 0xFF && head[1] == 0xD8,
            ".webp" => read >= 12 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
                       && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P',
            ".gif" => head[0] == 'G' && head[1] == 'I' && head[2] == 'F',
            ".mp4" or ".mov" => read >= 12 && head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p',
            ".webm" => head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3,
            _ => false
        };
    }
}
