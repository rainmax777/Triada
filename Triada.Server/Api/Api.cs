using System.Text.Json;
using Triada.Auth;

namespace Triada.Api;

public static class Api
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static IResult Ok(object? data) => Results.Json(data, Json);
    public static IResult Fail(string message, int status = 400) =>
        Results.Json(new { error = message }, Json, statusCode: status);

    public static CurrentUser? User(this HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<AuthService>().FromContext(ctx);

    public static CurrentUser Require(this HttpContext ctx, params string[] roles)
    {
        var user = RequireSession(ctx, roles);
        // с временным паролем работать нельзя, пока пользователь его не сменил;
        // исключения для разработчика нет — выданный ему пароль тоже временный
        if (user.MustChangePassword)
            throw new ApiException("Сначала смените временный пароль", 403);
        return user;
    }

    /// <summary>Проверка сессии и роли без запрета на работу с временным паролем.</summary>
    public static CurrentUser RequireSession(this HttpContext ctx, params string[] roles)
    {
        var user = ctx.User();
        if (user is null) throw new ApiException("Нужно войти в систему", 401);
        // разработчику разделы доступны для просмотра, а суммы скрываются в ответах
        if (user.IsDeveloper) return user;
        // Иерархия ролей задана в одном месте (CurrentUser.InRole): владелец может
        // всё, администратор — то же, что преподаватель. Маршруты не должны
        // перечислять роль администратора вручную — иначе один из них снова
        // вернёт 403, как было в «Моих учениках».
        if (roles.Length > 0 && !roles.Any(user.InRole))
        {
            // владелец может выдать администратору отдельный раздел в карточке
            // сотрудника («Права»): маршрут пускает по этому праву
            var section = Permissions.ForPath(ctx.Request.Path);
            if (!(user.IsAdmin && section is not null && user.Can(section)))
                throw new ApiException("Недостаточно прав", 403);
        }
        return user;
    }

    /// <summary>
    /// Право разработчика на запись выдаётся не списком путей, а явной меткой на
    /// самом маршруте: вход, обращения об ошибках, обновление и откат сборки,
    /// копии и восстановление базы. Новый маршрут без метки для записи закрыт,
    /// поэтому школьные данные и выгрузки остаются недоступны.
    /// </summary>
    public sealed class DeveloperWriteAttribute : Attribute { }

    /// <summary>Пометить маршрут обслуживания как доступный разработчику на запись.</summary>
    public static TBuilder AllowDeveloperWrite<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new DeveloperWriteAttribute());

    /// <summary>Можно ли разработчику писать в выбранный маршрут.</summary>
    public static bool IsDeveloperWriteAllowed(HttpContext ctx)
        => ctx.GetEndpoint()?.Metadata.GetMetadata<DeveloperWriteAttribute>() is not null;

    /// <summary>
    /// Выгрузки базы, копий и Excel: разработчику они запрещены, даже когда он
    /// читает школьные данные. Право выдаётся маршруту, а не роли.
    /// </summary>
    public static CurrentUser RequireExport(this HttpContext ctx, params string[] roles)
    {
        var user = RequireSession(ctx, roles);
        if (user.IsDeveloper && !user.Can("dev.exports"))
            throw new ApiException("Режим разработчика: выгрузка данных запрещена", 403);
        return user;
    }

    public static async Task<Dictionary<string, JsonElement>> Body(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType()) throw new ApiException("Ожидается JSON", 415);
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var d = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in doc.RootElement.EnumerateObject()) d[p.Name] = p.Value.Clone();
            return d;
        }
        catch (JsonException)
        {
            throw new ApiException("Некорректный JSON", 400);
        }
    }

    public static string Str(this Dictionary<string, JsonElement> d, string key, string fallback = "")
        => d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    public static string? StrOrNull(this Dictionary<string, JsonElement> d, string key)
        => d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static long Lng(this Dictionary<string, JsonElement> d, string key, long fallback = 0)
    {
        if (!d.TryGetValue(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt64(out var l) => l,
            JsonValueKind.String when long.TryParse(v.GetString(), out var p) => p,
            _ => fallback
        };
    }

    public static long? LngOrNull(this Dictionary<string, JsonElement> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v.ValueKind is JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l > 0 ? l : null;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var p)) return p > 0 ? p : null;
        return null;
    }

    public static double Dbl(this Dictionary<string, JsonElement> d, string key, double fallback = 0)
    {
        if (!d.TryGetValue(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetDouble(out var x) => x,
            JsonValueKind.String when double.TryParse(v.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var x) => x,
            _ => fallback
        };
    }

    public static bool Bool(this Dictionary<string, JsonElement> d, string key, bool fallback = false)
    {
        if (!d.TryGetValue(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.TryGetInt64(out var l) && l != 0,
            _ => fallback
        };
    }

    public static object? ToDb(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.Null => null,
        _ => e.GetRawText()
    };

    public static long? AsId(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number when e.TryGetInt64(out var l) && l > 0 => l,
        JsonValueKind.String when long.TryParse(e.GetString(), out var p) && p > 0 => p,
        _ => null
    };

    /// <summary>Телефон в режиме разработчика: видны только последние 4 цифры.</summary>
    public static string MaskPhone(string? value)
    {
        var digits = new string((value ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length == 0) return "";
        return "•••• " + (digits.Length > 4 ? digits[^4..] : digits);
    }

    /// <summary>Email в режиме разработчика: видно начало адреса и домен.</summary>
    public static string MaskEmail(string? value)
    {
        var email = (value ?? "").Trim();
        var at = email.IndexOf('@');
        return at > 0 && at < email.Length - 1 ? email[0] + "•••" + email[at..] : "•••";
    }

    /// <summary>Свободный текст с персональными данными (адрес, медицинская заметка).</summary>
    public static string MaskText(string? value) => string.IsNullOrWhiteSpace(value) ? "" : "•••";

    /// <summary>
    /// Скрывает контакты человека в ответе разработчику: телефон, email и
    /// телефоны родителей, которые приходят строкой «Имя · телефон; …».
    /// </summary>
    public static void MaskContacts(Dictionary<string, object?> row)
    {
        foreach (var key in row.Keys.ToList())
        {
            if (key.EndsWith("phone", StringComparison.OrdinalIgnoreCase))
                row[key] = MaskPhone(Convert.ToString(row[key]));
            else if (key.EndsWith("email", StringComparison.OrdinalIgnoreCase))
                row[key] = MaskEmail(Convert.ToString(row[key]));
            else if (key == "parents")
                row[key] = MaskParentList(Convert.ToString(row[key]));
        }
    }

    /// <summary>Список «Имя · телефон; …»: телефоны родителей тоже скрываются.</summary>
    public static string MaskParentList(string? value)
    {
        var items = (value ?? "").Split("; ", StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < items.Length; i++)
        {
            var cut = items[i].LastIndexOf(" · ", StringComparison.Ordinal);
            if (cut > 0) items[i] = items[i][..(cut + 3)] + MaskPhone(items[i][(cut + 3)..]);
        }
        return string.Join("; ", items);
    }

    /// <summary>Контакты и данные ученика: адрес и медицинская заметка.</summary>
    public static void MaskPersonal(Dictionary<string, object?> row)
    {
        MaskContacts(row);
        MaskTextFields(row);
    }

    /// <summary>
    /// Строка ответа разработчику: контакты и личные данные скрыты, если владелец
    /// не открыл соответствующее право в его карточке.
    /// </summary>
    public static Dictionary<string, object?> MaskFor(CurrentUser user, Dictionary<string, object?> row)
    {
        MaskForUser(user, row, personal: false);
        return row;
    }

    /// <summary>Строки ответа: у разработчика из них убираются контакты.</summary>
    public static List<Dictionary<string, object?>> MaskFor(CurrentUser user,
        List<Dictionary<string, object?>> rows)
    {
        foreach (var row in rows) MaskForUser(user, row, personal: false);
        return rows;
    }

    /// <summary>Строка ученика: ещё адрес и медицинская заметка.</summary>
    public static Dictionary<string, object?> MaskPersonal(CurrentUser user, Dictionary<string, object?> row)
    {
        MaskForUser(user, row, personal: true);
        return row;
    }

    /// <summary>
    /// Разработчику без права dev.finance разделы деньги показываются, но цифры в них
    /// скрыты, как конфиденциальная информация: интерфейс остаётся рабочим.
    /// </summary>
    public static bool FinanceHidden(CurrentUser? user) =>
        user is { IsDeveloper: true } && !user.Can("dev.finance");

    /// <summary>Сумма, скрытая в режиме разработчика вместо цифр.</summary>
    public const string HiddenMoney = "•••";

    private static readonly HashSet<string> MoneyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "amount", "price", "base_price", "amount_paid", "debt", "sub_debt", "invoice_debt",
        "total_debt", "debt_total", "tariff_price", "admin_salary", "salary", "pay_value",
        "payments_base", "accrued", "paid", "balance", "income", "expenses", "profit",
        "avg_payment", "unpaid_lessons_amount", "unpaid_amount", "payment_diff",
        "paid_payments", "diff", "revenue", "refunded_amount", "left_amount"
    };

    /// <summary>Суммы в строке ответа: цифры заменяются на «•••».</summary>
    public static void MaskMoney(Dictionary<string, object?> row)
    {
        foreach (var key in row.Keys.ToList())
            if (MoneyKeys.Contains(key) && row[key] is not null) row[key] = HiddenMoney;
    }

    /// <summary>Строки с суммами: у разработчика без dev.finance цифры скрыты.</summary>
    public static List<Dictionary<string, object?>> MaskMoney(CurrentUser user,
        List<Dictionary<string, object?>> rows)
    {
        if (!FinanceHidden(user)) return rows;
        foreach (var row in rows) { MaskMoney(row); MaskNestedMoney(row); }
        return rows;
    }

    /// <summary>
    /// Суммы внутри вложенных строк: абонемент в сводке ученика, платежи в карточке.
    /// Без этого цифры оставались видны разработчику в подобъектах ответа.
    /// </summary>
    private static void MaskNestedMoney(Dictionary<string, object?> row)
    {
        foreach (var key in row.Keys.ToList())
        {
            if (row[key] is Dictionary<string, object?> nested)
            {
                MaskMoney(nested);
                MaskNestedMoney(nested);
            }
            else if (row[key] is List<Dictionary<string, object?>> list)
                foreach (var item in list) { MaskMoney(item); MaskNestedMoney(item); }
        }
    }

    /// <summary>Отдельная сумма в ответе: разработчику без dev.finance — без цифр.</summary>
    public static object Money(CurrentUser user, double value) =>
        FinanceHidden(user) ? HiddenMoney : Math.Round(value, 2);

    private static void MaskForUser(CurrentUser user, Dictionary<string, object?> row, bool personal)
    {
        if (!user.IsDeveloper) return;
        if (!user.Can("dev.contacts")) MaskContacts(row);
        if (personal && !user.Can("dev.personal")) MaskTextFields(row);
        if (FinanceHidden(user)) { MaskMoney(row); MaskNestedMoney(row); }
    }

    private static void MaskTextFields(Dictionary<string, object?> row)
    {
        foreach (var key in new[] { "address", "medical_note" })
            if (row.ContainsKey(key)) row[key] = MaskText(Convert.ToString(row[key]));
    }
}

public sealed class ApiException : Exception
{
    public int Status { get; }
    public ApiException(string message, int status = 400) : base(message) => Status = status;
}
