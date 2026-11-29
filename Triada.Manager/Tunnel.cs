using System.Text.RegularExpressions;

namespace Triada.Manager;

internal sealed record TunnelStatus(bool On, int Port, string Url, string Raw, string Error);

internal static class Tunnel
{
    private static readonly string Exe = ResolveExe();

    /// <summary>Пользователь остановил туннель вручную — служба не включает его сама.</summary>
    public static bool ManuallyOff => File.Exists(AppPaths.TunnelOffFlag);

    public static Task<TunnelStatus> GetStatusAsync()
        => Task.Run(() =>
        {
            var result = ProcessRunner.Run(Exe, "funnel status", 12000);
            var text = result.All;

            if (result.TimedOut)
                return new TunnelStatus(false, 0, "", text, "таймаут Tailscale");

            var on = text.Contains("Funnel on", StringComparison.OrdinalIgnoreCase);
            var proxy = Regex.Match(text, @"proxy\s+http://127\.0\.0\.1:(\d+)");
            var port = proxy.Success && int.TryParse(proxy.Groups[1].Value, out var parsed) ? parsed : 0;
            var url = Regex.Match(text, @"https://([A-Za-z0-9.\-]+\.ts\.net)", RegexOptions.IgnoreCase);

            if (result.ExitCode != 0)
                return new TunnelStatus(false, 0, "", text,
                    string.IsNullOrWhiteSpace(text) ? "Tailscale не найден" : "Tailscale недоступен");

            return new TunnelStatus(
                on,
                port,
                url.Success ? url.Groups[1].Value : "",
                text,
                "");
        });

    /// <summary>Запускает публикацию на заданном порту.</summary>
    public static Task<(bool ok, string message)> StartAsync(int port)
        => Task.Run(() =>
        {
            ClearOffFlag();
            var result = ProcessRunner.Run(Exe,
                $"funnel --bg --https=443 http://127.0.0.1:{port}", 25000);
            return (result.ExitCode == 0, result.All.Length > 0 ? result.All : "готово");
        });

    /// <summary>Останавливает публикацию и запоминает ручную остановку.</summary>
    public static Task<(bool ok, string message)> StopAsync()
        => Task.Run(() =>
        {
            SetOffFlag();
            var result = ProcessRunner.Run(Exe, "funnel --https=443 off", 15000);
            return (result.ExitCode == 0, result.All.Length > 0 ? result.All : "готово");
        });

    public static Task<(bool ok, string message)> RestartAsync(int port)
        => Task.Run(() =>
        {
            ClearOffFlag();
            var enable = ProcessRunner.Run(Exe,
                $"funnel --bg --https=443 http://127.0.0.1:{port}", 25000);

            if (enable.ExitCode == 0) return (true, enable.All);

            ProcessRunner.Run(Exe, "funnel --https=443 off", 12000);
            var again = ProcessRunner.Run(Exe,
                $"funnel --bg --https=443 http://127.0.0.1:{port}", 25000);

            return again.ExitCode == 0
                ? (true, again.All)
                : (false, string.Join(Environment.NewLine,
                    new[] { enable.All, again.All }.Where(s => !string.IsNullOrWhiteSpace(s))));
        });

    private static void SetOffFlag()
    {
        try { File.WriteAllText(AppPaths.TunnelOffFlag, "off"); } catch { }
    }

    private static void ClearOffFlag()
    {
        try { if (File.Exists(AppPaths.TunnelOffFlag)) File.Delete(AppPaths.TunnelOffFlag); } catch { }
    }

    private static string ResolveExe()
    {
        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                 })
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var path = Path.Combine(folder, "Tailscale", "tailscale.exe");
            if (File.Exists(path)) return path;
        }
        return "tailscale.exe";
    }
}
