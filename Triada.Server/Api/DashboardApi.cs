using System.Globalization;
using Triada.Data;

namespace Triada.Api;

public static class DashboardApi
{
    public static void Map(WebApplication app)
    {
        // Простой отчёт владельца за месяц: доход, долги, заморозки, заполняемость групп.
        app.MapGet("/api/admin/report", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner");
            var raw = ctx.Request.Query["month"].ToString();
            var month = DateTime.TryParseExact(raw, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? new DateTime(parsed.Year, parsed.Month, 1)
                : new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            using var c = db.Open();
            var report = OwnerReport(c, month);
            foreach (var key in new[] { "income", "expenses", "profit", "debt_total" })
                report[key] = Api.Money(user, Convert.ToDouble(report[key]));
            return Api.Ok(report);
        });

        app.MapGet("/api/announcements", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            var audience = user.Role switch
            {
                "owner" => new[] { "all", "trainers", "students", "parents" },
                "trainer" => new[] { "all", "trainers" },
                "student" => new[] { "all", "students" },
                _ => new[] { "all", "students", "parents" }
            };
            var roleAudience = user.Role switch { "trainer" => "trainers", "student" => "students", "parent" => "parents", _ => "all" };
            var rows = c.Rows("""
                SELECT a.*, u.full_name AS author, g.name AS group_name
                FROM announcements a
                LEFT JOIN users u ON u.id=a.created_by
                LEFT JOIN groups g ON g.id=a.group_id
                WHERE a.audience IN (@all, @role) OR a.audience='group'
                ORDER BY a.pinned DESC, a.created_at DESC LIMIT 30
                """, ("@all", "all"), ("@role", roleAudience));

            if (user.Role is "student" or "parent")
            {
                var groupIds = c.Rows("""
                    SELECT e.group_id FROM enrollments e WHERE e.active=1 AND e.student_id IN (
                        SELECT @s
                        UNION SELECT student_id FROM parent_links WHERE parent_id=@s)
                    """, ("@s", user.Id)).Select(r => Convert.ToInt64(r["group_id"])).ToHashSet();
                rows = rows.Where(r =>
                    (string?)r["audience"] != "group" ||
                    (r["group_id"] is not null && groupIds.Contains(Convert.ToInt64(r["group_id"])))).ToList();
            }
            return Api.Ok(rows);
        });

