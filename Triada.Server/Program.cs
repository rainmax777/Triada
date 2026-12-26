using System.Net;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Triada.Api;
using Triada.Auth;
using Triada.Data;

// русский текст в консоли при двойном клике по exe (без chcp в .cmd)
try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }

// Восстановление пароля владельца без входа в интерфейс (кнопка в Triada.Manager).
// Работает на запущенной службе: SQLite в режиме WAL допускает такую запись.
var resetAt = Array.FindIndex(args, a =>
    string.Equals(a, "--reset-owner-password", StringComparison.OrdinalIgnoreCase));
if (resetAt >= 0)
{
    var dataDir = resetAt + 1 < args.Length && !args[resetAt + 1].StartsWith("--")
        ? args[resetAt + 1]
        : Db.Env("TRIADA_DATA_DIR", Path.Combine(AppContext.BaseDirectory, "data"));
    var passwordAt = Array.FindIndex(args, a =>
        string.Equals(a, "--password", StringComparison.OrdinalIgnoreCase));
    var password = passwordAt >= 0 && passwordAt + 1 < args.Length ? args[passwordAt + 1] : null;

    var (result, error) = OwnerRecovery.Reset(dataDir, password);
    if (result is null)
    {
        Console.Error.WriteLine("Не удалось сбросить пароль владельца: " + error);
        Environment.ExitCode = 1;
        return;
    }

    // значения для Triada.Manager: он показывает пароль, но не пишет его в журнал
    Console.WriteLine("LOGIN=" + result.Login);
    Console.WriteLine("PASSWORD=" + result.Password);
    Console.WriteLine("DB=" + result.DbPath);
    if (result.PasswordFile is not null) Console.WriteLine("FILE=" + result.PasswordFile);
    Console.WriteLine("Пароль владельца восстановлен, прежние сеансы закрыты.");
    return;
}

// Пароль владельца для сброса базы: первая строка stdin или --password.
static string ReadPasswordArg(string[] argv)
{
    var value = "";
    try
    {
        if (Console.IsInputRedirected) value = (Console.ReadLine() ?? "").TrimEnd('\r', '\n');
    }
    catch { }
    if (value.Length == 0)
    {
        var passwordAt = Array.FindIndex(argv, a =>
            string.Equals(a, "--password", StringComparison.OrdinalIgnoreCase));
        if (passwordAt >= 0 && passwordAt + 1 < argv.Length) value = argv[passwordAt + 1];
    }
    return value;
}

// Папка данных из аргумента команды или из окружения по умолчанию.
static string DataDirArg(string[] argv, int at)
    => at + 1 < argv.Length && !argv[at + 1].StartsWith("--")
        ? argv[at + 1]
        : Db.Env("TRIADA_DATA_DIR", Path.Combine(AppContext.BaseDirectory, "data"));

// Проверка пароля владельца без изменений: менеджер вызывает её до остановки сервера.
var checkOwnerAt = Array.FindIndex(args, a =>
    string.Equals(a, "--check-owner-password", StringComparison.OrdinalIgnoreCase));
if (checkOwnerAt >= 0)
{
    var (ownerLogin, checkError) = DatabaseReset.VerifyOwner(
        DataDirArg(args, checkOwnerAt), ReadPasswordArg(args));
    if (ownerLogin is null)
    {
        Console.Error.WriteLine(checkError);
        Environment.ExitCode = 1;
        return;
    }
    Console.WriteLine("LOGIN=" + ownerLogin);
    return;
}

// Сброс базы данных из Triada.Manager: пароль владельца приходит в stdin
// (первая строка) или в --password; перед удалением делается копия базы.
var resetDbAt = Array.FindIndex(args, a =>
    string.Equals(a, "--reset-database", StringComparison.OrdinalIgnoreCase));
