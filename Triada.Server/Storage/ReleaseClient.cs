using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Triada.Data;

namespace Triada.Data;

/// <summary>
/// Клиент сервера обновлений: читает фид, скачивает пакет, проверяет SHA256
/// и передаёт ZIP существующему механизму установки (UpdateStore).
/// Все правила безопасности — здесь, чтобы ими пользовались и API, и автообновление.
/// </summary>
public static class ReleaseClient
{
    private const long MaxPackageBytes = 400L * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 3,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(20)
    })
    { Timeout = TimeSpan.FromMinutes(30) };

    /// <summary>Дополняет адрес до фида: «host/releases» → «host/releases/feed.json».</summary>
    public static string NormalizeFeedUrl(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!text.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            text = text.TrimEnd('/') + "/feed.json";
        return text;
    }

    /// <summary>Только https; http разрешён лишь для локальной проверки (127.0.0.1).</summary>
    public static bool IsAllowedUrl(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps ||
        (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    public static string BaseUrl(string feedUrl)
    {
        var trimmed = (feedUrl ?? "").Trim().TrimEnd('/');
        return trimmed.EndsWith("/feed.json", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^"/feed.json".Length]
            : trimmed;
    }

    /// <summary>Адреса фида из настроек: основной и дополнительные, без повторов.</summary>
    public static List<string> ConfiguredFeedUrls(ReleaseSettings settings)
    {
        var list = new List<string>();
        Add(NormalizeFeedUrl(settings.FeedUrl));
        foreach (var extra in settings.FeedUrls ?? new List<string>()) Add(NormalizeFeedUrl(extra));
        return list;

        void Add(string url)
        {
            if (url.Length == 0) return;
            if (!list.Contains(url, StringComparer.OrdinalIgnoreCase)) list.Add(url);
        }
    }

    /// <summary>Порядок проверки: адрес, сработавший в прошлый раз, затем остальные.</summary>
    public static List<string> FeedCandidates(ReleaseSettings settings)
    {
        var list = ConfiguredFeedUrls(settings);
        var last = NormalizeFeedUrl(settings.LastGoodFeedUrl);
        if (last.Length > 0 && list.Contains(last, StringComparer.OrdinalIgnoreCase))
        {
            list.RemoveAll(x => string.Equals(x, last, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, last);
        }
        return list;
    }

    public static async Task<(ReleaseFeed? feed, string error)> FetchAsync(ReleaseSettings settings, CancellationToken ct)
    {
        var candidates = FeedCandidates(settings);
        if (candidates.Count == 0) return (null, "Не задан адрес сервера обновлений");

        var errors = new List<string>();
        foreach (var url in candidates)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAllowedUrl(uri))
            {
                errors.Add(url + ": нужен https (http допустим только для 127.0.0.1)");
                continue;
            }

            var (feed, error) = await FetchOneAsync(uri, settings, ct);
            if (feed is not null)
            {
                settings.LastGoodFeedUrl = url;
                return (feed, "");
            }
            errors.Add(candidates.Count > 1 ? $"{uri.Host}: {error}" : error);
        }
        return (null, errors.Count > 0 ? string.Join("; ", errors) : "Не задан адрес сервера обновлений");
    }

    private static async Task<(ReleaseFeed? feed, string error)> FetchOneAsync(
        Uri uri, ReleaseSettings settings, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (settings.Token.Length > 0)
                request.Headers.TryAddWithoutValidation("X-Release-Token", settings.Token);

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return (null, response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        => "Сервер обновлений отклонил ключ доступа — проверьте ключ в настройках",
                    _ => $"Сервер обновлений ответил {(int)response.StatusCode}"
                });

            var json = await response.Content.ReadAsStringAsync(ct);
            var feed = JsonSerializer.Deserialize<ReleaseFeed>(json, ReleaseJson.Options);
            if (feed is null) return (null, "Сервер обновлений вернул пустой ответ");

            feed.Releases ??= new List<ReleaseEntry>();
            feed.Releases = feed.Releases.Where(r => ReleaseVersion.IsValid(r.Version)).ToList();
            if (feed.Releases.Count == 0) return (null, "На сервере обновлений нет ни одного релиза");

            if (string.IsNullOrWhiteSpace(feed.Name)) feed.Name = "Triada";
            var baseUrl = BaseUrl(uri.ToString());
            foreach (var release in feed.Releases)
            {
                if (string.IsNullOrWhiteSpace(release.Url) && release.File.Length > 0)
                    release.Url = baseUrl + "/files/" + Uri.EscapeDataString(release.File);
            }

            feed.Releases = ReleaseVersion.Sort(feed.Releases);
            feed.Latest = feed.Releases[0].Version;
            return (feed, "");
        }
        // Отмена самим клиентом — не ошибка фида, её пробрасываем. Таймаут HttpClient
        // приходит тем же исключением, и его надо вернуть текстом: иначе /check отдаёт 500.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (null, "Сервер обновлений не ответил вовремя");
        }
        catch (Exception ex)
        {
            return (null, "Не удалось связаться с сервером обновлений: " + ex.Message);
        }
    }

    /// <summary>Скачивает пакет и проверяет SHA256 из фида; без суммы загрузка отклоняется.</summary>
    /// <param name="timeout">Срок на всю загрузку; по умолчанию 30 минут, как у HttpClient.</param>
    public static async Task<(string? path, long bytes, string error)> DownloadAsync(
        ReleaseSettings settings, ReleaseEntry entry, string targetDir, CancellationToken ct,
        TimeSpan? timeout = null)
    {
        if (!Uri.TryCreate(entry.Url ?? "", UriKind.Absolute, out var uri) || !IsAllowedUrl(uri))
            return (null, 0, "В фиде некорректная ссылка на пакет");

        var expected = (entry.Sha256 ?? "").Trim().ToUpperInvariant();
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            return (null, 0, "В фиде нет контрольной суммы SHA256 — скачивание отклонено");

        Directory.CreateDirectory(targetDir);
        var path = Path.Combine(targetDir, "release-" + Guid.NewGuid().ToString("N") + ".zip");

        // Свой срок на загрузку: истёкший таймаут — обычная ошибка (текст в ответе /install),
        // а отмена вызывающим (закрыли вкладку, остановка службы) по-прежнему исключение.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? TimeSpan.FromMinutes(30));
        var token = limit.Token;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (settings.Token.Length > 0)
                request.Headers.TryAddWithoutValidation("X-Release-Token", settings.Token);

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
                return (null, 0, response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "Сервер обновлений не отдал пакет: неверный ключ доступа"
                    : $"Сервер обновлений не отдал пакет ({(int)response.StatusCode})");

            var declared = response.Content.Headers.ContentLength ?? -1;
            if (declared > MaxPackageBytes) return (null, 0, "Пакет больше 400 МБ — установка отменена");

            long total = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var file = File.Create(path))
            {
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    total += read;
                    if (total > MaxPackageBytes)
                    {
                        file.Close();
                        File.Delete(path);
                        return (null, 0, "Пакет больше 400 МБ — установка отменена");
                    }
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                }
            }

            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(path);
                return (null, 0, "Контрольная сумма пакета не совпала с фидом — файл повреждён или подменён");
            }
            if (total < 1024)
            {
                File.Delete(path);
                return (null, 0, "Сервер обновлений вернул пустой файл");
            }
            return (path, total, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(path);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDelete(path);
            return (null, 0, "Скачивание пакета прервано: сервер обновлений не ответил вовремя");
        }
        catch (Exception ex)
        {
            TryDelete(path);
            return (null, 0, "Не удалось скачать пакет: " + ex.Message);
        }
    }

    /// <summary>Скачивает и принимает пакет в папку обновлений (без установки).</summary>
    public static async Task<(string stamp, string version, string error)> ImportAsync(
        ReleaseSettings settings, ReleaseEntry entry, string dataDir, CancellationToken ct)
    {
        var incoming = Path.Combine(UpdateStore.RootDir(dataDir), "_incoming");
        var (path, _, downloadError) = await DownloadAsync(settings, entry, incoming, ct);
        if (path is null) return ("", "", downloadError);

        try
        {
            using var stream = File.OpenRead(path);
            var (item, importError) = UpdateStore.Import(stream, "Triada-" + entry.Version + ".zip", dataDir);
            if (item is null) return ("", "", importError);
            if (entry.Version.Length > 0 && item.Version.Length > 0 &&
                !string.Equals(item.Version, entry.Version, StringComparison.OrdinalIgnoreCase))
                return ("", "", $"В пакете версия {item.Version}, а на сервере обновлений — {entry.Version}");
            return (item.Stamp, item.Version, "");
        }
        finally
        {
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
