using System.Text.Json;
using System.Text.RegularExpressions;

namespace Triada.Api;

/// <summary>
/// Манифест PWA: значок берётся из профиля пользователя, а без выбранного
/// значка (и без входа) — эмблема школы. Готовые PNG-значки лежат в wwwroot/icons/pwa.
/// </summary>
public static class PwaApi
{
    private static readonly Regex HexColor = new("^#?[0-9a-fA-F]{6}$", RegexOptions.Compiled);

    public static void Map(WebApplication app)
    {
        app.MapGet("/manifest.webmanifest", (HttpContext ctx) =>
        {
            var stored = UiPrefs.Read(ctx.User()?.UiPrefs);
            var q = ctx.Request.Query;
            var icon = PickIcon(q["i"].ToString(), stored.Icon);
            var bg = PickColor(q["b"].ToString(), stored.Bg);

            string IconUrl(int size, bool maskable = false) => maskable
                ? $"/icons/pwa/{icon}-maskable-512.png"
                : $"/icons/pwa/{icon}-{size}.png";

            var manifest = new
            {
                name = "ТриадА · школа танцев и ударного искусства",
                short_name = "ТриадА",
                description = "Расписание, абонементы и оплата занятий школы ТриадА",
                lang = "ru",
                id = "/",
                start_url = "/",
                scope = "/",
                shortcuts = new object[]
                {
                    new { name = "Расписание", url = "/#/me-schedule", description = "Ближайшие занятия" },
                    new { name = "Абонемент", url = "/#/me-subscriptions", description = "Остаток и срок абонемента" },
                    new { name = "Оплата", url = "/#/me-payments", description = "Оплатить занятия" }
                },
                display = "standalone",
                orientation = "portrait-primary",
                background_color = bg,
                theme_color = bg,
                icons = new object[]
                {
                    new { src = IconUrl(192), sizes = "192x192", type = "image/png", purpose = "any" },
                    new { src = IconUrl(512), sizes = "512x512", type = "image/png", purpose = "any" },
                    new { src = IconUrl(512, maskable: true), sizes = "512x512", type = "image/png", purpose = "maskable" }
                }
            };
            ctx.Response.Headers.CacheControl = "no-store";
            var json = JsonSerializer.Serialize(manifest, Api.Json);
            return Results.Text(json, "application/manifest+json; charset=utf-8");
        });
    }

    private static string PickIcon(string? queryValue, string? storedValue)
    {
        var q = (queryValue ?? "").Trim().ToLowerInvariant();
        if (UiPrefs.IsIcon(q)) return q;
        var s = (storedValue ?? "").Trim().ToLowerInvariant();
        return UiPrefs.IsIcon(s) ? s : UiPrefs.DefaultIcon;
    }

    private static string PickColor(string? value, string fallback)
    {
        value = (value ?? "").Trim();
        if (!HexColor.IsMatch(value)) return fallback;
        return (value.StartsWith('#') ? value : "#" + value).ToLowerInvariant();
    }
}