if (resetDbAt >= 0)
{
    var dataDir = DataDirArg(args, resetDbAt);
    var password = ReadPasswordArg(args);

    bool HasFlag(string flag) => args.Any(a =>
        string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
    var options = new DatabaseResetOptions(
        KeepStaff: HasFlag("--keep-staff"),
        KeepStudents: HasFlag("--keep-students"),
        KeepCatalog: HasFlag("--keep-catalog"),
        KeepSettings: HasFlag("--keep-settings"),
        FullReset: HasFlag("--full-reset"));

    var (result, error) = DatabaseReset.Reset(dataDir, password, options);
    if (result is null)
    {
        Console.Error.WriteLine(error);
        Environment.ExitCode = 1;
        return;
    }

    Console.WriteLine("DB=" + result.DbPath);
    Console.WriteLine("BACKUP=" + result.BackupPath);
    Console.WriteLine("LOGIN=" + result.OwnerLogin);
    if (result.FullReset)
    {
        // новые временные пароли нужны только Triada.Manager: он показывает их и не пишет в журнал
        Console.WriteLine("OWNER_PASSWORD=" + result.OwnerPassword);
        Console.WriteLine("ADMIN_LOGIN=" + result.AdminLogin);
        Console.WriteLine("ADMIN_PASSWORD=" + result.AdminPassword);
        Console.WriteLine("DEVELOPER_LOGIN=" + result.DeveloperLogin);
        Console.WriteLine("DEVELOPER_PASSWORD=" + result.DeveloperPassword);
        if (result.PasswordsFile is not null) Console.WriteLine("PASSWORDS_FILE=" + result.PasswordsFile);
    }
    Console.WriteLine("База данных сброшена. Резервная копия: " + result.BackupPath);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Порт: PORT (так задают облачные хостинги) → TRIADA_PORT → 5080.
// Нулевые/пустые значения из окружения игнорируем, иначе приложение встанет на случайный порт.
static string PickPort()
{
    foreach (var name in new[] { "PORT", "TRIADA_PORT" })
    {
        var raw = Db.Env(name, "");
        if (int.TryParse(raw, out var n) && n is > 0 and < 65536) return raw;
    }
    return "5080";
}

var port = PickPort();
var explicitUrls = Db.Env("TRIADA_URLS", Db.Env("ASPNETCORE_URLS", ""));
if (explicitUrls.Length > 0)
    builder.WebHost.UseUrls(explicitUrls);
else if (!args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// За reverse-proxy (nginx/Caddy/облачный балансировщик) берём протокол и IP из X-Forwarded-*.
var trustProxy = Db.Env("TRIADA_TRUST_PROXY", "") is "1" or "true" or "yes";
if (trustProxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 2;
        o.KnownNetworks.Clear();
        o.KnownProxies.Clear();
    });
}
// Ограничения запросов: приложение не рассчитано на большие тела и долгие заголовки.
builder.WebHost.ConfigureKestrel(o =>
{
    o.AddServerHeader = false;
    // до 6 МБ: скриншот к обращению об ошибке (сам файл ограничен 5 МБ)
    o.Limits.MaxRequestBodySize = 6 * 1024 * 1024;
    o.Limits.MaxRequestLineSize = 8 * 1024;
    o.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
    o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
    o.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
});

// Список разрешённых Host: защита от подмены заголовка Host и случайных доменов.
var allowedHosts = Db.Env("TRIADA_ALLOWED_HOSTS", "");
if (allowedHosts.Length > 0) builder.Configuration["AllowedHosts"] = allowedHosts;

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    static string Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    // общий предел на IP: отдельно API и статика (шрифты/иконки грузятся пачкой)
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var api = ctx.Request.Path.StartsWithSegments("/api");
        return RateLimitPartition.GetFixedWindowLimiter(Ip(ctx) + (api ? "|api" : "|web"), _ =>
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = api ? 240 : 600,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    // вход: не больше 10 попыток за 5 минут с одного IP (дополнительно к блокировке по логину)
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx) + "|login", _ =>
        new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(5),
            QueueLimit = 0,
            AutoReplenishment = true
        }));

    o.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = "Слишком много запросов. Попробуйте через минуту." }, Api.Json);
    };
});

// Загрузка обновлений: ZIP со сборкой заметно больше скриншотов, поднимаем лимит формы.
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
    o.MultipartBodyLengthLimit = 420L * 1024 * 1024);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });

builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddHostedService<BackupWorker>();
builder.Services.AddHostedService<ReminderWorker>();
// фоновая проверка ожидающих онлайн-платежей: оплата зачисляется и без уведомления от ЮKassa
builder.Services.AddHostedService<OnlinePaymentWorker>();
builder.Services.AddHostedService<SessionCleanupWorker>();
builder.Services.AddHostedService<UpdatePackageCleanupWorker>();
builder.Services.AddHostedService<ReleaseWorker>();
// push-уведомления на подключённые устройства: ПК и телефоны (Web Push)
builder.Services.AddHostedService<PushWorker>();
builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(o =>
{
    o.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});

var app = builder.Build();
var startupDataDir = Db.Env("TRIADA_DATA_DIR", Path.Combine(app.Environment.ContentRootPath, "db"));
try { RestoreStore.ApplyPending(startupDataDir, app.Logger); }
catch (Exception ex) { app.Logger.LogError(ex, "Restore at startup failed"); }
var db = app.Services.GetRequiredService<Db>();
var dataRoot = Path.GetDirectoryName(db.FilePath) ?? ".";
// старые пакеты и копии обновлений не должны занимать диск бесконечно
try { UpdateStore.Prune(dataRoot); }
catch (Exception ex) { app.Logger.LogWarning(ex, "Update prune failed"); }
// после успешной установки пакет и распакованная сборка не нужны — остаётся бэкап
try { UpdateStore.CleanupPackages(dataRoot); }
catch (Exception ex) { app.Logger.LogWarning(ex, "Update package cleanup failed"); }
// служба могла записать result.json без версии — дописываем версию запущенной сборки
try { UpdateStore.RepairResultVersion(dataRoot, UpdateStore.ReadAppVersion(app.Environment.ContentRootPath)); }
catch (Exception ex) { app.Logger.LogWarning(ex, "Update result version repair failed"); }

