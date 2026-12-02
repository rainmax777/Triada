using Triada.Data;

namespace Triada.Manager;

/// <summary>
/// Вкладка «Релизы»: сервер обновлений для удалённых серверов Триады.
/// Здесь настраивается адрес и ключ, публикуются сборки с заметками,
/// и открывается полный список изменений по всем релизам.
/// </summary>
internal partial class MainForm
{
    private List<ReleaseEntry> _releaseItems = new();
    private ReleaseHealth _releaseHealth = ReleaseHealth.Offline("не проверено");

    private void WireReleaseEvents()
    {
        _btnReleasesToggle.Click += async (_, _) => await CheckReleaseHealthAsync();
        _btnReleasesOpen.Click += (_, _) => OpenFolderOrCreate(ReleaseCatalog.Dir(_settings.ReleasesDir));
        _btnReleasesTokenNew.Click += (_, _) =>
        {
            _txtReleasesToken.Text = ReleaseServerRuntime.NewToken();
            _lblReleasesHint.Text = "Ключ создан. Нажмите «Сохранить и применить» и передайте ключ на удалённый сервер.";
        };
        _chkReleasesEnabled.CheckedChanged += (_, _) => ReleaseEnabledUi();
        _btnReleasesSave.Click += async (_, _) => await RunBusyAsync("Сервер обновлений", SaveReleaseSettingsAsync);
        _btnReleasesCopy.Click += (_, _) => CopyReleaseInstructions();
        _listReleases.SelectedIndexChanged += (_, _) => ReleaseSelectionUi();
        _btnReleasesAdd.Click += async (_, _) => await PublishReleaseAsync();
        _btnReleasesNotes.Click += async (_, _) => await EditReleaseNotesAsync();
        _btnReleasesDelete.Click += async (_, _) => await DeleteReleaseAsync();
        _btnReleasesChangelog.Click += (_, _) => ShowChangelog();
    }

    private void LoadReleaseSettings()
    {
        _txtReleasesPort.Text = _settings.ReleasesPort.ToString();
        _txtReleasesUrl.Text = string.IsNullOrWhiteSpace(_settings.ReleasesPublicUrl)
            ? ReleaseServerRuntime.DefaultPublicUrl(_settings.ReleasesPort)
            : _settings.ReleasesPublicUrl;
        _txtReleasesToken.Text = _settings.ReleasesToken;
        _chkReleasesEnabled.Checked = _settings.ReleasesEnabled;
        ReleaseEnabledUi();
        RefreshReleases();
    }

    /// <summary>Выключенный сервер не слушает порт: адрес и ключ остаются, но поля неактивны.</summary>
    private void ReleaseEnabledUi()
    {
        var on = _chkReleasesEnabled.Checked;
        _txtReleasesPort.Enabled = on;
        _txtReleasesUrl.Enabled = on;
        _txtReleasesToken.Enabled = on;
        _btnReleasesTokenNew.Enabled = on;
        _btnReleasesCopy.Enabled = on;
        ReleaseStateUi();
    }

    private void RefreshReleases()
    {
        if (IsDisposed) return;

        var root = ReleaseCatalog.Dir(_settings.ReleasesDir);
        _releaseItems = ReleaseCatalog.Load(root).Releases;
        var selected = SelectedRelease()?.Version;

        _listReleases.BeginUpdate();
        _listReleases.Items.Clear();
        foreach (var item in _releaseItems)
        {
            var row = new ListViewItem(string.IsNullOrWhiteSpace(item.Version) ? "—" : item.Version);
            row.SubItems.Add(item.ReleasedAt);
            row.SubItems.Add(ReleaseCatalog.FormatBytes(item.SizeBytes));
            row.SubItems.Add(FirstLine(item.Notes));
            row.Tag = item;
            _listReleases.Items.Add(row);
            if (item.Version == selected)
            {
                row.Selected = true;
                row.Focused = true;
            }
        }
        _listReleases.EndUpdate();

        ReleaseStateUi();
        _ = CheckReleaseHealthAsync();
        ReleaseSelectionUi();
    }

    private ReleaseEntry? SelectedRelease() =>
        _listReleases.SelectedItems.Count > 0 ? _listReleases.SelectedItems[0].Tag as ReleaseEntry : null;

    private void ReleaseSelectionUi()
    {
        var item = SelectedRelease();
        _btnReleasesNotes.Enabled = item is not null;
        _btnReleasesDelete.Enabled = item is not null;
        if (item is null)
        {
            _txtReleaseNotes.Text = _releaseItems.Count == 0
                ? "Релизов пока нет. Нажмите «Опубликовать ZIP…» и добавьте сборку из dist\releases."
                : "Выберите релиз, чтобы увидеть список изменений.";
            return;
        }

        var notes = (item.Notes ?? "").Trim();
        _txtReleaseNotes.Text =
            $"Версия {item.Version} · {item.ReleasedAt} · {ReleaseCatalog.FormatBytes(item.SizeBytes)}" +
            Environment.NewLine + "SHA256: " + item.Sha256 + Environment.NewLine + Environment.NewLine +
            (notes.Length > 0 ? notes : "Изменения не указаны — добавьте их кнопкой «Изменить заметки…».");
    }

