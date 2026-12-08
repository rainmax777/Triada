using Microsoft.Data.Sqlite;
using Triada.Auth;

namespace Triada.Data;

/// <summary>
/// Демонстрационные данные: заполняются только в пустую базу.
/// Отключить можно переменной окружения TRIADA_SEED=none.
/// </summary>
public static class Seed
{
    /// <summary>
    /// Страховка для "чистой" базы (TRIADA_SEED=none): без владельца в приложение не войти.
    /// Логин и пароль можно задать переменными TRIADA_OWNER_LOGIN / TRIADA_OWNER_PASSWORD.
    /// </summary>
    public static void EnsureOwner(SqliteConnection c)
    {
        if (c.Long("SELECT COUNT(*) FROM users") > 0) return;

        var login = Db.Env("TRIADA_OWNER_LOGIN", "owner").Trim().ToLowerInvariant();
        var pass = Db.Env("TRIADA_OWNER_PASSWORD", "triada2026");
        var byDefault = pass == "triada2026";
        var name = Db.Env("TRIADA_OWNER_NAME", "Владелец школы");
        var (hash, salt) = AuthService.HashPassword(pass);
        c.Insert("users", new Dictionary<string, object?>
        {
            ["role"] = "owner", ["full_name"] = name, ["login"] = login,
            ["password_hash"] = hash, ["password_salt"] = salt,
            ["active"] = 1, ["created_at"] = Db.Now(),
            // пароль по умолчанию опубликован в README: первый вход — его смена
            ["must_change_password"] = byDefault ? 1 : 0
        });

        Console.WriteLine();
        Console.WriteLine($"  Создан владелец: логин «{login}».");
        // о пароле по умолчанию предупредит ForceDefaultChange: сообщение одно
        if (!byDefault) Console.WriteLine("  Пароль задан переменной TRIADA_OWNER_PASSWORD.");
        Console.WriteLine();
    }

    /// <summary>
    /// Администратор школы. Создаётся отдельно от владельца, поэтому работает и на
    /// уже заполненной production-базе. Логин/пароль можно переопределить
    /// переменными TRIADA_ADMIN_LOGIN / TRIADA_ADMIN_PASSWORD.
    /// </summary>
    public static void EnsureAdmin(SqliteConnection c)
    {
        if (c.Long("SELECT COUNT(*) FROM users WHERE role='admin'") > 0) return;

        var login = Db.Env("TRIADA_ADMIN_LOGIN", "admin").Trim().ToLowerInvariant();
        var pass = Db.Env("TRIADA_ADMIN_PASSWORD", "admin2026");
        var byDefault = pass == "admin2026";
        var name = Db.Env("TRIADA_ADMIN_NAME", "Администратор школы");
        if (c.Long("SELECT COUNT(*) FROM users WHERE lower(login)=lower(@l)", ("@l", login)) > 0)
        {
            Console.WriteLine($"  Администратор не создан: логин «{login}» уже занят другим пользователем.");
            return;
        }

        var (hash, salt) = AuthService.HashPassword(pass);
        c.Insert("users", new Dictionary<string, object?>
        {
            ["role"] = "admin", ["full_name"] = name, ["login"] = login,
            ["password_hash"] = hash, ["password_salt"] = salt,
            ["active"] = 1, ["note"] = "Администратор школы", ["created_at"] = Db.Now(),
            // пароль по умолчанию опубликован в README: первый вход — его смена
            ["must_change_password"] = byDefault ? 1 : 0
        });

        Console.WriteLine();
        Console.WriteLine($"  Создан администратор: логин «{login}».");
        // о пароле по умолчанию предупредит ForceDefaultChange: сообщение одно
        if (!byDefault) Console.WriteLine("  Пароль администратора задан переменной TRIADA_ADMIN_PASSWORD.");
        Console.WriteLine();
    }

    /// <summary>
    /// Владелец и администратор с опубликованным паролем по умолчанию обязаны
    /// сменить его при первом входе; сам пароль в журнал не печатается.
    /// </summary>
    public static void ForceDefaultChange(SqliteConnection c)
    {
        WarnDefault(c, "owner", "triada2026", "владельца");
        WarnDefault(c, "admin", "admin2026", "администратора");
    }

