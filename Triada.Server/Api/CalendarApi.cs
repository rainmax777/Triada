using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Подписка на расписание в календаре телефона: файл iCal по постоянной ссылке.
/// Ссылка содержит секретный токен пользователя, поэтому календарь может
/// забирать её без входа в кабинет. Токен можно перевыпустить.
/// </summary>
public static class CalendarApi
{
    public const string PathPrefix = "/calendar/";

    private static readonly string[] AllowedRoles = { "student", "parent", "trainer", "owner", "admin" };

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/me/calendar", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require(AllowedRoles);
            using var c = db.Open();
            var token = EnsureToken(c, user.Id);
            return Api.Ok(new { token, path = PathPrefix + token + ".ics" });
        });

        app.MapPost("/api/me/calendar/reset", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require(AllowedRoles);
            using var c = db.Open();
            c.Exec("DELETE FROM calendar_tokens WHERE user_id=@u", ("@u", user.Id));
            var token = EnsureToken(c, user.Id);
            Audit.Write(c, user.Id, "calendar_reset", "user", user.Id, "ссылка на календарь обновлена");
            return Api.Ok(new { token, path = PathPrefix + token + ".ics" });
        });

        app.MapGet(PathPrefix + "{token}.ics", (HttpContext ctx, Db db, string token) =>
        {
            if (token.Length is < 16 or > 128) return Results.NotFound();
            using var c = db.Open();
            var row = c.Row("""
                SELECT u.id, u.role FROM calendar_tokens ct
                JOIN users u ON u.id=ct.user_id
                WHERE ct.token=@t AND u.active=1
                """, ("@t", token));
            if (row is null) return Results.NotFound();
            var role = (string)row["role"]!;
            if (!AllowedRoles.Contains(role)) return Results.NotFound();

            var ics = BuildIcs(c, Convert.ToInt64(row["id"]), role);
            ctx.Response.Headers.CacheControl = "no-cache, max-age=0";
            ctx.Response.Headers.ContentDisposition = "inline; filename=\"triada.ics\"";
            return Results.Content(ics, "text/calendar; charset=utf-8", Encoding.UTF8);
        });
    }

    /// <summary>Токен подписки пользователя; при первом обращении создаётся.</summary>
    public static string EnsureToken(SqliteConnection c, long userId)
    {
        var existing = c.Scalar("SELECT token FROM calendar_tokens WHERE user_id=@u", ("@u", userId)) as string;
        if (!string.IsNullOrEmpty(existing)) return existing;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        c.Exec("INSERT OR REPLACE INTO calendar_tokens(token,user_id,created_at) VALUES(@t,@u,@at)",
            ("@t", token), ("@u", userId), ("@at", Db.Now()));
        return token;
    }

    /// <summary>Расписание пользователя в формате iCal: окно от 60 дней назад до года вперёд.</summary>
    public static string BuildIcs(SqliteConnection c, long userId, string role)
    {
        var from = DateTime.Today.AddDays(-60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = DateTime.Today.AddDays(365).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var where = role switch
        {
            "student" => "l.group_id IN (SELECT group_id FROM enrollments WHERE student_id=@u AND active=1)",
            "parent" => """
                l.group_id IN (SELECT e.group_id FROM enrollments e
                    JOIN parent_links pl ON pl.student_id=e.student_id
                    WHERE pl.parent_id=@u AND e.active=1)
                """,
            "trainer" => "(l.trainer_id=@u OR instr(',' || l.trainer_ids || ',', ',' || @u || ',') > 0)",
            _ => "1=1"
        };
        var args = role is "student" or "parent" or "trainer"
            ? new[] { ("@u", (object?)userId), ("@f", (object?)from), ("@t", (object?)to) }
            : new[] { ("@f", (object?)from), ("@t", (object?)to) };
        var rows = c.Rows($"""
            SELECT l.id, l.starts_at, l.duration_min, l.topic, l.status, l.notice, l.updated_at,
                   g.name AS group_name, d.name AS direction_name,
                   COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                       FROM users tu WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0), ''),
                       (SELECT full_name FROM users WHERE id=l.trainer_id)) AS trainer_names,
                   loc.name AS location_name, loc.address AS location_address
            FROM lessons l
            LEFT JOIN groups g ON g.id=l.group_id
            LEFT JOIN directions d ON d.id=g.direction_id
            LEFT JOIN locations loc ON loc.id=l.location_id
            WHERE substr(l.starts_at,1,10) >= @f AND substr(l.starts_at,1,10) <= @t AND {where}
            ORDER BY l.starts_at
            """, args);

        var sb = new StringBuilder();
        void Line(string value)
        {
            foreach (var part in Fold(value)) sb.Append(part).Append("\r\n");
        }

        Line("BEGIN:VCALENDAR");
        Line("VERSION:2.0");
        Line("PRODID:-//Triada//School Schedule//RU");
        Line("CALSCALE:GREGORIAN");
        Line("METHOD:PUBLISH");
        Line("X-WR-CALNAME:" + Esc("Триада — расписание"));
        Line("X-WR-CALDESC:" + Esc("Занятия школы «Триада»"));
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        foreach (var r in rows)
        {
            var startsAt = Convert.ToString(r["starts_at"]) ?? "";
            if (!DateTime.TryParse(startsAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) continue;
            var minutes = Convert.ToInt32(r["duration_min"] ?? 60);
            if (minutes <= 0) minutes = 60;
            var end = start.AddMinutes(minutes);
            var cancelled = Convert.ToString(r["status"]) == "cancelled";
            var group = Convert.ToString(r["group_name"]) ?? "";
            var direction = Convert.ToString(r["direction_name"]) ?? "";
            var trainers = Convert.ToString(r["trainer_names"]) ?? "";
            var topic = Convert.ToString(r["topic"]) ?? "";
            var notice = Convert.ToString(r["notice"]) ?? "";
            var place = string.Join(", ", new[] { Convert.ToString(r["location_name"]) ?? "",
                Convert.ToString(r["location_address"]) ?? "" }.Where(p => p.Length > 0));

            var description = new List<string>();
            if (direction.Length > 0) description.Add(direction);
            if (trainers.Length > 0) description.Add("Преподаватели: " + trainers);
            if (topic.Length > 0) description.Add("Тема: " + topic);
            if (cancelled) description.Add("Занятие отменено");
            if (notice.Length > 0) description.Add(notice);

            Line("BEGIN:VEVENT");
            Line("UID:lesson-" + Convert.ToInt64(r["id"]) + "@triada-school");
            Line("DTSTAMP:" + stamp);
            Line("DTSTART:" + start.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            Line("DTEND:" + end.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            Line("SUMMARY:" + Esc(group.Length > 0 ? group : "Занятие"));
            if (place.Length > 0) Line("LOCATION:" + Esc(place));
            if (description.Count > 0) Line("DESCRIPTION:" + Esc(string.Join("\n", description)));
            Line("STATUS:" + (cancelled ? "CANCELLED" : "CONFIRMED"));
            Line("SEQUENCE:1");
            if (DateTime.TryParse(Convert.ToString(r["updated_at"]), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var updated))
                Line("LAST-MODIFIED:" + updated.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
            Line("END:VEVENT");
        }

        Line("END:VCALENDAR");
        return sb.ToString();
    }

    private static string Esc(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Replace("\r\n", "\n").Replace('\r', '\n')
            .Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\n", "\\n");
    }

    /// <summary>Строки iCal режутся по 75 байт без разрыва символов UTF-8.</summary>
    private static IEnumerable<string> Fold(string line)
    {
        var sb = new StringBuilder();
        var bytes = 0;
        var first = true;
        foreach (var rune in line.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            var limit = first ? 75 : 74;
            if (bytes + size > limit)
            {
                yield return sb.ToString();
                sb.Clear();
                sb.Append(' ');
                bytes = 1;
                first = false;
            }
            sb.Append(rune.ToString());
            bytes += size;
        }
        yield return sb.ToString();
    }
}
