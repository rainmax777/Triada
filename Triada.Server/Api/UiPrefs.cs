using System.Text.Json;
using System.Text.RegularExpressions;

namespace Triada.Api;

/// <summary>
/// Вид интерфейса пользователя: значок приложения, цветовая тема и свои цвета.
/// Хранится в users.ui_prefs строкой JSON; сервер проверяет значения по спискам.
/// </summary>
public static class UiPrefs
{
    public const string DefaultAccent = "#ff4b2b";
    public const string DefaultBg = "#0a0a0d";

    private static readonly string[] Icons = { "triada", "star", "note", "flame", "bolt", "moon", "emblem" };
    private static readonly string[] Themes = { "triada", "ocean", "forest", "sunset", "gold", "light", "custom" };

    public static string Normalize(string? icon, string? theme, string? accent, string? bg)
    {
        icon = (icon ?? "").Trim().ToLowerInvariant();
        if (Array.IndexOf(Icons, icon) < 0) icon = Icons[0];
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
