using Triada.Data;

namespace Triada.Api;

/// <summary>
/// Раздел «Обновления» → сервер обновлений: настройки подключения, проверка фида,
/// ручная и автоматическая установка. Скачивание проверяет SHA256 из фида, установка
/// идёт через UpdateStore (проверка пакета, копия кода и базы, откат при сбое).
/// </summary>
public static class ReleaseApi
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/admin/releases", (HttpContext ctx, Db db, IWebHostEnvironment env) =>
        {
            ctx.Require("owner");
            var dataDir = DataDir(db);
            var settings = ReleaseSettings.Load(dataDir);
            var current = UpdateStore.ReadAppVersion(env.ContentRootPath);
            var latest = settings.Cache.Count > 0 ? ReleaseVersion.Sort(settings.Cache)[0].Version : "";
            return Api.Ok(new
            {
                ok = true,
                current_version = current,
                settings = View(settings),
                latest,
                update_available = ReleaseVersion.Newer(latest, current),
                items = Items(settings),
                changelog = ReleaseChangelog.Text(new ReleaseFeed { Releases = settings.Cache }),
                job = UpdateStore.ReadJob(dataDir)
            });
        });

        app.MapPost("/api/admin/releases/settings", async (HttpContext ctx, Db db) =>
        {
            var user = ctx.Require("owner");
            var body = await Api.Body(ctx);
            var dataDir = DataDir(db);
            var settings = ReleaseSettings.Load(dataDir);

            if (body.ContainsKey("token")) settings.Token = body.Str("token").Trim();
            if (body.ContainsKey("auto_check")) settings.AutoCheck = body.Bool("auto_check", settings.AutoCheck);
            if (body.ContainsKey("auto_install")) settings.AutoInstall = body.Bool("auto_install", settings.AutoInstall);
            if (body.ContainsKey("enabled")) settings.Enabled = body.Bool("enabled", settings.Enabled);
            if (body.ContainsKey("check_hours"))
                settings.CheckHours = (int)Math.Clamp(body.Lng("check_hours", settings.CheckHours), 1, 168);

            // адресов может быть несколько: по одному в строке (или через ; )
            if (body.ContainsKey("feed_urls") || body.ContainsKey("feed_url"))
            {
                var raw = body.ContainsKey("feed_urls") ? body.Str("feed_urls") : body.Str("feed_url");
                var urls = raw
                    .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(ReleaseClient.NormalizeFeedUrl)
                    .Where(url => url.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var url in urls)
                {
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !ReleaseClient.IsAllowedUrl(uri))
                        return Api.Fail($"Адрес «{url}» не подходит: нужен https (http — только 127.0.0.1)");
                }
                settings.FeedUrl = urls.Count > 0 ? urls[0] : "";
                settings.FeedUrls = urls.Skip(1).ToList();
                if (!urls.Contains(settings.LastGoodFeedUrl, StringComparer.OrdinalIgnoreCase))
                    settings.LastGoodFeedUrl = "";
            }
            // автоустановка без автопроверки не имеет смысла
            if (settings.AutoInstall) settings.AutoCheck = true;

            settings.Save(dataDir);
            MaintenanceAuditStore.Write(dataDir, user.RealId, user.Name, user.Login,
                "release_settings", "release", settings.FeedUrl);
            return Api.Ok(new { ok = true, settings = View(settings) });
        }).AllowDeveloperWrite();

        app.MapPost("/api/admin/releases/check", async (HttpContext ctx, Db db,
            IWebHostEnvironment env, CancellationToken ct) =>
        {
            ctx.Require("owner");
            var dataDir = DataDir(db);
            var settings = ReleaseSettings.Load(dataDir);
            var current = UpdateStore.ReadAppVersion(env.ContentRootPath);
            var (feed, error) = await ReleaseClient.FetchAsync(settings, ct);

            settings.LastCheckedAt = Db.Now();
            if (feed is null)
            {
                settings.LastError = error;
                settings.LastResult = "check_failed";
                settings.Save(dataDir);
                return Api.Ok(new
                {
                    ok = false,
                    error,
                    current_version = current,
                    settings = View(settings),
                    items = Items(settings),
                    changelog = ReleaseChangelog.Text(new ReleaseFeed { Releases = settings.Cache })
                });
            }

            var latest = feed.Releases[0];
            var available = ReleaseVersion.Newer(latest.Version, current);
            settings.Cache = feed.Releases;
            settings.AvailableVersion = latest.Version;
            settings.AvailableNotes = latest.Notes;
            settings.LastError = "";
            settings.LastResult = available ? "update_available" : "up_to_date";
            settings.Save(dataDir);

            return Api.Ok(new
            {
                ok = true,
                current_version = current,
                latest = latest.Version,
                update_available = available,
                settings = View(settings),
                items = Items(settings),
                changelog = ReleaseChangelog.Text(feed)
            });
        }).AllowDeveloperWrite();

        app.MapPost("/api/admin/releases/install", async (HttpContext ctx, Db db,
            IWebHostEnvironment env, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            var user = ctx.Require("owner");
            var body = await Api.Body(ctx);
            if (!string.Equals(body.Str("confirm"), "UPDATE", StringComparison.Ordinal))
                return Api.Fail("Для установки введите слово UPDATE");

            var dataDir = DataDir(db);
            var settings = ReleaseSettings.Load(dataDir);
            var version = body.Str("version").Trim();
            var entry = version.Length > 0
                ? settings.Cache.FirstOrDefault(r => string.Equals(r.Version, version, StringComparison.OrdinalIgnoreCase))
                : ReleaseVersion.Sort(settings.Cache).FirstOrDefault();
            if (entry is null) return Api.Fail("Релиз не найден — сначала проверьте обновления");

            var current = UpdateStore.ReadAppVersion(env.ContentRootPath);
            if (ReleaseVersion.Compare(entry.Version, current) <= 0)
                return Api.Fail("Эта версия уже установлена или старше текущей");

            var (stamp, imported, error) = await ReleaseClient.ImportAsync(settings, entry, dataDir, ct);
            if (stamp.Length == 0) return Api.Fail(error);

            var (ok, prepareError) = UpdateStore.PrepareInstall(dataDir, env.ContentRootPath, stamp, user.Login);
            if (!ok) return Api.Fail(prepareError);

            MaintenanceAuditStore.Write(dataDir, user.RealId, user.Name, user.Login,
                "release_install", "release", $"{entry.Version} · {stamp}");
            UpdateStore.AppendLog(dataDir, stamp,
                $"{Db.Now()} пакет получен с сервера обновлений, версия {imported}");
            ScheduleRestart(lifetime);

            return Api.Ok(new
            {
                ok = true,
                restart_required = true,
                stamp,
                version = imported,
                message = $"Сборка {imported} скачана и проверена. Копия сохранена, сервер переключается на новую версию…"
            });
        }).AllowDeveloperWrite();
    }

    private static object View(ReleaseSettings s) => new
    {
        enabled = s.Enabled,
        feed_url = s.FeedUrl,
        feed_urls = string.Join("\n", ReleaseClient.ConfiguredFeedUrls(s)),
        token = s.Token,
        auto_check = s.AutoCheck,
        auto_install = s.AutoInstall,
        check_hours = s.SafeCheckHours,
        last_checked_at = s.LastCheckedAt,
        last_result = s.LastResult,
        last_error = s.LastError,
        available_version = s.AvailableVersion,
        available_notes = s.AvailableNotes,
        cached_releases = s.Cache.Count
    };

    private static object Items(ReleaseSettings s) => ReleaseVersion.Sort(s.Cache).Select(r => new
    {
        version = r.Version,
        released_at = r.ReleasedAt,
        notes = r.Notes,
        size_bytes = r.SizeBytes,
        sha256 = r.Sha256
    }).ToList();

    private static string DataDir(Db db) => Path.GetDirectoryName(db.FilePath) ?? ".";

    private static void ScheduleRestart(IHostApplicationLifetime lifetime)
    {
        // ответ успевает уйти клиенту; служба-супервизор применит задание и поднимет сервер
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            lifetime.StopApplication();
        });
    }
}
