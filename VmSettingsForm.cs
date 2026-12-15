using HvBackup.Ui;

namespace HvBackup;

/// <summary>Правило резервного копирования одной виртуальной машины.</summary>
public sealed class VmSettingsForm : Form
{
    private readonly AppSettings _settings;
    private string _vmName;
    private VmSettings _rule;
    private readonly ComboBox _machine = Choice("Виртуальная машина");
    private bool _loadingRule;
    private object[] _loadedValues = [];
    internal string VmName => _vmName;

    private readonly TableLayoutPanel _table = new()
    {
        Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Margin = Padding.Empty
    };
    private readonly CheckBox _chkAutoBackup = Check("Автобэкап для этой ВМ");
    private readonly CheckBox _chkRunOnStart = Check("Копировать при запуске программы");
    private readonly ComboBox _cmbKind = Choice("Расписание",
        "Без расписания", "Каждые N минут", "Ежедневно", "По дням недели");
    private readonly NumericUpDown _numEvery = Number("Интервал в минутах", 1, 60 * 24 * 30);
    private readonly DateTimePicker _first = TimePicker("Первый запуск");
    private readonly DateTimePicker _second = TimePicker("Второй запуск");
    private readonly CheckBox _chkSecond = Check("Второй запуск");
    private readonly WeekdayPicker _days = new();
    private readonly Label _preview = Caption("");
    private readonly Label _overlap = Caption("");
    private readonly Label _retention = Hint("");
    internal Func<string, int>? EstimateMinutes { get; set; }
    internal void RefreshForecast() => UpdateState();
    private readonly Label _timeLabel = Caption("Первый запуск");
    private readonly Label _daysLabel = Caption("Дни недели");
    private readonly Label _intervalLabel = Caption("Интервал, мин");
    private FlowLayoutPanel _times = null!;

    private readonly ComboBox _cmbMode = Choice("Режим копирования",
        "Горячий экспорт Hyper-V", "Контрольная точка и копирование дисков", "Прямой экспорт Hyper-V");
    private readonly CheckBox _chkProduction = Check("Использовать контрольную точку Production (VSS)");
    private readonly ModernTextBox _txtPath = Field("Папка для копий");
    private readonly ModernTextBox _txtExportTemp = Field("Папка временного экспорта");
    private readonly NumericUpDown _numKeep = Number("Хранить копий", 1, 999);
    private readonly CheckBox _deleteBefore = Check("Удалять старые копии до записи новой при достижении лимита");
    private readonly Label _rotationHint = Hint("");
    private readonly NumericUpDown _numSpeed = Number("Скорость в МБ/с", 0, 100000);
    private readonly CheckBox _chkNetwork = Check("Сеть (UNC)");
    private readonly ModernTextBox _txtNetwork = Field("Сетевая папка");
    private readonly CheckBox _chkFtp = Check("FTP / FTPS");
    private readonly ModernTextBox _txtFtpDir = Field("Каталог на FTP-сервере");
    private readonly CheckBox _chkKeepLocal = Check("Оставлять локальную копию после успешной отправки");
    private readonly Label _remoteHint = Caption("");
    private RoundedButton _browseNetwork = null!;
    private RoundedButton _browseTemp = null!;

    public VmSettingsForm(AppSettings settings, string vmName, IEnumerable<string>? machines = null)
    {
        _settings = settings;
        _vmName = vmName;
        _rule = settings.CreateRule(vmName);
        _machine.Items.AddRange((machines ?? settings.PerVm.Keys).Prepend(vmName)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray());
        _machine.SelectedItem = vmName;
        BuildUi();
        LoadValues();

        _machine.SelectedIndexChanged += ChangeMachine;
        _chkAutoBackup.CheckedChanged += UpdateState;
        _chkRunOnStart.CheckedChanged += UpdateState;
        _cmbKind.SelectedIndexChanged += UpdateState;
        _numEvery.ValueChanged += UpdateState;
        _first.ValueChanged += UpdateState;
        _second.ValueChanged += UpdateState;
        _chkSecond.CheckedChanged += UpdateState;
        _days.SelectionChanged += UpdateState;
        _cmbMode.SelectedIndexChanged += UpdateState;
        _numSpeed.ValueChanged += UpdateState;
        _numKeep.ValueChanged += UpdateState;
        _deleteBefore.CheckedChanged += UpdateState;
        _chkNetwork.CheckedChanged += UpdateState;
        _chkFtp.CheckedChanged += UpdateState;
        UpdateState();
    }

