using Triada.Data;

namespace Triada.Api;

public static class MetaApi
{
    // Тестовый стенд помечает себя в интерфейсе, чтобы его не путали с боевой установкой.
    private static bool TestStand => Db.Env("TRIADA_TEST_STAND", "") is "1" or "true" or "yes";

    // Реквизиты (payment_details, sbp_payment_url) сюда не входят: до входа они не нужны.
    private static readonly string[] PublicSettings = { "school_name", "school_tagline", "phone", "site", "currency" };

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/meta", (HttpContext ctx, Db db) =>
        {
            var user = ctx.User();
            using var c = db.Open();
            var settings = c.Rows("SELECT key, value FROM settings")
                .ToDictionary(r => (string)r["key"]!, r => (string?)r["value"] ?? "");
            // ключи платёжного сервиса нужны только серверу
            settings.Remove("yookassa_secret_key");
            settings.Remove("yookassa_shop_id");

            object school = PublicSettings
                .Where(settings.ContainsKey)
                .ToDictionary(k => k, k => settings[k]);

            // До входа отдаём только оформление экрана входа: название, слоган,
            // телефон, сайт и валюту. Залы, дата и метка стенда — после входа.
            if (user is null) return Api.Ok(new { school });

            var scopeArgs = new List<(string Name, object? Value)>();
            var locationIds = user.IsAdmin ? AdminScope.LocationIds(user, c) : null;
            var locationWhere = "";
            var groupWhere = "";
            var trainerWhere = "";
            var studentWhere = "";
            var parentWhere = "";
            if (locationIds is not null)
            {
                var locIn = AdminScope.InClause(locationIds, "metaLoc", scopeArgs);
                locationWhere = $" WHERE id IN ({locIn})";
                groupWhere = $" WHERE g.location_id IN ({locIn})";
                trainerWhere = $" WHERE EXISTS (SELECT 1 FROM groups tg WHERE (tg.trainer_id=u.id OR instr(',' || tg.trainer_ids || ',', ',' || u.id || ',') > 0) AND tg.location_id IN ({locIn}))";
                studentWhere = " WHERE 1=1" + AdminScope.StudentFilter(user, c, "u.id", "metaStu", scopeArgs);
                parentWhere = AdminScope.ParentFilter(user, c, "u.id", "metaPar", scopeArgs);
            }

            var directions = c.Rows("SELECT * FROM directions ORDER BY active DESC, name COLLATE ru");
            var locations = c.Rows($"SELECT * FROM locations{locationWhere} ORDER BY active DESC, name COLLATE ru", scopeArgs.ToArray());
            var trainers = c.Rows($"""
                SELECT u.id, u.full_name, u.phone, u.active, t.specialization, t.pay_type, t.pay_value
                FROM users u JOIN trainers t ON t.user_id=u.id{trainerWhere} ORDER BY u.full_name COLLATE ru
                """, scopeArgs.ToArray());
            var tariffs = c.Rows("SELECT * FROM tariffs ORDER BY active DESC, name COLLATE ru");
            var groups = c.Rows($"""
                SELECT g.*, d.name AS direction_name, d.color AS direction_color,
                       u.full_name AS trainer_name,
                       COALESCE(NULLIF((SELECT GROUP_CONCAT(tu.full_name, ', ')
                           FROM users tu WHERE instr(',' || g.trainer_ids || ',', ',' || tu.id || ',') > 0), ''), u.full_name) AS trainer_names,
                       l.name AS location_name,
                       (SELECT COUNT(*) FROM enrollments e WHERE e.group_id=g.id AND e.active=1) AS students_count,
                       (SELECT GROUP_CONCAT(gt.tariff_id, ',') FROM group_tariffs gt WHERE gt.group_id=g.id) AS tariff_ids,
                       (SELECT GROUP_CONCAT(t.id, ',') FROM tariffs t
                         WHERE t.active=1 AND {Pricing.AvailableForGroupSql("g", "t")}) AS available_tariff_ids
                FROM groups g
                LEFT JOIN directions d ON d.id=g.direction_id
                LEFT JOIN users u ON u.id=g.trainer_id
                LEFT JOIN locations l ON l.id=g.location_id
                {groupWhere}
                ORDER BY g.active DESC, g.name COLLATE ru
                """, scopeArgs.ToArray());
            var students = c.Rows($"""
                SELECT u.id, u.full_name, u.phone, u.active, s.status, s.location_id, l.name AS location_name
                FROM users u JOIN students s ON s.user_id=u.id
                LEFT JOIN locations l ON l.id=s.location_id
                {studentWhere}
                ORDER BY u.full_name COLLATE ru
                """, scopeArgs.ToArray());
            var parents = c.Rows($"SELECT id, full_name, phone, email FROM users u WHERE u.role='parent' AND u.active=1{parentWhere} ORDER BY u.full_name COLLATE ru", scopeArgs.ToArray());

            // контакты пользователей в режиме разработчика скрыты
            Api.MaskFor(user, trainers);
            Api.MaskFor(user, students);
            Api.MaskFor(user, parents);
            // цены тарифов — тоже деньги: разработчику без dev.finance без цифр
            Api.MaskMoney(user, tariffs);

            return Api.Ok(new
            {
                school,
                settings,
                // онлайн-оплата доступна в кабинете, только когда включена и настроена
                online_payments = OnlinePayments.Ready(c),
                online_receipts = OnlinePayments.ReceiptsEnabled(c),
                online_autopay = OnlinePayments.AutopayEnabled(c),
                test_stand = TestStand,
                today = Db.Today(),
                now = DateTime.Now.ToString("yyyy-MM-ddTHH:mm"),
                directions,
                locations,
                trainers,
                tariffs,
                groups,
                students,
                parents,
                // действующие права администратора/разработчика: по ним меню
                // прячет закрытые владельцем разделы
                permissions = user.Permissions,
                user
            });
        });
    }
}
