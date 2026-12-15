using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Triada.Manager;

internal static class AppPaths
{
    public static string Dir { get; } =
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string ServerExe => Path.Combine(Dir, "Triada.exe");
    public static string ServerCmd => Path.Combine(Dir, "server.cmd");
    public static string ConfigCmd => Path.Combine(Dir, "config.cmd");
    public static string ServerLog => Path.Combine(Dir, "server.log");
    public static string ManagerLog => Path.Combine(Dir, "manager.log");
    public static string SettingsFile => Path.Combine(Dir, "manager.settings.json");
    public static string StopFlag => Path.Combine(Dir, "stop.flag");
    public static string TunnelOffFlag => Path.Combine(Dir, "tunnel.off");
    /// <summary>Папка данных: TRIADA_DATA_DIR (уровень компьютера) или <папка приложения>\data.</summary>
    public static string DataDir
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("TRIADA_DATA_DIR")?.Trim();
            return string.IsNullOrEmpty(dir) ? Path.Combine(Dir, "data") : Path.GetFullPath(dir);
        }
    }
    public static string ManagerExe => Path.Combine(Dir, "Triada.Manager.exe");
}

internal sealed class ConfigData
{
    public int Port { get; set; } = 5080;
    public string ExternalHost { get; set; } = "";
    public string OwnerLogin { get; set; } = "owner";
    public string BackupExternalDir { get; set; } = "";
    public string BackupKey { get; set; } = "";

    public string PrimaryHost => ExternalHost
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .FirstOrDefault() ?? "";

    public string LocalUrl => $"http://localhost:{Port}";

    public string ExternalUrl => string.IsNullOrWhiteSpace(PrimaryHost) ? "" : $"https://{PrimaryHost}/";

    public bool ExternalHostLooksValid =>
        string.IsNullOrWhiteSpace(ExternalHost)
        || (!ExternalHost.Contains("://", StringComparison.Ordinal) && !ExternalHost.Contains('/'));

    public static ConfigData Load()
    {
        var cfg = new ConfigData();
        try
        {
            if (!File.Exists(AppPaths.ConfigCmd)) return cfg;
            foreach (var raw in File.ReadAllLines(AppPaths.ConfigCmd))
            {
                var line = raw.Trim();
                if (!line.StartsWith("set ", StringComparison.OrdinalIgnoreCase)) continue;

                string name;
                string value;
                var m = Regex.Match(line, "^set\\s+\"([^\"]+)=([^\"]*)\"", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    name = m.Groups[1].Value;
                    value = m.Groups[2].Value;
                }
                else
                {
                    var rest = line[4..].Trim();
                    var eq = rest.IndexOf('=');
                    if (eq <= 0) continue;
                    name = rest[..eq].Trim();
                    value = rest[(eq + 1)..].Trim().Trim('"');
                }

                switch (name.ToUpperInvariant())
                {
                    case "TRIADA_PORT":
                        if (int.TryParse(value, out var port) && port is > 0 and < 65536) cfg.Port = port;
                        break;
                    case "TRIADA_EXTERNAL_HOST":
                        cfg.ExternalHost = value.Trim();
                        break;
                    case "TRIADA_OWNER_LOGIN":
                        if (!string.IsNullOrWhiteSpace(value)) cfg.OwnerLogin = value.Trim();
                        break;
                    case "TRIADA_BACKUP_EXTERNAL_DIR":
                        cfg.BackupExternalDir = value.Trim();
                        break;
                    case "TRIADA_BACKUP_KEY":
                        cfg.BackupKey = value.Trim();
                        break;
                }
            }
        }
        catch
        {
            // конфиг может быть занят редактором — используем значения по умолчанию
        }
        return cfg;
    }
}

/// <summary>
/// Правка config.cmd из менеджера: сервер читает эти переменные окружения при запуске.
/// Остальные строки и комментарии файла сохраняются, предыдущая версия — config.cmd.bak.
/// </summary>
internal static class ConfigStore
{
    public static (bool ok, string error) SaveServerSettings(int port, string externalHost, string ownerLogin)
    {
        try
        {
            var lines = ReadOrInit();
            SetValue(lines, "TRIADA_PORT", port.ToString());
            SetValue(lines, "TRIADA_EXTERNAL_HOST", externalHost);
            SetValue(lines, "TRIADA_OWNER_LOGIN", ownerLogin);
            return Write(lines);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool ok, string error) SaveBackupSettings(string externalDir, string key)
    {
        try
        {
            var lines = ReadOrInit();
            SetValue(lines, "TRIADA_BACKUP_EXTERNAL_DIR", externalDir);
            SetValue(lines, "TRIADA_BACKUP_KEY", key);
            return Write(lines);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static List<string> ReadOrInit()
        => File.Exists(AppPaths.ConfigCmd)
            ? File.ReadAllLines(AppPaths.ConfigCmd).ToList()
            : new List<string>
            {
                "@echo off",
                "rem ============================================================",
                "rem  Triada settings.",
                "rem  Edit this file in Notepad or use Triada.Manager.exe.",
                "rem ============================================================",
                ""
            };

    private static (bool ok, string error) Write(List<string> lines)
    {
        if (File.Exists(AppPaths.ConfigCmd))
        {
            try { File.Copy(AppPaths.ConfigCmd, AppPaths.ConfigCmd + ".bak", true); } catch { }
        }
        File.WriteAllLines(AppPaths.ConfigCmd, lines, new UTF8Encoding(false));
        return (true, "");
    }

    private static void SetValue(List<string> lines, string name, string value)
    {
        var replacement = $"set \"{name}={value}\"";
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].TrimStart();
            if (!line.StartsWith("set ", StringComparison.OrdinalIgnoreCase)) continue;
            var rest = line[4..].TrimStart();
            if (rest.StartsWith("\"", StringComparison.Ordinal) &&
                rest.Length > 1 &&
                rest[1..].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = replacement;
                return;
            }
            var eq = rest.IndexOf('=');
            if (eq > 0 && rest[..eq].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = replacement;
                return;
            }
        }

        if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
        lines.Add(replacement);
    }
}

internal sealed class ManagerSettings
{
    public bool AutoLog { get; set; } = true;

