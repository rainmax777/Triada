using Triada.Api;

namespace Triada.Data;

/// <summary>
/// Фоновая проверка ожидающих онлайн-платежей. Раз в несколько минут спрашивает
/// ЮKassa о каждом неоплаченном платеже, чтобы оплата зачислилась сама, даже если
/// уведомление от сервиса не дошло. Зачисление идёт тем же путём, что и по кнопке
/// «Проверить оплату»: повторная проверка не создаёт второй платёж.
/// </summary>
public sealed class OnlinePaymentWorker : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(10);
    private const int BatchSize = 50;
    private const int MaxAgeDays = 7;

    private readonly Db _db;
    private readonly ILogger<OnlinePaymentWorker> _logger;

    public OnlinePaymentWorker(Db db, ILogger<OnlinePaymentWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    private static TimeSpan Interval()
    {
        // переменная окружения — только для тестового стенда, по умолчанию раз в 5 минут
        var raw = Db.Env("TRIADA_ONLINE_SYNC_SECONDS", "").Trim();
        if (int.TryParse(raw, out var seconds) && seconds >= 5 && seconds <= 3600)
            return TimeSpan.FromSeconds(seconds);
        return TimeSpan.FromMinutes(5);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await TickAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _logger.LogWarning(ex, "online payment check failed"); }

            try { await Task.Delay(Interval(), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        // ссылки с истёкшим сроком закрываем до проверки статусов
        using (var gate = _db.Open())
        {
            if (!OnlinePayments.Ready(gate)) return;
            try { await OnlinePayments.ExpireLinksAsync(gate, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "online link expiry failed"); }
        }

        var ids = new List<long>();
        using (var c = _db.Open())
        {
            // без ключей магазина проверять нечего; старые платежи не опрашиваем бесконечно
            if (!OnlinePayments.Ready(c)) return;
            var from = DateTime.Now.AddDays(-MaxAgeDays).ToString("yyyy-MM-dd HH:mm:ss");
            foreach (var row in c.Rows("""
                SELECT id FROM online_payments
                WHERE status IN ('pending','waiting','processing')
                  AND provider_payment_id<>''
                  AND created_at>=@from
                ORDER BY updated_at, id
                LIMIT @limit
                """, ("@from", from), ("@limit", BatchSize)))
                ids.Add(Convert.ToInt64(row["id"]));
        }

        foreach (var id in ids)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                using var c = _db.Open();
                var (row, error, _) = await OnlinePayments.SyncAsync(c, id, 0);
                if (error is not null && row is not null && Convert.ToString(row["status"]) != "succeeded")
                    _logger.LogWarning("Online payment {Id}: {Error}", id, error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "online payment {Id} check failed", id);
            }
        }

        // возвраты в обработке: проверяем так же, чтобы возврат дошёл без ручной кнопки
        var refundIds = new List<long>();
        using (var c = _db.Open())
        {
            if (!OnlinePayments.Ready(c)) return;
            var from = DateTime.Now.AddDays(-MaxAgeDays).ToString("yyyy-MM-dd HH:mm:ss");
            foreach (var row in c.Rows("""
                SELECT id FROM online_refunds
                WHERE status IN ('pending','processing')
                  AND created_at>=@from
                ORDER BY updated_at, id
                LIMIT @limit
                """, ("@from", from), ("@limit", BatchSize)))
                refundIds.Add(Convert.ToInt64(row["id"]));
        }

        foreach (var id in refundIds)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                using var c = _db.Open();
                var (row, error, _) = await OnlinePayments.SyncRefundAsync(c, id, 0);
                if (error is not null && row is not null &&
                    Convert.ToString(row["status"]) is not ("succeeded" or "canceled" or "failed"))
                    _logger.LogWarning("Online refund {Id}: {Error}", id, error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "online refund {Id} check failed", id);
            }
        }
    }
}
