namespace Triada.Manager;

/// <summary>
/// Подтверждение сброса базы: что оставить, подтверждение и текущий пароль владельца.
/// Пароль передаётся в Triada.exe через stdin и в журнал не попадает.
/// </summary>
internal sealed class ResetDatabaseDialog : Form
{
    private readonly CheckBox _chkStaff = new();
    private readonly CheckBox _chkStudents = new();
    private readonly CheckBox _chkCatalog = new();
    private readonly CheckBox _chkSettings = new();
    private readonly TextBox _txtPassword = new();
    private readonly CheckBox _chkConfirm = new();
    private readonly Button _btnReset = new();
    private readonly Button _btnCancel = new();

    public bool KeepStaff => _chkStaff.Checked;
    public bool KeepStudents => _chkStudents.Checked;
    public bool KeepCatalog => _chkCatalog.Checked;
    public bool KeepSettings => _chkSettings.Checked;
    public string Password => _txtPassword.Text;

    public ResetDatabaseDialog(string ownerLogin, string dataDir)
    {
        Text = "Сброс базы данных";
        Font = new Font("Segoe UI", 9F);
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(580, 430);

        var root = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 7,
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 12, 14, 12)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 148F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var warning = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(176, 58, 46),
            Text = "Сброс удалит данные из базы без возможности отмены.\r\n" +
                   $"Владелец «{ownerLogin}» останется. Перед сбросом сервер остановится\r\n" +
                   $"и сделает резервную копию базы в папке backups.\r\n" +
                   $"Папка данных: {dataDir}"
        };
        root.Controls.Add(warning, 0, 0);

        var keepGroup = new GroupBox
        {
            Dock = DockStyle.Fill,
            Text = "Оставить в базе",
            Padding = new Padding(10, 4, 10, 6)
        };
        var keepFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false
        };
        foreach (var chk in new[] { _chkStaff, _chkStudents, _chkCatalog, _chkSettings })
        {
            chk.AutoSize = true;
            chk.Margin = new Padding(0, 3, 0, 3);
            keepFlow.Controls.Add(chk);
        }
        _chkStaff.Text = "Сотрудники: администраторы, преподаватели, разработчик";
        _chkStudents.Text = "Ученики и родители";
        _chkCatalog.Text = "Справочники и расписание: направления, площадки, группы, тарифы, расписание";
        _chkSettings.Text = "Настройки школы";
        keepGroup.Controls.Add(keepFlow);
        root.Controls.Add(keepGroup, 0, 1);

        var note = new Label
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 8.5F),
            ForeColor = Color.FromArgb(95, 95, 105),
            Text = "Без отметок останется только владелец. Всегда удаляются: занятия, посещаемость, " +
                   "абонементы, оплаты и счета, долги, расходы, объявления, уведомления и журнал действий."
        };
        root.Controls.Add(note, 0, 2);

        var passwordCaption = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(95, 95, 105),
            Text = "Текущий пароль владельца:",
            TextAlign = ContentAlignment.MiddleLeft
        };
        root.Controls.Add(passwordCaption, 0, 3);

        _txtPassword.Dock = DockStyle.Fill;
        _txtPassword.UseSystemPasswordChar = true;
        _txtPassword.PlaceholderText = "пароль владельца";
        root.Controls.Add(_txtPassword, 0, 4);

        _chkConfirm.AutoSize = true;
        _chkConfirm.Margin = new Padding(0, 4, 0, 0);
        _chkConfirm.Text = "Подтверждаю сброс базы данных";
        root.Controls.Add(_chkConfirm, 0, 5);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Padding = new Padding(0, 8, 0, 0)
        };
        _btnCancel.Text = "Отмена";
        _btnCancel.Width = 110;
        _btnCancel.Height = 30;
        _btnCancel.DialogResult = DialogResult.Cancel;
        _btnCancel.Margin = new Padding(6, 0, 0, 0);
        _btnReset.Text = "Сбросить базу";
        _btnReset.Width = 150;
        _btnReset.Height = 30;
        _btnReset.DialogResult = DialogResult.OK;
        _btnReset.Enabled = false;
        buttons.Controls.Add(_btnCancel);
        buttons.Controls.Add(_btnReset);
        root.Controls.Add(buttons, 0, 6);

        Controls.Add(root);
        AcceptButton = _btnReset;
        CancelButton = _btnCancel;

        void UpdateState() => _btnReset.Enabled = _chkConfirm.Checked && _txtPassword.Text.Length > 0;
        _chkConfirm.CheckedChanged += (_, _) => UpdateState();
        _txtPassword.TextChanged += (_, _) => UpdateState();
        Shown += (_, _) => _txtPassword.Focus();
    }
}
