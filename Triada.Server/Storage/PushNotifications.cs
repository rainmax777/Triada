using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Triada.Auth;

namespace Triada.Data;

public enum PushResult
{
    Sent,
    /// <summary>Подписка больше не существует (404/410) — её нужно удалить.</summary>
    Gone,
    Failed
}

public sealed record VapidKeys(string PublicKey, string PrivateKey);

/// <summary>
/// Push-уведомления на ПК и телефоны: подписки устройств, ключи VAPID и отправка
/// по Web Push (RFC 8030) с шифрованием payload (aes128gcm, RFC 8291).
/// Работает в браузере и в установленной PWA; на iPhone — после установки
/// приложения на экран «Домой» (iOS 16.4+).
/// </summary>
public static class PushNotifications
{
    public const int MaxSubscriptionsPerUser = 10;
    public const int MaxBodyChars = 400;

    private const string PrivateKeySetting = "push_vapid_private";
    private const string PublicKeySetting = "push_vapid_public";
    private const string CursorSetting = "push_last_id";
    private const string DefaultSubject = "mailto:owner@triada.local";
    private const long MaxEndpointLength = 1200;

    /// <summary>Контакт для push-сервиса (sub в VAPID); без него часть служб отклоняет отправку.</summary>
    public static string Subject
    {
        get
        {
            var value = Db.Env("TRIADA_PUSH_SUBJECT", "").Trim();
            return value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? value
                : DefaultSubject;
        }
    }

    // ---------- ключи ----------

    /// <summary>Ключ VAPID создаётся один раз и хранится в settings: от него зависят подписки.</summary>
    public static VapidKeys EnsureKeys(SqliteConnection c)
    {
        var priv = c.Scalar("SELECT value FROM settings WHERE key=@k", ("@k", PrivateKeySetting)) as string;
        var pub = c.Scalar("SELECT value FROM settings WHERE key=@k", ("@k", PublicKeySetting)) as string;
        if (!string.IsNullOrWhiteSpace(priv) && IsVapidPublicKey(pub ?? ""))
            return new VapidKeys(pub!, priv!);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var generatedPriv = Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey());
        var generatedPub = Base64Url(ExportUncompressedPublic(ecdsa));

