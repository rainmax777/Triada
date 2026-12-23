using System.Globalization;
using Microsoft.Data.Sqlite;
using Triada.Api;

namespace Triada.Data;

/// <summary>
/// Заморозка абонемента: пауза в занятиях. Остаток занятий не меняется, а дата окончания
/// сдвигается на фактическое число дней паузы при возобновлении. Каждая пауза пишется
/// в subscription_freezes — это история для админки и личного кабинета.
/// </summary>
public static class Freezes
{
    /// <summary>Предохранитель от опечаток в сроке заморозки.</summary>
    public const int MaxDays = 365;

    public static DateTime ParseDate(string? value, DateTime? fallback = null)
        => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.Date
            : (fallback ?? DateTime.Today).Date;

    private static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Сколько дней заморозки разрешает тариф абонемента (0 — заморозка не предусмотрена).</summary>
    public static int TariffLimit(SqliteConnection c, long subscriptionId)
    {
        var value = c.Scalar("""
            SELECT COALESCE(t.freeze_days, 0) FROM subscriptions s
            LEFT JOIN tariffs t ON t.id = s.tariff_id WHERE s.id = @id
            """, ("@id", subscriptionId));
        return value is null ? 0 : Math.Max(0, Convert.ToInt32(value));
    }

    /// <summary>Дни паузы: не больше запланированного срока и не меньше нуля.</summary>
    private static int ElapsedDays(DateTime start, DateTime resume, int planned)
    {
        var days = Math.Max(0, (resume.Date - start.Date).Days);
        return planned > 0 ? Math.Min(days, planned) : days;
    }

    private static Dictionary<string, object?>? ActiveFreeze(SqliteConnection c, long subscriptionId)
        => c.Row("""
            SELECT * FROM subscription_freezes
            WHERE subscription_id=@id AND ends_on='' ORDER BY id DESC LIMIT 1
            """, ("@id", subscriptionId));

    /// <summary>Израсходованные дни заморозки: завершённые паузы плюс текущая.</summary>
    public static int UsedDays(SqliteConnection c, long subscriptionId, DateTime? today = null)
    {
        var used = (int)c.Long("""
            SELECT COALESCE(SUM(days),0) FROM subscription_freezes
            WHERE subscription_id=@id AND ends_on <> ''
            """, ("@id", subscriptionId));
        var active = ActiveFreeze(c, subscriptionId);
        if (active is not null)
            used += ElapsedDays(ParseDate((string?)active["starts_on"]), today ?? DateTime.Today,
                Convert.ToInt32(active["planned_days"]));
        return used;
    }

    /// <summary>Проверка, что абонемент можно заморозить на этот срок. Базу не меняет:
    /// её вызывают и заморозка, и заявка из кабинета до подтверждения администратором.</summary>
    public static void Check(SqliteConnection c, long subscriptionId, int days, DateTime? startOn = null)
    {
        var sub = c.Row("SELECT * FROM subscriptions WHERE id=@id", ("@id", subscriptionId))
                  ?? throw new ApiException("Абонемент не найден", 404);
        var status = (string?)sub["status"] ?? "";
        if (status == "frozen") throw new ApiException("Абонемент уже заморожен");
        if (status != "active") throw new ApiException("Заморозить можно только действующий абонемент");

        var start = (startOn ?? DateTime.Today).Date;
        if (ParseDate((string?)sub["ends_on"]) < start)
            throw new ApiException("Срок абонемента истёк");
        var total = Convert.ToInt32(sub["lessons_total"]);
        if (total > 0 && Convert.ToInt32(sub["lessons_left"]) <= 0)
            throw new ApiException("В абонементе не осталось занятий");

        var limit = TariffLimit(c, subscriptionId);
        if (limit <= 0) throw new ApiException("Тариф не предусматривает заморозку");
        if (days < 1) throw new ApiException("Укажите срок заморозки в днях");
        if (days > MaxDays) throw new ApiException($"Заморозка не может быть дольше {MaxDays} дней");

        var remaining = limit - UsedDays(c, subscriptionId, start);
        if (remaining <= 0) throw new ApiException("Лимит заморозки по тарифу исчерпан");
        if (days > remaining) throw new ApiException($"По тарифу доступно {remaining} дн. заморозки");
    }

