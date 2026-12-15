using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using System.Text;
using Triada.Data;

namespace Triada.Manager;

internal partial class MainForm : Form
{
    private static readonly Color Green = Color.FromArgb(27, 127, 75);
    private static readonly Color Orange = Color.FromArgb(176, 106, 0);
    private static readonly Color Red = Color.FromArgb(176, 58, 46);
    private static readonly Color Gray = Color.FromArgb(95, 95, 105);
    private static readonly Color TextColor = Color.FromArgb(32, 32, 38);

    private readonly ManagerSettings _settings;
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 5000 };
    private readonly System.Windows.Forms.Timer _logTimer = new() { Interval = 2000 };

    private ConfigData _cfg = new();
    private bool _refreshing;
    private bool _busy;
    private bool _updatesBusy;
    private bool _backupSettingsLoaded;
    private bool _serverSettingsLoaded;
    private List<LocalUpdateItem> _updateItems = new();
    private UpdateJobState? _pendingJob;
    private long _lastLogSize = -1;

    public MainForm()
    {
        _settings = ManagerSettings.Load();
        InitializeComponent();

        if (LicenseManager.UsageMode == LicenseUsageMode.Designtime) return;

        _lblPath.Text = AppPaths.Dir;
        _chkLogAuto.Checked = _settings.AutoLog;
        WireEvents();

        _cmbLog.SelectedIndex = 0;
        LoadLog();
        LoadServerSettings();
        LoadBackupSettings();
        WireReleaseEvents();
        LoadReleaseSettings();
        RefreshUpdates();

        _statusTimer.Tick += async (_, _) => await RefreshAllAsync();
        _statusTimer.Start();
        _logTimer.Tick += (_, _) => LoadLogIfChanged();
        _logTimer.Start();

        Shown += async (_, _) => await RefreshAllAsync();
        FormClosing += (_, _) => SaveSettings();

        // автозапуск через Планировщик больше не используется — убираем старую задачу
        Task.Run(LegacyAutostart.RemoveIfServiceInstalled);
    }

    private void WireEvents()
    {
        _btnStart.Click += async (_, _) => await RunBusyAsync("Запуск сервера", StartServerAsync);
        _btnStop.Click += async (_, _) => await RunBusyAsync("Остановка сервера", StopServerAsync);
        _btnRestart.Click += async (_, _) => await RunBusyAsync("Перезапуск сервера", RestartServerAsync);
        _btnCheck.Click += async (_, _) => await RefreshAllAsync();
        _btnOpenSite.Click += (_, _) => OpenSite();
        _btnGear.Click += (_, _) => tabs.SelectedTab = settingsPage;

        _btnServiceInstall.Click += async (_, _) => await RunBusyAsync("Служба Windows", ToggleServiceAsync);
        _btnServiceControl.Click += async (_, _) => await RunBusyAsync("Служба Windows", ToggleServiceRunAsync);

        _btnTunnelStart.Click += async (_, _) => await RunBusyAsync("Запуск туннеля", StartTunnelAsync);
        _btnTunnelStop.Click += async (_, _) => await RunBusyAsync("Остановка туннеля", StopTunnelAsync);
        _btnTunnelRestart.Click += async (_, _) => await RunBusyAsync("Перезапуск туннеля", RestartTunnelAsync);

        _cmbLog.SelectedIndexChanged += (_, _) => LoadLog();
        _btnLogRefresh.Click += (_, _) => LoadLog();
        _btnLogFolder.Click += (_, _) => OpenFolder(AppPaths.Dir);
        _chkLogAuto.CheckedChanged += (_, _) =>
        {
            _settings.AutoLog = _chkLogAuto.Checked;
            _settings.Save();
        };

        _btnSaveServer.Click += async (_, _) => await SaveServerSettingsAsync();
        _btnOpenConfig.Click += (_, _) => OpenConfigInNotepad();
        _btnResetOwner.Click += async (_, _) => await RunBusyAsync("Пароль владельца", ResetOwnerPasswordAsync);
        _btnResetDatabase.Click += async (_, _) => await RunBusyAsync("Сброс базы", ResetDatabaseAsync);
        _btnOpenFolder.Click += (_, _) => OpenFolder(AppPaths.Dir);
        _btnOpenData.Click += (_, _) => OpenFolder(AppPaths.DataDir);

        _btnBackupBrowse.Click += (_, _) => BrowseBackupFolder();
        _btnBackupReveal.Click += (_, _) => ToggleBackupKey();
        _btnBackupSave.Click += async (_, _) => await SaveBackupSettingsAsync();
        _btnBackupClear.Click += async (_, _) => await ClearBackupSettingsAsync();

        _btnUpdatePick.Click += async (_, _) => await PickUpdateAsync();
        _btnUpdateRefresh.Click += (_, _) => RefreshUpdates();
        _btnUpdateFolder.Click += (_, _) => OpenFolderOrCreate(UpdateCenter.UpdatesRoot);
        _listUpdates.SelectedIndexChanged += (_, _) => UpdateSelectionUi();
        _btnUpdateInstall.Click += async (_, _) => await InstallSelectedUpdateAsync();
        _btnUpdateRollback.Click += async (_, _) => await RollbackSelectedUpdateAsync();
        _btnUpdateDelete.Click += async (_, _) => await DeleteSelectedUpdateAsync();
        _btnUpdateCancelJob.Click += async (_, _) => await CancelPendingJobAsync();
        tabs.SelectedIndexChanged += (_, _) =>
        {
            if (tabs.SelectedTab == updatesPage) RefreshUpdates();
            if (tabs.SelectedTab == releasesPage) RefreshReleases();
        };
    }

    private static void SetStatus(Label label, string text, Color color)
    {
        label.Text = text;
        label.ForeColor = color;
    }

    private async Task RefreshAllAsync()
    {
        if (_refreshing || IsDisposed) return;
        _refreshing = true;
        try
        {
            _cfg = ConfigData.Load();
            _lblVersion.Text = "версия " + UpdateCenter.CurrentVersion();

            var localTask = ServerControl.CheckLocalAsync(_cfg.Port);
            Task<(bool ok, string detail)> externalTask = string.IsNullOrWhiteSpace(_cfg.PrimaryHost)
                ? Task.FromResult((ok: false, detail: "не задан"))
                : ServerControl.CheckExternalAsync(_cfg.PrimaryHost);
            var tunnelTask = Tunnel.GetStatusAsync();
            var serviceTask = Task.Run(() => ServiceInfo.Status);
            var processTask = Task.Run(ServerControl.ProcessRunning);

            await Task.WhenAll(localTask, externalTask, tunnelTask, serviceTask, processTask);

            var local = await localTask;
            var external = await externalTask;
            var tunnel = await tunnelTask;
            var serviceStatus = await serviceTask;
            var processRunning = await processTask;
            var serviceRunning = serviceStatus == ServiceControllerStatus.Running;
            var active = local.ok || processRunning || serviceRunning;

            SetStatus(_lblServer,
                local.ok ? "работает"
                : processRunning ? "процесс есть, сервер не отвечает"
                : serviceRunning ? "служба работает, сервер не отвечает"
                : "остановлен",
                local.ok ? Green : (processRunning || serviceRunning) ? Orange : Gray);

            SetStatus(_lblLocal,
                local.ok ? "200 OK" : active ? local.detail : "не проверено",
                local.ok ? Green : active ? Red : Gray);

            if (string.IsNullOrWhiteSpace(_cfg.PrimaryHost))
                SetStatus(_lblExternal, "внешний адрес не задан", Gray);
            else
                SetStatus(_lblExternal, external.ok ? "200 OK" : external.detail, external.ok ? Green : Red);

            if (!_cfg.ExternalHostLooksValid)
                SetStatus(_lblExternal, "уберите https:// и слэш из внешнего адреса", Red);

            UpdateTunnelUi(tunnel);

            var serviceText = serviceStatus switch
            {
                null => "не установлена",
                ServiceControllerStatus.Running => "работает",
                ServiceControllerStatus.Stopped => "остановлена",
                ServiceControllerStatus.StartPending => "запускается",
                ServiceControllerStatus.StopPending => "останавливается",
                ServiceControllerStatus.Paused => "приостановлена",
                _ => serviceStatus.Value.ToString()
            };
            SetStatus(_lblService, serviceText,
                serviceStatus == null ? Gray : serviceStatus == ServiceControllerStatus.Running ? Green : Orange);
            _btnServiceInstall.Text = serviceStatus.HasValue ? "Удалить службу" : "Установить службу";
            _btnServiceControl.Text = serviceRunning ? "Остановить службу" : "Запустить службу";
            _btnServiceControl.Enabled = serviceStatus.HasValue && !_busy;
            _lblServiceDetail.Text = serviceStatus.HasValue
                ? "Служба TriadaSchoolServer · запуск при старте Windows, перезапуск после сбоя"
                : "Служба не установлена. Установите её, чтобы сервер работал без менеджера.";

            _btnStart.Enabled = !active && !_busy;
            _btnStop.Enabled = active && !_busy;
            _btnRestart.Enabled = active && !_busy;
            _btnCheck.Enabled = !_busy;
            _btnOpenSite.Enabled = !_busy;
            _btnResetOwner.Enabled = !_busy;
            _btnResetDatabase.Enabled = !_busy;
            _btnServiceInstall.Enabled = !_busy;

            var hostReady = !string.IsNullOrWhiteSpace(_cfg.PrimaryHost);
            _btnTunnelStart.Enabled = !_busy && hostReady;
            _btnTunnelStop.Enabled = !_busy;
            _btnTunnelRestart.Enabled = !_busy && hostReady;

            _status.Text = $"Порт {_cfg.Port} · {AppPaths.Dir} · проверено {DateTime.Now:HH:mm:ss}";
            _admin.Text = Elevation.IsAdmin ? "Права: администратор" : "Права: пользователь";

            if (tabs.SelectedTab == updatesPage) RefreshUpdates();
            if (tabs.SelectedTab == releasesPage) RefreshReleases();
            if (!_serverSettingsLoaded) LoadServerSettings();
            if (!_backupSettingsLoaded) LoadBackupSettings();
        }
        catch (Exception ex)
        {
            ManagerLog.Write("refresh: " + ex.Message);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void UpdateTunnelUi(TunnelStatus tunnel)
    {
        _lblExternalAddress.Text = string.IsNullOrWhiteSpace(_cfg.ExternalUrl)
            ? "Внешний адрес: не задан"
            : "Внешний адрес: " + _cfg.ExternalUrl;

        if (!string.IsNullOrWhiteSpace(tunnel.Error))
        {
            SetStatus(_lblTunnel, tunnel.Error, Red);
            SetStatus(_lblTunnelState, tunnel.Error, Red);
        }
        else if (tunnel.On)
        {
            var portOk = tunnel.Port == _cfg.Port;
            SetStatus(_lblTunnel, $"Funnel on → порт {tunnel.Port}", portOk ? Green : Orange);
            SetStatus(_lblTunnelState, $"Работает · порт {tunnel.Port}", portOk ? Green : Orange);
        }
        else if (Tunnel.ManuallyOff)
        {
            SetStatus(_lblTunnel, "остановлен вручную", Orange);
            SetStatus(_lblTunnelState, "Остановлен вручную", Orange);
        }
        else
        {
            SetStatus(_lblTunnel, "публикация выключена", Orange);
            SetStatus(_lblTunnelState, "Публикация выключена", Orange);
        }

        _lblTunnelDetail.Text = tunnel.On
            ? $"Прокси на 127.0.0.1:{tunnel.Port}" + (tunnel.Port != _cfg.Port ? $" · ожидается {_cfg.Port}" : "")
            : string.IsNullOrWhiteSpace(_cfg.PrimaryHost)
                ? "Сначала задайте внешний адрес на вкладке «Настройки»"
                : Tunnel.ManuallyOff
                    ? "Туннель остановлен вручную — нажмите «Запустить»"
                    : "Funnel выключен — нажмите «Запустить»";
    }

    private async Task RunBusyAsync(string label, Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        UseWaitCursor = true;
        _status.Text = label + "…";
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ManagerLog.Write(label + ": " + ex);
            ShowError(ex.Message);
        }
        finally
        {
            _busy = false;
            UseWaitCursor = false;
        }
        await RefreshAllAsync();
    }

    /* ================= сервер и служба ================= */

    private async Task StartServerAsync()
    {
        var cfg = ConfigData.Load();

        if (!ServiceInfo.Installed)
        {
            var answer = MessageBox.Show(this,
                "Служба Windows не установлена.\n\nУстановить её сейчас? Служба запускается при старте Windows и перезапускает сервер после сбоя.",
                "Запуск сервера", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer == DialogResult.Yes) await ToggleServiceAsync();
            return;
        }

        if (!EnsureAdmin("запуска службы")) return;
        if (ServiceInfo.Status != ServiceControllerStatus.Running)
        {
            var start = ServiceInfo.Start();
            if (!start.ok)
            {
                ShowError("Не удалось запустить службу:\n" + start.message);
                return;
            }
        }

        if (!await ServerControl.WaitLocalAsync(cfg.Port, true, 30))
            ShowError("Сервер не ответил за 30 секунд. Откройте вкладку «Журнал».");
    }

    private async Task StopServerAsync()
    {
        var cfg = ConfigData.Load();

        if (ServiceInfo.Installed)
        {
            if (!EnsureAdmin("остановки службы")) return;
            var stop = ServiceInfo.Stop();
            if (!stop.ok)
            {
                ShowError("Не удалось остановить службу:\n" + stop.message);
                return;
            }
        }
        else
        {
            ServerControl.Kill();
        }

        if (!await ServerControl.WaitLocalAsync(cfg.Port, false, 10))
            ShowError("Сервер всё ещё отвечает на порту " + cfg.Port + ".");
    }

    private async Task RestartServerAsync()
    {
        await StopServerAsync();
        await Task.Delay(800);
        await StartServerAsync();
    }

    private async Task ToggleServiceAsync()
    {
        if (ServiceInfo.Installed)
        {
            if (!EnsureAdmin("удаления службы")) return;
            var uninstall = ServiceInfo.Uninstall();
            if (!uninstall.ok)
            {
                ShowError("Не удалось удалить службу:\n" + uninstall.message);
                return;
            }
            ManagerLog.Write("service removed");
            return;
        }

        if (!EnsureAdmin("установки службы")) return;

        ServerControl.Kill();
        await Task.Delay(500);

        var install = ServiceInfo.Install();
        if (!install.ok)
        {
            ShowError(install.message);
            return;
        }
        ManagerLog.Write("service installed");
        await ServerControl.WaitLocalAsync(ConfigData.Load().Port, true, 30);
    }

    private async Task ToggleServiceRunAsync()
    {
        var running = ServiceInfo.Running;
        if (!EnsureAdmin(running ? "остановки службы" : "запуска службы")) return;

        var result = running ? ServiceInfo.Stop() : ServiceInfo.Start();
        if (!result.ok)
            ShowError("Не удалось изменить состояние службы:\n" + result.message);

        await Task.CompletedTask;
    }

    /* ================= туннель ================= */

    private async Task StartTunnelAsync()
    {
        var cfg = ConfigData.Load();
        if (string.IsNullOrWhiteSpace(cfg.PrimaryHost))
        {
            ShowError("Сначала задайте внешний адрес на вкладке «Настройки».");
            return;
        }

        var result = await Tunnel.StartAsync(cfg.Port);
        ManagerLog.Write("tunnel start: " + result.message);

        if (!result.ok)
            ShowError("Не удалось запустить туннель:\n" + result.message);
        else
            _status.Text = $"Туннель запущен на порт {cfg.Port}";
    }

    private async Task StopTunnelAsync()
    {
        var result = await Tunnel.StopAsync();
        ManagerLog.Write("tunnel stop: " + result.message);

        if (!result.ok)
            ShowError("Не удалось остановить туннель:\n" + result.message);
        else
            _status.Text = "Туннель остановлен";
    }

    private async Task RestartTunnelAsync()
    {
        var cfg = ConfigData.Load();
        if (string.IsNullOrWhiteSpace(cfg.PrimaryHost))
        {
            ShowError("Сначала задайте внешний адрес на вкладке «Настройки».");
            return;
        }

        var result = await Tunnel.RestartAsync(cfg.Port);
        ManagerLog.Write("tunnel restart: " + result.message);

        if (!result.ok)
            ShowError("Не удалось перезапустить туннель:\n" + result.message);
        else
            _status.Text = "Туннель перезапущен";
    }

    private bool EnsureAdmin(string action)
    {
        if (Elevation.IsAdmin) return true;

        var answer = MessageBox.Show(this,
            $"Для {action} нужны права администратора.\n\nПерезапустить программу от имени администратора?\nПосле перезапуска нажмите кнопку ещё раз.",
            "Нужны права администратора", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

        if (answer == DialogResult.Yes)
        {
            if (Elevation.RelaunchAsAdmin()) Close();
            else ShowError("Не удалось запросить права администратора.");
        }
        return false;
    }

    private void OpenSite()
    {
        var cfg = ConfigData.Load();
        var url = string.IsNullOrWhiteSpace(cfg.PrimaryHost) ? cfg.LocalUrl : cfg.ExternalUrl;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void OpenFolderOrCreate(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            OpenFolder(path);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                ShowError("Папка не найдена:\n" + path);
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    /// <summary>config.cmd — обычный текстовый файл, открываем его Блокнотом.</summary>
    private void OpenConfigInNotepad()
    {
        try
        {
            if (!File.Exists(AppPaths.ConfigCmd))
            {
                ShowError("Файл не найден:\n" + AppPaths.ConfigCmd);
                return;
            }
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{AppPaths.ConfigCmd}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    /* ================= журнал ================= */

    private void LoadLog()
    {
        var path = _cmbLog.SelectedIndex == 1 ? AppPaths.ManagerLog : AppPaths.ServerLog;
        try
        {
            if (!File.Exists(path))
            {
                _txtLog.Text = "Файл ещё не создан:\r\n" + path;
                _lastLogSize = -1;
                return;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var start = Math.Max(0, length - 256 * 1024);
            stream.Seek(start, SeekOrigin.Begin);

            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            var text = reader.ReadToEnd();
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length > 500) lines = lines[^500..];

            _txtLog.Text = string.Join(Environment.NewLine, lines);
            _lastLogSize = length;

            if (_chkLogAuto.Checked)
            {
                _txtLog.SelectionStart = _txtLog.TextLength;
                _txtLog.ScrollToCaret();
            }
        }
        catch (Exception ex)
        {
            _txtLog.Text = "Не удалось прочитать журнал:\r\n" + ex.Message;
        }
    }

    private void LoadLogIfChanged()
    {
        if (!_settings.AutoLog || _cmbLog.SelectedIndex != 0) return;
        try
        {
            var info = new FileInfo(AppPaths.ServerLog);
            if (!info.Exists)
            {
                if (_lastLogSize != -1) LoadLog();
                return;
            }
            if (info.Length != _lastLogSize) LoadLog();
        }
        catch { }
    }

    /* ================= параметры сервера ================= */

    private void LoadServerSettings()
    {
        var cfg = ConfigData.Load();
        _txtPort.Text = cfg.Port.ToString();
        _txtHost.Text = cfg.ExternalHost;
        _txtOwner.Text = cfg.OwnerLogin;
        _serverSettingsLoaded = true;
    }

    private async Task SaveServerSettingsAsync()
    {
        if (_busy || _updatesBusy) return;

        var portText = _txtPort.Text.Trim();
        var host = _txtHost.Text.Trim().Trim('"');
        var owner = _txtOwner.Text.Trim();

        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            ShowError("Порт должен быть числом от 1 до 65535.");
            return;
        }
        if (host.Contains("://", StringComparison.Ordinal) || host.Contains('/') || host.Contains('\\') ||
            host.Contains('"') || host.Contains('%'))
        {
            ShowError("Внешний адрес указывается без https:// и без слэша.\nНапример: p1.tail300d9b.ts.net");
            return;
        }
        if (owner.Length == 0 || owner.Any(char.IsWhiteSpace) ||
            owner.Contains('"') || owner.Contains('%'))
        {
            ShowError("Логин владельца не должен быть пустым и не должен содержать пробелы, кавычки и знак %.");
            return;
        }

        var (ok, error) = ConfigStore.SaveServerSettings(port, host, owner);
        if (!ok)
        {
            ShowError("Не удалось сохранить config.cmd:\n" + error);
            return;
        }

        ManagerLog.Write($"config: port={port} external host set={host.Length > 0} owner={owner}");
        LoadServerSettings();
        _cfg = ConfigData.Load();
        _status.Text = "Параметры сервера сохранены";

        var restart = MessageBox.Show(this,
            "Параметры сохранены в config.cmd.\r\nИзменения вступят в силу после перезапуска сервера.\r\n\r\nПерезапустить сервер сейчас?",
            "Настройки сервера", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (restart != DialogResult.Yes) return;

        await RunBusyAsync("Перезапуск сервера", RestartServerAsync);

        // туннель публикует новый порт только после перезапуска
        if (!string.IsNullOrWhiteSpace(host) && !Tunnel.ManuallyOff)
            await Tunnel.RestartAsync(port);
    }

    /* ================= настройки внешних копий ================= */

    private void LoadBackupSettings()
    {
        _cfg = ConfigData.Load();
        _txtBackupDir.Text = _cfg.BackupExternalDir;
        _txtBackupKey.Text = _cfg.BackupKey;
        _backupSettingsLoaded = true;
    }

    private void BrowseBackupFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Папка для внешних резервных копий базы",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        var current = _txtBackupDir.Text.Trim();
        if (Directory.Exists(current)) dialog.SelectedPath = current;
        if (dialog.ShowDialog(this) == DialogResult.OK) _txtBackupDir.Text = dialog.SelectedPath;
    }

    private void ToggleBackupKey()
    {
        var hidden = _txtBackupKey.UseSystemPasswordChar;
        _txtBackupKey.UseSystemPasswordChar = !hidden;
        _btnBackupReveal.Text = hidden ? "Скрыть" : "Показать";
    }

    private async Task SaveBackupSettingsAsync()
    {
        if (_busy || _updatesBusy) return;

        var dir = _txtBackupDir.Text.Trim().Trim('"');
        var key = _txtBackupKey.Text.Trim();

        if (dir.Length > 0 && !Path.IsPathRooted(dir))
        {
            ShowError("Внешняя папка должна быть полным путём.\nНапример: D:\\TriadaBackups или \\\\server\\share\\triada");
            return;
        }
        if (key.Length > 0 && (key.Contains('"') || key.Contains('%') || key.Contains('\n') || key.Contains('\r')))
        {
            ShowError("Ключ не должен содержать кавычки, знак % и перевод строки.");
            return;
        }

        if (dir.Length > 0)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".triada-write-test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                ShowError("В эту папку нельзя писать:\n" + dir + "\n\n" + ex.Message);
                return;
            }
        }

        var (ok, error) = ConfigStore.SaveBackupSettings(dir, key);
        if (!ok)
        {
            ShowError("Не удалось сохранить config.cmd:\n" + error);
            return;
        }

        ManagerLog.Write($"config: external backup dir set={dir.Length > 0}, encryption key set={key.Length > 0}");
        LoadBackupSettings();
        _status.Text = "Настройки резервных копий сохранены";

        var restart = MessageBox.Show(this,
            "Настройки сохранены в config.cmd.\r\nИзменения применятся после перезапуска сервера.\r\n\r\nПерезапустить сервер сейчас?",
            "Настройки резервных копий", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (restart == DialogResult.Yes) await RunBusyAsync("Перезапуск сервера", RestartServerAsync);
    }

    private async Task ClearBackupSettingsAsync()
    {
        if (_busy || _updatesBusy) return;
        if (MessageBox.Show(this,
            "Выключить внешнее копирование и шифрование?\r\nВнешняя папка и ключ будут удалены из config.cmd.",
            "Внешние копии", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _txtBackupDir.Text = "";
        _txtBackupKey.Text = "";
        await SaveBackupSettingsAsync();
    }

    /* ================= пароль владельца ================= */

    /// <summary>
    /// Забытый пароль владельца: серверный exe в режиме восстановления меняет хеш
    /// в базе, закрывает сеансы владельца и отдаёт новый пароль только этому окну.
    /// </summary>
    private async Task ResetOwnerPasswordAsync()
    {
        var cfg = ConfigData.Load();
        if (!File.Exists(AppPaths.ServerExe))
        {
            ShowError("Рядом с программой нет Triada.exe — восстановить пароль нечем.");
            return;
        }

        var answer = MessageBox.Show(this,
            $"Сбросить пароль владельца «{cfg.OwnerLogin}»?\r\n\r\n" +
            "Новый пароль появится в следующем окне и сохранится в owner-password.txt.\r\n" +
            "Все текущие входы владельца закроются, а при первом входе он обязан будет сменить пароль.",
            "Пароль владельца", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        var run = await Task.Run(() => ProcessRunner.Run(AppPaths.ServerExe,
            new[] { "--reset-owner-password", AppPaths.DataDir }, 120000));

        var login = OutputValue(run.Output, "LOGIN=") ?? cfg.OwnerLogin;
        var password = OutputValue(run.Output, "PASSWORD=");
        var file = OutputValue(run.Output, "FILE=");
        if (run.ExitCode != 0 || string.IsNullOrEmpty(password))
        {
            // сам пароль в журнал не попадает
            ManagerLog.Write($"owner password reset failed: exit={run.ExitCode} {run.All}");
            ShowError("Не удалось сбросить пароль владельца:\n\n" +
                      (run.All.Length > 0 ? run.All : "Triada.exe не ответил."));
            return;
        }

        ManagerLog.Write($"owner password reset: ok, file set={(file is not null)}");
        var copied = false;
        try { Clipboard.SetText(password); copied = true; } catch { }

        MessageBox.Show(this,
            "Пароль владельца восстановлен. Прежние входы закрыты.\r\n\r\n" +
            $"Логин: {login}\r\nПароль: {password}\r\n\r\n" +
            (file is not null ? $"Пароль записан в {file}\r\n" : "Файл owner-password.txt сохранить не удалось.\r\n") +
            (copied ? "Пароль скопирован в буфер обмена.\r\n" : "") +
            "Сейчас же войдите и смените его на свой.",
            "Пароль владельца", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /* ================= сброс базы ================= */

    /// <summary>
    /// Сброс базы: выбор, что оставить, подтверждение и текущий пароль владельца.
    /// Сервер останавливается, Triada.exe делает копию и очищает базу, затем сервер запускается снова.
    /// </summary>
    private async Task ResetDatabaseAsync()
    {
        var cfg = ConfigData.Load();
        if (!File.Exists(AppPaths.ServerExe))
        {
            ShowError("Рядом с программой нет Triada.exe — сбросить базу нечем.");
            return;
        }
        var dbPath = Path.Combine(AppPaths.DataDir, "triada.db");
        if (!File.Exists(dbPath))
        {
            ShowError("База не найдена:\n" + dbPath);
            return;
        }
        if (ServiceInfo.Installed && !EnsureAdmin("сброса базы")) return;

        using var dialog = new ResetDatabaseDialog(cfg.OwnerLogin, AppPaths.DataDir);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var password = dialog.Password;
        var keep = $"full={dialog.FullReset} staff={dialog.KeepStaff} students={dialog.KeepStudents} catalog={dialog.KeepCatalog} settings={dialog.KeepSettings}";

        // пароль проверяется до остановки сервера: при ошибке ничего не меняется
        var check = await Task.Run(() => ProcessRunner.Run(AppPaths.ServerExe,
            new[] { "--check-owner-password", AppPaths.DataDir }, 60000, null, password + "\n"));
        if (check.ExitCode != 0)
        {
            ManagerLog.Write($"database reset: owner password check failed exit={check.ExitCode}");
            ShowError("Не удалось сбросить базу:\n\n" +
                      (check.All.Length > 0 ? check.All : "Неверный пароль владельца."));
            return;
        }

        var wasRunning = ServiceInfo.Running || ServerControl.ProcessRunning() ||
                         (await ServerControl.CheckLocalAsync(cfg.Port)).ok;
        var stopped = false;
        var args = new List<string> { "--reset-database", AppPaths.DataDir };
        if (dialog.FullReset) args.Add("--full-reset");
        else
        {
            if (dialog.KeepStaff) args.Add("--keep-staff");
            if (dialog.KeepStudents) args.Add("--keep-students");
            if (dialog.KeepCatalog) args.Add("--keep-catalog");
            if (dialog.KeepSettings) args.Add("--keep-settings");
        }

        var error = "";
        string? backup = null;
        var newOwnerPassword = "";
        var adminLogin = "";
        var adminPassword = "";
        var developerLogin = "";
        var developerPassword = "";
        string? passwordsFile = null;
        var serverUp = true;
        try
        {
            if (wasRunning)
            {
                if (!await StopServerQuietAsync())
                {
                    ShowError("Не удалось остановить сервер. Сброс отменён, данные не изменены.");
                    return;
                }
                stopped = true;
            }

            var run = await Task.Run(() => ProcessRunner.Run(AppPaths.ServerExe, args, 180000, null,
                password + "\n"));
            if (run.ExitCode != 0)
            {
                // сам пароль в журнал не попадает
                ManagerLog.Write($"database reset failed: exit={run.ExitCode} {run.All}");
                error = run.All.Length > 0 ? run.All : "Triada.exe не ответил.";
            }
            else
            {
                backup = OutputValue(run.Output, "BACKUP=");
                newOwnerPassword = OutputValue(run.Output, "OWNER_PASSWORD=") ?? "";
                adminLogin = OutputValue(run.Output, "ADMIN_LOGIN=") ?? "";
                adminPassword = OutputValue(run.Output, "ADMIN_PASSWORD=") ?? "";
                developerLogin = OutputValue(run.Output, "DEVELOPER_LOGIN=") ?? "";
                developerPassword = OutputValue(run.Output, "DEVELOPER_PASSWORD=") ?? "";
                passwordsFile = OutputValue(run.Output, "PASSWORDS_FILE=");
                // сами пароли в журнал не попадают
                ManagerLog.Write($"database reset: ok, backup set={(backup is not null)} {keep}");
            }
        }
        catch (Exception ex)
        {
            ManagerLog.Write("database reset: " + ex);
            error = ex.Message;
        }
        finally
        {
            if (stopped) serverUp = await StartServerQuietAsync();
        }

        if (error.Length > 0)
        {
            ShowError("Не удалось сбросить базу:\n\n" + error);
            return;
        }
        if (!serverUp)
        {
            ShowError("База сброшена, но сервер не ответил после запуска. Откройте вкладку «Журнал».");
            return;
        }

        MessageBox.Show(this,
            (dialog.FullReset
                ? "База данных сброшена полностью. Владелец, администратор и разработчик созданы заново.\r\n\r\n" +
                  $"Владелец: логин {dialog.OwnerLogin}, пароль {newOwnerPassword}\r\n" +
                  $"Администратор: логин {adminLogin}, пароль {adminPassword}\r\n" +
                  $"Разработчик: логин {developerLogin}, пароль {developerPassword}\r\n\r\n" +
                  (passwordsFile is not null
                      ? $"Пароли записаны в {passwordsFile}\r\n"
                      : "Файл passwords-after-reset.txt сохранить не удалось.\r\n") +
                  "При первом входе смените пароли.\r\n\r\n"
                : "База данных сброшена. Владелец остался, вход прежний.\r\n\r\n") +
            (backup is not null ? $"Резервная копия: {backup}\r\n" : "Резервная копия не найдена.\r\n") +
            (wasRunning ? "Сервер запущен заново." : "Сервер сейчас остановлен."),
            "Сброс базы", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Значение строки вида KEY=value из вывода Triada.exe.</summary>
    private static string? OutputValue(string output, string prefix)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..].Trim();
        }
        return null;
    }

    /* ================= обновления ================= */

    private void RefreshUpdates()
    {
        if (_updatesBusy || IsDisposed) return;

        var selected = SelectedUpdate()?.Stamp;
        _updateItems = UpdateCenter.List();
        _pendingJob = UpdateCenter.ReadPendingJob();

        _listUpdates.BeginUpdate();
        _listUpdates.Items.Clear();
        foreach (var item in _updateItems)
        {
            var row = new ListViewItem(item.Stamp);
            row.SubItems.Add(string.IsNullOrWhiteSpace(item.Version) ? "—" : item.Version);
            row.SubItems.Add(item.StateLabel);
            row.SubItems.Add(UpdateCenter.FormatBytes(item.SizeBytes));
            row.SubItems.Add(item.CreatedAt);
            row.Tag = item;
            row.ForeColor = item.State switch
            {
                "failed" => Red,
                "auto_rolled_back" => Orange,
                "installed" => Green,
                _ => TextColor
            };
            _listUpdates.Items.Add(row);
            if (item.Stamp == selected)
            {
                row.Selected = true;
                row.Focused = true;
            }
        }
        _listUpdates.EndUpdate();

        _lblUpdateCurrent.Text = $"Текущая версия: {UpdateCenter.CurrentVersion()} · в папке обновлений: {_updateItems.Count}";
        UpdateJobUi();
        UpdateSelectionUi();
    }

    private LocalUpdateItem? SelectedUpdate() =>
        _listUpdates.SelectedItems.Count > 0 ? _listUpdates.SelectedItems[0].Tag as LocalUpdateItem : null;

    /// <summary>Задание службе (update-job.json): что оно делает и можно ли его снять.</summary>
    private void UpdateJobUi()
    {
        var job = _pendingJob;
        if (job is null)
        {
            _lblUpdateJob.Text = "";
            return;
        }

        _lblUpdateJob.Text = job.CanCancel
            ? $"Задание службе: {UpdateCenter.KindLabel(job.Kind)} {job.Stamp} · сервер уже работает на версии {job.RunningVersion} — задание можно снять"
            : $"Задание службе: {UpdateCenter.KindLabel(job.Kind)} {job.Stamp} · ждёт версию {Describe(job.TargetVersion)} · снять нельзя: {job.CancelReason}";
    }

    private static string Describe(string version) => version.Length > 0 ? version : "—";

    /// <summary>
    /// Снимает зависшее задание, только если сервер уже работает на его версии.
    /// Пакет и резервная копия не удаляются — меняется только data\update-job.json.
    /// </summary>
    private async Task CancelPendingJobAsync()
    {
        var job = _pendingJob;
        if (job is null || _updatesBusy) return;
        if (!job.CanCancel)
        {
            ShowError("Снять задание нельзя: " + job.CancelReason + ".");
            return;
        }

        if (MessageBox.Show(this,
            $"Снять задание {UpdateCenter.KindLabel(job.Kind)} {job.Stamp}?\r\n\r\n" +
            $"Сервер уже работает на версии {job.RunningVersion}, поэтому менять файлы нечего: " +
            "будет удалён только файл задания. Пакет и резервная копия останутся на месте.",
            "Зависшее задание обновления", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        _updatesBusy = true;
        UseWaitCursor = true;
        UpdateJobUi();
        UpdateSelectionUi();

        var (ok, error) = await Task.Run(() => UpdateCenter.CancelPendingJob(job.Stamp));
        _updatesBusy = false;
        UseWaitCursor = false;

        if (!ok)
        {
            ShowError("Не удалось снять задание:\n" + error);
        }
        else
        {
            ManagerLog.Write($"update: job {job.Stamp} cancelled from manager");
            _lblUpdateStatus.Text = "зависшее задание снято";
        }

        RefreshUpdates();
    }

    private void UpdateSelectionUi()
    {
        var item = SelectedUpdate();
        _btnUpdatePick.Enabled = !_updatesBusy;
        _btnUpdateRefresh.Enabled = !_updatesBusy;
        // пока служба ждёт задание, новую установку не начинаем
        _btnUpdateInstall.Enabled = !_updatesBusy && _pendingJob is null && item is { HasPackage: true };
        _btnUpdateRollback.Enabled = !_updatesBusy && _pendingJob is null && item is { HasBackup: true };
        _btnUpdateDelete.Enabled = !_updatesBusy && item is not null;
        _btnUpdateCancelJob.Enabled = !_updatesBusy && _pendingJob is { CanCancel: true };

        if (item is null)
        {
            _txtUpdateLog.Text = "";
            if (!_updatesBusy) _lblUpdateStatus.Text = "";
            return;
        }

        var log = item.LogTail;
        if (item.Error.Length > 0)
            log = (log.Length > 0 ? log + Environment.NewLine : "") + "Ошибка: " + item.Error;
        _txtUpdateLog.Text = log.Length > 0 ? log : "Журнал этого обновления пуст.";

        if (!_updatesBusy)
            _lblUpdateStatus.Text = item.HasBackup
                ? "есть копия для откката"
                : item.HasPackage ? "готово к установке" : "";
    }

    private async Task PickUpdateAsync()
    {
        if (_updatesBusy) return;

        var releases = Path.GetFullPath(Path.Combine(AppPaths.Dir, "..", "releases"));
        using var dialog = new OpenFileDialog
        {
            Title = "Выберите ZIP-пакет со сборкой",
            Filter = "ZIP-пакет сборки (*.zip)|*.zip|Все файлы (*.*)|*.*",
            InitialDirectory = Directory.Exists(releases) ? releases : AppPaths.Dir
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var path = dialog.FileName;
        var size = new FileInfo(path).Length;
        if (MessageBox.Show(this,
            $"Загрузить пакет {Path.GetFileName(path)} ({UpdateCenter.FormatBytes(size)})?\r\n\r\nПакет будет проверен и распакован в папку обновлений. Сервер и данные не изменятся.",
            "Загрузка обновления", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _updatesBusy = true;
        UseWaitCursor = true;
        UpdateSelectionUi();
        _lblUpdateStatus.Text = "проверка пакета…";

        var (stamp, version, error) = await Task.Run(() => UpdateCenter.Import(path));
        _updatesBusy = false;
        UseWaitCursor = false;

        if (error.Length > 0)
        {
            _lblUpdateStatus.Text = "пакет не принят";
            ShowError("Пакет не принят:\n" + error);
            UpdateSelectionUi();
            return;
        }

        ManagerLog.Write($"update: imported {stamp} version={version}");
        UpdateCenter.Prune();
        RefreshUpdates();

        var row = _listUpdates.Items.Cast<ListViewItem>()
            .FirstOrDefault(x => (x.Tag as LocalUpdateItem)?.Stamp == stamp);
        if (row is not null)
        {
            row.Selected = true;
            row.Focused = true;
        }

        MessageBox.Show(this,
            "Пакет проверен" + (version.Length > 0 ? " · версия " + version : "") +
            ".\r\nТеперь его можно установить кнопкой «Установить».",
            "Загрузка обновления", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task InstallSelectedUpdateAsync()
    {
        var item = SelectedUpdate();
        if (item is null || _updatesBusy) return;
        if (!item.HasPackage)
        {
            ShowError("В этом обновлении нет распакованной сборки.");
            return;
        }

        if (MessageBox.Show(this,
            $"Установить сборку {(item.Version.Length > 0 ? item.Version : item.Stamp)}?\r\n\r\n" +
            "Сервер остановится на несколько секунд, сборка и база будут сохранены в копию. " +
            "Если новая версия не запустится, прежняя вернётся автоматически.",
            "Установка обновления", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        _updatesBusy = true;
        UseWaitCursor = true;
        UpdateSelectionUi();

        try
        {
            _lblUpdateStatus.Text = "остановка сервера…";
            if (!await StopServerQuietAsync())
            {
                ShowError("Не удалось остановить сервер. Установка отменена, файлы не менялись.");
                return;
            }

            UpdateCenter.AppendLog(item.Stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} менеджер: подготовка к установке");
            _lblUpdateStatus.Text = "резервная копия…";
            var backup = await Task.Run(() => UpdateCenter.PrepareBackup(item.Stamp));
            if (!backup.ok)
            {
                UpdateCenter.WriteResult(item.Stamp, "install", false, false, backup.error);
                await StartServerQuietAsync();
                ShowError("Установка отменена: " + backup.error);
                return;
            }

            _lblUpdateStatus.Text = "замена файлов…";
            var apply = await Task.Run(() =>
            {
                var outcome = UpdateCenter.ApplyInstall(item.Stamp, out var applyError, out var restored);
                return (outcome, error: applyError, restored);
            });

            if (apply.outcome != UpdateApplyOutcome.Ok)
            {
                UpdateCenter.WriteResult(item.Stamp, "install", false, apply.restored,
                    apply.outcome == UpdateApplyOutcome.Blocked
                        ? apply.error + " Прежняя сборка не возвращена — сервер не запускается."
                        : apply.error);
                await StartServerQuietAsync();
                ShowError("Сборка не установлена:\n" + apply.error);
                return;
            }

            UpdateCenter.AppendLog(item.Stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} менеджер: запускаю новую сборку");
            _lblUpdateStatus.Text = "запуск сервера…";
            var healthy = await StartServerQuietAsync(item.Version);

            if (healthy)
            {
                UpdateCenter.WriteResult(item.Stamp, "install", true, false, "");
                UpdateApplier.CleanupRenamedFiles();
                ManagerLog.Write($"update: installed {item.Stamp} version={item.Version}");
                MessageBox.Show(this,
                    "Обновление установлено. Текущая версия: " + UpdateCenter.CurrentVersion(),
                    "Обновление", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            UpdateCenter.AppendLog(item.Stamp, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} менеджер: сервер не ответил, откатываю");
            _lblUpdateStatus.Text = "новая сборка не ответила, откат…";
            await StopServerQuietAsync();
            var rollback = await Task.Run(() =>
            {
                var outcome = UpdateCenter.ApplyRollback(item.Stamp, out var rollbackError);
                return (outcome, error: rollbackError);
            });
            var restoredOk = rollback.outcome == UpdateApplyOutcome.Ok;

            UpdateCenter.WriteResult(item.Stamp, "install", false, restoredOk,
                restoredOk
                    ? "Новая сборка не ответила на проверку здоровья — выполнен автоматический откат"
                    : "Новая сборка не ответила, откат не удался: " + rollback.error);

            var back = await StartServerQuietAsync();
            ManagerLog.Write($"update: {item.Stamp} not healthy, rollback={restoredOk} server={back}");
            ShowError(restoredOk
                ? back
                    ? "Новая сборка не запустилась — прежняя версия и база возвращены."
                    : "Новая сборка не запустилась, прежняя версия возвращена, но сервер не ответил. Откройте вкладку «Журнал»."
                : "Новая сборка не запустилась, вернуть копию не удалось:\n" + rollback.error);
        }
        catch (Exception ex)
        {
            ManagerLog.Write("update: " + ex);
            ShowError("Ошибка обновления: " + ex.Message);
        }
        finally
        {
            _updatesBusy = false;
            UseWaitCursor = false;
            RefreshUpdates();
            await RefreshAllAsync();
        }
    }

    private async Task RollbackSelectedUpdateAsync()
    {
        var item = SelectedUpdate();
        if (item is null || _updatesBusy) return;
        if (!item.HasBackup)
        {
            ShowError("Для этого обновления нет резервной копии сборки.");
            return;
        }

        if (MessageBox.Show(this,
            $"Вернуть сборку и базу из копии {item.Stamp}?\r\n\r\n" +
            "Данные, внесённые после этой копии, будут заменены. Сервер перезапустится.",
            "Откат обновления", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        _updatesBusy = true;
        UseWaitCursor = true;
        UpdateSelectionUi();

        try
        {
            _lblUpdateStatus.Text = "остановка сервера…";
            if (!await StopServerQuietAsync())
            {
                ShowError("Не удалось остановить сервер. Откат отменён.");
                return;
            }

            _lblUpdateStatus.Text = "возврат копии…";
            var rollback = await Task.Run(() =>
            {
                var outcome = UpdateCenter.ApplyRollback(item.Stamp, out var rollbackError);
                return (outcome, error: rollbackError);
            });
            var ok = rollback.outcome == UpdateApplyOutcome.Ok;
            UpdateCenter.WriteResult(item.Stamp, "rollback", ok, false, ok ? "" : rollback.error);

            _lblUpdateStatus.Text = "запуск сервера…";
            var up = await StartServerQuietAsync();
            ManagerLog.Write($"update: rollback {item.Stamp} ok={ok} server={up}");

            if (!ok) ShowError("Откат не удался:\n" + rollback.error);
            else if (!up) ShowError("Сборка и база возвращены, но сервер не ответил. Откройте вкладку «Журнал».");
            else MessageBox.Show(this, "Откат выполнен. Текущая версия: " + UpdateCenter.CurrentVersion(),
                "Откат обновления", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            ManagerLog.Write("rollback: " + ex);
            ShowError("Ошибка отката: " + ex.Message);
        }
        finally
        {
            _updatesBusy = false;
            UseWaitCursor = false;
            RefreshUpdates();
            await RefreshAllAsync();
        }
    }

    private async Task DeleteSelectedUpdateAsync()
    {
        var item = SelectedUpdate();
        if (item is null || _updatesBusy) return;

        if (MessageBox.Show(this,
            $"Удалить пакет и резервную копию {item.Stamp}?\r\nПосле этого вернуться к этой версии будет нельзя.",
            "Удаление обновления", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        _updatesBusy = true;
        UseWaitCursor = true;
        UpdateSelectionUi();
        try
        {
            var (ok, error) = await Task.Run(() => UpdateCenter.Delete(item.Stamp));
            if (!ok)
            {
                ShowError(error);
                return;
            }
            ManagerLog.Write($"update: deleted {item.Stamp}");
        }
        finally
        {
            _updatesBusy = false;
            UseWaitCursor = false;
            RefreshUpdates();
        }
    }

    /// <summary>Останавливает сервер без диалогов — для установки и откката.</summary>
    private async Task<bool> StopServerQuietAsync()
    {
        var cfg = ConfigData.Load();

        if (ServiceInfo.Installed)
        {
            var stop = ServiceInfo.Stop();
            if (!stop.ok && ServiceInfo.Status == ServiceControllerStatus.Running)
            {
                ManagerLog.Write("update: stop service failed: " + stop.message);
                return false;
            }
        }
        else
        {
            ServerControl.Kill();
        }

        return await ServerControl.WaitLocalAsync(cfg.Port, false, 15);
    }

    /// <summary>Запускает сервер и ждёт ответа /api/health без диалогов.</summary>
    private async Task<bool> StartServerQuietAsync(string expectedVersion = "")
    {
        var cfg = ConfigData.Load();

        if (ServiceInfo.Installed)
        {
            if (!ServiceInfo.Running)
            {
                var start = ServiceInfo.Start();
                if (!start.ok)
                {
                    ManagerLog.Write("update: start service failed: " + start.message);
                    return false;
                }
            }
        }
        else
        {
            try
            {
                ServerControl.StartManual();
            }
            catch (Exception ex)
            {
                ManagerLog.Write("update: start server: " + ex.Message);
                return false;
            }
        }

        // холодный старт свежекопированной сборки может занять больше минуты; ждём именно
        // нужную версию, иначе медленный старт снова даёт ложный автооткат
        return await Task.Run(() => UpdateApplier.WaitHealth(cfg.Port, expectedVersion, 300));
    }

    private void SaveSettings()
    {
        _settings.AutoLog = _chkLogAuto.Checked;
        _settings.Save();
    }

    private void ShowError(string message)
    {
        var text = string.IsNullOrWhiteSpace(message) ? "Неизвестная ошибка." : message.Trim();
        if (text.Length > 4000) text = text[..4000];
        MessageBox.Show(this, text, "ТриадА", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