        app.MapGet("/api/dashboard", (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require();
            using var c = db.Open();
            var month = DateTime.Now.ToString("yyyy-MM");
            var today = Db.Today();

            if (user.Role == "owner")
            {
                var income = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE paid_on LIKE @m", ("@m", month + "%"));
                var expenses = c.Num("SELECT COALESCE(SUM(amount),0) FROM expenses WHERE spent_on LIKE @m", ("@m", month + "%"));
                var debtRows = Debtors(c);
                // итог считаем до маскировки: разработчику цифры заменяются на «•••» после
                var debt = debtRows.Sum(r => Convert.ToDouble(r["total_debt"]));
                Api.MaskFor(user, debtRows);
                var todayLessons = c.Rows("""
                    SELECT l.*, g.name AS group_name, d.color AS direction_color, u.full_name AS trainer_name,
                           COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                               FROM users tu WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0), ''), u.full_name) AS trainer_names,
                           loc.name AS location_name,
                           (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=l.group_id AND e.active=1) AS students_count,
                           (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status IN ('present','late')) AS attended_count,
                           (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status IN ('will','late')) AS rsvp_count
                    FROM lessons l LEFT JOIN groups g ON g.id=l.group_id LEFT JOIN directions d ON d.id=g.direction_id
                    LEFT JOIN users u ON u.id=l.trainer_id LEFT JOIN locations loc ON loc.id=l.location_id
                    WHERE l.starts_at LIKE @d ORDER BY l.starts_at
                    """, ("@d", today + "%"));
                var recentPayments = c.Rows("""
                    SELECT p.*, u.full_name AS student_name FROM payments p JOIN users u ON u.id=p.student_id
                    ORDER BY p.paid_on DESC, p.id DESC LIMIT 6
                    """);
                return Api.Ok(new
                {
                    role = "owner",
                    stats = new
                    {
                        students = c.Long("SELECT COUNT(*) FROM users WHERE role='student' AND active=1"),
                        groups = c.Long("SELECT COUNT(*) FROM groups WHERE active=1"),
                        lessons_today = todayLessons.Count,
                        lessons_week = c.Long("SELECT COUNT(*) FROM lessons WHERE starts_at >= @a AND starts_at < @b",
                            ("@a", today), ("@b", DateTime.Today.AddDays(7).ToString("yyyy-MM-dd"))),
                        income_month = Api.Money(user, income),
                        expenses_month = Api.Money(user, expenses),
                        profit_month = Api.Money(user, income - expenses),
                        debt_total = Api.Money(user, debt),
                        debtors_count = debtRows.Count,
                        requests_new = c.Long("SELECT COUNT(*) FROM payment_requests WHERE status='new'"),
                        freezes_new = c.Long("SELECT COUNT(*) FROM freeze_requests WHERE status='new'"),
                        unmarked = c.Long("SELECT COUNT(*) FROM lessons WHERE status='planned' AND starts_at < @n",
                            ("@n", DateTime.Now.ToString("yyyy-MM-ddTHH:mm")))
                    },
                    today_lessons = todayLessons,
                    recent_payments = Api.MaskMoney(user, recentPayments),
                    debtors = debtRows.Take(5)
                });
            }

            // администратор: сводка школы без денег владельца
            if (user.Role == "admin")
            {
                var todayLessons = c.Rows("""
                    SELECT l.*, g.name AS group_name, d.color AS direction_color,
                           COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                               FROM users tu WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0), ''),
                               (SELECT full_name FROM users WHERE id=l.trainer_id)) AS trainer_names,
                           loc.name AS location_name,
                           (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=l.group_id AND e.active=1) AS students_count,
                           (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status IN ('present','late')) AS attended_count,
                           (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status IN ('will','late')) AS rsvp_count,
                           (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id) AS marked_count
                    FROM lessons l LEFT JOIN groups g ON g.id=l.group_id LEFT JOIN directions d ON d.id=g.direction_id
                    LEFT JOIN locations loc ON loc.id=l.location_id
                    WHERE l.starts_at LIKE @d ORDER BY l.starts_at
                    """, ("@d", today + "%"));
                return Api.Ok(new
                {
                    role = "admin",
                    stats = new
                    {
                        students = c.Long("SELECT COUNT(*) FROM users WHERE role='student' AND active=1"),
                        groups = c.Long("SELECT COUNT(*) FROM groups WHERE active=1"),
                        lessons_today = todayLessons.Count,
                        lessons_week = c.Long("SELECT COUNT(*) FROM lessons WHERE starts_at >= @a AND starts_at < @b",
                            ("@a", today), ("@b", DateTime.Today.AddDays(7).ToString("yyyy-MM-dd"))),
                        requests_new = c.Long("SELECT COUNT(*) FROM payment_requests WHERE status='new'"),
                        freezes_new = c.Long("SELECT COUNT(*) FROM freeze_requests WHERE status='new'"),
                        unmarked = c.Long("SELECT COUNT(*) FROM lessons WHERE status='planned' AND starts_at < @n",
                            ("@n", DateTime.Now.ToString("yyyy-MM-ddTHH:mm")))
                    },
                    today_lessons = todayLessons
                });
            }

            if (user.Role == "trainer")
            {
                var todayLessons = c.Rows("""
                    SELECT l.*, g.name AS group_name, d.color AS direction_color, loc.name AS location_name,
                           COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                               FROM users tu WHERE instr(',' || l.trainer_ids || ',', ',' || tu.id || ',') > 0), ''),
                               (SELECT full_name FROM users WHERE id=l.trainer_id)) AS trainer_names,
                           (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=l.group_id AND e.active=1) AS students_count,
                           (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id AND a.status IN ('present','late')) AS attended_count,
                           (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status IN ('will','late')) AS rsvp_count,
                           (SELECT COUNT(*) FROM attendance a WHERE a.lesson_id=l.id) AS marked_count
                    FROM lessons l LEFT JOIN groups g ON g.id=l.group_id LEFT JOIN directions d ON d.id=g.direction_id
                    LEFT JOIN locations loc ON loc.id=l.location_id
                    WHERE (l.trainer_id=@t OR instr(',' || l.trainer_ids || ',', ',' || @t || ',') > 0)
                      AND l.starts_at LIKE @d ORDER BY l.starts_at
                    """, ("@t", user.Id), ("@d", today + "%"));
                var salary = Salary.ForTrainer(c, user.Id, month);
                return Api.Ok(new
                {
                    role = "trainer",
                    stats = new
                    {
                        lessons_today = todayLessons.Count,
                        lessons_week = c.Long("""
                            SELECT COUNT(*) FROM lessons WHERE (trainer_id=@t OR instr(',' || trainer_ids || ',', ',' || @t || ',') > 0)
                              AND starts_at >= @a AND starts_at < @b
                            """, ("@t", user.Id), ("@a", today), ("@b", DateTime.Today.AddDays(7).ToString("yyyy-MM-dd"))),
                        students = c.Long("""
                            SELECT COUNT(DISTINCT e.student_id) FROM enrollments e JOIN groups g ON g.id=e.group_id
                            WHERE (g.trainer_id=@t OR instr(',' || g.trainer_ids || ',', ',' || @t || ',') > 0) AND e.active=1
                            """, ("@t", user.Id)),
                        unmarked = c.Long("""
                            SELECT COUNT(*) FROM lessons WHERE (trainer_id=@t OR instr(',' || trainer_ids || ',', ',' || @t || ',') > 0)
                              AND status='planned' AND starts_at < @n
                            """, ("@t", user.Id), ("@n", DateTime.Now.ToString("yyyy-MM-ddTHH:mm"))),
                        accrued = salary.GetValueOrDefault("accrued"),
                        paid = salary.GetValueOrDefault("paid")
                    },
                    today_lessons = todayLessons
                });
            }

            // ученик или родитель
            var studentIds = new List<long>();
            if (user.Role == "student") studentIds.Add(user.Id);
            else studentIds.AddRange(c.Rows("SELECT student_id FROM parent_links WHERE parent_id=@p", ("@p", user.Id))
                .Select(r => Convert.ToInt64(r["student_id"])));

            var children = studentIds.Select(id => StudentSummary(c, id)).ToList();
            // итоги по детям тоже считаем до маскировки
            var upcoming = children.Sum(ch => Convert.ToInt64(ch.GetValueOrDefault("upcoming_count") ?? 0L));
            var debtTotal = children.Sum(ch => Convert.ToDouble(ch.GetValueOrDefault("debt") ?? 0d));
            Api.MaskFor(user, children);
            var announcementsCount = c.Long("SELECT COUNT(*) FROM announcements WHERE audience IN ('all', @r)", ("@r", user.Role == "student" ? "students" : "parents"));
            Dictionary<string, object?>? closure = null;
            if (studentIds.Count > 0)
            {
                var closureArgs = new List<(string Name, object? Value)>();
                var studentIn = AdminScope.InClause(studentIds.Distinct(), "closureStu", closureArgs);
                closure = c.Row($"""
                    SELECT sc.starts_on, sc.reason, sc.location_id, loc.name AS location_name
                    FROM school_closures sc LEFT JOIN locations loc ON loc.id=sc.location_id
                    WHERE sc.status='active' AND (
                        sc.location_id IS NULL
                        OR sc.location_id IN (
                            SELECT st.location_id FROM students st
                            WHERE st.user_id IN ({studentIn}) AND st.location_id IS NOT NULL)
                        OR sc.location_id IN (
                            SELECT g.location_id FROM enrollments e JOIN groups g ON g.id=e.group_id
                            WHERE e.student_id IN ({studentIn}) AND e.active=1 AND g.location_id IS NOT NULL)
                    )
                    ORDER BY sc.id DESC LIMIT 1
                    """, closureArgs.ToArray());
            }

            return Api.Ok(new
            {
                role = user.Role,
                stats = new
                {
                    upcoming = upcoming,
                    debt = Api.Money(user, debtTotal),
                    announcements = announcementsCount,
                    active_subscriptions = children.Count(ch => ch.GetValueOrDefault("active_subscription") is not null)
                },
                closure,
                children
            });
        });
    }

    /// <summary>Простой отчёт владельца за месяц: деньги, долги, заморозки, заполняемость групп.</summary>
    public static Dictionary<string, object?> OwnerReport(Microsoft.Data.Sqlite.SqliteConnection c, DateTime monthStart)
    {
        var from = monthStart.ToString("yyyy-MM-dd");
        var to = monthStart.AddMonths(1).AddDays(-1).ToString("yyyy-MM-dd");
        var monthKey = monthStart.ToString("yyyy-MM");
        var income = c.Num("SELECT COALESCE(SUM(amount),0) FROM payments WHERE paid_on BETWEEN @f AND @t",
            ("@f", from), ("@t", to));
        var expenses = c.Num("SELECT COALESCE(SUM(amount),0) FROM expenses WHERE spent_on BETWEEN @f AND @t",
            ("@f", from), ("@t", to));
        var debtors = Debtors(c);
        var debtTotal = debtors.Sum(d => Convert.ToDouble(d["total_debt"]));

        // дни заморозок, начатых в месяце: завершённые — зачтённые дни, текущая — уже прошедшие в пределах плана
        var freezeDays = 0;
        var freezeCount = 0;
        var today = DateTime.Today;
        foreach (var f in c.Rows("""
            SELECT starts_on, ends_on, days, planned_days FROM subscription_freezes
            WHERE substr(starts_on,1,7)=@m
            """, ("@m", monthKey)))
        {
            freezeCount++;
            var starts = Freezes.ParseDate((string?)f["starts_on"]);
            var planned = Convert.ToInt32(f["planned_days"]);
            int days;
            if (string.IsNullOrEmpty((string?)f["ends_on"]))
            {
                var elapsed = Math.Max(0, (today.Date - starts.Date).Days);
                days = planned > 0 ? Math.Min(elapsed, planned) : elapsed;
            }
            else days = Convert.ToInt32(f["days"]);
            freezeDays += Math.Max(0, days);
        }

        var activeSubscriptions = c.Long("SELECT COUNT(*) FROM subscriptions WHERE status='active'");
        var frozenSubscriptions = c.Long("SELECT COUNT(*) FROM subscriptions WHERE status='frozen'");
        var soldSubscriptions = c.Long("""
            SELECT COUNT(*) FROM subscriptions
            WHERE status<>'cancelled'
              AND ((purchased_on BETWEEN @f AND @t) OR (purchased_on='' AND starts_on BETWEEN @f AND @t))
            """, ("@f", from), ("@t", to));
        var revenueByTariff = c.Rows("""
            SELECT COALESCE(t.name, 'Без тарифа') AS tariff_name,
                   COALESCE(SUM(p.amount),0) AS revenue
            FROM payments p
            LEFT JOIN subscriptions s ON s.id = COALESCE(p.subscription_id,
                (SELECT i.subscription_id FROM invoices i WHERE i.id=p.invoice_id))
            LEFT JOIN tariffs t ON t.id=s.tariff_id
            WHERE p.paid_on BETWEEN @f AND @t AND s.id IS NOT NULL
            GROUP BY COALESCE(t.id, 0), COALESCE(t.name, 'Без тарифа')
            ORDER BY revenue DESC, tariff_name COLLATE ru
            """, ("@f", from), ("@t", to));
        foreach (var r in revenueByTariff)
            r["revenue"] = Math.Round(Convert.ToDouble(r["revenue"]), 2);

        var groups = c.Rows("""
            SELECT g.id, g.name, g.capacity,
                   d.name AS direction_name, l.name AS location_name,
                   (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=g.id AND e.active=1) AS students
            FROM groups g
            LEFT JOIN directions d ON d.id=g.direction_id
            LEFT JOIN locations l ON l.id=g.location_id
            WHERE g.active=1
            ORDER BY g.name COLLATE ru
            """);
        var totalStudents = 0L;
        var totalCapacity = 0L;
        foreach (var g in groups)
        {
            var students = Convert.ToInt64(g["students"]);
            var capacity = Convert.ToInt64(g["capacity"]);
            totalStudents += students;
            totalCapacity += capacity;
            g["fill_percent"] = capacity > 0 ? (int)Math.Round(students * 100d / capacity) : 0;
            g["free_seats"] = Math.Max(0, capacity - students);
        }
        return new Dictionary<string, object?>
        {
            ["month"] = monthKey,
            ["income"] = Math.Round(income, 2),
            ["expenses"] = Math.Round(expenses, 2),
            ["profit"] = Math.Round(income - expenses, 2),
            ["debt_total"] = Math.Round(debtTotal, 2),
            ["debtors_count"] = debtors.Count,
            ["freeze_days"] = freezeDays,
            ["freeze_count"] = freezeCount,
            ["active_subscriptions"] = activeSubscriptions,
            ["frozen_subscriptions"] = frozenSubscriptions,
            ["sold_subscriptions"] = soldSubscriptions,
            ["revenue_by_tariff"] = revenueByTariff,
            ["groups"] = groups,
            ["students_total"] = totalStudents,
            ["capacity_total"] = totalCapacity,
            ["fill_percent"] = totalCapacity > 0 ? (int)Math.Round(totalStudents * 100d / totalCapacity) : 0
        };
    }

    public static Dictionary<string, object?> StudentSummary(Microsoft.Data.Sqlite.SqliteConnection c, long studentId)
    {
        var u = c.Row("SELECT id, full_name, phone, email FROM users WHERE id=@id", ("@id", studentId));
        var next = c.Row("""
            SELECT l.*, g.name AS group_name, d.color AS direction_color, d.name AS direction_name,
                   tu.full_name AS trainer_name,
                   COALESCE(NULLIF((SELECT GROUP_CONCAT(tu2.full_name, ', ')
                       FROM users tu2 WHERE instr(',' || l.trainer_ids || ',', ',' || tu2.id || ',') > 0), ''), tu.full_name) AS trainer_names,
                   loc.name AS location_name,
                   (SELECT COUNT(*) FROM lesson_rsvp r WHERE r.lesson_id=l.id AND r.status IN ('will','late')) AS rsvp_count
            FROM lessons l
            JOIN enrollments e ON e.group_id=l.group_id AND e.student_id=@s AND e.active=1
            LEFT JOIN groups g ON g.id=l.group_id LEFT JOIN directions d ON d.id=g.direction_id
            LEFT JOIN users tu ON tu.id=l.trainer_id LEFT JOIN locations loc ON loc.id=l.location_id
            WHERE l.status='planned' AND l.starts_at >= @now
            ORDER BY l.starts_at LIMIT 1
            """, ("@s", studentId), ("@now", DateTime.Now.ToString("yyyy-MM-ddTHH:mm")));

        var sub = c.Row("""
            SELECT s.*, t.name AS tariff_name FROM subscriptions s LEFT JOIN tariffs t ON t.id=s.tariff_id
            WHERE s.student_id=@s AND s.status IN ('active','frozen')
            ORDER BY s.ends_on DESC LIMIT 1
            """, ("@s", studentId));

        var subDebt = c.Num("SELECT COALESCE(SUM(MAX(price-amount_paid,0)),0) FROM subscriptions WHERE student_id=@s AND status IN ('active','frozen','finished')", ("@s", studentId));
        var invDebt = c.Num("SELECT COALESCE(SUM(amount),0) FROM invoices WHERE student_id=@s AND status='open' AND subscription_id IS NULL", ("@s", studentId));
        var monthStart = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).ToString("yyyy-MM-dd");
        var attended = c.Long("""
            SELECT COUNT(*) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
            WHERE a.student_id=@s AND a.status IN ('present','late') AND substr(l.starts_at,1,10) >= @f
            """, ("@s", studentId), ("@f", monthStart));
        var missed = c.Long("""
            SELECT COUNT(*) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
            WHERE a.student_id=@s AND a.status IN ('absent') AND substr(l.starts_at,1,10) >= @f
            """, ("@s", studentId), ("@f", monthStart));

        var groups = c.Rows("""
            SELECT g.id, g.name, d.name AS direction_name, d.color AS direction_color
            FROM enrollments e JOIN groups g ON g.id=e.group_id LEFT JOIN directions d ON d.id=g.direction_id
            WHERE e.student_id=@s AND e.active=1
            """, ("@s", studentId));

        return new Dictionary<string, object?>
        {
            ["id"] = studentId,
            ["full_name"] = u?["full_name"] ?? "",
            ["phone"] = u?["phone"] ?? "",
            ["email"] = u?["email"] ?? "",
            ["next_lesson"] = next,
            ["upcoming_count"] = c.Long("""
                SELECT COUNT(*) FROM lessons l JOIN enrollments e ON e.group_id=l.group_id AND e.active=1 AND e.student_id=@s
                WHERE l.status='planned' AND l.starts_at >= @now
                """, ("@s", studentId), ("@now", DateTime.Now.ToString("yyyy-MM-ddTHH:mm"))),
            ["active_subscription"] = sub,
            ["debt"] = Math.Round(subDebt + invDebt, 2),
            ["attended_month"] = attended,
            ["missed_month"] = missed,
            // прошедшие занятия без подтверждения ученика: за последние 14 дней
            ["confirm_due"] = !Notify.ConfirmEnabled(c) ? 0 : c.Long("""
                SELECT COUNT(*) FROM lessons l
                  JOIN enrollments e ON e.group_id=l.group_id AND e.active=1 AND e.student_id=@s
                WHERE l.status<>'cancelled' AND l.starts_at < @now
                  AND substr(l.starts_at,1,10) >= @from
                  AND NOT EXISTS (SELECT 1 FROM attendance_confirm ac
                                  WHERE ac.lesson_id=l.id AND ac.student_id=@s)
                """, ("@s", studentId), ("@now", DateTime.Now.ToString("yyyy-MM-ddTHH:mm")),
                ("@from", DateTime.Today.AddDays(-14).ToString("yyyy-MM-dd"))),
            ["groups"] = groups
        };
    }

    public static List<Dictionary<string, object?>> Debtors(Microsoft.Data.Sqlite.SqliteConnection c,
        HashSet<long>? allowedLocations = null)
    {
        var args = new List<(string, object?)>();
        var scope = "";
        if (allowedLocations is not null)
        {
            var inClause = AdminScope.InClause(allowedLocations, "debt", args);
            scope = $"""
                 AND ((EXISTS (SELECT 1 FROM students st WHERE st.user_id=u.id AND st.location_id IN ({inClause})))
                      OR (EXISTS (SELECT 1 FROM enrollments de JOIN groups dg ON dg.id=de.group_id
                                  WHERE de.student_id=u.id AND dg.location_id IN ({inClause}))))
                """;
        }
        var rows = c.Rows($"""
            SELECT u.id, u.full_name, u.phone,
              (SELECT COALESCE(SUM(MAX(s.price - s.amount_paid, 0)),0) FROM subscriptions s
                 WHERE s.student_id=u.id AND s.status IN ('active','frozen','finished')) AS sub_debt,
              (SELECT COALESCE(SUM(i.amount),0) FROM invoices i WHERE i.student_id=u.id AND i.status='open' AND i.subscription_id IS NULL) AS inv_debt,
              (SELECT COUNT(*) FROM attendance a JOIN lessons l ON l.id=a.lesson_id
                 WHERE a.student_id=u.id AND a.subscription_id IS NULL
                   AND a.status IN ('present','late') AND l.status<>'cancelled') AS unpaid_lessons,
              (SELECT COALESCE(SUM(i.amount),0) FROM invoices i
                 WHERE i.student_id=u.id AND i.status='open' AND i.lesson_id IS NOT NULL) AS unpaid_amount,
              (SELECT MIN(s.ends_on) FROM subscriptions s WHERE s.student_id=u.id AND s.status='active') AS sub_ends,
              (SELECT st.payment_promise_on FROM students st WHERE st.user_id=u.id) AS promise_on
            FROM users u WHERE u.role='student' AND u.active=1{scope}
            """, args.ToArray());
        var result = new List<Dictionary<string, object?>>();
        foreach (var r in rows)
        {
            var subDebt = Convert.ToDouble(r["sub_debt"]);
            var invDebt = Convert.ToDouble(r["inv_debt"]);
            var lessons = Convert.ToInt64(r["unpaid_lessons"]);
            var unpaidAmount = Math.Round(Convert.ToDouble(r["unpaid_amount"]), 2);
            var total = subDebt + invDebt;
            if (total <= 0.01) continue;
            result.Add(new Dictionary<string, object?>
            {
                ["id"] = r["id"],
                ["full_name"] = r["full_name"],
                ["phone"] = r["phone"],
                ["sub_debt"] = Math.Round(subDebt, 2),
                ["invoice_debt"] = Math.Round(invDebt, 2),
                ["unpaid_lessons"] = lessons,
                ["unpaid_lessons_amount"] = unpaidAmount,
                ["total_debt"] = Math.Round(total, 2),
                ["sub_ends"] = r["sub_ends"],
                ["promise_on"] = Convert.ToString(r["promise_on"]) ?? ""
            });
        }
        // должники с обещанной датой — сверху по дате, остальные — по размеру долга
        return result
            .OrderBy(r => string.IsNullOrEmpty((string)r["promise_on"]!) ? 1 : 0)
            .ThenBy(r => (string)r["promise_on"]!, StringComparer.Ordinal)
            .ThenByDescending(r => Convert.ToDouble(r["total_debt"]))
            .ToList();
    }
}