    /// <summary>Ставит абонемент на паузу. Срок окончания пока не двигается: он сдвинется
    /// при возобновлении на фактические дни паузы.</summary>
    public static long Start(SqliteConnection c, long subscriptionId, int days, string reason,
        long? actorId, DateTime? startOn = null)
    {
        Check(c, subscriptionId, days, startOn);
        var start = (startOn ?? DateTime.Today).Date;

        c.Exec("""
            UPDATE subscriptions SET status='frozen', frozen_from=@f, frozen_until=@u
            WHERE id=@id
            """, ("@f", Iso(start)), ("@u", Iso(start.AddDays(days))), ("@id", subscriptionId));

        var id = c.Insert("subscription_freezes", new Dictionary<string, object?>
        {
            ["subscription_id"] = subscriptionId,
            ["starts_on"] = Iso(start),
            ["ends_on"] = "",
            ["days"] = 0,
            ["planned_days"] = days,
            ["reason"] = reason,
            ["created_by"] = actorId,
            ["created_at"] = Db.Now(),
            ["resumed_by"] = null,
            ["resumed_at"] = ""
        });

        Audit.Write(c, actorId ?? 0, "subscription_freeze", "subscription", subscriptionId,
            $"{Iso(start)}: план {days} дн." + (reason.Length > 0 ? $" · {reason}" : ""));
        return id;
    }

    /// <summary>Возобновляет занятия: переносит дату окончания на зачтённые дни паузы.
    /// Остаток занятий не меняется.</summary>
    public static (int days, string endsOn) Resume(SqliteConnection c, long subscriptionId,
        long? actorId, DateTime? resumeOn = null)
    {
        var sub = c.Row("SELECT * FROM subscriptions WHERE id=@id", ("@id", subscriptionId))
                  ?? throw new ApiException("Абонемент не найден", 404);
        if ((string?)sub["status"] != "frozen") throw new ApiException("Абонемент не заморожен");

        var today = (resumeOn ?? DateTime.Today).Date;
        var freeze = ActiveFreeze(c, subscriptionId);
        var planned = freeze is null ? 0 : Convert.ToInt32(freeze["planned_days"]);
        var start = freeze is not null
            ? ParseDate((string?)freeze["starts_on"], today)
            : ParseDate((string?)sub["frozen_from"], today);
        var days = ElapsedDays(start, today, planned);

        // Лимит тарифа — жёсткий: пауза дольше плана засчитывается только в пределах остатка.
        var limit = TariffLimit(c, subscriptionId);
        if (limit > 0)
        {
            var usedBefore = (int)c.Long("""
                SELECT COALESCE(SUM(days),0) FROM subscription_freezes
                WHERE subscription_id=@id AND ends_on<>'' AND id<>@fid
                """, ("@id", subscriptionId), ("@fid", freeze is null ? -1 : Convert.ToInt64(freeze["id"])));
            days = Math.Min(days, Math.Max(0, limit - usedBefore));
        }

        var endsOn = ParseDate((string?)sub["ends_on"]).AddDays(days);
        var startsOn = ParseDate((string?)sub["starts_on"]);
        if (startsOn > start) startsOn = startsOn.AddDays(days);

        c.Exec("""
            UPDATE subscriptions
            SET status='active', starts_on=@s, ends_on=@e, frozen_from='', frozen_until=@f
            WHERE id=@id
            """, ("@s", Iso(startsOn)), ("@e", Iso(endsOn)), ("@f", Iso(today)), ("@id", subscriptionId));

        if (freeze is not null)
            c.Exec("""
                UPDATE subscription_freezes
                SET ends_on=@e, days=@d, resumed_by=@u, resumed_at=@at
                WHERE id=@id
                """, ("@e", Iso(today)), ("@d", days), ("@u", actorId),
                ("@at", Db.Now()), ("@id", freeze["id"]));

        Audit.Write(c, actorId ?? 0, "subscription_resume", "subscription", subscriptionId,
            $"{Iso(today)}: +{days} дн. к сроку, до {Iso(endsOn)}");
        return (days, Iso(endsOn));
    }