// ---------- защита и обработка ошибок ----------
if (trustProxy) app.UseForwardedHeaders();

app.Use(async (ctx, next) =>
{
    // адрес запроса попадёт в журнал действий: откуда пришло изменение
    Audit.SetRequestIp(ctx.Connection.RemoteIpAddress?.ToString());
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Content-Security-Policy"] =
        "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; " +
        "script-src 'self'; connect-src 'self'; manifest-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    h["Cross-Origin-Opener-Policy"] = "same-origin";
    h["Cross-Origin-Resource-Policy"] = "same-origin";
    // HSTS только при реальном HTTPS (за reverse-proxy — по X-Forwarded-Proto)
    if (ctx.Request.IsHttps) h["Strict-Transport-Security"] = "max-age=15552000; includeSubDomains";

    if (ctx.Request.Method is "POST" or "PUT" or "DELETE" or "PATCH")
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            !string.Equals(uri.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsJsonAsync(new { error = "Запрос с чужого домена запрещён" }, Api.Json);
            return;
        }
    }

    try
    {
        await next();
    }
    catch (ApiException ex)
    {
        if (ctx.Response.HasStarted) throw;
        ctx.Response.Clear();
        ctx.Response.StatusCode = ex.Status;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }, Api.Json);
    }
    catch (SqliteException ex)
    {
        app.Logger.LogWarning(ex, "SQLite error");
        if (ctx.Response.HasStarted) throw;
        ctx.Response.Clear();
        ctx.Response.StatusCode = 400;
        var message = ex.SqliteErrorCode == 19
            ? "Не удалось сохранить: запись уже существует или нарушены связи"
            : "Ошибка базы данных";
        await ctx.Response.WriteAsJsonAsync(new { error = message }, Api.Json);
    }
    catch (Exception ex) when (ex is System.Text.Json.JsonException || ex.InnerException is System.Text.DecoderFallbackException)
    {
        if (ctx.Response.HasStarted) throw;
        ctx.Response.Clear();
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsJsonAsync(new { error = "Некорректный формат данных запроса" }, Api.Json);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled error");
        if (ctx.Response.HasStarted) throw;
        ctx.Response.Clear();
        ctx.Response.StatusCode = 500;
        await ctx.Response.WriteAsJsonAsync(new { error = "Внутренняя ошибка: " + ex.Message }, Api.Json);
    }
});

// Режим разработчика: изменения школьных данных запрещены на сервере.
// Разрешены только маршруты обслуживания, вход/выход, смена пароля и обращения
// об ошибках — каждый помечен меткой DeveloperWrite на самом маршруте.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE")
    {
        var user = ctx.User();
        if (user?.IsDeveloper == true && !Api.IsDeveloperWriteAllowed(ctx) && !user.Can("dev.write"))
            throw new ApiException("Режим разработчика: сохранение данных запрещено", 403);
    }
    await next();
});

// Права администратора: владелец точечно закрывает разделы в карточке сотрудника.
// Проверка стоит на сервере, поэтому прямой переход по ссылке тоже получает 403.
app.Use(async (ctx, next) =>
{
    var user = ctx.User();
    // разработчик в чужом кабинете остаётся в режиме просмотра без этих прав
    if (user is { IsAdmin: true, IsDeveloper: false, MustChangePassword: false })
    {
        var section = Permissions.ForPath(ctx.Request.Path);
        if (section is not null && !user.Can(section))
            throw new ApiException("Доступ к разделу закрыт владельцем", 403);
    }
    await next();
});

app.UseRateLimiter();

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.File.Name;
        // код оболочки не хэшируется браузером — всегда перепроверяем, чтобы обновления доходили
        if (path is "index.html" or "sw.js" or "manifest.webmanifest"
            || path.EndsWith(".js") || path.EndsWith(".css"))
            ctx.Context.Response.Headers.CacheControl = "no-cache";
        else
            ctx.Context.Response.Headers.CacheControl = "public, max-age=3600";
    }
});

app.MapGet("/api/health", (HttpContext ctx) =>
{
    // Подробности (версия, PID, база) — только для своего компьютера: так спрашивают
    // служба, Triada.Manager и скрипты. Снаружи отвечаем только «работаю».
    var ip = ctx.Connection.RemoteIpAddress;
    if (ip is null || !System.Net.IPAddress.IsLoopback(ip)) return Api.Ok(new { ok = true });
    return Api.Ok(new
    {
        ok = true,
        version = HealthVersion(),
        // версия именно запущенной сборки: по ней служба-супервизор отличает новую
        // сборку от старой, которая ещё может отвечать на том же порту
        running = RunningVersion(),
        pid = Environment.ProcessId,
        time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        db = Path.GetFileName(db.FilePath)
    });
});