    private void BuildUi()
    {
        SuspendLayout();
        Text = $"Правило резервного копирования — {_vmName}";
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(760, 740);
        MinimumSize = new Size(660, 410);
        Font = Theme.Body;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;
        Padding = new Padding(18, 10, 18, 8);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(0, 0, 6, 0) };
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 162));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));

        _chkAutoBackup.Font = Theme.BodyBold;
        AddRow(Caption("Виртуальная машина"), _machine, 38);
        AddRow(null, Inline(_chkAutoBackup, _chkRunOnStart), 32);
        AddRow(Caption("Расписание"), _cmbKind);
        AddRow(_intervalLabel, _numEvery, 0);
        _times = Inline(_first, _chkSecond, _second);
        AddRow(_timeLabel, _times, 0);
        AddRow(_daysLabel, _days, 0);
        AddRow(Caption("Ближайший запуск"), _preview, 30);
        _overlap.Font = Theme.Small;
        _overlap.ForeColor = Theme.Danger;
        _overlap.MaximumSize = new Size(640, 0);
        AddRow(null, _overlap, 0);

        AddRow(null, Section("Копирование и хранение"), 32);
        AddRow(Caption("Режим копирования"), _cmbMode);
        AddRow(Caption(""), _chkProduction, 28);
        AddRow(Caption("Папка для копий"), _txtPath, 36, Browse(_txtPath));
        AddRow(Caption("Хранить копий"), Inline(_numKeep, _retention));
        AddRow(Caption(""), _deleteBefore, 28);
        _rotationHint.ForeColor = Theme.Danger;
        AddRow(null, _rotationHint, 0);
        AddRow(Caption("Скорость, МБ/с"), Inline(_numSpeed, Hint("0 — без ограничения")));
        _browseTemp = Browse(_txtExportTemp);
        AddRow(Caption("Временный экспорт"), _txtExportTemp, 36, _browseTemp);
        AddRow(Caption(""), Hint("Если поле пустое, используется временная папка Windows."), 24);

        AddRow(null, Section("Дополнительные хранилища"), 32);
        _browseNetwork = Browse(_txtNetwork);
        AddRow(_chkNetwork, _txtNetwork, 36, _browseNetwork);
        AddRow(_chkFtp, _txtFtpDir, 36);
        AddRow(Caption(""), _chkKeepLocal, 30);
        _remoteHint.Font = Theme.Small;
        AddRow(Caption(""), _remoteHint, 28);

        scroll.Controls.Add(_table);
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 6, 0, 0), WrapContents = false
        };
        var save = new RoundedButton
        {
            Text = "Сохранить", Appearance = RoundedButton.ButtonKind.Accent,
            Pill = true, Bold = true, Size = new Size(124, 34), Font = Theme.BodyBold
        };
        var cancel = new RoundedButton { Text = "Отмена", Size = new Size(104, 34) };
        save.Click += (_, _) => ApplyValues();
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        Controls.Add(scroll);
        Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;
        ResumeLayout(true);
    }

    private object[] EditorValues() =>
    [
        _chkAutoBackup.Checked, _chkRunOnStart.Checked, _cmbKind.SelectedIndex, _numEvery.Value,
        _first.Value, _chkSecond.Checked, _second.Value, string.Join(",", _days.SelectedDays),
        _cmbMode.SelectedIndex, _chkProduction.Checked, _txtPath.Text, _txtExportTemp.Text, _numKeep.Value,
        _deleteBefore.Checked, _numSpeed.Value, _chkNetwork.Checked, _txtNetwork.Text, _chkFtp.Checked,
        _txtFtpDir.Text, _chkKeepLocal.Checked
    ];

    private void ChangeMachine(object? sender, EventArgs e)
    {
        if (_machine.SelectedItem is not string name || name == _vmName) return;
        if (!EditorValues().SequenceEqual(_loadedValues) && MessageBox.Show(this,
            $"Перейти к «{name}» и сбросить несохранённые изменения для «{_vmName}»?",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            _machine.SelectedItem = _vmName;
            return;
        }
        _vmName = name;
        _rule = _settings.CreateRule(name);
        Text = $"Правило резервного копирования — {name}";
        LoadValues();
        UpdateState();
    }

    private void LoadValues()
    {
        _loadingRule = true;
        _chkAutoBackup.Checked = _settings.SelectedVms.Contains(_vmName, StringComparer.OrdinalIgnoreCase);
        _chkRunOnStart.Checked = _rule.RunOnStart == true;
        _cmbKind.SelectedIndex = Enum.IsDefined(_rule.Schedule) ? (int)_rule.Schedule : (int)ScheduleKind.Disabled;
        _numEvery.Value = Math.Clamp(_rule.EveryMinutes, 1, 60 * 24 * 30);
        var first = Math.Clamp(_rule.Hour, 0, 23) * 60 + Math.Clamp(_rule.Minute, 0, 59);
        _first.Value = DateTime.Today.AddMinutes(first);
        _chkSecond.Checked = _rule.SecondRunMinutes is >= 0 and < 1440;
        _second.Value = DateTime.Today.AddMinutes(_chkSecond.Checked ? _rule.SecondRunMinutes!.Value : (first + 720) % 1440);
        _days.SelectedDays = _rule.WeeklyDays;

        _cmbMode.SelectedIndex = _rule.Mode switch
        {
            CopyMode.CheckpointThrottled => 1,
            CopyMode.VmExport => 2,
            _ => 0
        };
        _chkProduction.Checked = _rule.UseProductionCheckpoint == true;
        _txtPath.Text = _rule.BackupRoot;
        _txtExportTemp.Text = _rule.ExportTempRoot ?? "";
        _numKeep.Value = Math.Clamp(_rule.KeepCopies ?? 3, 1, 999);
        _deleteBefore.Checked = _rule.DeleteBeforeBackup;
        _numSpeed.Value = Math.Clamp(_rule.SpeedLimitMBps ?? 0, 0, 100000);
        _chkNetwork.Checked = _rule.NetworkEnabled == true;
        _txtNetwork.Text = _rule.NetworkPath;
        _chkFtp.Checked = _rule.FtpEnabled == true;
        _txtFtpDir.Text = _rule.FtpRemoteDir;
        _chkKeepLocal.Checked = _rule.KeepLocalCopy == true;
        _loadingRule = false;
        _loadedValues = EditorValues();
    }

    private void UpdateState(object? sender = null, EventArgs? e = null)
    {
        if (_loadingRule) return;
        _rule.Schedule = (ScheduleKind)_cmbKind.SelectedIndex;
        _rule.EveryMinutes = (int)_numEvery.Value;
        _rule.Hour = _first.Value.Hour;
        _rule.Minute = _first.Value.Minute;
        var timed = _rule.Schedule is ScheduleKind.Daily or ScheduleKind.Weekly;
        var weekly = _rule.Schedule == ScheduleKind.Weekly;
        _rule.SecondRunMinutes = timed && _chkSecond.Checked ? _second.Value.Hour * 60 + _second.Value.Minute : null;
        var days = _days.SelectedDays;
        if (days.Count > 0) _rule.WeeklyDays = days;

        _intervalLabel.Visible = _numEvery.Visible = _rule.Schedule == ScheduleKind.EveryMinutes;
        _timeLabel.Visible = _times.Visible = timed;
        _daysLabel.Visible = _days.Visible = weekly;
        _second.Enabled = _chkSecond.Checked;
        _chkRunOnStart.Enabled = _chkAutoBackup.Checked;
        _chkProduction.Enabled = _cmbMode.SelectedIndex == 1;
        _txtExportTemp.Enabled = _browseTemp.Enabled = _cmbMode.SelectedIndex == 0 && _numSpeed.Value > 0;
        _txtNetwork.Enabled = _browseNetwork.Enabled = _chkNetwork.Checked;
        _txtFtpDir.Enabled = _chkFtp.Checked;
        _chkKeepLocal.Enabled = _chkNetwork.Checked || _chkFtp.Checked;
        var missingHost = _chkFtp.Checked && string.IsNullOrWhiteSpace(_settings.FtpHost);
        _remoteHint.ForeColor = missingHost ? Theme.Danger : Theme.TextSecondary;
        _remoteHint.Text = missingHost
            ? "Укажите FTP-сервер в настройках программы на вкладке «FTP / FTPS»."
            : "Сервер FTP и учётные данные задаются в настройках программы.";

        var error = weekly && days.Count == 0 ? "Выберите хотя бы один день недели."
            : _rule.SecondRunMinutes == _rule.Hour * 60 + _rule.Minute ? "Укажите разное время для двух запусков."
            : null;
        if (AcceptButton is Control save) save.Enabled = error == null;
        _preview.ForeColor = error != null ? Theme.Danger : _chkAutoBackup.Checked ? Theme.Accent : Theme.TextSecondary;
        _preview.Text = error ?? Preview();
        var copiesPerWeek = _rule.Schedule switch
        {
            ScheduleKind.Weekly => days.Count * _rule.RunTimes().Length,
            ScheduleKind.Daily => 7 * _rule.RunTimes().Length,
            ScheduleKind.EveryMinutes => 10080d / _rule.EveryMinutes,
            _ => 0d
        };
        _retention.Text = copiesPerWeek > 0 && _chkAutoBackup.Checked
            ? $"≈ {7 * (double)_numKeep.Value / copiesPerWeek:0.#} сут. при успешных запусках по графику"
            : "Самые старые копии удаляются первыми.";
        _rotationHint.Visible = _deleteBefore.Checked;
        _rotationHint.Text = _numKeep.Value == 1
            ? "При лимите 1 удалится единственная копия. В случае сбоя копий может не остаться."
            : "При сбое удалённая копия не вернётся. Лимит действует отдельно на диске, NAS и FTP.";
        _overlap.Text = error == null && _chkAutoBackup.Checked && timed ? ForecastConflict() : "";
        _overlap.Visible = _overlap.Text.Length > 0;
    }

    private string ForecastConflict()
    {
        int Duration(string vm) => EstimateMinutes?.Invoke(vm) ?? 30;
        var now = DateTime.Now;
        foreach (var day in Enumerable.Range(0, 8).Select(i => now.Date.AddDays(i)))
        foreach (var start in WorkspacePlan.Starts(_rule, day).Where(t => t > now))
        foreach (var other in _settings.SelectedVms)
        {
            if (other.Equals(_vmName, StringComparison.OrdinalIgnoreCase) || _settings.PerVmSettings(other) is not { } rule) continue;
            var left = start.AddMinutes(-Duration(other));
            var candidate = BackupScheduler.NextScheduledTime(left, rule);
            if (candidate is DateTime at && at < start.AddMinutes(Duration(_vmName)))
                return $"Возможна очередь {start:dd.MM в HH:mm}. ВМ «{other}» ориентировочно занята до {at.AddMinutes(Duration(other)):dd.MM HH:mm}.";
        }
        return "";
    }

    private string Preview()
    {
        if (!_chkAutoBackup.Checked) return "Автобэкап выключен";
        if (_rule.Schedule == ScheduleKind.Disabled)
            return _chkRunOnStart.Checked ? "При запуске программы" : "Запусков нет. Выберите расписание или запуск при старте.";
        var next = BackupScheduler.NextScheduledTime(DateTime.Now, _rule);
        return next is DateTime start ? $"{start:dd.MM.yyyy} в {start:HH:mm}" : "Нет запланированных запусков";
    }

    private void ApplyValues()
    {
        UpdateState();
        if (AcceptButton is Control { Enabled: false }) return;
        if (string.IsNullOrWhiteSpace(_txtPath.Text))
        {
            MessageBox.Show(this, "Выберите папку для резервных копий.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            _txtPath.Focus();
            return;
        }
        if (_chkNetwork.Checked && NetworkShare.UncRoot(_txtNetwork.Text).Length == 0)
        {
            MessageBox.Show(this, @"Укажите сетевой путь вида \\сервер\папка.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            _txtNetwork.Focus();
            return;
        }

        _rule.UseOwnSchedule = true;
        _rule.RunOnStart = _chkRunOnStart.Checked;
        _rule.Mode = _cmbMode.SelectedIndex switch
        {
            1 => CopyMode.CheckpointThrottled,
            2 => CopyMode.VmExport,
            _ => CopyMode.HotExport
        };
        _rule.UseProductionCheckpoint = _chkProduction.Checked;
        _rule.BackupRoot = _txtPath.Text.Trim();
        _rule.ExportTempRoot = _txtExportTemp.Text.Trim();
        _rule.KeepCopies = (int)_numKeep.Value;
        _rule.DeleteBeforeBackup = _deleteBefore.Checked;
        _rule.SpeedLimitMBps = (int)_numSpeed.Value;
        _rule.NetworkEnabled = _chkNetwork.Checked;
        _rule.NetworkPath = _txtNetwork.Text.Trim();
        _rule.FtpEnabled = _chkFtp.Checked;
        _rule.FtpRemoteDir = _txtFtpDir.Text.Trim();
        _rule.KeepLocalCopy = _chkKeepLocal.Checked;

        // Пока диалог открыт, планировщик мог выполнить очередную копию.
        _rule.LastRunUtc = _settings.PerVmSettings(_vmName)?.LastRunUtc;
        _settings.SetPerVm(_vmName, _rule);
        _settings.SetAutoBackup(_vmName, _chkAutoBackup.Checked);
        DialogResult = DialogResult.OK;
        Close();
    }

    // Строки с высотой 0 занимают место только при видимых полях расписания.
    private void AddRow(Control? label, Control field, int height = 34, Control? browse = null)
    {
        var row = _table.RowCount++;
        _table.RowStyles.Add(height == 0 ? new RowStyle(SizeType.AutoSize) : new RowStyle(SizeType.Absolute, height));
        if (label != null) _table.Controls.Add(label, 0, row);
        var column = label == null ? 0 : 1;
        _table.Controls.Add(field, column, row);
        _table.SetColumnSpan(field, (browse == null ? 3 : 2) - column);
        if (browse != null) _table.Controls.Add(browse, 2, row);
    }

    private RoundedButton Browse(ModernTextBox field)
    {
        var button = new RoundedButton
        {
            Text = "Обзор…", Dock = DockStyle.Fill, Margin = new Padding(8, 3, 0, 3),
            AccessibleName = "Выбрать папку — " + field.AccessibleName
        };
        button.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = field.AccessibleName ?? "Выберите папку", SelectedPath = field.Text.Trim(),
                UseDescriptionForTitle = true, ShowNewFolderButton = true
            };
            if (dialog.ShowDialog(this) == DialogResult.OK) field.Text = dialog.SelectedPath;
        };
        return button;
    }

    private static Label Caption(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 4, 0, 4), ForeColor = Theme.Text
    };

    private static Label Section(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left,
        Font = Theme.BodyBold, ForeColor = Theme.Text, Margin = new Padding(0, 6, 0, 0)
    };

    private static Label Hint(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left,
        Font = Theme.Small, ForeColor = Theme.TextSecondary, Margin = Padding.Empty
    };

    private static FlowLayoutPanel Inline(params Control[] fields)
    {
        var panel = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left, WrapContents = false, Margin = Padding.Empty
        };
        panel.Controls.AddRange(fields);
        return panel;
    }

    private static CheckBox Check(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 4, 18, 4), ForeColor = Theme.Text
    };

    private static ModernTextBox Field(string name) => new()
    {
        AccessibleName = name, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3)
    };

    private static ComboBox Choice(string name, params string[] items)
    {
        var box = new ComboBox
        {
            AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Margin = Padding.Empty, BackColor = Theme.Card, ForeColor = Theme.Text, FlatStyle = FlatStyle.Flat
        };
        box.Items.AddRange(items);
        return box;
    }

    private static NumericUpDown Number(string name, int min, int max) => new()
    {
        AccessibleName = name, Minimum = min, Maximum = max, Width = 95, Anchor = AnchorStyles.Left,
        BackColor = Theme.Card, ForeColor = Theme.Text, Margin = new Padding(0, 5, 14, 5)
    };

    private static DateTimePicker TimePicker(string name) => new()
    {
        AccessibleName = name, Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm",
        ShowUpDown = true, Width = 95, Anchor = AnchorStyles.Left, Margin = new Padding(0, 5, 20, 5)
    };
}
