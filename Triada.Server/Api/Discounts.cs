using System.Globalization;
using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Скидки на абонементы. Индивидуальная скидка задаётся вручную (5–100% с шагом 5),
/// автоматическая начисляется только при своевременном продлении после нескольких
/// полностью оплаченных абонементов. Параметры задаются в настройках школы.
/// </summary>
public static class Discounts
{
    public const double AutomaticPercent = 5;

    public sealed record DiscountSettings(bool Enabled, double Percent, int MinPaid, int WindowDays, int GraceDays);

    public static DiscountSettings Load(SqliteConnection c)
    {
        var values = c.Rows("SELECT key, value FROM settings WHERE key LIKE 'auto_discount_%'")
            .ToDictionary(r => (string)r["key"]!, r => (string?)r["value"] ?? "");
        double Number(string key, double fallback) =>
            double.TryParse(values.GetValueOrDefault(key), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : fallback;
        int Whole(string key, int fallback) =>
            int.TryParse(values.GetValueOrDefault(key), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : fallback;
        var percent = Math.Clamp(Number("auto_discount_percent", AutomaticPercent), 1, 100);
        return new DiscountSettings(
            !values.TryGetValue("auto_discount_enabled", out var enabled) || enabled != "0",
            percent,
            Math.Max(1, Whole("auto_discount_min_paid", 2)),
            Math.Max(1, Whole("auto_discount_window_days", 180)),
            Math.Max(0, Whole("auto_discount_grace_days", 7)));
    }
    public const string Individual = "individual";
    public const string Automatic = "automatic";

    public static bool IsValidIndividual(double percent)
        => percent == 0 || (percent >= 5 && percent <= 100 && Math.Abs(percent / 5 - Math.Round(percent / 5)) < 0.0001);

    public static double FinalPrice(double basePrice, double percent)
        => Math.Round(Math.Max(0, basePrice) * (1 - percent / 100), 2, MidpointRounding.AwayFromZero);

    public static (double BasePrice, double Percent, string Type) Resolve(
        SqliteConnection c, long studentId, string startsOn, long? tariffId, double basePrice, double individualPercent)
    {
        if (individualPercent > 0)
            return (Math.Round(basePrice, 2), individualPercent, Individual);

        var config = Load(c);
        return IsAutomaticEligible(c, studentId, startsOn, tariffId, config)
            ? (Math.Round(basePrice, 2), config.Percent, Automatic)
            : (Math.Round(basePrice, 2), 0, "");
    }

    /// <summary>
    /// Автоматическая скидка: предыдущий абонемент полностью оплачен, новый начинается
    /// не позже льготного срока после его окончания, а за окно до нового абонемента
    /// было достаточно полностью оплаченных абонементов.
    /// </summary>
    public static bool IsAutomaticEligible(SqliteConnection c, long studentId, string startsOn, long? tariffId,
        DiscountSettings? settings = null)
    {
        settings ??= Load(c);
        if (!settings.Enabled) return false;
        if (tariffId is null) return false;
        var tariff = c.Row("SELECT kind, price FROM tariffs WHERE id=@id AND active=1", ("@id", tariffId));
        if (tariff is null) return false;
        var kind = (string)tariff["kind"]!;
        if (kind is not ("lessons" or "monthly")) return false;

        if (!DateTime.TryParse(startsOn, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            return false;

        var previous = c.Row("""
            SELECT id, price, amount_paid, ends_on
            FROM subscriptions
            WHERE student_id=@student AND status IN ('active','finished','frozen')
              AND tariff_id IN (SELECT id FROM tariffs WHERE kind IN ('lessons','monthly'))
              AND date(ends_on) <= date(@start)
            ORDER BY date(ends_on) DESC, id DESC
            LIMIT 1
            """, ("@student", studentId), ("@start", start.ToString("yyyy-MM-dd")));
        if (previous is null) return false;

        var previousPrice = Convert.ToDouble(previous["price"]);
        var previousPaid = Convert.ToDouble(previous["amount_paid"]);
        if (previousPrice <= 0 || previousPaid + 0.01 < previousPrice) return false;

        if (!DateTime.TryParse((string?)previous["ends_on"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var previousEnd))
            return false;
        if (previousEnd.Date < start.Date.AddDays(-settings.GraceDays)) return false;

        // Если оплата проводилась через кассу, она должна быть не позже трёх дней после окончания.
        // Ручная корректировка amount_paid без платежа не блокирует скидку.
        var lastPaid = c.Scalar("SELECT MAX(paid_on) FROM payments WHERE subscription_id=@id",
            ("@id", previous["id"]));
        if (lastPaid is string paidOn &&
            DateTime.TryParse(paidOn, CultureInfo.InvariantCulture, DateTimeStyles.None, out var paidDate) &&
            paidDate.Date > previousEnd.Date.AddDays(3))
            return false;

        var regular = c.Long("""
            SELECT COUNT(*)
            FROM subscriptions
            WHERE student_id=@student
              AND status IN ('active','finished','frozen')
              AND tariff_id IN (SELECT id FROM tariffs WHERE kind IN ('lessons','monthly'))
              AND price > 0
              AND amount_paid + 0.01 >= price
              AND date(starts_on) >= date(@from)
              AND date(starts_on) < date(@start)
            """, ("@student", studentId), ("@from", start.AddDays(-settings.WindowDays).ToString("yyyy-MM-dd")),
            ("@start", start.ToString("yyyy-MM-dd")));

        return regular >= settings.MinPaid;
    }
}