        SetSetting(c, PrivateKeySetting, generatedPriv);
        SetSetting(c, PublicKeySetting, generatedPub);
        return new VapidKeys(generatedPub, generatedPriv);
    }

    public static string PublicKey(SqliteConnection c) => EnsureKeys(c).PublicKey;

    /// <summary>Публичный ключ VAPID для applicationServerKey (65 байт, base64url).</summary>
    public static bool IsVapidPublicKey(string value)
    {
        try
        {
            var raw = FromBase64Url(value);
            return raw.Length == 65 && raw[0] == 0x04;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ExportUncompressedPublic(ECDsa ecdsa)
        => ExportUncompressedPublic(ecdsa.ExportParameters(false));

    private static byte[] ExportUncompressedPublic(ECDiffieHellman ecdh)
        => ExportUncompressedPublic(ecdh.ExportParameters(false));

    private static byte[] ExportUncompressedPublic(ECParameters p)
    {
        var bytes = new byte[65];
        bytes[0] = 0x04;
        p.Q.X!.CopyTo(bytes, 1);
        p.Q.Y!.CopyTo(bytes, 33);
        return bytes;
    }

    private static void SetSetting(SqliteConnection c, string key, string value)
        => c.Exec("INSERT INTO settings(key,value) VALUES(@k,@v) " +
                  "ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            ("@k", key), ("@v", value));

    // ---------- подписки ----------

    /// <summary>Сохраняет подписку устройства. Один endpoint — одна запись, даже при смене аккаунта.</summary>
    public static bool Subscribe(SqliteConnection c, long userId, string endpoint, string p256dh,
        string auth, string userAgent, out string error)
    {
        error = "";
        endpoint = (endpoint ?? "").Trim();
        p256dh = (p256dh ?? "").Trim();
        auth = (auth ?? "").Trim();
        if (userId <= 0) { error = "Нет пользователя"; return false; }
        if (endpoint.Length is 0 or > (int)MaxEndpointLength) { error = "Некорректный адрес подписки"; return false; }
        if (EndpointError(endpoint) is { } endpointError) { error = endpointError; return false; }
        if (!IsValidKey(p256dh, 65) || !IsValidKey(auth, 16))
        {
            error = "Некорректные ключи подписки";
            return false;
        }

        try
        {
            // лимит устройств: старая подписка обновляется, новая сверх лимита отклоняется
            var existing = c.Long("SELECT COUNT(*) FROM push_subscriptions WHERE user_id=@u AND endpoint<>@e",
                ("@u", userId), ("@e", endpoint));
            if (existing >= MaxSubscriptionsPerUser)
            {
                error = "Слишком много устройств. Отключите уведомления на лишнем устройстве.";
                return false;
            }

            c.Exec("""
                INSERT INTO push_subscriptions(user_id, endpoint, p256dh, auth, user_agent, created_at)
                VALUES(@u, @e, @p, @a, @ua, @n)
                ON CONFLICT(endpoint) DO UPDATE SET
                  user_id=@u, p256dh=@p, auth=@a, user_agent=@ua
                """,
                ("@u", userId), ("@e", endpoint), ("@p", p256dh), ("@a", auth),
                ("@ua", AuthService.Cut(userAgent ?? "", 250)), ("@n", Db.Now()));
            return true;
        }
        catch (SqliteException ex)
        {
            error = "Не удалось сохранить подписку: " + ex.Message;
            return false;
        }
    }

    public static bool Unsubscribe(SqliteConnection c, long userId, string endpoint)
        => c.Exec("DELETE FROM push_subscriptions WHERE user_id=@u AND endpoint=@e",
            ("@u", userId), ("@e", (endpoint ?? "").Trim())) > 0;

    public static long DeviceCount(SqliteConnection c, long userId)
        => c.Long("SELECT COUNT(*) FROM push_subscriptions WHERE user_id=@u", ("@u", userId));

    public sealed record Subscription(long Id, long UserId, string Endpoint, string P256dh, string Auth);

    public static List<Subscription> Subscriptions(SqliteConnection c, long userId)
        => c.Rows("SELECT id, user_id, endpoint, p256dh, auth FROM push_subscriptions WHERE user_id=@u",
                ("@u", userId))
            .Select(r => new Subscription(
                Convert.ToInt64(r["id"]), Convert.ToInt64(r["user_id"]),
                Convert.ToString(r["endpoint"]) ?? "", Convert.ToString(r["p256dh"]) ?? "",
                Convert.ToString(r["auth"]) ?? ""))
            .ToList();

    /// <summary>Дешёвая проверка при каждой отправке: https на 443, без DNS и без разбора имени.</summary>
    private static bool IsPushAddress(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443;

    /// <summary>
    /// Форма адреса подписки: https на 443, без логина в URL и без локальных имён.
    /// Поле endpoint приходит от клиента, поэтому буквальные IP-адреса не принимаем:
    /// ни одна push-служба их не выдаёт.
    /// </summary>
    public static string? EndpointError(string endpoint)
    {
        const string message = "Адрес подписки должен быть https-адресом push-сервиса";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !IsPushAddress(uri) ||
            uri.UserInfo.Length > 0)
            return message;
        var host = uri.DnsSafeHost;
        if (host.Length == 0 || IPAddress.TryParse(host, out _) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return message;
        return null;
    }

    /// <summary>
    /// Проверка адреса при сохранении подписки: имя службы резолвится один раз и должно
    /// вести только на публичные адреса. При отправке DNS уже не трогаем.
    /// </summary>
    public static async Task<string?> EndpointErrorAsync(string endpoint, CancellationToken token)
    {
        if (EndpointError(endpoint) is { } error) return error;

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(new Uri(endpoint).DnsSafeHost, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "Не удалось проверить адрес подписки";
        }

        return addresses.Length > 0 && addresses.All(IsPublicAddress)
            ? null
            : "Адрес подписки должен вести на публичный push-сервис";
    }

    /// <summary>Публичный адрес: не локальный, не служебный и не из частных диапазонов.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] is not (0 or 10 or 127) &&
                   !(b[0] == 169 && b[1] == 254) &&               // link-local
                   !(b[0] == 172 && b[1] is >= 16 and <= 31) &&
                   !(b[0] == 192 && b[1] == 168) &&
                   !(b[0] == 100 && b[1] is >= 64 and <= 127) &&  // CGNAT
                   b[0] < 224;                                    // multicast и зарезервированные
        }

        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
        var bytes = address.GetAddressBytes();
        return bytes.Any(x => x != 0) && (bytes[0] & 0xFE) != 0xFC; // fc00::/7 — unique local
    }

    // ---------- отправка ----------

    /// <summary>Отправляет одно уведомление на одно устройство.</summary>
    public static async Task<PushResult> SendAsync(VapidKeys keys, Subscription sub, string payload,
        CancellationToken token)
    {
        if (!Uri.TryCreate(sub.Endpoint, UriKind.Absolute, out var uri) || !IsPushAddress(uri))
            return PushResult.Gone;

        byte[] body;
        try
        {
            body = EncryptPayload(sub.P256dh, sub.Auth, Encoding.UTF8.GetBytes(payload));
        }
        catch
        {
            // битые ключи подписки (например, после обновления браузера) — переподписка
            return PushResult.Gone;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.TryAddWithoutValidation("TTL", "86400");
            request.Headers.TryAddWithoutValidation("Urgency", "normal");
            request.Headers.TryAddWithoutValidation("Authorization",
                $"vapid t={CreateVapidToken(keys, uri)}, k={keys.PublicKey}");
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.TryAddWithoutValidation("Content-Encoding", "aes128gcm");
            request.Content = content;

            using var response = await Http.SendAsync(request, token);
            var code = (int)response.StatusCode;
            if (code is 200 or 201 or 202) return PushResult.Sent;
            if (code is 404 or 410) return PushResult.Gone;
            return PushResult.Failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PushResult.Failed;
        }
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>JWT для VAPID (ES256): aud — origin push-сервиса, срок 12 часов.</summary>
    public static string CreateVapidToken(VapidKeys keys, Uri endpoint)
    {
        var header = Base64Url(Encoding.UTF8.GetBytes("{\"typ\":\"JWT\",\"alg\":\"ES256\"}"));
        var exp = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
        var aud = $"{endpoint.Scheme}://{endpoint.Authority}";
        var claims = JsonSerializer.Serialize(new { aud, exp, sub = Subject });
        var payload = Base64Url(Encoding.UTF8.GetBytes(claims));
        var unsigned = header + "." + payload;

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(keys.PrivateKey), out _);
        var signature = ecdsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return unsigned + "." + Base64Url(signature);
    }

    /// <summary>
    /// Шифрование payload по RFC 8291 (aes128gcm): ECDH P-256, HKDF-SHA256 и AES-128-GCM.
    /// </summary>
    public static byte[] EncryptPayload(string p256dh, string auth, byte[] plaintext)
    {
        var uaPublic = FromBase64Url(p256dh);
        var authSecret = FromBase64Url(auth);
        if (uaPublic.Length != 65 || uaPublic[0] != 0x04 || authSecret.Length != 16)
            throw new CryptographicException("Некорректные ключи подписки");

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var asPublic = ExportUncompressedPublic(ephemeral);

        using var userKey = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] }
        });
        // сырой секрет ECDH: DeriveKeyMaterial хеширует его, и браузер payload не расшифрует
        var shared = ephemeral.DeriveRawSecretAgreement(userKey.PublicKey);

        var prk = HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret);
        var keyInfo = Encoding.UTF8.GetBytes("WebPush: info\0")
            .Concat(uaPublic).Concat(asPublic).ToArray();
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, keyInfo);

        var salt = RandomNumberGenerator.GetBytes(16);
        var prk2 = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk2, 16,
            Encoding.UTF8.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk2, 12,
            Encoding.UTF8.GetBytes("Content-Encoding: nonce\0"));

        // один рекорд: последний байт 0x02 означает конец данных
        var record = new byte[plaintext.Length + 1];
        plaintext.CopyTo(record, 0);
        record[^1] = 0x02;

        var cipher = new byte[record.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16))
            aes.Encrypt(nonce, record, cipher, tag);

        // заголовок RFC 8188: salt(16) + размер записи(4) + длина ключа(1) + ключ отправителя(65)
        var body = new byte[16 + 4 + 1 + asPublic.Length + cipher.Length + tag.Length];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16, 4), 4096);
        body[20] = (byte)asPublic.Length;
        asPublic.CopyTo(body, 21);
        cipher.CopyTo(body, 21 + asPublic.Length);
        tag.CopyTo(body, 21 + asPublic.Length + cipher.Length);
        return body;
    }

    /// <summary>JSON, который показывает сервис-воркер.</summary>
    public static string Payload(long notificationId, string kind, string title, string body, string link)
    {
        if (body.Length > MaxBodyChars) body = body[..MaxBodyChars].TrimEnd() + "…";
        return JsonSerializer.Serialize(new
        {
            id = notificationId,
            kind,
            title = title.Length > 120 ? title[..120] : title,
            body,
            link,
            tag = "triada-" + notificationId
        });
    }

    // ---------- помощники ----------

    private static bool IsValidKey(string value, int expectedBytes)
    {
        try { return FromBase64Url(value).Length == expectedBytes; }
        catch { return false; }
    }

    public static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string value)
    {
        var text = (value ?? "").Trim().Replace('-', '+').Replace('_', '/');
        text += (text.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(text);
    }

    // ---------- курсор для воркера ----------

    /// <summary>Номер последнего обработанного уведомления; при первом запуске — текущий максимум.</summary>
    public static long Cursor(SqliteConnection c)
    {
        var saved = Convert.ToString(c.Scalar("SELECT value FROM settings WHERE key=@k", ("@k", CursorSetting)));
        if (long.TryParse(saved, out var cursor)) return cursor;
        var max = c.Long("SELECT COALESCE(MAX(id),0) FROM notifications");
        MoveCursor(c, max);
        return max;
    }

    public static void MoveCursor(SqliteConnection c, long id)
        => SetSetting(c, CursorSetting, Math.Max(0, id).ToString());
}