    /// <summary>Предупреждение «пароль по умолчанию» — без самого пароля, в консоль и журнал.</summary>
    private static void WarnDefault(SqliteConnection c, string role, string known, string who)
    {
        if (!RequiresDefaultChange(c, role, known)) return;
        Console.WriteLine();
        Console.WriteLine($"  ВНИМАНИЕ: у {who} пароль по умолчанию — при первом входе он обязан его сменить.");
        Console.WriteLine();
    }

    /// <summary>
    /// Стоит ли у учётки ещё пароль по умолчанию: вход тогда требует смены.
    /// Возвращает true, если пароль совпал, и ставит пометку смены.
    /// </summary>
    private static bool RequiresDefaultChange(SqliteConnection c, string role, string known)
    {
        var row = c.Row("SELECT id, password_hash, password_salt FROM users WHERE role=@r ORDER BY id LIMIT 1",
            ("@r", role));
        if (row is null || !AuthService.Verify(known,
                (string)row["password_hash"]!, (string)row["password_salt"]!)) return false;
        if (c.Long("SELECT must_change_password FROM users WHERE id=@id", ("@id", row["id"])) == 0)
            c.Exec("UPDATE users SET must_change_password=1 WHERE id=@id", ("@id", row["id"]));
        return true;
    }

    /// <summary>
    /// Учётная запись разработчика: просмотр интерфейсов без права изменения
    /// школьных данных. Создаётся на уже заполненной базе, если её ещё нет.
    /// Одноразовый пароль кладётся в файл папки данных, а не в консоль: вывод
    /// сервера попадает в manager.log, и пароль оказался бы в журнале.
    /// </summary>
    public static void EnsureDeveloper(SqliteConnection c, string dataDir)
    {
        var file = Path.Combine(dataDir, "developer-password.txt");
        // пароль «developer2026» известен всем: если он ещё стоит, вход требует смены
        WarnDefault(c, "developer", "developer2026", "разработчика");

        var existing = c.Row("SELECT must_change_password FROM users WHERE role='developer' ORDER BY id LIMIT 1");
        if (existing is not null)
        {
            // временный пароль уже сменён: файл с ним больше не нужен
            if ((long)existing["must_change_password"]! == 0) TryDelete(file);
            return;
        }
        // файл остался от удалённой учётки: его пароль больше никому не подходит
        TryDelete(file);

        var login = Db.Env("TRIADA_DEVELOPER_LOGIN", "developer").Trim().ToLowerInvariant();
        var configured = Db.Env("TRIADA_DEVELOPER_PASSWORD", "").Trim();
        // без заданного пароля создаём случайный и записываем его в отдельный файл
        var pass = configured.Length > 0 ? configured : GeneratedPassword();
        var name = Db.Env("TRIADA_DEVELOPER_NAME", "Разработчик");
        if (c.Long("SELECT COUNT(*) FROM users WHERE lower(login)=lower(@l)", ("@l", login)) > 0)
        {
            Console.WriteLine($"  Разработчик не создан: логин «{login}» уже занят другим пользователем.");
            return;
        }

        // пароль без ограниченного доступа не сохраняем: тогда нужен TRIADA_DEVELOPER_PASSWORD
        if (configured.Length == 0 && !WritePasswordFile(file, login, pass))
        {
            Console.WriteLine();
            Console.WriteLine("  Разработчик не создан: не удалось сохранить одноразовый пароль в отдельном файле.");
            Console.WriteLine("  Задайте TRIADA_DEVELOPER_PASSWORD и перезапустите сервер.");
            Console.WriteLine();
            return;
        }

        var (hash, salt) = AuthService.HashPassword(pass);
        c.Insert("users", new Dictionary<string, object?>
        {
            ["role"] = "developer", ["full_name"] = name, ["login"] = login,
            ["password_hash"] = hash, ["password_salt"] = salt,
            ["active"] = 1, ["note"] = "Только просмотр, без изменения данных",
            ["must_change_password"] = 1, ["created_at"] = Db.Now()
        });

        Console.WriteLine();
        Console.WriteLine($"  Создан разработчик: логин «{login}».");
        if (configured.Length == 0)
        {
            Console.WriteLine($"  Одноразовый пароль записан в файл {file} (файл закрыт от общего доступа).");
            Console.WriteLine("  Смените его при первом входе — файл удалится при следующем запуске.");
        }
        else
            Console.WriteLine("  Пароль разработчика задан переменной TRIADA_DEVELOPER_PASSWORD и требует смены.");
        Console.WriteLine();
    }

