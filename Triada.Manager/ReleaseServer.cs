using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Triada.Data;

namespace Triada.Manager;

/// <summary>Ответ сервера обновлений на /releases/health — то, что видит окно менеджера.</summary>
internal sealed record ReleaseHealth(bool Ok, string Latest, int Count, string Error)
{
    public static ReleaseHealth Offline(string error) => new(false, "", 0, error);
}

/// <summary>
/// Небольшой HTTP-сервер релизов для менеджера. Слушает только 127.0.0.1:
/// наружу его публикует Tailscale Funnel (https://хост/releases).
/// Фид и пакеты отдаются по ключу доступа, страница со списком изменений — открыта.
/// </summary>
internal static class ReleaseServerRuntime
{
    private static readonly object Gate = new();
    // Неудачные попытки считаются одним общим счётчиком, без привязки к адресу клиента:
    // за Tailscale Funnel все запросы приходят с 127.0.0.1, поэтому лимит «по адресу»
    // был бы всё равно общим и только путал бы диагностику.
    private static int _failures;
    private static DateTime _failureWindow;
    private static TcpListener? _listener;
    private static CancellationTokenSource? _cancellation;
    private static int _port;
    private static string _token = "";
    private static string _root = "";
    private static string _publicUrl = "";
    private static string _error = "";
    public static string Error { get { lock (Gate) return _error; } }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static string DefaultPublicUrl(int port)
    {
        var cfg = ConfigData.Load();
        return cfg.PrimaryHost.Length > 0
            ? $"https://{cfg.PrimaryHost}/releases"
            : $"http://127.0.0.1:{port}/releases";
    }

    /// <summary>
    /// Запуск сервера обновлений. Вызывается службой (и режимом --releases).
    /// false - сервер не запущен: режим --releases выходит с кодом 1, а не висит
    /// молча, когда порт занят другим экземпляром.
    /// </summary>
    public static bool AutoStart(bool force = false)
    {
        try
        {
            var settings = ManagerSettings.Load();
            if (!settings.ReleasesEnabled && !force) return false;
            if (string.IsNullOrWhiteSpace(settings.ReleasesToken))
            {
                settings.ReleasesToken = NewToken();
                settings.Save();
            }
            var root = ReleaseCatalog.Dir(settings.ReleasesDir);
            var url = string.IsNullOrWhiteSpace(settings.ReleasesPublicUrl)
                ? DefaultPublicUrl(settings.ReleasesPort)
                : settings.ReleasesPublicUrl.Trim();
            if (!Bind(settings.ReleasesPort, settings.ReleasesToken, root, url))
            {
                ManagerLog.Write("releases: не удалось запустить сервер: " + Error);
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("releases: autostart " + ex.Message);
            return false;
        }
    }

    private static bool Bind(int port, string token, string root, string publicUrl)
    {
        if (port is < 1024 or > 65535)
        {
            _error = "Порт должен быть от 1024 до 65535";
            return false;
        }

        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var cancellation = new CancellationTokenSource();
            lock (Gate)
            {
                _port = port;
                _token = token ?? "";
                _root = root ?? "";
                _publicUrl = (publicUrl ?? "").Trim().TrimEnd('/');
                _listener = listener;
                _cancellation = cancellation;
                _error = "";
            }
            _ = Task.Run(() => AcceptLoopAsync(listener, cancellation.Token));
            ManagerLog.Write($"releases: слушаю 127.0.0.1:{port}, папка {root}");
            return true;
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Состояние сервера обновлений через /releases/health. Окно менеджера только
    /// спрашивает службу и никогда не занимает порт.
    /// </summary>
    public static ReleaseHealth CheckHealth(int port)
    {
        if (port is < 1024 or > 65535) return ReleaseHealth.Offline("некорректный порт");
        try
        {
            using var client = new TcpClient();
            if (!client.ConnectAsync(IPAddress.Loopback, port).Wait(1500))
                return ReleaseHealth.Offline("нет соединения");

            var stream = client.GetStream();
            client.ReceiveTimeout = 3000;
            var request = Encoding.ASCII.GetBytes("GET /releases/health HTTP/1.0\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
            stream.Write(request, 0, request.Length);

            var data = new List<byte>(512);
            var buffer = new byte[1024];
            while (data.Count < 32768)
            {
                int read;
                try { read = stream.Read(buffer, 0, buffer.Length); }
                catch { break; }
                if (read <= 0) break;
                for (var i = 0; i < read; i++) data.Add(buffer[i]);
            }

            var text = Encoding.UTF8.GetString(data.ToArray());
            if (!text.StartsWith("HTTP/1.", StringComparison.Ordinal) ||
                !text.Contains(" 200 ", StringComparison.Ordinal))
                return ReleaseHealth.Offline("нет ответа сервера обновлений");

            var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var body = split < 0 ? "" : text[(split + 4)..];
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var latest = root.TryGetProperty("latest", out var l) ? l.GetString() ?? "" : "";
            var count = root.TryGetProperty("count", out var c) && c.TryGetInt32(out var n) ? n : 0;
            var ok = root.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            return ok ? new ReleaseHealth(true, latest, count, "") : ReleaseHealth.Offline("ответ без ok");
        }
        catch (Exception ex)
        {
            return ReleaseHealth.Offline(ex.Message);
        }
    }

    private static async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                ManagerLog.Write("releases: accept " + ex.Message);
                await Task.Delay(500, CancellationToken.None);
                continue;
            }
            _ = Task.Run(() => Handle(client), CancellationToken.None);
        }
    }

