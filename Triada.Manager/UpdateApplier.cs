using System.Text.Json;
using Triada.Data;

namespace Triada.Manager;

internal sealed class UpdateJobData
{
    public string Kind { get; set; } = "";
    public string Stamp { get; set; } = "";
    public string RequestedAt { get; set; } = "";
    public string RequestedBy { get; set; } = "";
}

internal sealed class UpdateResultData
{
    public string Kind { get; set; } = "";
    public string Stamp { get; set; } = "";
    public bool Ok { get; set; }
    public bool RolledBack { get; set; }
    public string Error { get; set; } = "";
    public string FinishedAt { get; set; } = "";
    public string Version { get; set; } = "";
}

/// <summary>
/// Применение обновления, подготовленного веб-сервером. Работает внутри службы-супервизора:
/// сервер уже остановлен, поэтому файлы можно заменить, а при неудачном запуске или сбое
/// копирования — вернуть прежнюю сборку и базу из резервной копии.
/// </summary>
internal static class UpdateApplier
{
    private static readonly JsonSerializerOptions ReadJson =
        new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

    private static readonly JsonSerializerOptions WriteJson =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // то же место, где задание сохранил сервер: <папка данных>\update-job.json
    private static string RootDir => Path.Combine(AppPaths.DataDir, "updates");
    private static string JobPath => Path.Combine(AppPaths.DataDir, "update-job.json");
    private static string StampDir(string stamp) => Path.Combine(RootDir, stamp);