    private static string FirstLine(string notes)
    {
        var line = (notes ?? "").Replace("\r\n", "\n").Split('\n')
            .Select(x => x.Trim().TrimStart('-', '•', '*').Trim())
            .FirstOrDefault(x => x.Length > 0) ?? "";
        return line.Length > 90 ? line[..90] + "…" : line;
    }

    private string PublicReleaseUrl() =>
        (_txtReleasesUrl.Text.Trim().TrimEnd('/') is { Length: > 0 } url ? url : ReleaseServerRuntime.DefaultPublicUrl(_settings.ReleasesPort));

    /// <summary>
    /// Спрашиваем живой сервер даже при выключенной настройке: пока служба не перезапущена,
    /// она продолжает слушать порт, и статус не должен выдавать её за выключенную.
    /// </summary>
    private async Task CheckReleaseHealthAsync()
    {
        var port = _settings.ReleasesPort;
        var health = await Task.Run(() => ReleaseServerRuntime.CheckHealth(port));
        if (IsDisposed) return;
        _releaseHealth = health;
        ReleaseStateUi();
    }

    private void ReleaseStateUi()
    {
        if (IsDisposed) return;
        var port = _settings.ReleasesPort;
        var savedOn = _settings.ReleasesEnabled;
        var listening = _releaseHealth.Ok;

        if (savedOn)
        {
            if (listening)
            {
                var latest = _releaseHealth.Latest.Length > 0 ? _releaseHealth.Latest : "нет";
                _lblReleasesState.Text =
                    $"Сервер обновлений: работает · последний релиз {latest} · {_releaseHealth.Count} шт. · 127.0.0.1:{port}";
                _lblReleasesState.ForeColor = Green;
            }
            else
            {
                _lblReleasesState.Text = $"Сервер обновлений: включён в настройках, но не отвечает на 127.0.0.1:{port} · запускается службой";
                _lblReleasesState.ForeColor = Gray;
            }
        }
        else if (listening)
        {
            _lblReleasesState.Text =
                $"Сервер обновлений: выключен в настройках, но служба ещё слушает 127.0.0.1:{port} · перезапустите службу";
            _lblReleasesState.ForeColor = Orange;
        }
        else
        {
            _lblReleasesState.Text = $"Сервер обновлений: отключён · 127.0.0.1:{port} не слушается";
            _lblReleasesState.ForeColor = Gray;
        }

        if (_chkReleasesEnabled.Checked != savedOn)
            _lblReleasesState.Text += _chkReleasesEnabled.Checked
                ? " · включение не сохранено"
                : " · отключение не сохранено";
    }

    private async Task SaveReleaseSettingsAsync()
    {
        if (!int.TryParse(_txtReleasesPort.Text.Trim(), out var port) || port is < 1024 or > 65535)
        {
            ShowError("Порт сервера обновлений должен быть числом от 1024 до 65535.");
            return;
        }

        var enabled = _chkReleasesEnabled.Checked;
        var url = _txtReleasesUrl.Text.Trim().TrimEnd('/');
        var token = _txtReleasesToken.Text.Trim();
        // ключ доступа не используется — в буфер копируется только адрес фида (https, без токена).
        var beforeEnabled = _settings.ReleasesEnabled;
        var beforePort = _settings.ReleasesPort;
        var beforeUrl = _settings.ReleasesPublicUrl;
        var beforeToken = _settings.ReleasesToken;

        // у выключенного сервера незаполненные адрес и ключ не мешают сохранению
        if (enabled)
        {
            if (url.Length > 0 &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase))
            {
                ShowError("Публичный адрес должен начинаться с https:// — например https://p1.tail300d9b.ts.net/releases");
                return;
            }

            if (token.Length < 16)
            {
                ShowError("Ключ доступа слишком короткий — нажмите «Создать ключ».");
                return;
            }
        }

        _settings.ReleasesPort = port;
        _settings.ReleasesPublicUrl = url;
        _settings.ReleasesToken = token;
        _settings.ReleasesEnabled = enabled;
        _settings.Save();

        var root = ReleaseCatalog.Dir(_settings.ReleasesDir);
        try { Directory.CreateDirectory(root); } catch { }