/// <summary>
/// Рассылает новые внутренние уведомления на подписанные устройства. Курсор хранится
/// в settings, поэтому после перезапуска старое повторно не отправляется: каждое
/// уведомление уходит один раз, а подписка, которую служба отвергла, удаляется.
/// </summary>
public sealed class PushWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(5);
    private readonly Db _db;
    private readonly ILogger<PushWorker> _logger;

    public PushWorker(Db db, ILogger<PushWorker> logger)
    {
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SendNewAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _logger.LogWarning(ex, "Push dispatch failed"); }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task SendNewAsync(CancellationToken token)
    {
        VapidKeys keys;
        long cursor;
        long maxSeen;
        List<(long Id, long UserId, string Kind, string Title, string Body, string Link)> pending;

        using (var c = _db.Open())
        {
            maxSeen = c.Long("SELECT COALESCE(MAX(id),0) FROM notifications");
            if (!Notify.Enabled(c))
            {
                // уведомления выключены: курсор двигаем, чтобы после включения не было пачки старых
                PushNotifications.MoveCursor(c, maxSeen);
                return;
            }

            keys = PushNotifications.EnsureKeys(c);
            cursor = PushNotifications.Cursor(c);
            pending = c.Rows("""
                SELECT id, user_id, kind, title, body, link FROM notifications
                WHERE id > @c AND read_at=''
                ORDER BY id LIMIT 200
                """, ("@c", cursor))
                .Select(r => (
                    Convert.ToInt64(r["id"]),
                    Convert.ToInt64(r["user_id"]),
                    Convert.ToString(r["kind"]) ?? "info",
                    Convert.ToString(r["title"]) ?? "",
                    Convert.ToString(r["body"]) ?? "",
                    Convert.ToString(r["link"]) ?? ""))
                .ToList();
        }

        var sent = 0;
        foreach (var item in pending)
        {
            using var c = _db.Open();
            var subscriptions = PushNotifications.Subscriptions(c, item.UserId);
            if (subscriptions.Count == 0) continue;

            var payload = PushNotifications.Payload(item.Id, item.Kind, item.Title, item.Body, item.Link);
            foreach (var sub in subscriptions)
            {
                var result = await PushNotifications.SendAsync(keys, sub, payload, token);
                if (result == PushResult.Gone)
                    c.Exec("DELETE FROM push_subscriptions WHERE id=@id", ("@id", sub.Id));
                else if (result == PushResult.Sent)
                    sent++;
            }
        }

        // прочитанные и чужие записи не отправляем, но курсор перешагиваем
        using (var c = _db.Open())
        {
            var next = pending.Count > 0 ? pending[^1].Id : maxSeen;
            if (next > cursor) PushNotifications.MoveCursor(c, next);
        }

        if (sent > 0) _logger.LogInformation("Push sent: {Count} device(s)", sent);
    }
}