    private static int _active;

    private static void Handle(TcpClient client)
    {
        var active = Interlocked.Increment(ref _active);
        try
        {
            // Сервер локальный (за прокси): больше 32 одновременных соединений
            // не нужно, а медленный клиент не должен занимать очередь целиком.
            if (active > 32)
            {
                RejectBusy(client);
                return;
            }

            using (client)
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 300000;
                using var stream = client.GetStream();
                var head = ReadHead(stream);
                if (head is null) return;

                var lines = head.Split("\r\n");
                var parts = lines.Length > 0 ? lines[0].Split(' ') : Array.Empty<string>();
                if (parts.Length < 2)
                {
                    Send(stream, 400, "text/plain; charset=utf-8", Text("Некорректный запрос"));
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 1; i < lines.Length; i++)
                {
                    var colon = lines[i].IndexOf(':');
                    if (colon <= 0) continue;
                    headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }

                var method = parts[0].ToUpperInvariant();
                var path = parts[1];
                var queryAt = path.IndexOf('?');
                if (queryAt >= 0) path = path[..queryAt];
                try { path = Uri.UnescapeDataString(path); } catch { }

                Route(stream, method, path, headers);
            }
        }
        catch (Exception ex)
        {
            ManagerLog.Write("releases: " + ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private static void RejectBusy(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.SendTimeout = 5000;
                Send(client.GetStream(), 503, "text/plain; charset=utf-8", Text("Сервер занят"), "GET");
            }
        }
        catch { }
    }