    /// <summary>Создаёт заявку на заморозку из кабинета. Вторую заявку по абонементу не принимает.</summary>
    public static long CreateRequest(SqliteConnection c, long subscriptionId, long studentId, long actorId,
        int days, string reason)
    {
        Check(c, subscriptionId, days);
        if (c.Long("SELECT COUNT(*) FROM freeze_requests WHERE subscription_id=@id AND status='new'",
                ("@id", subscriptionId)) > 0)
            throw new ApiException("Заявка на заморозку уже отправлена и ждёт подтверждения администратора");
        return c.Insert("freeze_requests", new Dictionary<string, object?>
        {
            ["subscription_id"] = subscriptionId,
            ["student_id"] = studentId,
            ["created_by"] = actorId,
            ["days"] = days,
            ["reason"] = reason,
            ["status"] = "new",
            ["created_at"] = Db.Now()
        });
    }

    /// <summary>Ученик или родитель отменяет свою заявку, пока она ждёт решения.</summary>
    public static long CancelRequest(SqliteConnection c, long requestId, long studentId, long actorId)
    {
        var req = c.Row("SELECT * FROM freeze_requests WHERE id=@id", ("@id", requestId))
                  ?? throw new ApiException("Заявка не найдена", 404);
        if (Convert.ToInt64(req["student_id"]) != studentId)
            throw new ApiException("Нет доступа к этой заявке", 403);
        if ((string?)req["status"] != "new")
            throw new ApiException("Заявка уже обработана");
        c.Exec("""
            UPDATE freeze_requests
            SET status='cancelled', processed_by=@u, processed_at=@at, comment=@c
            WHERE id=@id
            """, ("@u", actorId), ("@at", Db.Now()), ("@c", "Отменена учеником"), ("@id", requestId));
        var subscriptionId = Convert.ToInt64(req["subscription_id"]);
        Audit.Write(c, actorId, "subscription_freeze_cancel", "subscription", subscriptionId,
            $"заявка #{requestId} отменена");
        return subscriptionId;
    }

    /// <summary>Администратор подтверждает заявку: пауза начинается в той же транзакции.</summary>
    public static long ApproveRequest(SqliteConnection c, Dictionary<string, object?> req, long actorId)
    {
        var id = Convert.ToInt64(req["id"]);
        if ((string?)req["status"] != "new") throw new ApiException("Заявка уже обработана");
        long freezeId;
        using (var tx = c.BeginTransaction())
        {
            freezeId = Start(c, Convert.ToInt64(req["subscription_id"]), Convert.ToInt32(req["days"]),
                (string?)req["reason"] ?? "", actorId);
            c.Exec("""
                UPDATE freeze_requests
                SET status='confirmed', processed_by=@u, processed_at=@at
                WHERE id=@id
                """, ("@u", actorId), ("@at", Db.Now()), ("@id", id));
            tx.Commit();
        }
        return freezeId;
    }

    /// <summary>Администратор отклоняет заявку; причина отказа сохраняется для ученика и истории.</summary>
    public static long RejectRequest(SqliteConnection c, Dictionary<string, object?> req, long actorId, string comment)
    {
        var id = Convert.ToInt64(req["id"]);
        if ((string?)req["status"] != "new") throw new ApiException("Заявка уже обработана");
        c.Exec("""
            UPDATE freeze_requests
            SET status='rejected', comment=@c, processed_by=@u, processed_at=@at
            WHERE id=@id
            """, ("@c", comment), ("@u", actorId), ("@at", Db.Now()), ("@id", id));
        return Convert.ToInt64(req["student_id"]);
    }

    /// <summary>История заморозок абонемента: новые сверху.</summary>
    public static List<Dictionary<string, object?>> History(SqliteConnection c, long subscriptionId)
        => c.Rows("""
            SELECT f.*, u.full_name AS created_by_name, ru.full_name AS resumed_by_name
            FROM subscription_freezes f
            LEFT JOIN users u ON u.id=f.created_by
            LEFT JOIN users ru ON ru.id=f.resumed_by
            WHERE f.subscription_id=@id ORDER BY f.id DESC
            """, ("@id", subscriptionId));
}