    // сервер обновлений (раздаёт релизы удалённым серверам Триады)
    public bool ReleasesEnabled { get; set; } = true;
    public int ReleasesPort { get; set; } = 5081;
    public string ReleasesPublicUrl { get; set; } = "";
    public string ReleasesToken { get; set; } = "";
    /// <summary>Пусто — <папка данных>\releases; иначе путь от папки приложения.</summary>
    public string ReleasesDir { get; set; } = "";

    public static ManagerSettings Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return new();
            var settings = JsonSerializer.Deserialize<ManagerSettings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new();
            // прежнее значение «data\releases» привязано к папке сборки: пусто — <папка данных>\releases
            var dir = (settings.ReleasesDir ?? "").Trim().Replace('/', '\\');
            if (dir.Equals("data\\releases", StringComparison.OrdinalIgnoreCase)) settings.ReleasesDir = "";
            return settings;
        }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(AppPaths.SettingsFile,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            // в файле лежит ключ сервера обновлений: читать его могут только
            // SYSTEM, администраторы и пользователь, который работает с менеджером
            Secrets.Protect(AppPaths.SettingsFile);
        }
        catch { }
    }
}

/// <summary>
/// Доступ к файлу с ключом сервера обновлений. Пользователь, который сейчас
/// работает с менеджером, сохраняет доступ, чтобы окно не теряло настройки;
/// остальные пользователи машины файл прочитать не могут.
/// </summary>
internal static class Secrets
{
    public static void Protect(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(path)) return;
            var args = new List<string>
            {
                path, "/inheritance:r",
                "/grant:r", "*S-1-5-18:(F)",     // SYSTEM
                "/grant:r", "*S-1-5-32-544:(F)" // Administrators
            };
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            if (user is not null && user.Value is not ("S-1-5-18" or "S-1-5-32-544"))
            {
                args.Add("/grant:r");
                args.Add($"*{user.Value}:(F)");
            }
            ProcessRunner.Run("icacls.exe", args, 5000);
        }
        catch { }
    }
}

internal static class ManagerLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var path = AppPaths.ManagerLog;
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                {
                    File.Copy(path, path + ".1", true);
                    File.WriteAllText(path, "");
                }
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}

internal readonly record struct RunResult(int ExitCode, string Output, string Error, bool TimedOut)
{
    public string All => string.Join(Environment.NewLine,
        new[] { Output, Error }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
}

internal static class ProcessRunner
{
    public static RunResult Run(string fileName, string arguments, int timeoutMs, string? cwd = null)
        => RunCore(fileName, psi => psi.Arguments = arguments, timeoutMs, cwd, null);

    public static RunResult Run(string fileName, IEnumerable<string> arguments, int timeoutMs, string? cwd = null)
        => RunCore(fileName, psi =>
        {
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        }, timeoutMs, cwd, null);

    /// <summary>То же, но в stdin процесса пишется строка (пароль не попадает в аргументы).</summary>
    public static RunResult Run(string fileName, IEnumerable<string> arguments, int timeoutMs, string? cwd, string? stdin)
        => RunCore(fileName, psi =>
        {
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        }, timeoutMs, cwd, stdin);

    private static RunResult RunCore(string fileName, Action<ProcessStartInfo> configure, int timeoutMs, string? cwd, string? stdin)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardInput = stdin is not null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (!string.IsNullOrEmpty(cwd)) psi.WorkingDirectory = cwd;
            configure(psi);

            using var p = new Process { StartInfo = psi };
            if (!p.Start()) return new(-1, "", "Не удалось запустить " + fileName, false);

            if (stdin is not null)
            {
                try
                {
                    p.StandardInput.Write(stdin);
                    p.StandardInput.Close();
                }
                catch { }
            }

            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                try { p.WaitForExit(3000); } catch { }
                return new(-1, Safe(output), Safe(error), true);
            }

            p.WaitForExit();
            return new(p.ExitCode, Safe(output), Safe(error), false);
        }
        catch (Exception ex)
        {
            return new(-1, "", ex.Message, false);
        }
    }

    private static string Safe(Task<string> task)
    {
        try { return task.GetAwaiter().GetResult(); }
        catch { return ""; }
    }
}

internal static class Elevation
{
    public static bool IsAdmin
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    public static bool RelaunchAsAdmin()
    {
        try
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }
}

/// <summary>
/// Менеджер больше не использует автозапуск через Планировщик — единственный способ
/// держать сервер запущенным это служба Windows. Старую задачу TriadaServer убираем,
/// чтобы она не поднимала вторую копию сервера рядом со службой.
/// </summary>
internal static class LegacyAutostart
{
    private const string TaskName = "TriadaServer";

    public static void RemoveIfServiceInstalled()
    {
        try
        {
            if (!ServiceInfo.Installed) return;
            if (ProcessRunner.Run("schtasks.exe", $"/query /tn {TaskName}", 8000).ExitCode != 0) return;

            var delete = ProcessRunner.Run("schtasks.exe", $"/delete /tn {TaskName} /f", 15000);
            ManagerLog.Write("legacy autostart removal: " + (delete.ExitCode == 0 ? "ok" : delete.All));
        }
        catch (Exception ex)
        {
            ManagerLog.Write("legacy autostart: " + ex.Message);
        }
    }
}
