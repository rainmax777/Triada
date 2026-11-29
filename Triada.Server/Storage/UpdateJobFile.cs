using System.Text.Json;

namespace Triada.Data;

/// <summary>Задание для службы-супервизора: что сделать с папкой сборки при перезапуске.</summary>
public sealed class UpdateJob
{
    public string Kind { get; set; } = "";
    public string Stamp { get; set; } = "";
    public string RequestedAt { get; set; } = "";
    public string RequestedBy { get; set; } = "";
}

/// <summary>Задание из data\update-job.json глазами раздела «Обновления».</summary>
public sealed class UpdateJobState
{
    public string Kind { get; set; } = "";
    public string Stamp { get; set; } = "";
    public string RequestedAt { get; set; } = "";
    public string RequestedBy { get; set; } = "";
    public double AgeMinutes { get; set; }
    public string TargetVersion { get; set; } = "";
    public string RunningVersion { get; set; } = "";
    public bool HasResult { get; set; }
    public string ResultVersion { get; set; } = "";
    public bool CanCancel { get; set; }
    /// <summary>Почему снять нельзя; пусто, когда можно.</summary>
    public string CancelReason { get; set; } = "";
}

/// <summary>
/// Чтение и снятие задания службе. Правило отмены одно на веб-сервер и менеджер:
/// задание считается зависшим, если служба его не выполнила за StaleAfter, а снять его
/// можно только когда сервер уже работает на версии задания — тогда файлы менять нечего
/// и удаление update-job.json ничего не прервёт. Пакет и резервная копия не трогаются.
/// </summary>
public static class UpdateJobFile
{
    public const string FileName = "update-job.json";
    public const string ResultFileName = "result.json";

    /// <summary>После этого времени задание считается зависшим: служба его не выполнила.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string RootDir(string dataDir) => Path.Combine(dataDir, "updates");
    public static string StampDir(string dataDir, string stamp) => Path.Combine(RootDir(dataDir), stamp);
    public static string PathIn(string dataDir) => Path.Combine(dataDir, FileName);

    public static bool IsSafeStamp(string stamp) =>
        stamp.Length is > 0 and <= 48 && stamp.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_');

    public static UpdateJob? Read(string dataDir)
    {
        try
        {
            var path = PathIn(dataDir);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<UpdateJob>(File.ReadAllText(path), Json);
        }
        catch { return null; }
    }

    public static UpdateJobState? State(string dataDir, string appDir)
    {
        var job = Read(dataDir);
        if (job is null || !IsSafeStamp(job.Stamp) || job.Kind is not ("install" or "rollback"))
            return null;

        var state = new UpdateJobState
        {
            Kind = job.Kind,
            Stamp = job.Stamp,
            RequestedAt = job.RequestedAt,
            RequestedBy = job.RequestedBy,
            TargetVersion = TargetVersion(dataDir, job),
            RunningVersion = InstalledVersion(appDir)
        };

        var resultVersion = ResultVersion(dataDir, job.Stamp);
        state.HasResult = resultVersion is not null;
        state.ResultVersion = resultVersion ?? "";

        var age = Age(dataDir, job);
        state.AgeMinutes = Math.Round(age.TotalMinutes, 1);

        if (age < StaleAfter)
            state.CancelReason = $"задание создано {DescribeAge(age)} назад — служба ещё может его выполнить";
        else if (state.TargetVersion.Length == 0)
            state.CancelReason = "у задания нет версии пакета — не с чем сверить запущенный сервер";
        else if (state.RunningVersion.Length == 0)
            state.CancelReason = "не удалось определить версию запущенного сервера";
        else if (ReleaseVersion.Compare(state.RunningVersion, state.TargetVersion) != 0)
            state.CancelReason = $"сервер работает на версии {state.RunningVersion}, а задание ждёт {state.TargetVersion} — установка ещё не завершена";

        state.CanCancel = state.CancelReason.Length == 0;
        return state;
    }

    /// <summary>
    /// Снимает только файл задания и возвращает его состояние для журнала вызывающего.
    /// </summary>
    public static (bool ok, string error, UpdateJobState? job) Cancel(string dataDir, string appDir, string stamp)
    {
        var state = State(dataDir, appDir);
        if (state is null) return (true, "", null);
        if (stamp.Length > 0 && !string.Equals(stamp, state.Stamp, StringComparison.Ordinal))
            return (false, $"Задание относится к другому обновлению: {state.Stamp}", null);
        if (!state.CanCancel) return (false, state.CancelReason, null);

        try
        {
            File.Delete(PathIn(dataDir));
        }
        catch (Exception ex)
        {
            return (false, "Не удалось снять задание: " + ex.Message, null);
        }

        return (true, "", state);
    }

    private static string TargetVersion(string dataDir, UpdateJob job)
    {
        var dir = StampDir(dataDir, job.Stamp);
        var version = ReadVersionFile(job.Kind == "rollback"
            ? Path.Combine(dir, "backup", "app", "build.json")
            : Path.Combine(dir, "pkg", "build.json"));
        if (version.Length > 0) return version;
        return ResultVersion(dataDir, job.Stamp) ?? "";
    }

    /// <summary>Возраст задания; при нечитаемой дате берётся время изменения файла.</summary>
    private static TimeSpan Age(string dataDir, UpdateJob job)
    {
        if (DateTime.TryParse(job.RequestedAt, out var requested))
        {
            var age = DateTime.Now - requested;
            if (age >= TimeSpan.Zero) return age;
        }
        try
        {
            var written = File.GetLastWriteTime(PathIn(dataDir));
            var age = DateTime.Now - written;
            if (age >= TimeSpan.Zero) return age;
        }
        catch { }
        return TimeSpan.Zero;
    }

    private static string DescribeAge(TimeSpan age) =>
        age.TotalMinutes < 1 ? "меньше минуты" : $"{(int)age.TotalMinutes} мин";

    /// <summary>Версия сборки, которая лежит в папке приложения (её и запускает служба).</summary>
    public static string InstalledVersion(string appDir)
    {
        var version = ReadVersionFile(Path.Combine(appDir, "build.json"));
        if (version.Length > 0) return version;
        try
        {
            var dll = Path.Combine(appDir, "Triada.dll");
            if (File.Exists(dll))
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(dll);
                return (info.ProductVersion ?? info.FileVersion ?? "").Trim();
            }
        }
        catch { }
        return "";
    }

    /// <summary>Версия из result.json; null — результата нет или он не читается.</summary>
    private static string? ResultVersion(string dataDir, string stamp)
    {
        var path = Path.Combine(StampDir(dataDir, stamp), ResultFileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return VersionFrom(doc.RootElement);
        }
        catch { return null; }
    }

    private static string ReadVersionFile(string path)
    {
        if (!File.Exists(path)) return "";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return VersionFrom(doc.RootElement);
        }
        catch { return ""; }
    }

    private static string VersionFrom(JsonElement root)
    {
        foreach (var key in new[] { "version", "Version", "build" })
            if (root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
                return (value.GetString() ?? "").Trim();
        return "";
    }
}