AuthApi.Map(app);
MetaApi.Map(app);
DashboardApi.Map(app);
MeApi.Map(app);
OnlinePaymentsApi.Map(app);
CalendarApi.Map(app);
AbsenceApi.Map(app);
    TrainerApi.Map(app);
    HomeworkApi.Map(app);
    StudentMediaApi.Map(app);
    AdminApi.Map(app);
    BackupApi.Map(app);
    UpdateApi.Map(app);
    ReleaseApi.Map(app);
    ClosureApi.Map(app);
    FinanceApi.Map(app);
    OpsApi.Map(app);
    ExcelExport.Map(app);
    SearchApi.Map(app);
    PrivacyApi.Map(app);
    FeedbackApi.Map(app);
    PushApi.Map(app);
    PwaApi.Map(app);

app.MapFallback("/api/{**rest}", () => Api.Fail("Раздел API не найден", 404));
app.MapFallbackToFile("index.html");

// ---------- адреса для доступа с телефонов ----------
static List<string> LanAddresses()
{
    var list = new List<string>();
    foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
    {
        // один сбойный (обычно виртуальный) адаптер не должен ломать список остальных
        try
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
            var name = ni.Name + " " + ni.Description;
            // vEthernet/Hyper-V не исключаем: на многих ПК именно через него виден Wi-Fi/Ethernet
            if (new[] { "VirtualBox", "VMware", "Tailscale", "WireGuard", "WSL", "Bluetooth", "Loopback", "Tunnel" }
                .Any(v => name.Contains(v, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var addr in ni.GetIPProperties().UnicastAddresses)
            {
                if (addr.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                var ip = addr.Address.ToString();
                if (ip.StartsWith("169.254")) continue;
                // 100.64.0.0/10 — CGNAT (мобильный интернет, Tailscale); с телефона по такому адресу не зайти
                var octets = ip.Split('.');
                if (octets.Length == 4 && octets[0] == "100" && int.TryParse(octets[1], out var o2) && o2 is >= 64 and <= 127) continue;
                if (!list.Contains(ip)) list.Add(ip);
            }
        }
        catch { }
    }
    // сначала самый вероятный адрес для телефона в Wi-Fi, потом остальные
    int Rank(string ip) => ip.StartsWith("192.168.") ? 0 : ip.StartsWith("10.") ? 1 : 2;
    return list.OrderBy(Rank).ToList();
}

app.Lifetime.ApplicationStarted.Register(() =>
{
    // реальный адрес прослушивания: его может задать launchSettings, --urls или PORT
    var bound = app.Urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                ?? $"http://0.0.0.0:{port}";
    var boundPort = Uri.TryCreate(bound, UriKind.Absolute, out var boundUri)
        ? boundUri.Port.ToString()
        : port;

    Console.WriteLine();
    Console.WriteLine("  ТриадА · школа танцев и ударного искусства");
    Console.WriteLine("  ------------------------------------------------");
    Console.WriteLine($"  База данных: {db.FilePath}");
    Console.WriteLine($"  На этом ПК:  http://localhost:{boundPort}");
    foreach (var ip in trustProxy ? new List<string>() : LanAddresses())
        Console.WriteLine($"  В сети:      http://{ip}:{boundPort}   (для телефонов)");
    Console.WriteLine("  Остановить:  Ctrl+C");
    Console.WriteLine();

    if (!args.Contains("--no-browser") && OperatingSystem.IsWindows())
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = $"http://localhost:{boundPort}",
                UseShellExecute = true
            });
        }
        catch { }
    }
});

// версия запущенного процесса (задаётся при сборке релиза: -p:Version=…)
static string RunningVersion()
{
    try
    {
        var assembly = System.Reflection.Assembly.GetEntryAssembly();
        var info = assembly?
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return (plus > 0 ? info[..plus] : info).Trim();
        }
        var version = assembly?.GetName().Version;
        return version is null ? "" : $"{version.Major}.{version.Minor}.{version.Build}";
    }
    catch { return ""; }
}

// версия для /api/health — та же build.json, что показывает раздел обновлений
static string HealthVersion()
{
    try
    {
        var manifest = Path.Combine(AppContext.BaseDirectory, "build.json");
        if (File.Exists(manifest))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
            if (doc.RootElement.TryGetProperty("version", out var value) &&
                value.GetString() is { Length: > 0 } version)
                return version;
        }
    }
    catch { }
    return "1.0.0";
}

app.Run();