        ManagerLog.Write(enabled
            ? $"releases: сохранены настройки, порт {port} (запускает служба)"
            : "releases: сервер обновлений отключён");
        await CheckReleaseHealthAsync();
        RefreshReleases();
        var listening = _releaseHealth.Ok;
        _lblReleasesHint.Text = enabled
            ? (listening
                ? "Настройки сохранены: сервер обновлений слушает 127.0.0.1:" + port + "."
                : "Настройки сохранены. Сервер обновлений запускает служба — перезапустите её, чтобы применить порт и ключ. " +
                  "В Tailscale Funnel адрес /releases должен вести на 127.0.0.1:" + port + ".")
            : (listening
                ? "Сервер обновлений сохранён выключенным, но служба ещё слушает 127.0.0.1:" + port +
                  ": до перезапуска службы удалённые серверы продолжают получать фид. Перезапустите службу, чтобы освободить порт."
                : "Сервер обновлений выключен и не слушает 127.0.0.1:" + port +
                  ". Удалённые серверы продолжат работать с прежним адресом фида и обновляться перестанут.");

        var changed = beforeEnabled != enabled || beforePort != port ||
                      !string.Equals(beforeUrl, url, StringComparison.Ordinal) ||
                      !string.Equals(beforeToken, token, StringComparison.Ordinal);
        // настройки могли быть сохранены и раньше, а служба так и не перезапущена:
        // «Сохранить» должно давать способ применить их, даже если поля не менялись
        if (!changed && enabled == listening) return;

        if (!ServiceInfo.Installed)
        {
            _lblReleasesHint.Text += " Служба не установлена — сервер обновлений поднимет только она.";
            return;
        }
        if (!ServiceInfo.Running || !Elevation.IsAdmin)
        {
            _lblReleasesHint.Text += " Перезапустите службу на вкладке «Сервер», чтобы применить изменения" +
                                     (Elevation.IsAdmin ? "." : " (нужны права администратора).");
            return;
        }

        var restart = MessageBox.Show(this,
            (enabled
                ? "Настройки сохранены. Служба применит их только после перезапуска."
                : "Сервер обновлений сохранён выключенным, но служба ещё слушает порт " + port + " и отдаёт фид.") +
            "\r\n\r\nПерезапустить службу сейчас? Сервер на несколько секунд станет недоступен.",
            "Сервер обновлений", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (restart != DialogResult.Yes) return;

        await RestartServerAsync();
        await CheckReleaseHealthAsync();
        RefreshReleases();
        _lblReleasesHint.Text = _releaseHealth.Ok
            ? "Служба перезапущена: сервер обновлений слушает 127.0.0.1:" + port + "."
            : "Служба перезапущена: сервер обновлений не слушает 127.0.0.1:" + port + ", фид больше не отдаётся.";
    }

