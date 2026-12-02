using Triada.Data;

namespace Triada.Data;

/// <summary>
/// Периодическая проверка сервера обновлений и (если включено) автоматическая установка.
/// Установка идёт тем же путём, что и ручная: проверка пакета, копия кода и базы,
/// задание службе-супервизору, поэтому сбой новой сборки откатывается автоматически.
/// </summary>
public sealed class ReleaseWorker : BackgroundService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly Db _db;
    private readonly IWebHostEnvironment _env;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ReleaseWorker> _log;
    private string _checkedAt = "";

    public ReleaseWorker(Db db, IWebHostEnvironment env, IHostApplicationLifetime lifetime,
        ILogger<ReleaseWorker> log)
    {
        _db = db;
        _env = env;
        _lifetime = lifetime;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "release check failed"); }

            try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
            catch { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var dataDir = Path.GetDirectoryName(_db.FilePath) ?? ".";
        var settings = ReleaseSettings.Load(dataDir);
        if (!settings.Enabled || !settings.AutoCheck || settings.FeedUrl.Trim().Length == 0) return;
        if (UpdateStore.ReadJob(dataDir) is not null) return;

        if (DateTime.TryParse(settings.LastCheckedAt, out var last) &&
            DateTime.Now - last < TimeSpan.FromHours(settings.SafeCheckHours)) return;
        if (_checkedAt.Length > 0 && _checkedAt == settings.LastCheckedAt) return;

        if (!await Gate.WaitAsync(TimeSpan.FromSeconds(1), ct)) return;
        try
        {
            _checkedAt = Db.Now();
            var current = UpdateStore.ReadAppVersion(_env.ContentRootPath);
            var (feed, error) = await ReleaseClient.FetchAsync(settings, ct);

            // настройки могли изменить во время запроса — берём свежие и не затираем их
            var fresh = ReleaseSettings.Load(dataDir);
            fresh.LastCheckedAt = Db.Now();
            if (feed is null)
            {
                fresh.LastError = error;
                fresh.LastResult = "check_failed";
                fresh.Save(dataDir);
                _log.LogWarning("release check: {Error}", error);
                return;
            }

            fresh.Cache = feed.Releases;
            var latest = feed.Releases[0];
            var available = ReleaseVersion.Newer(latest.Version, current);
            fresh.AvailableVersion = latest.Version;
            fresh.AvailableNotes = latest.Notes;
            fresh.LastGoodFeedUrl = settings.LastGoodFeedUrl;
            fresh.LastError = "";
            fresh.LastResult = available ? "update_available" : "up_to_date";
            fresh.Save(dataDir);
            _log.LogInformation("release check: current {Current}, latest {Latest}", current, latest.Version);

            if (!available || !fresh.AutoInstall) return;

            _log.LogInformation("release auto install {Version}", latest.Version);
            var (stamp, version, importError) = await ReleaseClient.ImportAsync(fresh, latest, dataDir, ct);
            if (stamp.Length == 0)
            {
                fresh.LastError = importError;
                fresh.LastResult = "install_failed";
                fresh.Save(dataDir);
                return;
            }

            var (ok, prepareError) = UpdateStore.PrepareInstall(dataDir, _env.ContentRootPath, stamp, "автообновление");
            if (!ok)
            {
                fresh.LastError = prepareError;
                fresh.LastResult = "install_failed";
                fresh.Save(dataDir);
                _log.LogWarning("release auto install failed: {Error}", prepareError);
                return;
            }

            fresh.LastResult = "installing";
            fresh.LastError = "";
            fresh.AvailableVersion = version;
            fresh.Save(dataDir);
            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
            _lifetime.StopApplication();
        }
        finally
        {
            Gate.Release();
        }
    }
}
