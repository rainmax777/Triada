using Microsoft.Data.Sqlite;
using Triada.Data;

namespace Triada.Auth;

/// <summary>
/// Уборка сессий: просроченные входы и лишние живые сессии одного пользователя.
/// Отметки последней активности и IP лежат в users и здесь не изменяются.
/// </summary>
public static class Sessions
{
    /// <summary>Сколько последних живых входов храним; более старые устройства попросят войти снова.</summary>
    public const int MaxLivePerUser = 10;

    /// <summary>Удаляет сессии с истёкшим сроком.</summary>
    public static int PruneExpired(SqliteConnection c, string? now = null)
        => c.Exec("DELETE FROM sessions WHERE expires_at < @n", ("@n", now ?? Db.Now()));

    /// <summary>Оставляет пользователю только самые свежие живые сессии.</summary>
    public static int TrimPerUser(SqliteConnection c, long userId, string? now = null)
    {
        var at = now ?? Db.Now();
        return c.Exec("""
            DELETE FROM sessions
            WHERE user_id=@u AND expires_at > @n
              AND token NOT IN (
                SELECT token FROM sessions
                WHERE user_id=@u AND expires_at > @n
                -- rowid разрешает ничьи, когда несколько входов попали в одну секунду
                ORDER BY last_seen_at DESC, rowid DESC
                LIMIT @keep)
            """, ("@u", userId), ("@n", at), ("@keep", MaxLivePerUser));
    }

    /// <summary>Полная уборка: просроченные сессии и превышение лимита у всех пользователей.</summary>
    public static void CleanupAll(SqliteConnection c, string? now = null)
    {
        PruneExpired(c, now);
        foreach (var row in c.Rows("SELECT DISTINCT user_id FROM sessions"))
            TrimPerUser(c, Convert.ToInt64(row["user_id"]), now);
    }
}

/// <summary>Часовая уборка сессий: срок входа истёк или устройств слишком много.</summary>
public sealed class SessionCleanupWorker : BackgroundService
{
    private readonly Db _db;
    private readonly ILogger<SessionCleanupWorker> _logger;

    public SessionCleanupWorker(Db db, ILogger<SessionCleanupWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // после запуска в базе могли остаться сессии, накопленные до обновления
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var c = _db.Open();
                Sessions.CleanupAll(c);
            }
            catch (Exception ex) { _logger.LogError(ex, "Session cleanup failed"); }

            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
