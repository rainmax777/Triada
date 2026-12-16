using System.Text.Json;
using System.Text.RegularExpressions;

namespace Triada.Api;

/// <summary>
/// Вид интерфейса пользователя: значок приложения, цветовая тема и свои цвета.
/// Хранится в users.ui_prefs строкой JSON; сервер проверяет значения по спискам.
/// </summary>
public static class UiPrefs
{
    public const string DefaultIcon = "emblem";
    public const string DefaultAccent = "#f2f2f2";
    public const string DefaultBg = "#0b0b0b";

    public static readonly string[] Icons = { "triada", "star", "note", "flame", "bolt", "moon", "emblem" };
    private static readonly string[] Themes = { "mono", "triada", "ocean", "forest", "sunset", "gold", "light", "custom" };

    public static bool IsIcon(string? value)
        => Array.IndexOf(Icons, (value ?? "").Trim().ToLowerInvariant()) >= 0;

    /// <summary>Значок и фон из сохранённой строки ui_prefs; null — если значок не задан.</summary>
    public static (string? Icon, string Bg) Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, DefaultBg);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, DefaultBg);
            var root = doc.RootElement;
            var icon = root.TryGetProperty("icon", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            var bg = root.TryGetProperty("bg", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            return (IsIcon(icon) ? icon!.Trim().ToLowerInvariant() : null, Color(bg, DefaultBg));
        }
        catch { return (null, DefaultBg); }
    }

    public static string Normalize(string? icon, string? theme, string? accent, string? bg)
    {
        icon = (icon ?? "").Trim().ToLowerInvariant();
        if (Array.IndexOf(Icons, icon) < 0) icon = DefaultIcon;
        theme = (theme ?? "").Trim().ToLowerInvariant();
        if (Array.IndexOf(Themes, theme) < 0) theme = Themes[0];
        return JsonSerializer.Serialize(new
        {
            icon,
            theme,
            accent = Color(accent, DefaultAccent),
            bg = Color(bg, DefaultBg)
        });
    }

    private static string Color(string? value, string fallback)
    {
        value = (value ?? "").Trim();
        return Regex.IsMatch(value, "^#[0-9a-fA-F]{6}$") ? value.ToLowerInvariant() : fallback;
    }
}
