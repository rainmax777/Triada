using System.ServiceProcess;
using Triada.Data;

namespace Triada.Manager;

internal static class Program
{
    public const string ServiceName = "TriadaSchoolServer";

    [STAThread]
    private static void Main(string[] args)
    {
        // версия сборки без запуска службы и окна (используется проверками обновления)
        if (args.Any(a => string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
            ApplyPendingManagerOnExit();
            return;
        }

        // проверка здоровья для скриптов и CI: 0 — сервер отвечает, 1 — нет
        if (args.Any(a => string.Equals(a, "--health", StringComparison.OrdinalIgnoreCase)))
        {
            var cfg = ConfigData.Load();
            var health = ServerControl.CheckHealthAsync(cfg.Port).GetAwaiter().GetResult();
            if (health.Ok)
                Console.WriteLine($"ok version={health.Version} running={health.Running} pid={health.Pid} port={cfg.Port}");
            else
                Console.Error.WriteLine($"failed port={cfg.Port}: {health.Detail}");
            Environment.ExitCode = health.Ok ? 0 : 1;
            return;
        }

        // пути видны в manager.log: какая папка данных, настроек и релизов выбрана
        LogPaths();

        // сервер обновлений: слушает только 127.0.0.1, наружу его публикует Tailscale Funnel
        if (args.Any(a => string.Equals(a, "--releases", StringComparison.OrdinalIgnoreCase)))
        {
            if (ReleaseServerRuntime.AutoStart(force: true))
            {
                Thread.Sleep(Timeout.Infinite);
            }
            else
            {
                Console.Error.WriteLine("Release server failed to start: " + ReleaseServerRuntime.Error);
                Environment.ExitCode = 1;
            }
            return;
        }
        // сервер обновлений поднимает только служба (и режим --releases выше):
        // окно менеджера никогда не занимает порт, а только показывает состояние через health
        var hostingService = args.Any(a =>
            string.Equals(a, "--supervise", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase));
        if (hostingService) ReleaseServerRuntime.AutoStart();

        // тот же цикл супервизора без регистрации службы: проверка обновления на копии
        if (args.Any(a => string.Equals(a, "--supervise", StringComparison.OrdinalIgnoreCase)))
        {
            new TriadaWindowsService().RunConsole();
            ApplyPendingManagerOnExit();
            return;
        }

        if (args.Any(a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase)))
        {
            ServiceBase.Run(new TriadaWindowsService());
            ApplyPendingManagerOnExit();
            return;
        }

        // служебные режимы для установки/удаления без окна (запускаются от администратора)
        if (args.Any(a => string.Equals(a, "--service-install", StringComparison.OrdinalIgnoreCase)))
        {
            var result = ServiceInfo.Install();
            ManagerLog.Write("cli: service install " + (result.ok ? "ok" : "failed: " + result.message));
            Environment.ExitCode = result.ok ? 0 : 1;
            return;
        }

        if (args.Any(a => string.Equals(a, "--service-uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            var result = ServiceInfo.Uninstall();
            ManagerLog.Write("cli: service uninstall " + (result.ok ? "ok" : "failed: " + result.message));
            Environment.ExitCode = result.ok ? 0 : 1;
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
        ApplyPendingManagerOnExit();
    }

    /// <summary>
    /// Записывает в manager.log пути, с которыми работает этот процесс. По строке
    /// видно, какую папку данных и каталог релизов видит служба.
    /// </summary>
    private static void LogPaths()
    {
        try
        {
            var settings = ManagerSettings.Load();
            ManagerLog.Write($"paths: app={AppPaths.Dir} data={AppPaths.DataDir} " +
                $"settings={AppPaths.SettingsFile} releases={ReleaseCatalog.Dir(settings.ReleasesDir)}");
        }
        catch (Exception ex)
        {
            ManagerLog.Write("paths: " + ex.Message);
        }
    }

    /// <summary>
    /// Ставит отложенную копию менеджера на место только после остановки процесса.
    /// На старте этого делать нельзя: после переименования работающего single-file exe
    /// он не может догрузить свои сборки и падает. Следующий запуск уже читает новый файл.
    /// </summary>
    private static void ApplyPendingManagerOnExit()
    {
        try { UpdateApply.ApplyPendingManager(AppPaths.Dir); } catch { }
    }
}
