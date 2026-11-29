using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>Расчёт зарплаты преподавателей и администраторов за месяц (формат month = "yyyy-MM").</summary>
public static class Salary
{
    public static Dictionary<string, object?> ForTrainer(SqliteConnection c, long trainerId, string month)
    {
        var t = c.Row("SELECT t.*, u.full_name FROM trainers t JOIN users u ON u.id=t.user_id WHERE t.user_id=@id", ("@id", trainerId));
        if (t is null) return new();
        var like = month + "%";

        var lessons = c.Long(@"SELECT COUNT(*) FROM lessons WHERE trainer_id=@t AND status='done' AND starts_at LIKE @m",
            ("@t", trainerId), ("@m", like));
        var baseSum = c.Num(@"SELECT COALESCE(SUM(p.amount),0) FROM payments p
            WHERE p.paid_on LIKE @m AND p.student_id IN (
                SELECT DISTINCT e.student_id FROM enrollments e JOIN groups g ON g.id=e.group_id WHERE g.trainer_id=@t)",
            ("@t", trainerId), ("@m", like));
        var paid = c.Num(@"SELECT COALESCE(SUM(amount),0) FROM expenses
            WHERE category='salary' AND trainer_id=@t AND spent_on LIKE @m",
            ("@t", trainerId), ("@m", like));

        var payType = (string)t["pay_type"]!;
        var value = Convert.ToDouble(t["pay_value"]);
        var accrued = payType switch
        {
            "percent" => Math.Round(baseSum * value / 100, 2),
            "per_lesson" => Math.Round(lessons * value, 2),
            _ => Math.Round(value, 2)
        };

        return new Dictionary<string, object?>
        {
            ["trainer_id"] = trainerId,
            ["trainer_name"] = t["full_name"],
            ["kind"] = "trainer",
            ["month"] = month,
            ["pay_type"] = payType,
            ["pay_value"] = value,
            ["lessons_done"] = lessons,
            ["payments_base"] = Math.Round(baseSum, 2),
            ["accrued"] = accrued,
            ["paid"] = Math.Round(paid, 2),
            ["balance"] = Math.Round(accrued - paid, 2)
        };
    }

    public static Dictionary<string, object?> ForAdmin(SqliteConnection c, long adminId, string month)
    {
        var a = c.Row("""
            SELECT u.id, u.full_name, COALESCE(a.salary,0) AS salary, COALESCE(a.hired_on,'') AS hired_on
            FROM users u LEFT JOIN admins a ON a.user_id=u.id
            WHERE u.id=@id AND u.role='admin' AND u.active=1
            """, ("@id", adminId));
        if (a is null) return new();
        var like = month + "%";
        var paid = c.Num("""
            SELECT COALESCE(SUM(amount),0) FROM expenses
            WHERE category='salary' AND trainer_id=@t AND spent_on LIKE @m
            """, ("@t", adminId), ("@m", like));
        var salary = Math.Round(Convert.ToDouble(a["salary"]), 2);

        return new Dictionary<string, object?>
        {
            ["trainer_id"] = adminId,
            ["trainer_name"] = a["full_name"],
            ["kind"] = "admin",
            ["month"] = month,
            ["pay_type"] = "fixed",
            ["pay_value"] = salary,
            ["lessons_done"] = 0,
            ["payments_base"] = 0.0,
            ["accrued"] = salary,
            ["paid"] = Math.Round(paid, 2),
            ["balance"] = Math.Round(salary - paid, 2),
            ["hired_on"] = a["hired_on"]
        };
    }

    public static List<Dictionary<string, object?>> ForMonth(SqliteConnection c, string month)
    {
        var rows = c.Rows("SELECT user_id FROM trainers ORDER BY user_id")
            .Select(r => ForTrainer(c, Convert.ToInt64(r["user_id"]), month))
            .Where(x => x.Count > 0)
            .ToList();
        rows.AddRange(c.Rows("SELECT id FROM users WHERE role='admin' AND active=1 ORDER BY full_name COLLATE ru")
            .Select(r => ForAdmin(c, Convert.ToInt64(r["id"]), month))
            .Where(x => x.Count > 0));
        return rows.OrderBy(r => Convert.ToString(r["trainer_name"]), Db.NameComparer).ToList();
    }
}