    /// <summary>Забирает задание, созданное сервером (файл удаляется после завершения).</summary>
    public static UpdateJobData? TakePending()
    {
        try
        {
            if (!File.Exists(JobPath)) return null;
            var job = JsonSerializer.Deserialize<UpdateJobData>(File.ReadAllText(JobPath), ReadJson);
            if (job is null || !IsSafeStamp(job.Stamp) || job.Kind is not ("install" or "rollback"))
            {
                ManagerLog.Write("update: empty or invalid job, ignored");
                TryDelete(JobPath);
                return null;
            }
            return job;
        }
        catch (Exception ex)
        {
            ManagerLog.Write("update: cannot read job: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Копирует подготовленную сборку или возвращает резервную копию. При сбое копирования
    /// новая сборка не остаётся наполовину: прежняя сборка возвращается сразу же.
    /// </summary>
    public static UpdateApplyOutcome ApplyFiles(UpdateJobData job, out string error, out bool restored)
    {
        error = "";
        restored = false;
        var dir = StampDir(job.Stamp);
        try
        {
            UpdateApplyOutcome outcome;
            if (job.Kind == "rollback")
            {
                Log(job, "возвращаю сборку и базу из резервной копии");
                outcome = UpdateApply.Rollback(
                    Path.Combine(dir, "backup", "app"),
                    Path.Combine(dir, "backup", "db", "triada.db"),
                    AppPaths.Dir, AppPaths.DataDir, job.Stamp, out error);
            }
            else
            {
                Log(job, "копирую новую сборку");
                outcome = UpdateApply.Install(Path.Combine(dir, "pkg"), AppPaths.Dir, AppPaths.DataDir, dir,
                    job.Stamp, out error, out restored, message => Log(job, message));
            }

            if (outcome == UpdateApplyOutcome.Ok)
                Log(job, job.Kind == "rollback" ? "сборка и база возвращены из резервной копии" : "новая сборка скопирована");
            else
                Log(job, (restored ? "копирование прервано, прежняя сборка возвращена: " : "ошибка: ") + error);
            return outcome;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log(job, "ошибка: " + ex.Message);
            return UpdateApplyOutcome.Failed;
        }
    }

    /// <summary>
    /// Версия сборки, которая уже лежит в папке приложения: build.json новой сборки,
    /// затем метаданные Triada.dll. Не зависит от pkg и package.json — их убирают
    /// после установки, а версия нужна и при откате.
    /// </summary>
    public static string InstalledVersion(string fallback = "")
    {
        var path = Path.Combine(AppPaths.Dir, "build.json");
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var key in new[] { "version", "Version" })
                    if (doc.RootElement.TryGetProperty(key, out var value) &&
                        value.ValueKind == JsonValueKind.String)
                    {
                        var text = (value.GetString() ?? "").Trim();
                        if (text.Length > 0) return text;
                    }
            }
        }
        catch { }

        try
        {
            var dll = Path.Combine(AppPaths.Dir, "Triada.dll");
            if (File.Exists(dll))
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(dll);
                var text = (info.ProductVersion ?? info.FileVersion ?? "").Trim();
                if (text.Length > 0) return text;
            }
        }
        catch { }
        return (fallback ?? "").Trim();
    }

    /// <summary>Версия сборки, которую мы только что разложили: из пакета или из резервной копии.</summary>
    public static string ExpectedVersion(UpdateJobData job)
    {
        try
        {
            var path = job.Kind == "rollback"
                ? Path.Combine(StampDir(job.Stamp), "backup", "app", "build.json")
                : Path.Combine(StampDir(job.Stamp), "pkg", "build.json");
            if (!File.Exists(path)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var key in new[] { "version", "Version" })
                if (doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                    return (value.GetString() ?? "").Trim();
        }
        catch { }
        return "";
    }

    /// <summary>
    /// Ждёт ответа именно новой сборки. Недостаточно «кто-то ответил 200»: сервер мог
    /// подняться не тот или старая сборка могла ещё держать порт. Поэтому проверяются
    /// версия запущенного процесса и его pid, а также что запущенный через server.cmd
    /// процесс ещё жив (иначе нечего ждать все 5 минут).
    /// </summary>
    public static bool WaitHealth(int port, string expectedVersion, int seconds,
        Func<bool>? serverExited = null, Action<string>? log = null, DateTime? notBefore = null)
    {
        var startedAt = notBefore ?? DateTime.Now;
        var want = (expectedVersion ?? "").Trim();
        var until = DateTime.UtcNow.AddSeconds(Math.Max(1, seconds));
        var last = "нет ответа";
        var lastReport = DateTime.UtcNow;

        while (DateTime.UtcNow < until)
        {
            if (serverExited?.Invoke() == true)
            {
                log?.Invoke("сервер завершился, не ответив на проверку здоровья: " + last);
                return false;
            }

            HealthStatus check;
            try { check = ServerControl.CheckHealthAsync(port).GetAwaiter().GetResult(); }
            catch (Exception ex) { check = new HealthStatus(false, ex.Message, 0, "", ""); }

            if (check.Ok)
            {
                if (!IsFreshServer(check, startedAt))
                    last = $"отвечает старый процесс (pid {check.Pid})";
                else if (VersionMatches(check, want, out var mismatch))
                {
                    log?.Invoke($"новая сборка ответила: pid {check.Pid}, версия {Describe(check)}");
                    return true;
                }
                else last = mismatch;
            }
            else last = check.Detail;

            if (log != null && DateTime.UtcNow - lastReport >= TimeSpan.FromSeconds(15))
            {
                log($"жду ответа новой сборки ({DateTime.Now:HH:mm:ss}): {last}");
                lastReport = DateTime.UtcNow;
            }
            Thread.Sleep(500);
        }

        log?.Invoke($"новая сборка не ответила за {seconds} с: {last}");
        return false;
    }

    /// <summary>Сервер должен быть новым процессом, а не остатком прежнего запуска.</summary>
    private static bool IsFreshServer(HealthStatus health, DateTime notBefore)
    {
        if (health.Pid <= 0) return true; // прежняя сборка не сообщает pid
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(health.Pid);
            if (!string.Equals(process.ProcessName, "Triada", StringComparison.OrdinalIgnoreCase))
                return false;
            return process.StartTime >= notBefore.AddSeconds(-3);
        }
        catch { return false; }
    }

    /// <summary>
    /// Сверяет версию запущенного процесса с установленной сборкой. Сборки без версии
    /// в метаданных (старые) проверяются только по факту ответа.
    /// </summary>
    private static bool VersionMatches(HealthStatus health, string expected, out string mismatch)
    {
        mismatch = "";
        if (expected.Length == 0) return true;
        var running = (health.Running ?? "").Trim();
        if (running.Length == 0 || running is "1.0.0" or "1.0.0.0") return true;
        if (string.Equals(running, expected, StringComparison.OrdinalIgnoreCase)) return true;
        mismatch = $"отвечает сборка {running}, ожидалась {expected}";
        return false;
    }

    private static string Describe(HealthStatus health) =>
        (health.Running ?? "").Length > 0 ? health.Running! : (health.Version ?? "?");

    public static void Complete(UpdateJobData job, bool ok, bool rolledBack, string error, string version = "")
    {
        try
        {
            Directory.CreateDirectory(StampDir(job.Stamp));
            var result = new UpdateResultData
            {
                Kind = job.Kind,
                Stamp = job.Stamp,
                Ok = ok,
                RolledBack = rolledBack,
                Error = error,
                FinishedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Version = version
            };
            var path = Path.Combine(StampDir(job.Stamp), "result.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(result, WriteJson));
            File.Move(path + ".tmp", path, true);
            Log(job, ok ? "установка завершена" : "установка не удалась: " + error);
        }
        catch (Exception ex)
        {
            ManagerLog.Write("update: cannot write result: " + ex.Message);
        }

        TryDelete(JobPath);
        ManagerLog.Write($"update: {job.Kind} {job.Stamp} ok={ok} rolledBack={rolledBack} {error}");
    }

    public static void Log(UpdateJobData job, string message)
    {
        try
        {
            Directory.CreateDirectory(StampDir(job.Stamp));
            File.AppendAllText(Path.Combine(StampDir(job.Stamp), "install.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] служба: {message}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Удаляет остатки заменённых файлов (.old-*), которые уже никто не держит.</summary>
    public static void CleanupRenamedFiles()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppPaths.Dir, "*.old-*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static bool IsSafeStamp(string stamp) =>
        stamp.Length is > 0 and <= 48 && stamp.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_');

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
