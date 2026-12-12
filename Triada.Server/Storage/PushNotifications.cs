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
/// Будит PushWorker сразу после появления уведомления: без ожидания очередного опроса.
/// </summary>
public static class PushSignal
{
    private static readonly SemaphoreSlim Gate = new(0, 1);

    public static void Pulse()
    {
        try { Gate.Release(); }
        catch (SemaphoreFullException) { /* сигнал уже есть */ }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Ждёт сигнал не дольше таймаута (false — истекло время).</summary>
    public static async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken token)
    {
        try { return await Gate.WaitAsync(timeout, token); }
        catch (OperationCanceledException) { throw; }
        catch (ObjectDisposedException) { return false; }
    }
}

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
    /// <summary>Отправка на устройство: результат и код ответа push-службы для журнала доставки.</summary>
    public static async Task<(PushResult Result, int Code)> SendAsync(VapidKeys keys, Subscription sub,
        string payload, CancellationToken token, string urgency = "normal")
    {
        if (!Uri.TryCreate(sub.Endpoint, UriKind.Absolute, out var uri) || !IsPushAddress(uri))
            return (PushResult.Gone, 0);

        byte[] body;
        try
        {
            body = EncryptPayload(sub.P256dh, sub.Auth, Encoding.UTF8.GetBytes(payload));
        }
        catch
        {
            // битые ключи подписки (например, после обновления браузера) — переподписка
            return (PushResult.Gone, 0);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.TryAddWithoutValidation("TTL", urgency == "high" ? "86400" : "43200");
            request.Headers.TryAddWithoutValidation("Urgency", urgency);
            request.Headers.TryAddWithoutValidation("Authorization",
                $"vapid t={CreateVapidToken(keys, uri)}, k={keys.PublicKey}");
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.TryAddWithoutValidation("Content-Encoding", "aes128gcm");
            request.Content = content;

            using var response = await Http.SendAsync(request, token);
            var code = (int)response.StatusCode;
            if (code is 200 or 201 or 202) return (PushResult.Sent, code);
            if (code is 404 or 410) return (PushResult.Gone, code);
            return (PushResult.Failed, code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (PushResult.Failed, 0);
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

    /// <summary>
    /// Текст для плашки: без путей к файлам и длинных номеров — на заблокированном экране
    /// это видит любой. Причины ошибок остаются во внутреннем уведомлении целиком.
    /// </summary>
    public static string Clean(string text)
    {
        var clean = PathPattern.Replace(text ?? "", "…");
        clean = LongNumberPattern.Replace(clean, "…");
        return clean.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static readonly System.Text.RegularExpressions.Regex PathPattern = new(
        @"[A-Za-z]:\\[^\s""']+|/(?:var|home|usr|tmp|etc|srv)/[^\s""']+",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex LongNumberPattern = new(
        @"\+?\d[\d\s\-()]{9,}\d",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// JSON, который показывает сервис-воркер. Список ids нужен для сводки: один показ
    /// относится к нескольким уведомлениям, и квитанция уходит по всем сразу.
    /// </summary>
    public static string Payload(long notificationId, string kind, string title, string body, string link,
        long device = 0, IReadOnlyList<long>? receiptIds = null, string? tag = null)
    {
        body = Clean(body);
        if (body.Length > MaxBodyChars) body = body[..MaxBodyChars].TrimEnd() + "…";
        receiptIds ??= notificationId > 0 ? [notificationId] : [];
        return JsonSerializer.Serialize(new
        {
            id = notificationId,
            ids = receiptIds,
            kind,
            title = title.Length > 120 ? title[..120] : title,
            body,
            link,
            // id подписки: квитанция покажет, на каком именно устройстве появилась плашка
            device,
            tag = tag ?? "triada-" + notificationId
        });
    }

    /// <summary>
    /// Старый service worker присылает квитанцию без device. Показ можно отнести
    /// к устройству только когда оно одно: иначе неизвестно, какое из них показало
    /// плашку, и чужие отметки были бы ложью. Возвращает 0, если устройство неизвестно.
    /// </summary>
    public static long ReceiptDevice(SqliteConnection c, long userId, IReadOnlyList<long> ids, long device)
    {
        if (device > 0 || ids.Count == 0) return device;
        var devices = c.Rows($"""
            SELECT DISTINCT subscription_id FROM push_deliveries
            WHERE user_id=@u AND notification_id IN ({string.Join(",", ids)})
            """, ("@u", userId));
        return devices.Count == 1 ? Convert.ToInt64(devices[0]["subscription_id"]) : 0;
    }

    /// <summary>
    /// Плашка сводки за тихие часы: id=0 у общей плашки, а показ относится ко всем
    /// уведомлениям пачки, поэтому в payload идёт их список и id своего устройства.
    /// </summary>
    public static string DigestPayload(int count, IReadOnlyList<string> titles, long device,
        IReadOnlyList<long> receiptIds)
        => Payload(0, "info", $"Накопилось уведомлений: {count}",
            string.Join(" · ", titles) + (count > titles.Count ? " и другие" : ""),
            "#/notifications", device, receiptIds, "triada-digest");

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

}
