using System.Diagnostics;
using System.Net.Http;
using System.ServiceProcess;
using System.Text.Json;

namespace Triada.Manager;

/// <summary>Ответ /api/health: при проверке обновления важно знать, кто именно ответил.</summary>
internal sealed record HealthStatus(bool Ok, string Detail, int Pid, string Version, string Running);

internal static class ServerControl
{
    private static readonly HttpClient LocalHttp = CreateClient(TimeSpan.FromSeconds(3));
    private static readonly HttpClient WebHttp = CreateClient(TimeSpan.FromSeconds(8));

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler { UseProxy = false };
        return new HttpClient(handler) { Timeout = timeout };
    }

    /// <summary>
    /// Опрашивает /api/health и возвращает pid и версию запущенного процесса. Соединение
    /// каждый раз новое: после замены сборки старый killsock-коннект к убитому серверу
    /// не должен давать ложных сбоев проверки.
    /// </summary>
    public static async Task<HealthStatus> CheckHealthAsync(int port)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/health");
            request.Headers.ConnectionClose = true;
            using var response = await LocalHttp.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                return new HealthStatus(false, $"HTTP {(int)response.StatusCode}", 0, "", "");

            var text = await response.Content.ReadAsStringAsync();
            var pid = 0;
            var version = "";
            var running = "";
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("pid", out var pidValue) && pidValue.ValueKind == JsonValueKind.Number)
                    pid = pidValue.GetInt32();
                if (root.TryGetProperty("version", out var versionValue) && versionValue.ValueKind == JsonValueKind.String)
                    version = versionValue.GetString() ?? "";
                if (root.TryGetProperty("running", out var runningValue) && runningValue.ValueKind == JsonValueKind.String)
                    running = runningValue.GetString() ?? "";
            }
            catch { }
            return new HealthStatus(true, "200 OK", pid, version, running);
        }
        catch (Exception ex)
        {
            return new HealthStatus(false, Short(ex), 0, "", "");
        }
    }

    public static async Task<(bool ok, string detail)> CheckLocalAsync(int port)
    {
        var health = await CheckHealthAsync(port);
        return (health.Ok, health.Detail);
    }

    public static async Task<(bool ok, string detail)> CheckExternalAsync(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return (false, "не задан");
        try
        {
            using var response = await WebHttp.GetAsync($"https://{host}/api/health");
            return (response.IsSuccessStatusCode,
                response.IsSuccessStatusCode ? "200 OK" : $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, Short(ex));
        }
    }

    public static bool ProcessRunning()
    {
        foreach (var process in Process.GetProcessesByName("Triada"))
        {
            try
            {
                var path = process.MainModule?.FileName;
                if (path != null &&
                    Path.GetFullPath(path).Equals(AppPaths.ServerExe, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
            finally { process.Dispose(); }
        }
        return false;
    }

    public static void Kill()
    {
        foreach (var process in Process.GetProcessesByName("Triada"))
        {
            var matches = false;
            try
            {
                var path = process.MainModule?.FileName;
                matches = path != null &&
                          Path.GetFullPath(path).Equals(AppPaths.ServerExe, StringComparison.OrdinalIgnoreCase);
            }
            catch { }

            if (matches)
            {
                try
                {
                    process.Kill(true);
                    process.WaitForExit(4000);
                }
                catch { }
            }
            process.Dispose();
        }
    }

    public static async Task<bool> WaitLocalAsync(int port, bool up, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            var check = await CheckLocalAsync(port);
            if (check.ok == up) return true;
            await Task.Delay(500);
        }
        return false;
    }

    public static void StartManual()
    {
        if (!File.Exists(AppPaths.ServerCmd))
            throw new FileNotFoundException("Не найден server.cmd рядом с программой.", AppPaths.ServerCmd);

        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{AppPaths.ServerCmd}\" /quiet\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppPaths.Dir
        };
        Process.Start(psi);
    }

    private static string Short(Exception ex)
    {
        var text = ex.Message.Replace(Environment.NewLine, " ").Trim();
        return text.Length <= 140 ? text : text[..140] + "…";
    }
}

internal static class ServiceInfo
{
    public static ServiceControllerStatus? Status
    {
        get
        {
            try
            {
                using var service = new ServiceController(Program.ServiceName);
                return service.Status;
            }
            catch
            {
                return null;
            }
        }
    }

    public static bool Installed => Status.HasValue;
    public static bool Running => Status == ServiceControllerStatus.Running;

    public static (bool ok, string message) Start()
    {
        try
        {
            using var service = new ServiceController(Program.ServiceName);
            if (service.Status != ServiceControllerStatus.Running)
            {
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool ok, string message) Stop()
    {
        try
        {
            using var service = new ServiceController(Program.ServiceName);
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool ok, string message) Install()
    {
        if (!Elevation.IsAdmin) return (false, "Нужны права администратора.");
        if (!File.Exists(AppPaths.ManagerExe)) return (false, "Рядом с программой нет Triada.Manager.exe.");
        if (!File.Exists(AppPaths.ServerCmd)) return (false, "Рядом с программой нет server.cmd.");

        var args = new List<string>
        {
            "create", Program.ServiceName,
            "binPath=", $"\"{AppPaths.ManagerExe}\" --service",
            "start=", "auto",
            "DisplayName=", "Triada School Server"
        };
        var create = ProcessRunner.Run("sc.exe", args, 30000);
        if (create.ExitCode != 0) return (false, create.All);

        ProcessRunner.Run("sc.exe", new[]
        {
            "description", Program.ServiceName,
            "Triada school server: web app and crash recovery"
        }, 15000);

        ProcessRunner.Run("sc.exe", new[]
        {
            "failure", Program.ServiceName,
            "reset=", "86400",
            "actions=", "restart/5000/restart/15000/restart/60000"
        }, 15000);

        var started = Start();
        return started.ok
            ? (true, "Служба установлена и запущена.")
            : (false, "Служба создана, но не запустилась: " + started.message);
    }

    public static (bool ok, string message) Uninstall()
    {
        if (!Elevation.IsAdmin) return (false, "Нужны права администратора.");

        Stop();
        Thread.Sleep(500);

        var delete = ProcessRunner.Run("sc.exe", new[] { "delete", Program.ServiceName }, 20000);
        if (delete.ExitCode == 0) return (true, "Служба удалена.");
        if (delete.All.Contains("1060", StringComparison.Ordinal)) return (true, "Служба не была установлена.");
        return (false, delete.All);
    }
}