    /// <summary>Одноразовый пароль в файле папки данных: в консоль и журнал не попадает.</summary>
    private static bool WritePasswordFile(string path, string login, string password)
    {
        var text = $"Логин: {login}{Environment.NewLine}" +
                   $"Одноразовый пароль: {password}{Environment.NewLine}" +
                   $"Смените пароль при первом входе — файл удалится при следующем запуске.{Environment.NewLine}";
        try
        {
            // на Unix файл сразу создаётся закрытым, без короткого окна с общим доступом
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(path, options))
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));

            if (!OperatingSystem.IsWindows() || Protect(path)) return true;
            TryDelete(path);
            return false;
        }
        catch
        {
            TryDelete(path);
            return false;
        }
    }

    /// <summary>Удаление файла с паролем — лучшая попытка: он больше не нужен.</summary>
    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>
    /// Доступ к файлу с паролем: SYSTEM, администраторы и текущий пользователь.
    /// Только Windows: на Unix файл создаётся закрытым сразу.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static bool Protect(string path)
    {
        try
        {
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            var args = new List<string>
            {
                path, "/inheritance:r",
                "/grant:r", "*S-1-5-18:(F)",     // SYSTEM
                "/grant:r", "*S-1-5-32-544:(F)"  // Администраторы
            };
            if (user is not null && user.Value is not ("S-1-5-18" or "S-1-5-32-544"))
            {
                args.Add("/grant:r");
                args.Add($"*{user.Value}:(F)");
            }
            var info = new System.Diagnostics.ProcessStartInfo("icacls.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var p = System.Diagnostics.Process.Start(info);
            if (p is null || !p.WaitForExit(5000))
            {
                try { p?.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Случайный пароль без похожих букв: записывается в файл при создании.</summary>
    private static string GeneratedPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
        return new string(chars);
    }

    public static void Apply(SqliteConnection c)
    {
        if (c.Long("SELECT COUNT(*) FROM users") > 0) return;

        var today = DateTime.Today;
        string D(int offset) => today.AddDays(offset).ToString("yyyy-MM-dd");
        string Stamp(int offset) => today.AddDays(offset).ToString("yyyy-MM-dd") + " " + DateTime.Now.ToString("HH:mm:ss");
        const string P = "trener2026", S = "uchenik2026", R = "roditel2026";

        long AddUser(string role, string name, string login, string pass, string phone = "", string email = "", string note = "")
        {
            var (hash, salt) = AuthService.HashPassword(pass);
            return c.Insert("users", new Dictionary<string, object?>
            {
                ["role"] = role, ["full_name"] = name, ["login"] = login,
                ["phone"] = phone, ["email"] = email, ["password_hash"] = hash,
                ["password_salt"] = salt, ["active"] = 1, ["note"] = note,
                ["created_at"] = Stamp(-200)
            });
        }

        // ---------- направления и площадки ----------
        long Dir(string name, string color, string desc) =>
            c.Insert("directions", new Dictionary<string, object?> { ["name"] = name, ["color"] = color, ["description"] = desc });
        var dBreak = Dir("Breaking", "#FF4B2B", "Брейк-данс: фризы, топрок, павермув, баттлы");
        var dDrum = Dir("Drumming", "#FFC44B", "Ударное искусство: акустическая установка, рудименты, грув");
        var dHeels = Dir("High heels", "#C86BFF", "Хореография на каблуках: пластика, подача, уверенность");
        var dGraff = Dir("Цифровое граффити", "#4BD7FF", "Скетчинг, леттеринг, цифровая иллюстрация");

        long Loc(string name, string city, string address) =>
            c.Insert("locations", new Dictionary<string, object?> { ["name"] = name, ["city"] = city, ["address"] = address });
        var lPushkino = Loc("Пушкино · Институтская", "Пушкино", "ул. Институтская, 12");
        var lNaberezhnaya = Loc("Пушкино · Набережная", "Пушкино", "ул. Набережная, 35, к5");
        var lIvanteevka = Loc("Ивантеевка · Библиотека", "Ивантеевка", "Центральный пр-д, 1");
        Loc("Лесные Поляны", "Лесные Поляны", "ул. Центральная, 2");

        // ---------- владелец и преподаватели ----------
        var owner = AddUser("owner", "Александр Кравцов", "owner", "triada2026", "+7 (977) 930-30-06", "owner@triada.local", "Владелец школы");

        long Trainer(string name, string login, string spec, string payType, double payValue, string phone, string bio)
        {
            var id = AddUser("trainer", name, login, P, phone);
            c.Insert("trainers", new Dictionary<string, object?>
            {
                ["user_id"] = id, ["specialization"] = spec, ["pay_type"] = payType,
                ["pay_value"] = payValue, ["hired_on"] = D(-420), ["bio"] = bio
            });
            return id;
        }

        var tKiselev = Trainer("Кирилл Киселев", "kiselev", "Drumming · Цифровое граффити", "percent", 40, "+7 (916) 200-11-22", "Барабанщик, преподаватель ударных, художник");
        var tKlimchenko = Trainer("Александр Климченко", "klimchenko", "Breaking", "per_lesson", 900, "+7 (916) 200-33-44", "Брейкер, судья баттлов, преподаватель начинающих");
        var tBlago = Trainer("Александра Благосклонная", "blagosklonnaya", "High heels", "percent", 35, "+7 (916) 200-55-66", "Хореограф, педагог по High heels");
        var tScherbakov = Trainer("Виталий Щербаков", "scherbakov", "Breaking", "percent", 30, "+7 (916) 200-77-88", "Брейкинг, продолжающие группы, постановки");

        // ---------- ученики ----------
        long Student(string name, string login, string birth, string phone = "")
        {
            var id = AddUser("student", name, login, S, phone);
            c.Insert("students", new Dictionary<string, object?>
            {
                ["user_id"] = id, ["birth_date"] = birth, ["source"] = "VK", ["status"] = "active"
            });
            return id;
        }

        var sArisha = Student("Ариша Агеева", "ageeva", "2012-04-18");
        var sMatvey = Student("Матвей Агеев", "ageev", "2013-09-02");
        var sPolina = Student("Полина Соколова", "sokolova", "2010-01-25");
        var sTimur = Student("Тимур Волков", "volkov", "2011-06-14");
        var sSofia = Student("София Лебедева", "lebedeva", "2009-11-30");
        var sDanila = Student("Данила Морозов", "morozov", "2008-03-07");
        var sKira = Student("Кира Новикова", "novikova", "2012-12-11");
        var sLev = Student("Лев Зайцев", "zajcev", "2013-02-20");
        var sMia = Student("Мия Павлова", "pavlova", "2011-08-05");
        var sArtem = Student("Артём Егоров", "egorov", "2010-10-19");

        // ---------- родители ----------
        long Parent(string name, string login, string relation, params long[] children)
        {
            var id = AddUser("parent", name, login, R);
            foreach (var child in children)
                c.Insert("parent_links", new Dictionary<string, object?>
                {
                    ["parent_id"] = id, ["student_id"] = child, ["relation"] = relation
                });
            return id;
        }

        Parent("Ольга Агеева", "parent1", "мама", sArisha, sMatvey);
        Parent("Дмитрий Соколов", "parent2", "папа", sPolina);
        Parent("Елена Волкова", "parent3", "мама", sTimur);

        // ---------- группы ----------
        long Group(string name, long dir, long trainer, long loc, string level, int cap, string note) =>
            c.Insert("groups", new Dictionary<string, object?>
            {
                ["name"] = name, ["direction_id"] = dir, ["trainer_id"] = trainer,
                ["location_id"] = loc, ["level"] = level, ["capacity"] = cap, ["note"] = note
            });

        var gBreakStart = Group("Breaking · начинающие", dBreak, tKlimchenko, lPushkino, "Начинающие", 15, "Среда 17:30");
        var gBreakPro = Group("Breaking · продолжающие", dBreak, tScherbakov, lPushkino, "Продолжающие", 12, "Понедельник 19:00");
        var gDrumStart = Group("Drumming · начинающие", dDrum, tKiselev, lIvanteevka, "Начинающие", 8, "Четверг 17:30");
        var gDrumPro = Group("Drumming · продолжающие", dDrum, tKiselev, lIvanteevka, "Продолжающие", 8, "Четверг 18:30");
        var gHeels = Group("High heels", dHeels, tBlago, lNaberezhnaya, "Все уровни", 14, "Вторник 16:00");
        var gDrumSolo = Group("Drumming · индивидуально", dDrum, tKiselev, lPushkino, "Индивидуально", 1, "Суббота 12:00");
        var gGraff = Group("Цифровое граффити", dGraff, tKiselev, lNaberezhnaya, "Все уровни", 10, "Четверг 18:00");

        void Enroll(long student, long group, int startedDaysAgo)
            => c.Insert("enrollments", new Dictionary<string, object?>
            {
                ["student_id"] = student, ["group_id"] = group, ["started_on"] = D(-startedDaysAgo), ["active"] = 1
            });

        Enroll(sArisha, gBreakStart, 60); Enroll(sTimur, gBreakStart, 40); Enroll(sArtem, gBreakStart, 20);
        Enroll(sDanila, gBreakPro, 90);
        Enroll(sMatvey, gDrumStart, 50); Enroll(sLev, gDrumStart, 30);
        Enroll(sSofia, gDrumPro, 120);
        Enroll(sPolina, gHeels, 70); Enroll(sKira, gHeels, 25);
        Enroll(sMia, gGraff, 35);

        // ---------- тарифы ----------
        long Tariff(string name, long? dir, string kind, double price, int lessons, int days, string desc) =>
            c.Insert("tariffs", new Dictionary<string, object?>
            {
                ["name"] = name, ["direction_id"] = dir, ["kind"] = kind, ["price"] = price,
                ["lessons_count"] = lessons, ["duration_days"] = days, ["description"] = desc
            });

        Tariff("Пробное занятие", null, "trial", 0, 1, 7, "Первое знакомство со школой — бесплатно");
        var tfSingle = Tariff("Разовое занятие", null, "single", 700, 1, 1, "Без абонемента");
        var tf8 = Tariff("Абонемент 8 занятий", null, "lessons", 4800, 8, 60, "Действует 2 месяца, 8 занятий");
        var tf12 = Tariff("Абонемент 12 занятий", null, "lessons", 6600, 12, 90, "Действует 3 месяца, 12 занятий");
        var tfMonth = Tariff("Безлимит · месяц", null, "monthly", 5500, 0, 30, "Неограниченное количество занятий в течение 30 дней");
        Tariff("Индивидуальное занятие · Drumming", dDrum, "single", 1600, 1, 1, "Персональное занятие с преподавателем");

        // ---------- абонементы ----------
        long Sub(long student, long tariff, int purchasedAgo, int startedAgo, int endsIn, int total, int left, double price, double paid, string status = "active")
        {
            return c.Insert("subscriptions", new Dictionary<string, object?>
            {
                ["student_id"] = student, ["tariff_id"] = tariff, ["purchased_on"] = D(-purchasedAgo),
                ["starts_on"] = D(-startedAgo), ["ends_on"] = D(endsIn), ["lessons_total"] = total,
                ["lessons_left"] = left, ["price"] = price, ["amount_paid"] = paid, ["status"] = status,
                ["created_by"] = owner, ["created_at"] = Stamp(-purchasedAgo)
            });
        }

        var subArisha = Sub(sArisha, tf8, 20, 20, 40, 8, 5, 4800, 4800);
        var subMatvey = Sub(sMatvey, tf8, 25, 25, 35, 8, 6, 4800, 4800);
        var subPolina = Sub(sPolina, tfMonth, 12, 12, 18, 0, 0, 5500, 5500);
        var subTimur = Sub(sTimur, tf8, 30, 30, 30, 8, 3, 4800, 3000);
        var subSofia = Sub(sSofia, tf12, 10, 10, 80, 12, 9, 6600, 6600);
        var subDanila = Sub(sDanila, tf8, 45, 45, 15, 8, 2, 4800, 4800);
        var subKira = Sub(sKira, tfMonth, 40, 40, -10, 0, 0, 5500, 5500, "finished");
        var subLev = Sub(sLev, tf8, 5, 5, 55, 8, 8, 4800, 0);
        var subMia = Sub(sMia, tfSingle, 12, 12, 1, 1, 0, 700, 700, "finished");

        // ---------- расписание (регулярные слоты) ----------
        long Slot(long group, long trainer, long loc, int weekday, string time, int dur)
            => c.Insert("schedule_slots", new Dictionary<string, object?>
            {
                ["group_id"] = group, ["trainer_id"] = trainer, ["location_id"] = loc,
                ["weekday"] = weekday, ["start_time"] = time, ["duration_min"] = dur,
                ["valid_from"] = D(-60), ["valid_to"] = "", ["active"] = 1
            });

        var slots = new List<(long Id, long Group, long Trainer, long Loc, int Weekday, string Time, int Dur)>
        {
            (Slot(gBreakStart, tKlimchenko, lPushkino, 2, "17:30", 90), gBreakStart, tKlimchenko, lPushkino, 2, "17:30", 90),
            (Slot(gBreakPro, tScherbakov, lPushkino, 0, "19:00", 90), gBreakPro, tScherbakov, lPushkino, 0, "19:00", 90),
            (Slot(gDrumStart, tKiselev, lIvanteevka, 3, "17:30", 60), gDrumStart, tKiselev, lIvanteevka, 3, "17:30", 60),
            (Slot(gDrumPro, tKiselev, lIvanteevka, 3, "18:30", 90), gDrumPro, tKiselev, lIvanteevka, 3, "18:30", 90),
            (Slot(gHeels, tBlago, lNaberezhnaya, 1, "16:00", 60), gHeels, tBlago, lNaberezhnaya, 1, "16:00", 60),
            (Slot(gDrumSolo, tKiselev, lPushkino, 5, "12:00", 60), gDrumSolo, tKiselev, lPushkino, 5, "12:00", 60),
            (Slot(gGraff, tKiselev, lNaberezhnaya, 3, "18:00", 60), gGraff, tKiselev, lNaberezhnaya, 3, "18:00", 60)
        };

        // ---------- занятия на 4 недели назад и 3 недели вперёд ----------
        var studentsByGroup = new Dictionary<long, List<long>>
        {
            [gBreakStart] = new() { sArisha, sTimur, sArtem },
            [gBreakPro] = new() { sDanila },
            [gDrumStart] = new() { sMatvey, sLev },
            [gDrumPro] = new() { sSofia },
            [gHeels] = new() { sPolina, sKira },
            [gGraff] = new() { sMia }
        };
        var subByStudent = new Dictionary<long, long>
        {
            [sArisha] = subArisha, [sMatvey] = subMatvey, [sPolina] = subPolina, [sTimur] = subTimur,
            [sSofia] = subSofia, [sDanila] = subDanila, [sKira] = subKira, [sLev] = subLev, [sMia] = subMia
        };
        var topics = new[] { "Разминка и база", "Отработка связки", "Ритмический рисунок", "Работа в парах", "Импровизация", "Силовая часть", "Постановка к концерту" };
        var rnd = new Random(1988);

        for (var offset = -28; offset <= 21; offset++)
        {
            var day = today.AddDays(offset);
            foreach (var slot in slots)
            {
                if (((int)day.DayOfWeek + 6) % 7 != slot.Weekday) continue;
                var startsAt = day.ToString("yyyy-MM-dd") + "T" + slot.Time;
                var status = offset < 0 ? "done" : "planned";
                var topic = offset < 0 ? topics[rnd.Next(topics.Length)] : "";
                var lessonId = c.Insert("lessons", new Dictionary<string, object?>
                {
                    ["group_id"] = slot.Group, ["slot_id"] = slot.Id, ["trainer_id"] = slot.Trainer,
                    ["location_id"] = slot.Loc, ["starts_at"] = startsAt, ["duration_min"] = slot.Dur,
                    ["topic"] = topic, ["status"] = status, ["created_by"] = owner, ["created_at"] = Stamp(-35)
                });

                if (offset >= 0) continue;
                if (!studentsByGroup.TryGetValue(slot.Group, out var list)) continue;
                foreach (var student in list)
                {
                    var roll = rnd.Next(100);
                    var att = roll < 82 ? "present" : roll < 91 ? "late" : roll < 97 ? "absent" : "excused";
                    subByStudent.TryGetValue(student, out var subId);
                    c.Insert("attendance", new Dictionary<string, object?>
                    {
                        ["lesson_id"] = lessonId, ["student_id"] = student, ["status"] = att,
                        ["subscription_id"] = subId == 0 ? null : subId, ["marked_by"] = slot.Trainer,
                        ["marked_at"] = startsAt.Replace("T", " ") + ":00"
                    });
                }
            }
        }

        // ---------- платежи ----------
        void Pay(long student, long? sub, double amount, string method, int daysAgo, string purpose, string comment = "")
            => c.Insert("payments", new Dictionary<string, object?>
            {
                ["student_id"] = student, ["subscription_id"] = sub, ["amount"] = amount,
                ["method"] = method, ["paid_on"] = D(-daysAgo), ["purpose"] = purpose,
                ["comment"] = comment, ["received_by"] = owner, ["created_at"] = Stamp(-daysAgo)
            });

        Pay(sArisha, subArisha, 4800, "transfer", 20, "Абонемент 8 занятий", "СБП");
        Pay(sMatvey, subMatvey, 4800, "card", 25, "Абонемент 8 занятий");
        Pay(sPolina, subPolina, 5500, "cash", 4, "Безлимит · месяц");
        Pay(sTimur, subTimur, 3000, "transfer", 30, "Абонемент 8 занятий", "Частичная оплата, остаток 1800");
        Pay(sSofia, subSofia, 6600, "card", 10, "Абонемент 12 занятий");
        Pay(sDanila, subDanila, 4800, "cash", 45, "Абонемент 8 занятий");
        Pay(sKira, subKira, 5500, "transfer", 40, "Безлимит · месяц");
        Pay(sKira, null, 4800, "card", 1, "Абонемент 8 занятий", "Продление");
        Pay(sMia, subMia, 700, "cash", 2, "Разовое занятие");

        // ---------- начисления и заявки на оплату ----------
        c.Insert("invoices", new Dictionary<string, object?>
        {
            ["student_id"] = sLev, ["subscription_id"] = null, ["title"] = "Форма школы · футболка",
            ["amount"] = 2500, ["due_on"] = D(5), ["status"] = "open", ["created_by"] = owner, ["created_at"] = Stamp(-5)
        });
        c.Insert("payment_requests", new Dictionary<string, object?>
        {
            ["student_id"] = sLev, ["created_by"] = sLev, ["amount"] = 4800, ["subscription_id"] = subLev,
            ["method"] = "transfer", ["comment"] = "Перевёл по СБП, жду подтверждения",
            ["status"] = "new", ["created_at"] = Stamp(-1)
        });

        // ---------- расходы ----------
        void Exp(string category, string title, double amount, int daysAgo, long? loc = null, long? trainer = null, string comment = "")
            => c.Insert("expenses", new Dictionary<string, object?>
            {
                ["category"] = category, ["title"] = title, ["amount"] = amount, ["spent_on"] = D(-daysAgo),
                ["location_id"] = loc, ["trainer_id"] = trainer, ["comment"] = comment,
                ["created_by"] = owner, ["created_at"] = Stamp(-daysAgo)
            });

        Exp("rent", "Аренда зала · Пушкино Институтская", 45000, 5, lPushkino);
        Exp("rent", "Аренда студии · Набережная", 30000, 5, lNaberezhnaya);
        Exp("rent", "Аренда · Ивантеевка", 18000, 5, lIvanteevka);
        Exp("equipment", "Барабанные палочки и пластик", 12500, 14);
        Exp("repair", "Ремонт пружин для баттлов", 8000, 9);
        Exp("marketing", "Продвижение набора в VK", 6000, 7);
        Exp("salary", "Зарплата преподавателя · Киселев К.", 40000, 3, null, tKiselev, "Расчёт за прошлый месяц");

        // ---------- объявления ----------
        void Announce(string title, string body, string audience, int pinned, long? group = null)
            => c.Insert("announcements", new Dictionary<string, object?>
            {
                ["title"] = title, ["body"] = body, ["audience"] = audience, ["group_id"] = group,
                ["pinned"] = pinned, ["created_by"] = owner, ["created_at"] = Stamp(-2)
            });

        Announce("Отчётный концерт · 20 декабря",
            "Готовим большой отчётный концерт: Breaking + Drumming. Репетиции по субботам в 14:00 в Пушкино. Участие для всех групп, кто ходит регулярно.",
            "all", 1);
        Announce("Набор в High heels",
            "Открыт набор в группу High heels (вторник 16:00, Набережная 35). Осталось 3 места — приводите подруг.",
            "students", 0);
        Announce("Работа в праздники",
            "9 и 10 января занятий нет. Все пропущенные занятия переносятся, абонементы продлеваются автоматически.",
            "trainers", 0);
    }
}
