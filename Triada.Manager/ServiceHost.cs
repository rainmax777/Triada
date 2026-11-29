using System.Diagnostics;
using System.ServiceProcess;
using Triada.Data;

namespace Triada.Manager;

internal sealed class TriadaWindowsService : ServiceBase
{
    private readonly object _gate = new();
    private Process? _child;
    private volatile bool _stopping;
    private Thread? _worker;
    private Thread? _tunnelWorker;

    public TriadaWindowsService()
    {
        ServiceName = Program.ServiceName;
        CanStop = true;
        CanShutdown = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        _stopping = false;
        ManagerLog.Write("service: started");
        _worker = new Thread(Loop) { IsBackground = true, Name = "TriadaSupervisor" };
        _worker.Start();

        _tunnelWorker = new Thread(TunnelLoop) { IsBackground = true, Name = "TriadaTunnel" };
        _tunnelWorker.Start();
        base.OnStart(args);
    }

    /// <summary>Тот же цикл супервизора, но без службы Windows — для проверки на копии сервера.</summary>
    internal void RunConsole()
    {
        _stopping = false;
        ManagerLog.Write("service: console supervisor (no service)");
        var worker = new Thread(Loop) { IsBackground = false, Name = "TriadaSupervisor" };
        worker.Start();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _stopping = true;
        };
        worker.Join();
    }

    // холодный старт только что скопированной self-contained сборки на медленном диске
    // доходил до 164 с; 3 минуты давали ложный автооткат, поэтому запас больше
    private const int UpdateHealthSeconds = 300;

    private void Loop()
    {
        var delay = 5;
        // .pending применяет Program.Main при любом запуске (служба, --supervise, окно)
        UpdateApplier.CleanupRenamedFiles();

        while (!_stopping)
        {
            // Обновление, подготовленное веб-сервером: сервер уже остановлен,
            // поэтому сборку можно заменить до следующего запуска.
            var job = UpdateApplier.TakePending();
            if (job is not null)
            {
                ManagerLog.Write($"update: applying {job.Kind} {job.Stamp}");
                UpdateApplier.Log(job, $"служба получила задание {job.Kind}");
                var apply = UpdateApplier.ApplyFiles(job, out var applyError, out var restored);
                if (apply == UpdateApplyOutcome.Blocked)
                {
                    // Смешанную сборку запускать нельзя: задание остаётся, служба
                    // повторяет возврат резервной копии, пока это не удастся.
                    WaitForRetry(job, applyError);
                    continue;
                }
                if (apply == UpdateApplyOutcome.Failed)
                {
                    UpdateApplier.Complete(job, false, restored, applyError);
                    job = null;
                }
            }

            var restartNow = false;
            try
            {
                // A previous stop may have left the child Triada.exe alive and
                // holding port 5080 and server.log. Remove it before starting.
                try { ServerControl.Kill(); } catch { }
                Thread.Sleep(500);

                var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{AppPaths.ServerCmd}\" /quiet\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppPaths.Dir
                };

                var startedAt = DateTime.Now;
                using var process = Process.Start(psi);
                if (process == null)
                {
                    ManagerLog.Write("service: cannot start server.cmd");
                    if (job is not null)
                    {
                        UpdateApplier.Complete(job, false, false, "служба не смогла запустить сервер");
                        job = null;
                    }
                }
                else
                {
                    lock (_gate) _child = process;
                    ManagerLog.Write($"service: server pid={process.Id}");

                    // ждём ответа именно новой сборки (версия из пакета и свежий pid),
                    // а не любого сервера на порту
                    if (job is not null && !UpdateApplier.WaitHealth(
                            ConfigData.Load().Port,
                            UpdateApplier.ExpectedVersion(job),
                            UpdateHealthSeconds,
                            () => process.HasExited,
                            message => UpdateApplier.Log(job, message),
                            startedAt))
                    {
                        if (job.Kind == "install")
                        {
                            UpdateApplier.Log(job, "новая сборка не ответила, откатываю");
                            try { process.Kill(true); } catch { }
                            try { ServerControl.Kill(); } catch { }
                            Thread.Sleep(1500);

                            var rollback = new UpdateJobData { Kind = "rollback", Stamp = job.Stamp };
                            var outcome = UpdateApplier.ApplyFiles(rollback, out var rollbackError, out _);
                            if (outcome == UpdateApplyOutcome.Blocked)
                            {
                                WaitForRetry(job, rollbackError);
                                continue;
                            }

                            var restored = outcome == UpdateApplyOutcome.Ok;
                            UpdateApplier.Complete(job, false, restored,
                                restored
                                    ? "Новая сборка не запустилась — выполнен автоматический откат"
                                    : "Новая сборка не запустилась, откат не удался: " + rollbackError,
                                restored ? UpdateApplier.InstalledVersion() : "");
                            restartNow = restored;
                        }
                        else
                        {
                            UpdateApplier.Complete(job, false, false, "Сервер не ответил после отката");
                        }
                    }
                    else if (job is not null)
                    {
                        // версию берём из уже разложенной сборки: pkg после установки удаляется
                        UpdateApplier.Complete(job, true, false, "",
                            UpdateApplier.InstalledVersion(UpdateApplier.ExpectedVersion(job)));
                    }

                    if (!restartNow)
                    {
                        process.WaitForExit();
                        ManagerLog.Write($"service: server exited code={SafeExitCode(process)}");
                        try { ServerControl.Kill(); } catch { }
                    }
                    else
                    {
                        ManagerLog.Write("service: starting restored build");
                    }
                }
            }
            catch (Exception ex)
            {
                ManagerLog.Write("service: " + ex.Message);
            }
            finally
            {
                lock (_gate) _child = null;
            }

            if (_stopping) break;
            if (restartNow) continue;

            for (var i = 0; i < delay && !_stopping; i++) Thread.Sleep(1000);
            if (delay < 60) delay += 5;
        }
    }

    /// <summary>Сервер не запускается со смешанной сборкой: ждём и повторяем возврат копии.</summary>
    private void WaitForRetry(UpdateJobData job, string error)
    {
        ManagerLog.Write($"update: refusing to start server, backup not restored: {error}");
        UpdateApplier.Log(job, "повторяю возврат резервной копии: " + error);
        for (var i = 0; i < 30 && !_stopping; i++) Thread.Sleep(1000);
    }

    private static string SafeExitCode(Process process)
    {
        try { return process.ExitCode.ToString(); } catch { return "?"; }
    }

    private void TunnelLoop()
    {
        // Tailscale can start a little later than this service, so retry in the
        // background until the Funnel configuration is applied and stays on.
        var firstCheck = true;
        while (!_stopping)
        {
            try
            {
                var cfg = ConfigData.Load();
                if (!string.IsNullOrWhiteSpace(cfg.PrimaryHost) && !Tunnel.ManuallyOff)
                {
                    var status = Tunnel.GetStatusAsync().GetAwaiter().GetResult();

                    if (firstCheck)
                    {
                        ManagerLog.Write($"service: tunnel check on={status.On} port={status.Port} target={cfg.Port}");
                        firstCheck = false;
                    }

                    if (!status.On || status.Port != cfg.Port)
                    {
                        ManagerLog.Write($"service: tunnel restore needed (on={status.On}, port={status.Port}, target={cfg.Port})");
                        var result = Tunnel.RestartAsync(cfg.Port).GetAwaiter().GetResult();
                        ManagerLog.Write("service: tunnel " + (result.ok ? "restored" : "restore failed: " + result.message));
                    }
                }
            }
            catch (Exception ex)
            {
                ManagerLog.Write("service: tunnel " + ex.Message);
            }

            if (_stopping) break;

            for (var i = 0; i < 60 && !_stopping; i++) Thread.Sleep(1000);
        }
    }

    protected override void OnStop()
    {
        _stopping = true;
        ManagerLog.Write("service: stopping");

        lock (_gate)
        {
            try { _child?.Kill(true); } catch { }
        }
        try { ServerControl.Kill(); } catch { }

        try { _worker?.Join(TimeSpan.FromSeconds(8)); } catch { }
        try { _tunnelWorker?.Join(TimeSpan.FromSeconds(8)); } catch { }
        base.OnStop();
    }

    protected override void OnShutdown()
    {
        OnStop();
        base.OnShutdown();
    }
}