    private async Task PublishReleaseAsync()
    {
        var distReleases = Path.GetFullPath(Path.Combine(AppPaths.Dir, "..", "releases"));
        using var dialog = new OpenFileDialog
        {
            Title = "ZIP-сборка для сервера обновлений",
            Filter = "ZIP-пакет сборки (*.zip)|*.zip|Все файлы (*.*)|*.*",
            InitialDirectory = Directory.Exists(distReleases) ? distReleases : AppPaths.Dir
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var path = dialog.FileName;
        var notesPath = Path.ChangeExtension(path, ".notes.txt");
        var notes = File.Exists(notesPath) ? File.ReadAllText(notesPath).Trim() : "";
        if (notes.Length == 0)
        {
            var entered = PromptText("Изменения в релизе",
                "Опишите, что изменилось в этой версии. Каждая строка станет пунктом списка изменений.", "");
            if (entered is null) return;
            notes = entered.Trim();
        }

        var root = ReleaseCatalog.Dir(_settings.ReleasesDir);
        var (ok, version, error) = await Task.Run(() => ReleaseCatalog.Publish(root, path, notes));
        if (!ok)
        {
            ShowError("Релиз не добавлен:\n" + error);
            return;
        }

        ManagerLog.Write($"releases: опубликован {version} ({path})");
        RefreshReleases();
        MessageBox.Show(this,
            $"Релиз {version} опубликован.\r\nФайл: files\\Triada-{version}.zip\r\n\r\n" +
            "Удалённые серверы увидят его при следующей проверке или сразу — по кнопке «Проверить».",
            "Сервер обновлений", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task EditReleaseNotesAsync()
    {
        var item = SelectedRelease();
        if (item is null) return;

        var text = PromptText($"Изменения в релизе {item.Version}",
            "Каждая строка — пункт списка изменений. Список видят и удалённые серверы, и страница /releases.", item.Notes);
        if (text is null) return;

        var root = ReleaseCatalog.Dir(_settings.ReleasesDir);
        var (ok, error) = await Task.Run(() => ReleaseCatalog.SetNotes(root, item.Version, text));
        if (!ok)
        {
            ShowError("Не удалось сохранить изменения:\n" + error);
            return;
        }
        RefreshReleases();
    }

    private async Task DeleteReleaseAsync()
    {
        var item = SelectedRelease();
        if (item is null) return;

        if (MessageBox.Show(this,
            $"Удалить релиз {item.Version} с сервера обновлений?\r\n\r\n" +
            "Пакет будет удалён, и серверы Триады больше не смогут его скачать. Уже установленные версии не изменятся.",
            "Сервер обновлений", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        var root = ReleaseCatalog.Dir(_settings.ReleasesDir);
        var (ok, error) = await Task.Run(() => ReleaseCatalog.Remove(root, item.Version));
        if (!ok)
        {
            ShowError("Не удалось удалить релиз:\n" + error);
            return;
        }
        ManagerLog.Write($"releases: удалён {item.Version}");
        RefreshReleases();
    }

    private void ShowChangelog()
    {
        var root = ReleaseCatalog.Dir(_settings.ReleasesDir);
        var feed = ReleaseCatalog.Load(root);
        ShowText("Полный список изменений",
            $"Все релизы сервера обновлений: {feed.Releases.Count}. Адрес страницы: {PublicReleaseUrl()}",
            ReleaseChangelog.Text(feed));
    }

    private void CopyReleaseInstructions()
    {
        var url = PublicReleaseUrl();
        var localUrl = $"http://127.0.0.1:{_settings.ReleasesPort}/releases";
        var text =
            "Сервер обновлений Триады" + Environment.NewLine +
            "Адрес фида (внешний): " + url + "/feed.json" + Environment.NewLine +
            "Второй адрес для сервера на этой машине: " + localUrl + "/feed.json" + Environment.NewLine +
            "Страница изменений: " + url + Environment.NewLine + Environment.NewLine +
            "В менеджере удалённого сервера: «Обновления» → «Сервер обновлений» — вставьте адрес, " + Environment.NewLine +
            "включите автопроверку (и при необходимости автоустановку). Адресов может быть несколько, " + Environment.NewLine +
            "по одному в строке: сервер проверит их по очереди и запомнит рабочий. " + Environment.NewLine +
            "Соединение только по https, пакеты проверяются по SHA256 из фида.";
        var pinnedUrl = "https://raw.githubusercontent.com/rainmax777/Triada/releases/feed.json";
        var hint = "Настройки скопированы в буфер обмена — вставьте их на удалённом сервере." +
            Environment.NewLine + "Пример публичного фида (GitHub): " + pinnedUrl;
        try
        {
            Clipboard.SetText(text);
            _lblReleasesHint.Text = hint;
        }
        catch (Exception ex)
        {
            ShowError("Не удалось скопировать: " + ex.Message);
        }
    }

    private string? PromptText(string title, string hint, string initial)
    {
        using var form = new Form
        {
            Text = title,
            Width = 660,
            Height = 440,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));
        var label = new Label { Text = hint, Dock = DockStyle.Fill, ForeColor = Color.FromArgb(95, 95, 105) };
        var box = new TextBox
        {
            Multiline = true,
            Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical,
            Text = initial,
            AcceptsReturn = true
        };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        var ok = new Button { Text = "Сохранить", DialogResult = DialogResult.OK, Width = 110, Height = 30 };
        var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Width = 100, Height = 30 };
        flow.Controls.Add(ok);
        flow.Controls.Add(cancel);
        layout.Controls.Add(label, 0, 0);
        layout.Controls.Add(box, 0, 1);
        layout.Controls.Add(flow, 0, 2);
        form.Controls.Add(layout);
        return form.ShowDialog(this) == DialogResult.OK ? box.Text : null;
    }

    private void ShowText(string title, string hint, string text)
    {
        using var form = new Form
        {
            Text = title,
            Width = 760,
            Height = 600,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            ShowInTaskbar = false
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40F));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));
        var label = new Label { Text = hint, Dock = DockStyle.Fill, ForeColor = Color.FromArgb(95, 95, 105) };
        var box = new TextBox
        {
            Multiline = true,
            Dock = DockStyle.Fill,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = new Font("Consolas", 9.5F),
            Text = text
        };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        var close = new Button { Text = "Закрыть", DialogResult = DialogResult.OK, Width = 110, Height = 30 };
        var copy = new Button { Text = "Копировать всё", Width = 130, Height = 30 };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(box.Text); } catch { }
        };
        flow.Controls.Add(close);
        flow.Controls.Add(copy);
        layout.Controls.Add(label, 0, 0);
        layout.Controls.Add(box, 0, 1);
        layout.Controls.Add(flow, 0, 2);
        form.Controls.Add(layout);
        form.ShowDialog(this);
    }
}
