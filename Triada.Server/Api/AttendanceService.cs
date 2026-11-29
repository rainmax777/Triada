using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Отметка посещения со списанием занятия с абонемента.
/// Списание идёт за «был» и «опоздал»; «уважительная» не списывает,
/// «прогул» списывает только если в настройках включено absent_deducts_lesson.
/// </summary>
public static class AttendanceService
{
    private static readonly string[] Allowed = { "present", "late", "absent", "excused" };

    public static Dictionary<string, object?> Mark(SqliteConnection c, long lessonId, long studentId, string status, long markedBy, long? subOverride = null)
    {
        status = Allowed.Contains(status) ? status : "present";
        var lesson = c.Row("SELECT id, starts_at, group_id FROM lessons WHERE id=@id", ("@id", lessonId))
                      ?? throw new ApiException("Занятие не найдено", 404);

        var absentDeducts = c.Scalar("SELECT value FROM settings WHERE key='absent_deducts_lesson'")?.ToString() == "1";
        var date = ((string)lesson["starts_at"]!)[..10];

        var existing = c.Row("SELECT status, subscription_id FROM attendance WHERE lesson_id=@l AND student_id=@s",
            ("@l", lessonId), ("@s", studentId));

        var oldStatus = existing?["status"] as string;
        var oldSubId = existing?["subscription_id"] is null ? (long?)null : Convert.ToInt64(existing["subscription_id"]);

        bool Consumes(string? st) => st is "present" or "late" || (st == "absent" && absentDeducts);

        var oldConsumed = Consumes(oldStatus) && oldSubId is not null;
        var newConsumes = Consumes(status);

        long? effectiveSub = oldConsumed ? oldSubId : null;

        // возврат занятия, если отметку сняли
        if (oldConsumed && !newConsumes && oldSubId is not null)
        {
            var sub = c.Row("SELECT lessons_total, lessons_left FROM subscriptions WHERE id=@id", ("@id", oldSubId));
            if (sub is not null && Convert.ToInt64(sub["lessons_total"]) > 0)
                c.Exec("UPDATE subscriptions SET lessons_left = MIN(lessons_total, lessons_left + 1) WHERE id=@id",
                    ("@id", oldSubId));
            effectiveSub = null;
        }

        // списание занятия
        if (newConsumes && !oldConsumed)
        {
            var sub = subOverride is not null
                ? c.Row("SELECT * FROM subscriptions WHERE id=@id AND student_id=@s", ("@id", subOverride), ("@s", studentId))
                : c.Row("""
                    SELECT * FROM subscriptions
                    WHERE student_id=@s AND status='active' AND starts_on<=@d AND ends_on>=@d
                      AND (lessons_total=0 OR lessons_left>0)
                    ORDER BY ends_on LIMIT 1
                    """, ("@s", studentId), ("@d", date));

            if (sub is not null)
            {
                var total = Convert.ToInt64(sub["lessons_total"]);
                var left = Convert.ToInt64(sub["lessons_left"]);
                var subId = Convert.ToInt64(sub["id"]);
                if (total > 0 && left > 0)
                {
                    c.Exec("UPDATE subscriptions SET lessons_left = lessons_left - 1 WHERE id=@id", ("@id", subId));
                    if (left - 1 == 0)
                        c.Exec("UPDATE subscriptions SET status='finished' WHERE id=@id", ("@id", subId));
                }
                effectiveSub = subId;
            }
        }

        // без абонемента посещение не списывается с занятий, а становится разовым к оплате
        var unpaidAmount = newConsumes && effectiveSub is null
            ? Math.Round(c.Num($"SELECT {Pricing.SinglePriceSql} FROM lessons l WHERE l.id=@id", ("@id", lessonId)), 2)
            : 0;

        // разовое посещение — это счёт: его можно оплатить и он закроется сам
        SyncVisitInvoice(c, lessonId, studentId, unpaidAmount, date, markedBy);

        if (existing is null)
            c.Insert("attendance", new Dictionary<string, object?>
            {
                ["lesson_id"] = lessonId, ["student_id"] = studentId, ["status"] = status,
                ["subscription_id"] = effectiveSub, ["marked_by"] = markedBy, ["marked_at"] = Db.Now()
            });
        else
            c.Exec("UPDATE attendance SET status=@st, subscription_id=@sub, marked_by=@m, marked_at=@at WHERE lesson_id=@l AND student_id=@s",
                ("@st", status), ("@sub", effectiveSub), ("@m", markedBy), ("@at", Db.Now()),
                ("@l", lessonId), ("@s", studentId));

        return new Dictionary<string, object?>
        {
            ["student_id"] = studentId,
            ["status"] = status,
            ["subscription_id"] = effectiveSub,
            ["charged"] = newConsumes && effectiveSub is not null ? 1 : 0,
            ["unpaid_warning"] = newConsumes && effectiveSub is null ? 1 : 0,
            ["unpaid_amount"] = unpaidAmount
        };
    }

    /// <summary>
    /// Держит счёт за разовое посещение в соответствии с отметкой: создаёт/обновляет открытый
    /// счёт, а при снятии отметки отменяет ещё не оплаченный.
    /// </summary>
    private static void SyncVisitInvoice(SqliteConnection c, long lessonId, long studentId, double amount,
        string date, long markedBy)
    {
        var existing = c.Row("SELECT id, status FROM invoices WHERE lesson_id=@l AND student_id=@s ORDER BY id DESC LIMIT 1",
            ("@l", lessonId), ("@s", studentId));

        if (amount <= 0.01)
        {
            if (existing is null || (string?)existing["status"] != "open") return;
            var paid = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE invoice_id=@id", ("@id", existing["id"]));
            if (paid <= 0.01)
                c.Exec("UPDATE invoices SET status='cancelled' WHERE id=@id", ("@id", existing["id"]));
            return;
        }

        var startsAt = Convert.ToString(c.Scalar("SELECT starts_at FROM lessons WHERE id=@id", ("@id", lessonId))) ?? date;
        var groupName = Convert.ToString(c.Scalar("""
            SELECT g.name FROM lessons l LEFT JOIN groups g ON g.id=l.group_id WHERE l.id=@id
            """, ("@id", lessonId))) ?? "";
        var title = "Разовое занятие · " + groupName + " · " + startsAt.Replace('T', ' ');

        if (existing is null)
            c.Insert("invoices", new Dictionary<string, object?>
            {
                ["student_id"] = studentId, ["lesson_id"] = lessonId, ["title"] = title,
                ["amount"] = Math.Round(amount, 2), ["due_on"] = date, ["status"] = "open",
                ["created_by"] = markedBy, ["created_at"] = Db.Now()
            });
        else if ((string?)existing["status"] == "open")
            c.Exec("UPDATE invoices SET title=@t, amount=@a, due_on=@d WHERE id=@id",
                ("@t", title), ("@a", Math.Round(amount, 2)), ("@d", date), ("@id", existing["id"]));
    }

    public static void EnsureLessonOwned(SqliteConnection c, long lessonId, long trainerId, bool isOwner, bool allowPast = true)
    {
        var lesson = c.Row("SELECT id, trainer_id, trainer_ids, status FROM lessons WHERE id=@id", ("@id", lessonId))
                     ?? throw new ApiException("Занятие не найдено", 404);
        if (isOwner) return;
        var primary = lesson["trainer_id"] is null ? (long?)null : Convert.ToInt64(lesson["trainer_id"]);
        if (primary != trainerId && !TrainerLinks.Contains((string?)lesson["trainer_ids"], trainerId))
            throw new ApiException("Это не ваше занятие", 403);
    }
}
