using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Excel-выгрузки для владельца: финансовый отчёт и сводный отчёт по школе.
/// Книга собирается без внешних пакетов: XLSX — это ZIP с XML-частями.
/// </summary>
public static class ExcelExport
{
    private const int MaxExcelDataRows = 1_048_575;

    private static readonly Dictionary<string, string> MethodLabels = new()
    {
        ["cash"] = "Наличные",
        ["card"] = "Карта",
        ["transfer"] = "Перевод (СБП)",
        ["online"] = "Онлайн"
    };

    private static readonly Dictionary<string, string> ExpenseLabels = new()
    {
        ["rent"] = "Аренда",
        ["equipment"] = "Оборудование",
        ["repair"] = "Ремонт",
        ["salary"] = "Зарплата",
        ["marketing"] = "Реклама",
        ["other"] = "Прочее"
    };

    private static readonly Dictionary<string, string> PayTypeLabels = new()
    {
        ["percent"] = "Процент от платежей",
        ["per_lesson"] = "За проведённое занятие",
        ["fixed"] = "Фиксированный оклад"
    };

    private sealed record Sheet(string Name, string[] Headers, List<object?[]> Rows);

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/admin/export/finance.xlsx", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            if (!TryPeriod(ctx.Request.Query["from"].ToString(), ctx.Request.Query["to"].ToString(),
                    out var from, out var to, out var error))
                return Api.Fail(error!, 400);

            using var c = db.Open();
            var bytes = BuildFinance(c, from, to);
            return Results.File(bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"triada-finance-{DateTime.Now:yyyy-MM-dd}.xlsx");
        });

        app.MapGet("/api/admin/export/database.xlsx", (HttpContext ctx, Db db) =>
        {
            ctx.RequireExport("owner");
            using var c = db.Open();
            var bytes = BuildSummary(c);
            return Results.File(bytes,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"triada-school-summary-{DateTime.Now:yyyy-MM-dd}.xlsx");
        });
    }

    private static bool TryPeriod(string rawFrom, string rawTo, out string from, out string to, out string? error)
    {
        var today = DateTime.Today;
        var defaultFrom = new DateTime(today.Year, today.Month, 1);
        if (rawFrom.Length == 0) rawFrom = defaultFrom.ToString("yyyy-MM-dd");
        if (rawTo.Length == 0) rawTo = today.ToString("yyyy-MM-dd");

        if (!DateTime.TryParseExact(rawFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var fromDate) ||
            !DateTime.TryParseExact(rawTo, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var toDate))
        {
            from = to = "";
            error = "Неверная дата. Ожидается формат ГГГГ-ММ-ДД";
            return false;
        }
        if (fromDate > toDate)
        {
            from = to = "";
            error = "Дата начала позже даты окончания";
            return false;
        }

        from = fromDate.ToString("yyyy-MM-dd");
        to = toDate.ToString("yyyy-MM-dd");
        error = null;
        return true;
    }

    private static byte[] BuildFinance(SqliteConnection c, string from, string to)
    {
        var income = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE paid_on BETWEEN @f AND @t",
            ("@f", from), ("@t", to));
        var expenses = c.Num("SELECT COALESCE(SUM(amount),0) FROM expenses WHERE spent_on BETWEEN @f AND @t",
            ("@f", from), ("@t", to));
        var paymentCount = c.Long("SELECT COUNT(*) FROM payments WHERE paid_on BETWEEN @f AND @t",
            ("@f", from), ("@t", to));
        var avgPayment = c.Num("SELECT COALESCE(AVG(amount),0) FROM payments WHERE paid_on BETWEEN @f AND @t",
            ("@f", from), ("@t", to));
        var debtors = DashboardApi.Debtors(c);

        var sheets = new List<Sheet>
        {
            new("Сводка", new[] { "Показатель", "Значение" }, new List<object?[]>
            {
                new object?[] { "Период", $"{from} — {to}" },
                new object?[] { "Доходы, ₽", Math.Round(income, 2) },
                new object?[] { "Расходы, ₽", Math.Round(expenses, 2) },
                new object?[] { "Прибыль, ₽", Math.Round(income - expenses, 2) },
                new object?[] { "Платежей", paymentCount },
                new object?[] { "Средний платёж, ₽", Math.Round(avgPayment, 2) },
                new object?[] { "Общий долг учеников, ₽", Math.Round(debtors.Sum(d => Convert.ToDouble(d["total_debt"])), 2) },
                new object?[] { "Должников", debtors.Count },
                new object?[] { "Сформировано", DateTime.Now.ToString("yyyy-MM-dd HH:mm") }
            })
        };

        sheets.Add(new Sheet("Платежи",
            new[] { "Дата", "Ученик", "Сумма, ₽", "Способ", "Назначение", "Абонемент", "Комментарий", "Принял" },
            c.Rows("""
                SELECT p.paid_on, u.full_name, p.amount, p.method, p.purpose, t.name AS tariff_name,
                       p.comment, ru.full_name AS received_by_name
                FROM payments p JOIN users u ON u.id=p.student_id
                LEFT JOIN subscriptions s ON s.id=p.subscription_id
                LEFT JOIN tariffs t ON t.id=s.tariff_id
                LEFT JOIN users ru ON ru.id=p.received_by
                WHERE p.paid_on BETWEEN @f AND @t
                ORDER BY p.paid_on, p.id
                """, ("@f", from), ("@t", to))
                .Select(r => new object?[]
                {
                    r["paid_on"], r["full_name"], r["amount"],
                    MethodLabels.GetValueOrDefault((string?)r["method"] ?? "", (string?)r["method"] ?? ""),
                    r["purpose"], r["tariff_name"], r["comment"], r["received_by_name"]
                }).ToList()));

        sheets.Add(new Sheet("Расходы",
            new[] { "Дата", "Категория", "Название", "Сумма, ₽", "Площадка", "Преподаватель", "Комментарий" },
            c.Rows("""
                SELECT e.spent_on, e.category, e.title, e.amount, l.name AS location_name,
                       u.full_name AS trainer_name, e.comment
                FROM expenses e LEFT JOIN locations l ON l.id=e.location_id
                LEFT JOIN users u ON u.id=e.trainer_id
                WHERE e.spent_on BETWEEN @f AND @t
                ORDER BY e.spent_on, e.id
                """, ("@f", from), ("@t", to))
                .Select(r => new object?[]
                {
                    r["spent_on"],
                    ExpenseLabels.GetValueOrDefault((string?)r["category"] ?? "", (string?)r["category"] ?? ""),
                    r["title"], r["amount"], r["location_name"], r["trainer_name"], r["comment"]
                }).ToList()));

        var salaryRows = new List<object?[]>();
        var startMonth = new DateTime(DateTime.Parse(from, CultureInfo.InvariantCulture).Year,
            DateTime.Parse(from, CultureInfo.InvariantCulture).Month, 1);
        var endMonth = new DateTime(DateTime.Parse(to, CultureInfo.InvariantCulture).Year,
            DateTime.Parse(to, CultureInfo.InvariantCulture).Month, 1);
        for (var month = startMonth; month <= endMonth; month = month.AddMonths(1))
        {
            var key = month.ToString("yyyy-MM");
            foreach (var r in Salary.ForMonth(c, key))
                salaryRows.Add(new object?[]
                {
                    key, r["trainer_name"], (string?)r["kind"] == "admin" ? "Администратор" : "Преподаватель",
                    PayTypeLabels.GetValueOrDefault((string?)r["pay_type"] ?? "", (string?)r["pay_type"] ?? ""),
                    r["pay_value"], r["lessons_done"], r["payments_base"], r["accrued"], r["paid"], r["balance"]
                });
        }
        sheets.Add(new Sheet("Зарплаты",
            new[] { "Месяц", "Сотрудник", "Роль", "Тип оплаты", "Ставка", "Занятий", "База платежей, ₽", "Начислено, ₽", "Выплачено, ₽", "Остаток, ₽" },
            salaryRows));

        sheets.Add(new Sheet("Должники",
            new[] { "Ученик", "Телефон", "Долг по абонементам, ₽", "Долг по счетам, ₽", "Неоплаченных занятий", "Неоплаченные занятия, ₽", "Итого долг, ₽", "Абонемент до" },
            debtors.Select(r => new object?[]
            {
                r["full_name"], r["phone"], r["sub_debt"], r["invoice_debt"], r["unpaid_lessons"],
                r["unpaid_lessons_amount"], r["total_debt"], r["sub_ends"]
            }).ToList()));

        sheets.Add(new Sheet("Способы оплаты",
            new[] { "Способ", "Платежей", "Сумма, ₽" },
            c.Rows("""
                SELECT method, COUNT(*) AS count, COALESCE(SUM(amount),0) AS amount
                FROM payments WHERE paid_on BETWEEN @f AND @t
                GROUP BY method ORDER BY amount DESC
                """, ("@f", from), ("@t", to))
                .Select(r => new object?[]
                {
                    MethodLabels.GetValueOrDefault((string?)r["method"] ?? "", (string?)r["method"] ?? ""),
                    r["count"], r["amount"]
                }).ToList()));

        sheets.Add(new Sheet("Категории расходов",
            new[] { "Категория", "Операций", "Сумма, ₽" },
            c.Rows("""
                SELECT category, COUNT(*) AS count, COALESCE(SUM(amount),0) AS amount
                FROM expenses WHERE spent_on BETWEEN @f AND @t
                GROUP BY category ORDER BY amount DESC
                """, ("@f", from), ("@t", to))
                .Select(r => new object?[]
                {
                    ExpenseLabels.GetValueOrDefault((string?)r["category"] ?? "", (string?)r["category"] ?? ""),
                    r["count"], r["amount"]
                }).ToList()));

        sheets.Add(new Sheet("По месяцам",
            new[] { "Месяц", "Доходы, ₽", "Расходы, ₽", "Прибыль, ₽" },
            c.Rows("""
                WITH RECURSIVE m(d) AS (
                    SELECT date(@f,'start of month')
                    UNION ALL SELECT date(d,'+1 month') FROM m WHERE d < date(@t,'start of month')
                )
                SELECT strftime('%Y-%m', d) AS month,
                    (SELECT COALESCE(SUM(amount),0) FROM payments p
                       WHERE p.paid_on LIKE strftime('%Y-%m', d) || '%') AS income,
                    (SELECT COALESCE(SUM(amount),0) FROM expenses e
                       WHERE e.spent_on LIKE strftime('%Y-%m', d) || '%') AS expenses
                FROM m
                """, ("@f", from), ("@t", to))
                .Select(r => new object?[]
                {
                    r["month"], r["income"], r["expenses"],
                    Math.Round(Convert.ToDouble(r["income"]) - Convert.ToDouble(r["expenses"]), 2)
                }).ToList()));

        return BuildWorkbook(sheets);
    }

    private static byte[] BuildSummary(SqliteConnection c)
    {
        var today = DateTime.Today;
        var month = today.ToString("yyyy-MM");
        var monthStart = new DateTime(today.Year, today.Month, 1).ToString("yyyy-MM-dd");
        var monthEnd = today.ToString("yyyy-MM-dd");
        var debtors = DashboardApi.Debtors(c);

        var incomeMonth = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE paid_on BETWEEN @f AND @t",
            ("@f", monthStart), ("@t", monthEnd));
        var expensesMonth = c.Num("SELECT COALESCE(SUM(amount),0) FROM expenses WHERE spent_on BETWEEN @f AND @t",
            ("@f", monthStart), ("@t", monthEnd));
        var incomeAll = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments");
        var expensesAll = c.Num("SELECT COALESCE(SUM(amount),0) FROM expenses");
        var salaryMonth = c.Num("SELECT COALESCE(SUM(amount),0) FROM expenses WHERE category='salary' AND spent_on BETWEEN @f AND @t",
            ("@f", monthStart), ("@t", monthEnd));

        var summaryRows = new List<object?[]>
        {
            new object?[] { "Сформировано", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
            new object?[] { "Текущий месяц", month },
            new object?[] { "Доходы за месяц, ₽", Math.Round(incomeMonth, 2) },
            new object?[] { "Расходы за месяц, ₽", Math.Round(expensesMonth, 2) },
            new object?[] { "Прибыль за месяц, ₽", Math.Round(incomeMonth - expensesMonth, 2) },
            new object?[] { "Доходы всего, ₽", Math.Round(incomeAll, 2) },
            new object?[] { "Расходы всего, ₽", Math.Round(expensesAll, 2) },
            new object?[] { "Прибыль всего, ₽", Math.Round(incomeAll - expensesAll, 2) },
            new object?[] { "Выплачено зарплат за месяц, ₽", Math.Round(salaryMonth, 2) },
            new object?[] { "Долг учеников, ₽", Math.Round(debtors.Sum(d => Convert.ToDouble(d["total_debt"])), 2) },
            new object?[] { "Должников", debtors.Count },
            new object?[] { "Учеников активных", c.Long("SELECT COUNT(*) FROM users WHERE role='student' AND active=1") },
            new object?[] { "Учеников всего", c.Long("SELECT COUNT(*) FROM users WHERE role='student'") },
            new object?[] { "Преподавателей активных", c.Long("SELECT COUNT(*) FROM users WHERE role='trainer' AND active=1") },
            new object?[] { "Администраторов активных", c.Long("SELECT COUNT(*) FROM users WHERE role='admin' AND active=1") },
            new object?[] { "Групп активных", c.Long("SELECT COUNT(*) FROM groups WHERE active=1") },
            new object?[] { "Занятий проведено", c.Long("SELECT COUNT(*) FROM lessons WHERE status='done'") },
            new object?[] { "Посещений отмечено", c.Long("SELECT COUNT(*) FROM attendance WHERE status IN ('present','late')") }
        };

        var sheets = new List<Sheet>
        {
            new("Сводка", new[] { "Показатель", "Значение" }, summaryRows),
            new("Финансы по месяцам", new[] { "Месяц", "Доходы, ₽", "Расходы, ₽", "Прибыль, ₽", "Выплаты сотрудникам, ₽" },
                c.Rows("""
                    WITH months AS (
                      SELECT DISTINCT substr(paid_on,1,7) AS month FROM payments WHERE paid_on <> ''
                      UNION SELECT DISTINCT substr(spent_on,1,7) FROM expenses WHERE spent_on <> ''
                    )
                    SELECT m.month,
                      (SELECT COALESCE(SUM(amount),0) FROM payments p WHERE substr(p.paid_on,1,7)=m.month) AS income,
                      (SELECT COALESCE(SUM(amount),0) FROM expenses e WHERE substr(e.spent_on,1,7)=m.month) AS expenses,
                      (SELECT COALESCE(SUM(amount),0) FROM expenses e WHERE substr(e.spent_on,1,7)=m.month AND e.category='salary') AS salary
                    FROM months m ORDER BY m.month
                    """)
                    .Select(r => new object?[]
                    {
                        r["month"], r["income"], r["expenses"],
                        Math.Round(Convert.ToDouble(r["income"]) - Convert.ToDouble(r["expenses"]), 2), r["salary"]
                    }).ToList()),
            new("Платежи", new[] { "Дата", "Ученик", "Сумма, ₽", "Способ", "Назначение", "Абонемент", "Комментарий", "Принял" },
                c.Rows("""
                    SELECT p.paid_on, u.full_name, p.amount, p.method, p.purpose, t.name AS tariff_name,
                           p.comment, ru.full_name AS received_by_name
                    FROM payments p JOIN users u ON u.id=p.student_id
                    LEFT JOIN subscriptions s ON s.id=p.subscription_id
                    LEFT JOIN tariffs t ON t.id=s.tariff_id
                    LEFT JOIN users ru ON ru.id=p.received_by
                    ORDER BY p.paid_on, p.id
                    """)
                    .Select(r => new object?[]
                    {
                        r["paid_on"], r["full_name"], r["amount"],
                        MethodLabels.GetValueOrDefault((string?)r["method"] ?? "", (string?)r["method"] ?? ""),
                        r["purpose"], r["tariff_name"], r["comment"], r["received_by_name"]
                    }).ToList()),
            new("Расходы", new[] { "Дата", "Категория", "Название", "Сумма, ₽", "Площадка", "Сотрудник", "Комментарий" },
                c.Rows("""
                    SELECT e.spent_on, e.category, e.title, e.amount, l.name AS location_name,
                           u.full_name AS employee_name, e.comment
                    FROM expenses e LEFT JOIN locations l ON l.id=e.location_id
                    LEFT JOIN users u ON u.id=e.trainer_id
                    ORDER BY e.spent_on, e.id
                    """)
                    .Select(r => new object?[]
                    {
                        r["spent_on"],
                        ExpenseLabels.GetValueOrDefault((string?)r["category"] ?? "", (string?)r["category"] ?? ""),
                        r["title"], r["amount"], r["location_name"], r["employee_name"], r["comment"]
                    }).ToList())
        };

        var salaryRows = new List<object?[]>();
        var salaryStart = new DateTime(today.Year, today.Month, 1).AddMonths(-11);
        for (var m = salaryStart; m <= new DateTime(today.Year, today.Month, 1); m = m.AddMonths(1))
        {
            var key = m.ToString("yyyy-MM");
            foreach (var r in Salary.ForMonth(c, key))
                salaryRows.Add(new object?[]
                {
                    key, r["trainer_name"], (string?)r["kind"] == "admin" ? "Администратор" : "Преподаватель",
                    PayTypeLabels.GetValueOrDefault((string?)r["pay_type"] ?? "", (string?)r["pay_type"] ?? ""),
                    r["pay_value"], r["lessons_done"], r["payments_base"], r["accrued"], r["paid"], r["balance"]
                });
        }
        sheets.Add(new Sheet("Зарплаты", new[] { "Месяц", "Сотрудник", "Роль", "Тип оплаты", "Ставка", "Занятий", "База платежей, ₽", "Начислено, ₽", "Выплачено, ₽", "Остаток, ₽" }, salaryRows));

        sheets.Add(new Sheet("Должники", new[] { "Ученик", "Телефон", "Долг по абонементам, ₽", "Долг по счетам, ₽", "Неоплаченных занятий", "Неоплаченные занятия, ₽", "Итого долг, ₽", "Абонемент до" },
            debtors.Select(r => new object?[]
            {
                r["full_name"], r["phone"], r["sub_debt"], r["invoice_debt"], r["unpaid_lessons"],
                r["unpaid_lessons_amount"], r["total_debt"], r["sub_ends"]
            }).ToList()));

        sheets.Add(new Sheet("Ученики", new[] { "Ученик", "Телефон", "Email", "Доступ", "Статус", "Площадка", "Группы", "Родители", "Абонемент", "Действует до", "Осталось занятий", "Цена, ₽", "Оплачено, ₽", "Долг по абонементу, ₽", "Долг по счетам, ₽", "Итого долг, ₽", "Посещений", "Пропусков", "Последнее посещение", "Дата рождения", "Адрес", "Источник", "Пробное", "Примечание" },
            c.Rows("""
                SELECT u.id, u.full_name, u.phone, u.email, u.active, s.status AS student_status,
                       l.name AS location_name,
                       (SELECT GROUP_CONCAT(g.name, ', ') FROM enrollments e JOIN groups g ON g.id=e.group_id
                          WHERE e.student_id=u.id AND e.active=1) AS groups,
                       (SELECT GROUP_CONCAT(p.full_name, ', ') FROM parent_links pl JOIN users p ON p.id=pl.parent_id
                          WHERE pl.student_id=u.id) AS parents,
                       tf.name AS tariff_name, sub.starts_on, sub.ends_on, sub.lessons_total, sub.lessons_left,
                       sub.price, sub.amount_paid,
                       COALESCE((SELECT SUM(MAX(s2.price-s2.amount_paid,0)) FROM subscriptions s2
                          WHERE s2.student_id=u.id AND s2.status IN ('active','frozen','finished')),0) AS sub_debt,
                       COALESCE((SELECT SUM(i.amount) FROM invoices i WHERE i.student_id=u.id AND i.status='open' AND i.subscription_id IS NULL),0) AS invoice_debt,
                       (SELECT COUNT(*) FROM attendance a JOIN lessons l2 ON l2.id=a.lesson_id
                          WHERE a.student_id=u.id AND a.status IN ('present','late') AND l2.status='done') AS attended,
                       (SELECT COUNT(*) FROM attendance a JOIN lessons l2 ON l2.id=a.lesson_id
                          WHERE a.student_id=u.id AND a.status='absent' AND l2.status='done') AS missed,
                       (SELECT MAX(substr(l3.starts_at,1,10)) FROM attendance a3 JOIN lessons l3 ON l3.id=a3.lesson_id
                          WHERE a3.student_id=u.id AND a3.status IN ('present','late')) AS last_visit,
                       s.birth_date, s.address, s.source, s.trial_date, s.medical_note
                FROM users u JOIN students s ON s.user_id=u.id
                LEFT JOIN locations l ON l.id=s.location_id
                LEFT JOIN subscriptions sub ON sub.id=(
                    SELECT id FROM subscriptions WHERE student_id=u.id AND status IN ('active','frozen')
                    ORDER BY ends_on DESC LIMIT 1)
                LEFT JOIN tariffs tf ON tf.id=sub.tariff_id
                WHERE u.role='student'
                ORDER BY u.full_name COLLATE ru
                """)
                .Select(r => new object?[]
                {
                    r["full_name"], r["phone"], r["email"], Convert.ToInt64(r["active"]) == 1 ? "Активен" : "Отключён",
                    (string?)r["student_status"] switch { "active" => "Занимается", "paused" => "Приостановил", "left" => "Ушёл", _ => r["student_status"] },
                    r["location_name"], r["groups"], r["parents"], r["tariff_name"], r["ends_on"],
                    r["lessons_total"] is null or DBNull ? "∞" : Convert.ToInt64(r["lessons_total"]) == 0 ? "∞" : r["lessons_left"],
                    r["price"], r["amount_paid"], r["sub_debt"], r["invoice_debt"],
                    Math.Round(Convert.ToDouble(r["sub_debt"]) + Convert.ToDouble(r["invoice_debt"]), 2),
                    r["attended"], r["missed"], r["last_visit"], r["birth_date"], r["address"], r["source"], r["trial_date"], r["medical_note"]
                }).ToList()));

        sheets.Add(new Sheet("Посещаемость", new[] { "Месяц", "Ученик", "Группы", "Были", "Опоздали", "Пропустили", "Уважительная причина", "Всего отмечено", "Посещаемость, %" },
            c.Rows("""
                SELECT substr(l.starts_at,1,7) AS month, u.full_name,
                       GROUP_CONCAT(DISTINCT g.name) AS groups,
                       SUM(CASE WHEN a.status IN ('present','late') THEN 1 ELSE 0 END) AS attended,
                       SUM(CASE WHEN a.status='late' THEN 1 ELSE 0 END) AS late,
                       SUM(CASE WHEN a.status='absent' THEN 1 ELSE 0 END) AS missed,
                       SUM(CASE WHEN a.status='excused' THEN 1 ELSE 0 END) AS excused,
                       COUNT(*) AS total
                FROM attendance a
                JOIN lessons l ON l.id=a.lesson_id
                JOIN users u ON u.id=a.student_id
                LEFT JOIN groups g ON g.id=l.group_id
                WHERE l.status='done'
                GROUP BY month, u.id
                ORDER BY month DESC, u.full_name COLLATE ru
                """)
                .Select(r => new object?[]
                {
                    r["month"], r["full_name"], r["groups"], r["attended"], r["late"], r["missed"], r["excused"], r["total"],
                    Math.Round(Convert.ToDouble(r["attended"]) * 100.0 / Convert.ToDouble(r["total"]), 1)
                }).ToList()));

        var trainerRows = c.Rows("""
            SELECT u.id, u.full_name, u.phone, u.email, u.active, t.specialization, t.pay_type, t.pay_value, t.hired_on,
                   (SELECT GROUP_CONCAT(g.name, ', ') FROM groups g WHERE g.trainer_id=u.id AND g.active=1) AS groups,
                   (SELECT COUNT(DISTINCT e.student_id) FROM enrollments e JOIN groups g ON g.id=e.group_id
                      WHERE g.trainer_id=u.id AND e.active=1) AS students,
                   (SELECT COUNT(*) FROM lessons l WHERE l.trainer_id=u.id AND l.status='done') AS lessons_done,
                   (SELECT COUNT(*) FROM lessons l WHERE l.trainer_id=u.id) AS lessons_total,
                   COALESCE((SELECT SUM(p.amount) FROM payments p WHERE p.student_id IN (
                      SELECT DISTINCT e.student_id FROM enrollments e JOIN groups g ON g.id=e.group_id WHERE g.trainer_id=u.id)),0) AS revenue
            FROM users u JOIN trainers t ON t.user_id=u.id
            WHERE u.role='trainer'
            ORDER BY u.full_name COLLATE ru
            """).Select(r =>
        {
            var s = Salary.ForTrainer(c, Convert.ToInt64(r["id"]), month);
            return new object?[]
            {
                r["full_name"], r["phone"], r["email"], Convert.ToInt64(r["active"]) == 1 ? "Активен" : "Отключён",
                r["specialization"], PayTypeLabels.GetValueOrDefault((string?)r["pay_type"] ?? "", (string?)r["pay_type"] ?? ""),
                r["pay_value"], r["hired_on"], r["groups"], r["students"], r["lessons_done"], r["lessons_total"], r["revenue"],
                s.GetValueOrDefault("accrued"), s.GetValueOrDefault("paid"), s.GetValueOrDefault("balance")
            };
        }).ToList();
        sheets.Add(new Sheet("Преподаватели", new[] { "Преподаватель", "Телефон", "Email", "Доступ", "Специализация", "Тип оплаты", "Ставка", "Дата приёма", "Группы", "Учеников", "Занятий проведено", "Занятий всего", "Платежи учеников, ₽", "Начислено за месяц, ₽", "Выплачено, ₽", "Остаток, ₽" }, trainerRows));

        var adminRows = c.Rows("""
            SELECT u.id, u.full_name, u.phone, u.email, u.active, COALESCE(a.salary,0) AS salary, COALESCE(a.hired_on,'') AS hired_on,
                   (SELECT GROUP_CONCAT(l.name, '; ') FROM admin_locations al JOIN locations l ON l.id=al.location_id
                      WHERE al.user_id=u.id) AS locations
            FROM users u LEFT JOIN admins a ON a.user_id=u.id
            WHERE u.role='admin' ORDER BY u.full_name COLLATE ru
            """).Select(r =>
        {
            var s = Salary.ForAdmin(c, Convert.ToInt64(r["id"]), month);
            return new object?[]
            {
                r["full_name"], r["phone"], r["email"], Convert.ToInt64(r["active"]) == 1 ? "Активен" : "Отключён",
                string.IsNullOrWhiteSpace((string?)r["locations"]) ? "Все площадки" : r["locations"], r["salary"], r["hired_on"],
                s.GetValueOrDefault("accrued"), s.GetValueOrDefault("paid"), s.GetValueOrDefault("balance")
            };
        }).ToList();
        sheets.Add(new Sheet("Администраторы", new[] { "Администратор", "Телефон", "Email", "Доступ", "Площадки", "Зарплата, ₽/мес", "Дата приёма", "Начислено за месяц, ₽", "Выплачено, ₽", "Остаток, ₽" }, adminRows));

        sheets.Add(new Sheet("Группы", new[] { "Группа", "Направление", "Преподаватель", "Площадка", "Уровень", "Вместимость", "Учеников", "Проведено занятий", "Всего занятий" },
            c.Rows("""
                SELECT g.name, d.name AS direction_name, u.full_name AS trainer_name, l.name AS location_name,
                       g.level, g.capacity,
                       (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=g.id AND e.active=1) AS students,
                       (SELECT COUNT(*) FROM lessons l2 WHERE l2.group_id=g.id AND l2.status='done') AS lessons_done,
                       (SELECT COUNT(*) FROM lessons l2 WHERE l2.group_id=g.id) AS lessons_total
                FROM groups g LEFT JOIN directions d ON d.id=g.direction_id
                LEFT JOIN users u ON u.id=g.trainer_id LEFT JOIN locations l ON l.id=g.location_id
                WHERE g.active=1 ORDER BY g.name COLLATE ru
                """)
                .Select(r => new object?[] { r["name"], r["direction_name"], r["trainer_name"], r["location_name"], r["level"], r["capacity"], r["students"], r["lessons_done"], r["lessons_total"] }).ToList()));

        sheets.Add(new Sheet("Занятия", new[] { "Дата", "Время", "Группа", "Направление", "Преподаватель", "Площадка", "Тема", "Статус", "Учеников", "Были", "Пропустили" },
            c.Rows("""
                SELECT substr(l.starts_at,1,10) AS d, substr(l.starts_at,12,5) AS t, g.name AS group_name,
                       d.name AS direction_name, u.full_name AS trainer_name, loc.name AS location_name, l.topic, l.status,
                       (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=l.group_id AND e.active=1) AS students,
                       (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status IN ('present','late')) AS attended,
                       (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status='absent') AS missed
                FROM lessons l LEFT JOIN groups g ON g.id=l.group_id LEFT JOIN directions d ON d.id=g.direction_id
                LEFT JOIN users u ON u.id=l.trainer_id LEFT JOIN locations loc ON loc.id=l.location_id
                ORDER BY l.starts_at DESC LIMIT 1000
                """)
                .Select(r => new object?[]
                {
                    r["d"], r["t"], r["group_name"], r["direction_name"], r["trainer_name"], r["location_name"], r["topic"],
                    (string?)r["status"] switch { "planned" => "Запланировано", "done" => "Проведено", "cancelled" => "Отменено", _ => r["status"] },
                    r["students"], r["attended"], r["missed"]
                }).ToList()));

        return BuildWorkbook(sheets);
    }

    private static byte[] BuildDatabase(SqliteConnection c)
    {
        var tableNames = c.Rows("""
            SELECT name FROM sqlite_master
            WHERE type='table' AND name NOT LIKE 'sqlite_%'
            ORDER BY name
            """)
            .Select(r => (string)r["name"]!)
            .ToList();

        var tableInfo = new List<(string Name, string[] Columns, List<Dictionary<string, object?>> Rows, long Count)>();
        var truncated = new List<string>();
        foreach (var table in tableNames)
        {
            var columns = c.Rows($"PRAGMA table_info({Quote(table)})")
                .Select(r => (string)r["name"]!)
                .ToArray();
            if (columns.Length == 0) continue;

            var count = c.Long($"SELECT COUNT(*) FROM {Quote(table)}");
            var rows = c.Rows($"SELECT * FROM {Quote(table)} LIMIT {MaxExcelDataRows}");
            if (count > MaxExcelDataRows) truncated.Add(table);
            tableInfo.Add((table, columns, rows, count));
        }

        var totalRows = tableInfo.Sum(t => t.Count);
        var infoRows = new List<object?[]>
        {
            new object?[] { "Файл создан", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
            new object?[] { "Таблиц", tableInfo.Count },
            new object?[] { "Всего строк", totalRows },
            new object?[] { "Внимание", "Файл содержит все данные базы, включая персональные. Храните его конфиденциально." }
        };
        if (truncated.Count > 0)
            infoRows.Add(new object?[] { "Ограничение", $"В Excel помещается не более {MaxExcelDataRows} строк на лист. Обрезаны: {string.Join(", ", truncated)}" });

        var sheets = new List<Sheet>
        {
            new("Информация", new[] { "Показатель", "Значение" }, infoRows),
            new("Таблицы", new[] { "Таблица", "Строк", "Колонок", "Выгружено" },
                tableInfo.Select(t => new object?[]
                {
                    t.Name, t.Count, t.Columns.Length, t.Rows.Count
                }).ToList())
        };

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Информация", "Таблицы" };
        for (var i = 0; i < tableInfo.Count; i++)
        {
            var t = tableInfo[i];
            var data = t.Rows.Select(r => t.Columns.Select(col =>
                r.TryGetValue(col, out var value) ? value : null).ToArray()).ToList();
            sheets.Add(new Sheet(SafeSheetName(t.Name, usedNames, i + 1), t.Columns, data));
        }

        return BuildWorkbook(sheets);
    }

    private static string SafeSheetName(string raw, HashSet<string> used, int index)
    {
        var chars = raw.Select(ch => "[]:*?/\\".Contains(ch) ? '_' : ch).ToArray();
        var name = new string(chars).Trim();
        if (name.Length == 0) name = "Таблица" + index;
        if (name.Length > 31) name = name[..31];

        var candidate = name;
        var n = 2;
        while (!used.Add(candidate))
        {
            var suffix = $" ({n++})";
            var cut = Math.Min(name.Length, 31 - suffix.Length);
            candidate = name[..cut] + suffix;
        }
        return candidate;
    }

    private static byte[] BuildWorkbook(List<Sheet> sheets)
    {
        if (sheets.Count == 0)
            sheets.Add(new Sheet("Информация", new[] { "Нет данных" }, new List<object?[]>()));

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            Add(zip, "[Content_Types].xml", ContentTypes(sheets.Count));
            Add(zip, "_rels/.rels", RootRelationships());
            Add(zip, "xl/workbook.xml", Workbook(sheets));
            Add(zip, "xl/_rels/workbook.xml.rels", WorkbookRelationships(sheets.Count));
            Add(zip, "xl/styles.xml", Styles());
            for (var i = 0; i < sheets.Count; i++)
                Add(zip, $"xl/worksheets/sheet{i + 1}.xml", Worksheet(sheets[i]));
        }
        return ms.ToArray();
    }

    private static string ContentTypes(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">""");
        sb.Append("""<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>""");
        sb.Append("""<Default Extension="xml" ContentType="application/xml"/>""");
        sb.Append("""<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>""");
        sb.Append("""<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>""");
        for (var i = 1; i <= sheetCount; i++)
            sb.Append($"""<Override PartName="/xl/worksheets/sheet{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""");
        sb.Append("</Types>");
        return sb.ToString();
    }

    private static string RootRelationships() =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""" +
        """<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>""" +
        """</Relationships>""";

    private static string Workbook(List<Sheet> sheets)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">""");
        sb.Append("<sheets>");
        for (var i = 0; i < sheets.Count; i++)
            sb.Append($"""<sheet name="{XmlAttr(sheets[i].Name)}" sheetId="{i + 1}" r:id="rId{i + 1}"/>""");
        sb.Append("</sheets></workbook>");
        return sb.ToString();
    }

    private static string WorkbookRelationships(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        for (var i = 1; i <= sheetCount; i++)
            sb.Append($"""<Relationship Id="rId{i}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i}.xml"/>""");
        sb.Append($"""<Relationship Id="rId{sheetCount + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>""");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string Styles() =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""" +
        """<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""" +
        """<fonts count="2"><font><sz val="11"/><name val="Calibri"/></font>""" +
        """<font><b/><sz val="11"/><color rgb="FFFFFFFF"/><name val="Calibri"/></font></fonts>""" +
        """<fills count="3"><fill><patternFill patternType="none"/></fill>""" +
        """<fill><patternFill patternType="gray125"/></fill>""" +
        """<fill><patternFill patternType="solid"><fgColor rgb="FF26262E"/><bgColor indexed="64"/></patternFill></fill></fills>""" +
        """<borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>""" +
        """<cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>""" +
        """<cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>""" +
        """<xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>""" +
        """<xf numFmtId="4" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>""" +
        """<cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>""" +
        """</styleSheet>""";

    private static string Worksheet(Sheet sheet)
    {
        var rowCount = sheet.Rows.Count + 1;
        var lastColumn = ColumnName(Math.Max(sheet.Headers.Length, 1));
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        sb.Append($"""<dimension ref="A1:{lastColumn}{rowCount}"/>""");
        sb.Append("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>""");
        sb.Append("""<sheetFormatPr defaultRowHeight="15"/>""");
        sb.Append("<cols>");
        for (var col = 1; col <= sheet.Headers.Length; col++)
            sb.Append($"""<col min="{col}" max="{col}" width="{ColumnWidth(sheet, col - 1)}" customWidth="1"/>""");
        sb.Append("</cols><sheetData>");

        sb.Append("""<row r="1" ht="22" customHeight="1">""");
        for (var col = 0; col < sheet.Headers.Length; col++)
            sb.Append(Cell(col, 1, sheet.Headers[col], 1));
        sb.Append("</row>");

        for (var i = 0; i < sheet.Rows.Count; i++)
        {
            sb.Append($"""<row r="{i + 2}">""");
            var row = sheet.Rows[i];
            for (var col = 0; col < sheet.Headers.Length; col++)
                sb.Append(Cell(col, i + 2, col < row.Length ? row[col] : null,
                    sheet.Headers[col].Contains('₽') ? 2 : 0));
            sb.Append("</row>");
        }
        sb.Append("</sheetData>");
        sb.Append($"""<autoFilter ref="A1:{lastColumn}{rowCount}"/>""");
        sb.Append("""<pageMargins left="0.3" right="0.3" top="0.5" bottom="0.5" header="0.2" footer="0.2"/>""");
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    private static string Cell(int columnIndex, int row, object? value, int style)
    {
        var reference = $"{ColumnName(columnIndex + 1)}{row}";
        var styleAttr = style == 0 ? "" : " s=\"" + style + "\"";
        if (value is null or DBNull) return "";

        switch (value)
        {
            case byte[] bytes:
                return InlineCell(reference, Convert.ToBase64String(bytes), styleAttr);
            case bool b:
                return $"""<c r="{reference}" t="b"{styleAttr}><v>{(b ? 1 : 0)}</v></c>""";
            case byte or sbyte or short or ushort or int or uint or long or ulong:
                return $"""<c r="{reference}"{styleAttr}><v>{Convert.ToString(value, CultureInfo.InvariantCulture)}</v></c>""";
            case float f:
                return NumberCell(reference, f, styleAttr);
            case double d:
                return NumberCell(reference, d, styleAttr);
            case decimal m:
                return $"""<c r="{reference}"{styleAttr}><v>{m.ToString(CultureInfo.InvariantCulture)}</v></c>""";
            case DateTime dt:
                return InlineCell(reference, dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), styleAttr);
            default:
                return InlineCell(reference, value.ToString() ?? "", styleAttr);
        }
    }

    private static string NumberCell(string reference, double value, string styleAttr)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return InlineCell(reference, value.ToString(CultureInfo.InvariantCulture), styleAttr);
        return $"""<c r="{reference}"{styleAttr}><v>{value.ToString("R", CultureInfo.InvariantCulture)}</v></c>""";
    }

    private static string InlineCell(string reference, string text, string styleAttr)
    {
        if (text.Length == 0) return "";
        text = CleanText(text);
        if (text.Length > 32_767) text = text[..32_767];
        return $"""<c r="{reference}" t="inlineStr"{styleAttr}><is><t xml:space="preserve">{Xml(text)}</t></is></c>""";
    }

    private static double ColumnWidth(Sheet sheet, int column)
    {
        var max = sheet.Headers.Length > column ? sheet.Headers[column].Length : 10;
        var sampled = Math.Min(sheet.Rows.Count, 80);
        for (var i = 0; i < sampled; i++)
        {
            if (column >= sheet.Rows[i].Length) continue;
            var text = sheet.Rows[i][column]?.ToString() ?? "";
            max = Math.Max(max, text.Length);
        }
        return Math.Min(45, Math.Max(10, max + 2));
    }

    private static string CleanText(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
            if (ch is '\t' or '\n' or '\r' || (ch >= 0x20 && ch != '\uFFFE' && ch != '\uFFFF'))
                sb.Append(ch);
        return sb.ToString();
    }

    private static string Xml(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string XmlAttr(string text) =>
        Xml(text).Replace("\"", "&quot;");

    private static string ColumnName(int column)
    {
        var name = "";
        while (column > 0)
        {
            column--;
            name = (char)('A' + column % 26) + name;
            column /= 26;
        }
        return name;
    }

    private static string Quote(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static void Add(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }
}