    private static void Route(NetworkStream stream, string method, string path,
        Dictionary<string, string> headers)
    {
        if (method is not ("GET" or "HEAD"))
        {
            Send(stream, 405, "text/plain; charset=utf-8", Text("Доступно только чтение (GET)"),
                method, "GET, HEAD");
            return;
        }

        var route = path;
        if (route.StartsWith("/releases", StringComparison.OrdinalIgnoreCase))
            route = route["/releases".Length..];
        if (route.Length == 0) route = "/";

        string root, token, publicUrl;
        int port;
        lock (Gate) { root = _root; token = _token; publicUrl = _publicUrl; port = _port; }

        if (route is "/health")
        {
            var feed = ReleaseCatalog.Load(root);
            SendJson(stream, new
            {
                ok = true,
                name = "Triada",
                version = typeof(ReleaseServerRuntime).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                latest = feed.Latest,
                count = feed.Releases.Count,
                dir = root,
                time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            }, method);
            return;
        }

        if (route is "/" or "/index.html")
        {
            Send(stream, 200, "text/html; charset=utf-8",
                Encoding.UTF8.GetBytes(ChangelogPage(root, publicUrl, port)), method);
            return;
        }

        if (route.Equals("/changelog.txt", StringComparison.OrdinalIgnoreCase))
        {
            var feed = ReleaseCatalog.Load(root);
            Send(stream, 200, "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes(ReleaseChangelog.Text(feed)), method);
            return;
        }

        if (route.Equals("/feed.json", StringComparison.OrdinalIgnoreCase))
        {
            if (!Authorized(stream, token, headers, method)) return;
            var feed = ReleaseCatalog.Load(root);
            var baseUrl = FeedBaseForRequest(headers, publicUrl);
            foreach (var release in feed.Releases) release.Url = FileUrl(baseUrl, release.File);
            SendJson(stream, feed, method);
            return;
        }

        if (route.StartsWith("/files/", StringComparison.OrdinalIgnoreCase))
        {
            if (!Authorized(stream, token, headers, method)) return;
            var name = route["/files/".Length..];
            if (!ReleaseCatalog.SafeName(name))
            {
                Send(stream, 404, "text/plain; charset=utf-8", Text("Файл не найден"), method);
                return;
            }
            var file = Path.Combine(ReleaseCatalog.FilesDir(root), name);
            if (!File.Exists(file))
            {
                Send(stream, 404, "text/plain; charset=utf-8", Text("Файл не найден"), method);
                return;
            }
            SendFile(stream, file, name, method);
            return;
        }

        Send(stream, 404, "text/plain; charset=utf-8", Text("Не найдено"), method);
    }

    private static string FileUrl(string publicUrl, string file) =>
        (string.IsNullOrWhiteSpace(publicUrl) ? "" : publicUrl.TrimEnd('/')) + "/files/" + Uri.EscapeDataString(file);

    /// <summary>
    /// Адрес пакетов для конкретного запроса: локальный клиент (127.0.0.1) получает ссылки
    /// на loopback, остальные — публичный адрес. Сервер на этой же машине обновляется
    /// без выхода в интернет, даже когда публичный адрес недоступен (например, из-за VPN).
    /// </summary>
    private static string FeedBaseForRequest(Dictionary<string, string> headers, string publicUrl)
    {
        if (headers.TryGetValue("Host", out var host) && host.Length > 0 &&
            Uri.TryCreate("http://" + host, UriKind.Absolute, out var uri) && uri.IsLoopback)
            return $"http://{host}/releases";
        return publicUrl;
    }

    private static bool Authorized(NetworkStream stream, string expected,
        Dictionary<string, string> headers, string method)
    {
        if (expected.Length == 0) return true;

        headers.TryGetValue("X-Release-Token", out var header);
        if (string.IsNullOrEmpty(header))
        {
            headers.TryGetValue("Authorization", out var auth);
            if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                header = auth[7..].Trim();
        }
        if (TokenMatches(header ?? "", expected)) return true;

        var blocked = false;
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            if (_failureWindow == default || now - _failureWindow > TimeSpan.FromMinutes(5))
            {
                _failureWindow = now;
                _failures = 0;
            }
            blocked = ++_failures > 20;
        }

        if (blocked)
            Send(stream, 429, "text/plain; charset=utf-8", Text("Слишком много неверных запросов"), method);
        else
            Send(stream, 401, "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"error\":\"Нужен ключ доступа к серверу обновлений\"}"), method);
        return false;
    }

    private static bool TokenMatches(string provided, string expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected)) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(provided.Trim()));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected.Trim()));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static void SendJson(NetworkStream stream, object value, string method)
        => Send(stream, 200, "application/json; charset=utf-8",
            JsonSerializer.SerializeToUtf8Bytes(value, ReleaseJson.Options), method);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static string BuildHead(int status, string contentType, long length, string cache,
        string? disposition = null, string? allow = null)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(status switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            405 => "Method Not Allowed",
            429 => "Too Many Requests",
            503 => "Service Unavailable",
            _ => "Error"
        }).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(length).Append("\r\n");
        sb.Append("Cache-Control: ").Append(cache).Append("\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("Cross-Origin-Resource-Policy: same-origin\r\n");
        sb.Append("X-Robots-Tag: noindex\r\n");
        sb.Append("Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'\r\n");
        if (disposition is not null) sb.Append("Content-Disposition: ").Append(disposition).Append("\r\n");
        if (allow is not null) sb.Append("Allow: ").Append(allow).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        return sb.ToString();
    }

    private static void Send(NetworkStream stream, int status, string contentType, byte[] body,
        string method = "GET", string? allow = null)
    {
        var head = BuildHead(status, contentType, body.Length, "no-store", null, allow);
        stream.Write(Encoding.ASCII.GetBytes(head));
        if (method != "HEAD" && body.Length > 0) stream.Write(body);
        stream.Flush();
    }

    private static void SendFile(NetworkStream stream, string path, string name, string method)
    {
        using var file = File.OpenRead(path);
        var head = BuildHead(200, "application/zip", file.Length, "no-store",
            "attachment; filename=\"" + name + "\"");
        stream.Write(Encoding.ASCII.GetBytes(head));
        if (method != "HEAD") file.CopyTo(stream);
        stream.Flush();
    }

    private static string? ReadHead(NetworkStream stream)
    {
        var buffer = new byte[4096];
        var data = new List<byte>(2048);
        while (data.Count < 16384)
        {
            int read;
            try { read = stream.Read(buffer, 0, buffer.Length); }
            catch { return null; }
            if (read <= 0) return null;
            for (var i = 0; i < read; i++) data.Add(buffer[i]);
            if (data.Count >= 4 && data[^4] == 13 && data[^3] == 10 && data[^2] == 13 && data[^1] == 10)
                return Encoding.UTF8.GetString(data.ToArray());
        }
        return null;
    }

    private static string ChangelogPage(string root, string publicUrl, int port)
    {
        var feed = ReleaseCatalog.Load(root);
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"ru\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>Триада — сервер обновлений</title><style>");
        sb.Append("body{font:15px/1.5 -apple-system,'Segoe UI',Roboto,sans-serif;margin:0;background:#f4f5f8;color:#202026}");
        sb.Append("main{max-width:820px;margin:0 auto;padding:28px 18px 60px}");
        sb.Append("h1{font-size:22px;margin:0 0 4px}h2{font-size:17px;margin:26px 0 6px}");
        sb.Append(".muted{color:#5f5f69}.rel{border-top:1px solid #dcdde4;padding-top:14px;margin-top:22px}");
        sb.Append(".ver{font-weight:600;font-size:16px}pre{white-space:pre-wrap;margin:8px 0 0;font:14px/1.55 inherit}");
        sb.Append("code{background:#e8e9ef;padding:1px 5px;border-radius:4px;font-size:13px}");
        sb.Append(".card{background:#fff;border:1px solid #e0e1e8;border-radius:10px;padding:18px 20px;margin-top:18px}");
        sb.Append("</style></head><body><main>");
        sb.Append("<h1>Триада — сервер обновлений</h1>");
        sb.Append("<div class=\"muted\">Адрес для сервера Триады: <code>")
          .Append(WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(publicUrl) ? "/releases" : publicUrl + "/feed.json"))
          .Append("</code></div>");
        if (!string.IsNullOrWhiteSpace(publicUrl))
        {
            sb.Append("<div class=\"muted\">Список изменений: <code>")
              .Append(WebUtility.HtmlEncode(publicUrl)).Append("</code></div>");
        }
        if (port is >= 1024 and <= 65535)
        {
            sb.Append("<div class=\"muted\">Второй, локальный адрес (сервер на этой же машине): <code>")
              .Append(WebUtility.HtmlEncode($"http://127.0.0.1:{port}/releases/feed.json"))
              .Append("</code></div>");
        }
        sb.Append("<div class=\"card\"><b>Подключение</b><div class=\"muted\" style=\"margin-top:6px\">");
        sb.Append("В менеджере Триады откройте «Обновления» → «Сервер обновлений», укажите этот адрес и ключ доступа. ");
        sb.Append("Фид и пакеты отдаются только с ключом; контрольная сумма SHA256 проверяется до установки.");
        sb.Append("</div></div>");

        if (feed.Releases.Count == 0)
        {
            sb.Append("<h2>Релизов пока нет</h2><div class=\"muted\">Опубликуйте ZIP-сборку в менеджере Триады.</div>");
        }
        else
        {
            sb.Append("<h2>Список изменений</h2><div class=\"muted\">Новые релизы сверху. Всего: ")
              .Append(feed.Releases.Count).Append("</div>");
            foreach (var release in feed.Releases)
            {
                sb.Append("<div class=\"rel\"><div class=\"ver\">Версия ")
                  .Append(WebUtility.HtmlEncode(release.Version)).Append("</div>");
                sb.Append("<div class=\"muted\">")
                  .Append(WebUtility.HtmlEncode(release.ReleasedAt)).Append(" · ")
                  .Append(ReleaseCatalog.FormatBytes(release.SizeBytes)).Append("</div>");
                var notes = (release.Notes ?? "").Trim();
                sb.Append("<pre>").Append(WebUtility.HtmlEncode(notes.Length > 0 ? notes : "Изменения не указаны"))
                  .Append("</pre></div>");
            }
        }

        sb.Append("</main></body></html>");
        return sb.ToString();
    }
}
