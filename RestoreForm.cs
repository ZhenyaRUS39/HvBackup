using HvBackup.Ui;

namespace HvBackup;

public enum RecoveryMode { Restore, Verify, Manage }

/// <summary>Выбор точки возврата и работа с копиями в выбранном хранилище.</summary>
public sealed class RestoreForm : Form
{
    private const int LabelWidth = 168;
    private const int ValueWidth = 330;
    private readonly AppSettings _settings;
    private readonly RecoveryMode _mode;
    private readonly List<BackupCopyInfo> _copies = new();
    private readonly HashSet<string> _filter = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _connected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<RecoveryCheck, Label> _checks = new();
    private readonly ToolTip _tips = new();
    private readonly ComboBox _source = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _expiry = new() { Text = "До", AutoSize = true };
    private readonly DateTimePicker _until = new()
    {
        Format = DateTimePickerFormat.Custom, CustomFormat = "dd.MM.yyyy HH:mm", Width = 154,
        Value = DateTime.Now.AddDays(30), Enabled = false
    };
    private readonly List<RoundedButton> _requiresSelection = [];
    private readonly List<RoundedButton> _sourceActions = [];
    private readonly IconListView _lv = new();
    private Label _lblDetails = null!, _lblPhase = null!, _lblStatus = null!, _lblHintDest = null!;
    private ModernTextBox _txtName = null!, _txtDest = null!;
    private CheckBox _chkNewId = null!, _chkStart = null!;
    private RoundedProgressBar _pb = null!;
    private Panel _options = null!;
    private RoundedButton _close = null!;
    private bool _destAuto = true;
    private bool _busy, _closed, _canCancel;
    private CancellationTokenSource? _cts;
    private string _lastSuggestedName = "";

    private sealed record Source(string Text, string Path = "", bool Nas = false)
    {
        public override string ToString() => Text;
    }

    public RestoreForm(AppSettings settings, IReadOnlyList<string>? vmNames = null, RecoveryMode mode = RecoveryMode.Restore)
    {
        _settings = settings;
        _mode = mode;
        if (vmNames != null)
            foreach (var n in vmNames)
                if (!string.IsNullOrWhiteSpace(n)) _filter.Add(n.Trim());

        Text = mode switch
        {
            RecoveryMode.Manage => "Управление хранилищем",
            RecoveryMode.Verify => "Проверка копий",
            _ => "Восстановление из копии"
        };
        StartPosition = FormStartPosition.CenterParent;
        Font = Theme.Body;
        ForeColor = Theme.Text;
        BackColor = Theme.Window;
        ClientSize = new Size(1000, mode == RecoveryMode.Restore ? 710 : 640);
        MinimumSize = new Size(916, mode == RecoveryMode.Restore ? 660 : 560);
        Padding = new Padding(18, 12, 18, 8);

        _options = mode switch
        {
            RecoveryMode.Restore => BuildOptions(),
            RecoveryMode.Verify => BuildChecks(),
            _ => BuildProtection()
        };
        _options.Dock = DockStyle.Bottom;
        _options.Height = mode switch { RecoveryMode.Restore => 207, RecoveryMode.Verify => 152, _ => 70 };
        Controls.Add(BuildListCard());
        Controls.Add(_options);
        Controls.Add(BuildProgress());
        Controls.Add(BuildButtons());
        Controls.Add(BuildHeader());
        EnableActions();
        FormClosing += (_, e) =>
        {
            if (_busy)
            {
                e.Cancel = true;
                if (_canCancel) Cancel();
                else _lblStatus.Text = "Дождитесь окончания операции.";
                return;
            }
            _closed = true;
        };
        FormClosed += (_, _) =>
        {
            foreach (var path in _connected) NetworkShare.Disconnect(path);
            _tips.Dispose();
        };
    }

    private Panel BuildHeader()
    {
        var panel = new Panel { Dock = DockStyle.Top, Height = 68 };
        panel.Controls.Add(new Label
        {
            Text = Text + (_filter.Count == 1 ? "   ·   " + _filter.First() : ""),
            Font = Theme.Title, Dock = DockStyle.Top, Height = 32, AutoEllipsis = true, UseMnemonic = false
        });
        var text = _mode switch
        {
            RecoveryMode.Manage => "Выделите версии с Ctrl или Shift. Закрепление защищает от ротации и ручной очистки в выбранной папке.",
            RecoveryMode.Verify => "Сверьте SHA-256, проверьте цепочки VHD или запустите отдельную машину без сети. Результаты сохраняются на хосте.",
            _ => "Выберите точку возврата и папку назначения. Перед восстановлением вы увидите план действий."
        };
        panel.Controls.Add(new Label
        {
            Text = text, Font = Theme.Subtitle, ForeColor = Theme.TextSecondary, AutoEllipsis = true,
            Dock = DockStyle.Bottom, Height = 31
        });
        return panel;
    }

    private static RoundedButton Button(string text, int width, Action click,
        RoundedButton.ButtonKind kind = RoundedButton.ButtonKind.Neutral)
    {
        var button = new RoundedButton { Text = text, Width = width, Height = 35, Appearance = kind };
        button.Click += (_, _) => click();
        return button;
    }

    private Panel BuildListCard()
    {
        var card = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(14, 10, 14, 8) };
        var head = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Theme.Card };
        _source.Font = Theme.Body;
        _source.Items.Add(new Source("Локальные папки из настроек"));
        foreach (var path in _settings.PerVm.Values.Select(r => r.NetworkPath).Prepend(_settings.NetworkPath)
                     .Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            _source.Items.Add(new Source("NAS  ·  " + path, path.Trim(), true));
        _source.SelectedIndex = 0;
        _source.SelectionChangeCommitted += (_, _) => _ = ReloadAsync();
        _source.DropDownWidth = 580;
        _source.BackColor = Theme.Card;
        _source.ForeColor = Theme.Text;
        _source.FlatStyle = FlatStyle.Flat;
        _sourceActions.Add(Button("Из другой папки…", 150, BrowseSource));
        if (_mode != RecoveryMode.Manage && !string.IsNullOrWhiteSpace(_settings.FtpHost))
            _sourceActions.Add(Button(_settings.FtpTlsMode == 0 ? "Скачать с FTP…" : "Скачать с FTPS…", 144, () => _ = FtpAsync()));
        _sourceActions.Add(Button("Обновить", 110, () => _ = ReloadAsync()));
        head.Controls.Add(_source);
        foreach (var action in _sourceActions) head.Controls.Add(action);
        head.Resize += (_, _) =>
        {
            var right = head.Width;
            foreach (var action in _sourceActions.AsEnumerable().Reverse())
            {
                action.Location = new Point(right - action.Width, 1);
                right -= action.Width + 8;
            }
            _source.SetBounds(0, Math.Max(0, (37 - _source.Height) / 2), Math.Max(100, right), _source.Height);
        };

        _lblDetails = new Label
        {
            Dock = DockStyle.Bottom, Height = 45, Font = Theme.Small, ForeColor = Theme.TextSecondary,
            AutoEllipsis = true, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft
        };
        _lv.View = View.Details;
        _lv.FullRowSelect = true;
        _lv.HideSelection = false;
        _lv.MultiSelect = _mode == RecoveryMode.Manage;
        _lv.Dock = DockStyle.Fill;
        _lv.BorderStyle = BorderStyle.None;
        _lv.BackColor = Theme.Card;
        _lv.ForeColor = Theme.Text;
        _lv.Font = Theme.Body;
        _lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _lv.Columns.Add("Виртуальная машина", 180);
        _lv.Columns.Add("Дата копии", 146);
        _lv.Columns.Add("Тип", 138);
        _lv.Columns.Add("Размер", 94);
        _lv.Columns.Add("Защита", 136);
        _lv.Columns.Add("SHA-256", 150);
        _lv.IconColumn = _lv.Columns.Count;
        _lv.Columns.Add("", 40);
        var trash = new Bitmap(20, 20);
        using (var g = Graphics.FromImage(trash))
            Glyphs.Draw(g, "trash", new RectangleF(0, 0, 20, 20), Color.FromArgb(204, 37, 49));
        _lv.RowIcon = trash;
        _lv.Disposed += (_, _) => trash.Dispose();
        _lv.ClientSizeChanged += (_, _) =>
        {
            var fixedWidth = _lv.Columns.Cast<ColumnHeader>().Skip(1).Sum(c => c.Width);
            _lv.Columns[0].Width = Math.Max(120, _lv.ClientSize.Width - fixedWidth - 2);
        };
        _lv.MouseMove += (_, e) =>
        {
            var overTrash = !_busy && CopyAtTrash(e.Location) != null;
            var cursor = overTrash ? Cursors.Hand : Cursors.Default;
            if (_lv.Cursor == cursor) return;
            _lv.Cursor = cursor;
            _tips.SetToolTip(_lv, overTrash ? "Удалить эту копию" : "");
        };
        _lv.MouseClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.Clicks == 1 && CopyAtTrash(e.Location) is { } copy)
                await ManageAsync(ManageAction.Delete, copy);
        };
        _lv.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Delete || e.Modifiers != Keys.None || _lv.SelectedItems.Count != 1) return;
            e.SuppressKeyPress = true;
            await ManageAsync(ManageAction.Delete, SelectedCopy());
        };
        _lv.SelectedIndexChanged += (_, _) => OnCopySelected();

        card.Controls.Add(_lv);
        card.Controls.Add(_lblDetails);
        card.Controls.Add(head);
        return card;
    }

    private Panel BuildChecks()
    {
        var panel = new Panel { Padding = new Padding(0, 12, 0, 0) };
        var table = new TableLayoutPanel { Dock = DockStyle.Top, Height = 135, ColumnCount = 3 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 168));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 204));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var (kind, title) in new[] { (RecoveryCheck.Hash, "SHA-256"), (RecoveryCheck.Chain, "Цепочки VHD"),
                                             (RecoveryCheck.Boot, "Пробная загрузка") })
        {
            var label = Hint("");
            label.AutoEllipsis = true;
            label.UseMnemonic = false;
            _checks.Add(kind, label);
            AddRow(table, title, SectionTitle(""), label, 44);
        }
        panel.Controls.Add(table);
        return panel;
    }

    private Panel BuildProtection()
    {
        var row = new FlowLayoutPanel { Padding = new Padding(0, 14, 0, 0), WrapContents = false };
        _expiry.Margin = new Padding(6, 10, 0, 0);
        _until.Margin = new Padding(4, 8, 12, 0);
        _expiry.CheckedChanged += (_, _) => _until.Enabled = _expiry.Checked;
        row.Controls.AddRange([new Label
        {
            Text = "Защита от удаления", AutoSize = true, Font = Theme.BodyBold,
            Margin = new Padding(0, 10, 8, 0)
        }, _expiry, _until]);
        var pin = Button("Закрепить", 125, () => _ = ManageAsync(ManageAction.Pin), RoundedButton.ButtonKind.Accent);
        var unpin = Button("Снять защиту…", 138, () => _ = ManageAsync(ManageAction.Unpin));
        _requiresSelection.AddRange([pin, unpin]);
        row.Controls.AddRange([pin, unpin, new Label
        {
            Text = "Без даты — бессрочно", AutoSize = true, Margin = new Padding(10, 10, 0, 0),
            ForeColor = Theme.TextSecondary
        }]);
        return row;
    }

    private Panel BuildOptions()
    {
        var host = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Window, Padding = new Padding(2, 10, 2, 0), AutoScroll = true };

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 3,
            AutoSize = true,
            BackColor = Theme.Window
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LabelWidth));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ValueWidth));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        AddRow(table, "", SectionTitle("Параметры восстановления"), null, 26);

        _txtName = new ModernTextBox { Dock = DockStyle.Fill, Height = 30, Margin = new Padding(0, 2, 0, 2), Placeholder = "имя машины" };
        _txtName.TextChanged += (_, _) => OnNameChanged();
        AddRow(table, "Имя машины", _txtName, Hint("как в копии"), 34);

        _lblHintDest = Hint("диски и конфигурация — в эту папку");
        var destField = BuildPathField(out _txtDest, out var btnDest);
        _txtDest.TextChanged += (_, _) => OnDestChanged();
        btnDest.Click += (_, _) => BrowseFolder(_txtDest, "Папка для восстановления");
        AddRow(table, "Папка восстановления", destField, _lblHintDest, 34);

        _chkNewId = new CheckBox
        {
            Text = "Создать машину с новым идентификатором (исходная ВМ может остаться на месте)",
            AutoSize = true,
            Dock = DockStyle.Fill,
            Checked = true,
            ForeColor = Theme.Text,
            Margin = new Padding(0, 4, 0, 0)
        };
        AddRow(table, "", _chkNewId, null, 26);

        _chkStart = new CheckBox
        {
            Text = "Запустить машину после восстановления",
            AutoSize = true,
            Dock = DockStyle.Fill,
            ForeColor = Theme.Text,
            Margin = new Padding(0, 4, 0, 0)
        };
        AddRow(table, "", _chkStart, null, 26);

        AddRow(table, "", Hint(
            "Из экспорта Hyper-V программа импортирует диски и конфигурацию. " +
            "Для контрольной точки она создаёт ВМ по описанию дисков из vm-info.json."), null, 40);
        host.Controls.Add(table);
        return host;
    }

    private Panel BuildProgress()
    {
        var panel = new Panel { Dock = DockStyle.Bottom, Height = 54, BackColor = Theme.Window };

        _lblPhase = new Label
        {
            Text = "Готов к работе",
            Font = Theme.BodyBold,
            ForeColor = Theme.Text,
            AutoEllipsis = true, UseMnemonic = false, Width = 830, Height = 21,
            Location = new Point(2, 2)
        };
        _lblStatus = new Label
        {
            Text = "",
            Font = Theme.Small,
            ForeColor = Theme.TextSecondary,
            AutoEllipsis = true, UseMnemonic = false, Width = 830, Height = 18,
            Location = new Point(2, 23)
        };

        _pb = new RoundedProgressBar { BarHeight = 8, Location = new Point(2, 40), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        panel.Resize += (_, _) => _lblPhase.Width = _lblStatus.Width = _pb.Width = Math.Max(50, panel.Width - 4);

        panel.Controls.Add(_lblPhase);
        panel.Controls.Add(_lblStatus);
        panel.Controls.Add(_pb);
        return panel;
    }


    private Panel BuildButtons()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 56, FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false, Padding = new Padding(0, 8, 0, 0)
        };
        _close = Button("Закрыть", 120, () => { if (_busy) Cancel(); else Close(); });
        bar.Controls.Add(_close);
        void Add(RoundedButton button)
        {
            _requiresSelection.Add(button);
            bar.Controls.Add(button);
        }
        if (_mode == RecoveryMode.Manage)
        {
            Add(Button("Удалить выбранные…", 194, () => _ = ManageAsync(ManageAction.Delete), RoundedButton.ButtonKind.Danger));
            Add(Button("Отменить отправки…", 200, () => _ = ManageAsync(ManageAction.CancelPending)));
        }
        else
        {
            if (_mode == RecoveryMode.Restore)
                Add(Button("Восстановить…", 165, () => _ = RestoreAsync(), RoundedButton.ButtonKind.Accent));
            Add(Button("Пробный запуск…", 164, () => _ = VerifyAsync(RecoveryCheck.Boot)));
            Add(Button("Проверить цепочки", 170, () => _ = VerifyAsync(RecoveryCheck.Chain)));
            Add(Button("Сверить SHA-256", 154, () => _ = VerifyAsync(RecoveryCheck.Hash),
                _mode == RecoveryMode.Verify ? RoundedButton.ButtonKind.Accent : RoundedButton.ButtonKind.Neutral));
        }
        return bar;
    }

    private void EnableActions()
    {
        _lv.Enabled = _source.Enabled = !_busy;
        foreach (var action in _sourceActions) action.Enabled = !_busy;
        foreach (var action in _requiresSelection) action.Enabled = !_busy && _lv.SelectedItems.Count > 0;
        _options.Enabled = !_busy && _lv.SelectedItems.Count > 0;
        _close.Enabled = !_busy || _canCancel;
        _close.Text = _busy && _canCancel ? "Отменить" : "Закрыть";
    }

    private void Cancel()
    {
        if (!_canCancel) return;
        _cts?.Cancel();
        _lblPhase.Text = "Ожидание отмены…";
        _close.Enabled = false;
    }

    private void Phase(string text)
    {
        PostProgress(new BackupProgress { Phase = text, Indeterminate = true });
    }

    private async Task RunAsync(string phase, bool canCancel, Func<CancellationToken, Task<string>> action)
    {
        if (_busy) return;
        _busy = true;
        _canCancel = canCancel;
        using var cts = _cts = new CancellationTokenSource();
        EnableActions();
        Phase(phase);
        try
        {
            var summary = await action(cts.Token);
            _lblPhase.Text = summary;
            _lblStatus.Text = "";
            if (summary.Length > 0) _pb.SetProgress(1, 1);
            else _pb.Reset();
        }
        catch (OperationCanceledException)
        {
            _pb.Reset();
            _lblPhase.Text = "Операция отменена";
            _lblStatus.Text = "";
        }
        catch (Exception ex)
        {
            _pb.Reset();
            _lblPhase.Text = "Операция не завершена";
            _lblStatus.Text = ex.Message;
            AppLog.Warn(phase + " · " + ex.Message);
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _busy = _canCancel = false;
            _cts = null;
            EnableActions();
        }
    }

    private void BrowseSource()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Выберите хранилище, папку машины или отдельную копию",
            UseDescriptionForTitle = true, ShowNewFolderButton = false
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        UseLocalFolder(dlg.SelectedPath);
        _ = ReloadAsync();
    }

    private void UseLocalFolder(string path)
    {
        var source = new Source("Папка  ·  " + path, path);
        if (!_source.Items.Contains(source)) _source.Items.Add(source);
        _source.SelectedItem = source;
    }

    private Task ReloadAsync() => RunAsync("Поиск копий…", true, async ct =>
    {
        var selected = SelectedCopy()?.Folder ?? "";
        _copies.Clear();
        FillList();
        var source = (Source)_source.SelectedItem!;
        var warnings = new List<string>();
        var copies = await Task.Run(() =>
        {
            if (source.Nas && !Directory.Exists(source.Path))
            {
                var (ok, error) = NetworkShare.Connect(source.Path, _settings.NetworkUser, _settings.NetworkPassword);
                if (!ok) throw new IOException(error);
                _connected.Add(source.Path);
            }
            var roots = source.Path.Length > 0
                ? new[] { source.Path }
                : _settings.PerVm.Values.Select(x => x.BackupRoot).Prepend(_settings.BackupRoot);
            return RestoreEngine.ScanFolders(roots, warnings.Add, ct);
        }, ct);
        _copies.AddRange(copies);
        FillList(selected);
        foreach (var warning in warnings) AppLog.Warn("Поиск копий · " + warning);
        _tips.SetToolTip(_lblPhase, string.Join(Environment.NewLine, warnings));
        return warnings.Count == 0 ? "Найдено копий — " + _lv.Items.Count
            : $"Найдено копий — {_lv.Items.Count} · недоступно папок — {warnings.Count} · {warnings[0]}";
    });

    private Task FtpAsync() => RunAsync("Чтение каталога FTP…", true, async ct =>
    {
        var errors = new List<string>();
        var copies = await Task.Run(() => RecoverySources.ListFtpAsync(_settings, _filter, ct, errors.Add), ct);
        ct.ThrowIfCancellationRequested();
        foreach (var warning in errors) AppLog.Warn("FTP · " + warning);
        if (copies.Count == 0)
            return errors.FirstOrDefault() ?? "Подходящих версий на сервере нет.";
        var choice = RecoverySources.PickRemote(this, copies, _settings.FtpHost);
        if (choice == null) return "";
        using var dlg = new FolderBrowserDialog
        {
            Description = "В выбранной папке будет создан отдельный каталог с копией",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return "";
        var target = Path.Combine(dlg.SelectedPath, choice.Stamp);
        if (Directory.Exists(target) || File.Exists(target))
            target += "_FTP_" + Guid.NewGuid().ToString("N")[..8];
        Phase("Загрузка и проверка копии с FTP…");
        var copy = await Task.Run(() => RecoverySources.DownloadAsync(_settings, choice, target, ct), ct);
        UseLocalFolder(copy.Folder);
        _copies.Clear();
        _copies.Add(copy);
        if (copy.HasManifest) Record(copy, RecoveryCheck.Hash, true, "SHA-256 совпадают после скачивания.");
        FillList(copy.Folder);
        return "Скачано с FTP · " + copy.Folder;
    });

    private void FillList(string selectedFolder = "")
    {
        var shown = FilterCopies(_copies, _filter);
        _lv.BeginUpdate();
        try
        {
            _lv.Items.Clear();
            foreach (var copy in shown)
            {
                var check = RecoveryCheckResult.Read(copy.Folder, RecoveryCheck.Hash);
                var status = !copy.HasManifest ? "Нет сумм" :
                    check == null ? "Не проверено" : (check.Ok ? "Да · " : "Ошибка · ") + check.When.ToLocalTime().ToString("dd.MM.yy HH:mm");
                var item = new ListViewItem(new[] { copy.VmName, copy.CreatedText, copy.KindText, copy.SizeText, copy.Pin.Text, status, "" })
                { Tag = copy };
                _lv.Items.Add(item);
                if (string.Equals(copy.Folder, selectedFolder, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
            }
        }
        finally { _lv.EndUpdate(); }
        if (_lv.Items.Count > 0 && _lv.SelectedItems.Count == 0) _lv.Items[0].Selected = true;
        OnCopySelected();
    }

    private enum ManageAction { Pin, Unpin, Delete, CancelPending }

    internal BackupCopyInfo? CopyAtTrash(Point point)
    {
        var hit = _lv.HitTest(point);
        return hit.Item is { } row && hit.SubItem == row.SubItems[_lv.IconColumn]
            ? row.Tag as BackupCopyInfo : null;
    }

    private async Task ManageAsync(ManageAction action, BackupCopyInfo? single = null)
    {
        if (_busy || (_mode != RecoveryMode.Manage && (action != ManageAction.Delete || single == null))) return;
        BackupCopyInfo[] copies = single != null ? [single] :
            _lv.SelectedItems.Cast<ListViewItem>().Select(item => (BackupCopyInfo)item.Tag!).ToArray();
        if (copies.Length == 0) return;
        var until = _expiry.Checked ? new DateTimeOffset(_until.Value) : (DateTimeOffset?)null;
        if (action == ManageAction.Delete)
        {
            if (copies.Any(x => x.Pin.Active))
            {
                MessageBox.Show(this, "Копия закреплена. Снять защиту можно в разделе «Все версии».", Text);
                return;
            }
            if (!RecoverySources.ConfirmDelete(this, copies)) return;
        }
        else if (action == ManageAction.CancelPending && MessageBox.Show(this,
            $"Отменить все ожидающие отправки выбранных версий ({copies.Length})?\n" +
            "Файлы останутся на месте. При следующей ротации незакреплённые версии могут быть удалены.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        else if (action == ManageAction.Unpin && MessageBox.Show(this,
            $"Снять защиту с выбранных копий ({copies.Length})? При следующей ротации они могут быть удалены.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        var failures = new List<string>();
        await RunAsync("Обновление хранилища…", false, async _ =>
        {
            await Task.Run(() =>
            {
                foreach (var copy in copies)
                {
                    try
                    {
                        if (action == ManageAction.CancelPending)
                        {
                            if (!DestinationStore.CancelPending(copy.VmName, copy.Folder))
                                throw new InvalidOperationException("Нет ожидающих отправок для этой версии.");
                        }
                        else if (action == ManageAction.Delete)
                        {
                            var reason = "";
                            if (!RestoreEngine.DeleteCopy(copy.Folder, s => { reason = s; AppLog.Info(s); }, copy))
                                throw new IOException(reason.Length > 0 ? reason : "Копия защищена, изменилась или недоступна.");
                            var eff = _settings.ForVm(copy.VmName);
                            var dir = Path.GetDirectoryName(copy.Folder)!;
                            if (!string.IsNullOrWhiteSpace(eff.NetworkPath) &&
                                string.Equals(dir, Path.Combine(eff.NetworkPath, BackupEngine.SafeName(copy.VmName)), StringComparison.OrdinalIgnoreCase))
                            {
                                using var lease = DestinationStore.Acquire(copy.VmName);
                                DestinationStore.Record(eff, copy.VmName, "nas", DestinationStore.Scan(dir, copy.VmName));
                            }
                        }
                        else
                        {
                            using var lease = DestinationStore.Acquire(copy.VmName);
                            if (action == ManageAction.Pin) CopySafety.SetPin(copy.Folder, until);
                            else CopySafety.ClearPin(copy.Folder);
                        }
                        AppLog.Info($"Изменено хранилище · {action} · {copy.Folder}");
                    }
                    catch (Exception ex)
                    {
                        failures.Add(copy.Folder + " — " + ex.Message);
                        AppLog.Warn(failures[^1]);
                    }
                }
            });
            return "";
        });
        if (single != null && failures.Count == 0)
        {
            _copies.Remove(single);
            FillList();
        }
        else await ReloadAsync();
        _lblPhase.Text = $"Обработано версий — {copies.Length - failures.Count} · ошибок — {failures.Count}";
        if (failures.Count != 0) MessageBox.Show(this, string.Join("\n", failures.Take(6)), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private BackupCopyInfo? SelectedCopy()
    {
        if (_lv.SelectedItems.Count == 0) return null;
        return _lv.SelectedItems[0].Tag as BackupCopyInfo;
    }

    /// <summary>
    /// Оставляет копии выбранных машин. Если машины не выбраны — возвращает все копии
    /// (так можно восстановить и машину, которой больше нет в Hyper-V).
    /// </summary>
    internal static List<BackupCopyInfo> FilterCopies(
        List<BackupCopyInfo> copies, IEnumerable<string> vmNames)
    {
        var names = new HashSet<string>(
            vmNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (names.Count == 0) return copies;
        return copies.Where(c => names.Contains(c.VmName)).ToList();
    }


    private void OnCopySelected()
    {
        EnableActions();
        var copy = SelectedCopy();
        if (copy == null)
        {
            _lblDetails.Text = _lv.Items.Count == 0
                ? "Здесь нет доступных копий. Выберите другой источник или проверьте права доступа."
                : "Выберите копию.";
            foreach (var label in _checks.Values) label.Text = "";
            return;
        }
        if (_lv.SelectedItems.Count > 1)
        {
            var bytes = _lv.SelectedItems.Cast<ListViewItem>().Sum(x => ((BackupCopyInfo)x.Tag!).SizeBytes);
            _lblDetails.Text = $"Выбрано версий — {_lv.SelectedItems.Count}  ·  {ThrottledCopier.FormatBytes(bytes)}";
            return;
        }
        _lblDetails.Text = copy.Folder + Environment.NewLine + copy.Consistency;
        _tips.SetToolTip(_lblDetails, _lblDetails.Text);
        if (_mode == RecoveryMode.Verify)
        {
            foreach (var (kind, detail) in _checks)
            {
                var last = RecoveryCheckResult.Read(copy.Folder, kind);
                var status = (Label)((TableLayoutPanel)detail.Parent!).GetControlFromPosition(1, (int)kind)!;
                status.Text = last?.Summary ?? "Не запускалась";
                status.ForeColor = last == null ? Theme.TextSecondary : last.Ok ? Theme.Success : Theme.Danger;
                detail.Text = last?.Details ?? kind switch
                {
                    RecoveryCheck.Hash => copy.HasManifest ? "Сопоставить каждый файл с исходным списком." : "У этой версии нет исходных сумм.",
                    RecoveryCheck.Chain => "Проверить связи родительских дисков в Hyper-V.",
                    _ => "Новая ВМ с копиями дисков, без сетевых адаптеров."
                };
                _tips.SetToolTip(detail, detail.Text);
            }
        }
        if (_mode != RecoveryMode.Restore) return;
        if (_txtName.Text.Trim().Length == 0 || _txtName.Text.Trim() == _lastSuggestedName)
            _txtName.Text = copy.VmName;
        _lastSuggestedName = copy.VmName;
        _chkNewId.Enabled = copy.IsExport;
        if (!copy.IsExport) _chkNewId.Checked = true;
        _lblHintDest.Text = "Сюда будут скопированы диски и конфигурация";
    }

    private static void Record(BackupCopyInfo copy, RecoveryCheck kind, bool ok, string details)
    {
        new RecoveryCheckResult(DateTimeOffset.Now, ok, details).Save(copy.Folder, kind);
        AppLog.Info($"Проверка · {kind} · {copy.VmName} · {copy.Folder} · {details}");
    }

    private async Task CheckAsync(BackupCopyInfo copy, RecoveryCheck kind, string? dest, CancellationToken ct)
    {
        RecoveryChecks.Link[]? links = null;
        var stages = kind == RecoveryCheck.Boot
            ? new[] { RecoveryCheck.Hash, RecoveryCheck.Chain, RecoveryCheck.Boot } : new[] { kind };
        foreach (var stage in stages)
        {
            ct.ThrowIfCancellationRequested();
            string result;
            try
            {
                switch (stage)
                {
                    case RecoveryCheck.Hash:
                        Phase("Сверка контрольных сумм…");
                        await CopySafety.VerifyManifestAsync(copy.Folder, ct, (done, total) => PostProgress(
                            new BackupProgress { Phase = "Сверка SHA-256", Done = done, Total = total }));
                        result = "Все файлы совпадают с исходными суммами SHA-256.";
                        break;
                    case RecoveryCheck.Chain:
                        Phase("Проверка цепочек в Hyper-V…");
                        links = RecoveryChecks.VerifyChains(copy, ct);
                        result = $"Проверено дисков — {links.Length}. Цепочки доступны, Test-VHD пройден.";
                        break;
                    default:
                        result = await RecoveryChecks.BootAsync(copy, links!, dest!, Phase, ct);
                        break;
                }
            }
            catch (Exception ex)
            {
                var message = stage == RecoveryCheck.Boot
                    ? ex.Message + "\nПроверьте клон «" + Path.GetFileName(dest) + "» в Hyper-V и папку " + dest +
                      ". Автоматическая очистка не выполняется."
                    : ex.Message;
                Record(copy, stage, false, message);
                if (stage == RecoveryCheck.Boot) throw new InvalidOperationException(message, ex);
                throw;
            }
            Record(copy, stage, true, result);
        }
    }

    private async Task VerifyAsync(RecoveryCheck kind)
    {
        if (_busy || SelectedCopy() is not { } copy) return;
        string? dest = null;
        if (kind == RecoveryCheck.Boot)
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "Выберите локальную папку для пробной машины. Внутри появится новый каталог.",
                UseDescriptionForTitle = true
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var name = "HvTest-" + Guid.NewGuid().ToString("N")[..12];
            dest = Path.Combine(dlg.SelectedPath, name);
            if (MessageBox.Show(this, $"Пробная загрузка «{copy.VmName}» · {copy.CreatedText}\n{copy.Folder}\n\n" +
                "Сначала будут проверены SHA-256 и цепочка VHD. Поддерживается одна цепочка системного диска.\n" +
                $"Будет создана и запущена ВМ «{name}» с новым ID, без сетевых адаптеров и автозапуска. Копия дисков — до {copy.SizeText}.\n{dest}\n\n" +
                "Ожидание Heartbeat — до 120 секунд. После проверки остановите и удалите клон и его файлы вручную. Продолжить?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        }
        await RunAsync("Проверка копии…", kind != RecoveryCheck.Boot, async ct =>
        {
            await Task.Run(async () =>
            {
                using var lease = DestinationStore.Acquire(copy.VmName);
                await CheckAsync(copy, kind, dest, ct);
            }, ct);
            var result = RecoveryCheckResult.Read(copy.Folder, kind);
            if (kind == RecoveryCheck.Boot)
                MessageBox.Show(this, result?.Details + "\n\nПосле осмотра остановите и удалите клон вручную.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return result?.Details ?? "Проверка завершена";
        });
        FillList(copy.Folder);
    }

    /// <summary>Имя машины изменилось — пересчитываем целевую папку.</summary>
    private void OnNameChanged()
    {
        if (!_destAuto) return;
        ApplyAutoDestination(_txtName.Text.Trim());
    }

    /// <summary>
    /// Подставляет целевую папку по умолчанию: одна папка на машину, внутри неё
    /// программа сама разложит диски и конфигурацию.
    /// </summary>
    private void ApplyAutoDestination(string vmName)
    {
        if (_hostVhdPath.Length == 0) return;

        var safe = BackupEngine.SafeName(vmName).TrimEnd('.', ' ');
        if (safe.Length == 0) safe = "VM";
        _settingDest = true;
        try { _txtDest.Text = Path.Combine(_hostVhdPath, "HvRestore", safe); }
        finally { _settingDest = false; }
    }

    /// <summary>Папку задал пользователь — больше не пересчитываем её автоматически.</summary>
    private void OnDestChanged()
    {
        if (_settingDest) return;
        _destAuto = false;
    }

    private bool _settingDest;

    private string _hostVhdPath = "";

    // ─────────────────────────────── Восстановление ───────────────────────────────

    private void BrowseFolder(ModernTextBox box, string title)
    {
        try
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = title,
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };
            if (box.Text.Trim().Length > 0 && Directory.Exists(box.Text.Trim())) dlg.SelectedPath = box.Text.Trim();
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                box.Text = dlg.SelectedPath;
                _destAuto = false;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось открыть выбор папки: " + ex.Message);
        }
    }


    private async Task RestoreAsync()
    {
        if (_busy || SelectedCopy() is not { } copy) return;
        var name = _txtName.Text.Trim();
        var dest = _txtDest.Text.Trim();
        if (name.Length == 0 || !Path.IsPathFullyQualified(dest))
        {
            MessageBox.Show(this, "Укажите имя машины и полный путь для восстановления.", Text);
            return;
        }
        bool restored = false;
        await RunAsync("Подготовка восстановления…", false, async ct =>
        {
            dest = await Task.Run(() => RestoreEngine.UniqueFolder(Path.GetFullPath(dest)));
            if (dest.StartsWith(Path.TrimEndingDirectorySeparator(copy.Folder) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) || File.Exists(dest) ||
                (Directory.Exists(dest) && Directory.EnumerateFileSystemEntries(dest).Any()))
                throw new IOException("Выберите свободную папку вне исходной копии.");
            var (vhdPath, vmPath) = RestoreEngine.SplitDestination(dest, copy.IsExport);
            var options = new RestoreOptions
            {
                VmName = name, VhdPath = vhdPath, VmPath = vmPath,
                GenerateNewId = _chkNewId.Checked, StartAfter = _chkStart.Checked
            };
            var plan = $"Восстановить «{copy.VmName}» за {copy.CreatedText}?\n{copy.Folder}\n\n" +
                $"Новая машина — {name}\nПапка — {dest}\nОбъём — {copy.SizeText}\n" +
                (options.GenerateNewId ? "Новый ID" : "Исходный ID") + " · " +
                (options.StartAfter ? "Запустить с исходной сетью" : "Оставить выключенной") + "\n" +
                (copy.HasManifest ? "Перед восстановлением будут сверены суммы SHA-256." : "Нет исходных сумм SHA-256.") +
                (copy.IsExport ? "" : "\nДиски будут подключены по данным vm-info.json. Выбирайте только доверенные источники.");
            if (MessageBox.Show(this, plan, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return "";
            var result = await Task.Run(() => RestoreEngine.RestoreAsync(copy, options, Log, PostProgress, ct));
            if (!result.Ok) throw new InvalidOperationException(result.Error);
            restored = true;
            AppLog.Info($"Восстановление завершено · {result.VmName} · {dest}");
            return "Восстановлена машина «" + result.VmName + "»";
        });
        if (restored)
        {
            DialogResult = DialogResult.OK;
            Close();
        }
        else FillList(copy.Folder);
    }

    private void Log(string message)
    {
        AppLog.Info(message);
        if (_closed) return;
        try
        {
            if (InvokeRequired) BeginInvoke(new Action(() => _lblStatus.Text = message));
            else _lblStatus.Text = message;
        }
        catch { }
    }

    /// <summary>Прогресс приходит из фонового потока — переносим его на поток интерфейса.</summary>
    private void PostProgress(BackupProgress progress)
    {
        if (_closed || IsDisposed) return;
        try
        {
            if (!IsHandleCreated) return;
            if (InvokeRequired) BeginInvoke(new Action(() => ApplyProgress(progress)));
            else ApplyProgress(progress);
        }
        catch { }
    }

    private void ApplyProgress(BackupProgress p)
    {
        if (_closed || !_busy) return;
        _lblPhase.Text = p.Phase;
        if (p.Indeterminate) _pb.SetIndeterminate();
        else _pb.SetProgress(p.Done, p.Total);

        var speed = ProgressText.Speed(p);
        var eta = ProgressText.Eta(p);
        var volume = ProgressText.Volume(p);
        var parts = new List<string>();
        if (speed.Length > 0) parts.Add("скорость " + speed);
        if (eta.Length > 0) parts.Add("осталось " + eta);
        if (volume.Length > 0) parts.Add(volume);
        _lblStatus.Text = string.Join(" · ", parts);
    }

    /// <summary>Добавляет строку: подпись | значение | пояснение.</summary>
    private static void AddRow(TableLayoutPanel table, string label, Control control, Label? hint, int height)
    {
        var r = table.RowStyles.Count;
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, height));

        if (!string.IsNullOrEmpty(label))
            table.Controls.Add(new Label
            {
                Text = label,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Theme.Text,
                AutoSize = false,
                Margin = new Padding(0)
            }, 0, r);

        table.Controls.Add(control, 1, r);

        if (hint != null)
        {
            table.Controls.Add(hint, 2, r);
        }
        else
        {
            table.SetColumnSpan(control, 2);
        }
    }

    /// <summary>Поле ввода с кнопкой выбора папки (позиции заданы вручную).</summary>
    private static Panel BuildPathField(out ModernTextBox box, out RoundedButton browse)
    {
        var panel = new Panel { Dock = DockStyle.Fill, Height = 34, BackColor = Theme.Window, Margin = new Padding(0) };

        box = new ModernTextBox { Dock = DockStyle.Fill, Height = 30, Margin = new Padding(0, 2, 0, 2) };
        browse = new RoundedButton { Text = "…", Dock = DockStyle.Right, Size = new Size(36, 30), Font = Theme.BodyBold };

        panel.Controls.Add(box);
        panel.Controls.Add(browse);
        return panel;
    }

    private static Label Hint(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        AutoSize = false,
        Height = 34,
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Theme.TextSecondary,
        Font = Theme.Small,
        Margin = new Padding(0)
    };

    private static Label SectionTitle(string text) => new()
    {
        Text = text,
        Dock = DockStyle.Fill,
        AutoSize = false,
        Height = 24,
        TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Theme.TextSecondary,
        Font = Theme.BodyBold,
        Margin = new Padding(0)
    };

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (SkipHostPaths) return;
        _ = ReloadAsync();
        if (_mode == RecoveryMode.Restore) _ = LoadHostPathsAsync();
    }

    /// <summary>Не опрашивать пути хоста (для предпросмотра оформления).</summary>
    internal bool SkipHostPaths { get; set; }

    /// <summary>Рисует значки строк поверх снимка окна (для предпросмотра).</summary>
    internal void PaintRowIcons(Bitmap bmp) => _lv.PaintIconsOnto(bmp, this);

    /// <summary>Демонстрационные данные для предпросмотра оформления.</summary>
    internal void ApplyPreviewData()
    {
        // Как при открытии окна с выделенной машиной в главном окне.
        _filter.Add("Win10-Test");

        _copies.Clear();
        _copies.Add(new BackupCopyInfo
        {
            VmName = "Win10-Test",
            Folder = @"D:\Backups\Hyper-V\Win10-Test\2026-11-27_22-14-03",
            Created = new DateTime(2026, 11, 27, 22, 14, 3),
            SizeBytes = 42L << 30,
            Kind = "export",
            Consistency = "экспорт Hyper-V работающей ВМ (согласованный Production-снимок VSS, машина не останавливалась)"
        });
        _copies.Add(new BackupCopyInfo
        {
            VmName = "Win10-Test",
            Folder = @"D:\Backups\Hyper-V\Win10-Test\2026-11-25_03-00-00",
            Created = new DateTime(2026, 11, 25, 3, 0, 0),
            SizeBytes = 41L << 30,
            Kind = "export",
            Consistency = "экспорт Hyper-V (машина была выключена)"
        });
        _copies.Add(new BackupCopyInfo
        {
            VmName = "Win10-Test",
            Folder = @"D:\Backups\Hyper-V\Win10-Test\2026-11-26_03-00-00",
            Created = new DateTime(2026, 11, 26, 3, 0, 0),
            SizeBytes = 41L << 30,
            Kind = "checkpoint",
            Consistency = "контрольная точка Production, машина продолжала работать"
        });
        _copies.Add(new BackupCopyInfo
        {
            VmName = "Win-Server-2019",
            Folder = @"D:\Backups\Hyper-V\Win-Server-2019\2026-11-26_03-00-00",
            Created = new DateTime(2026, 11, 26, 3, 0, 0),
            SizeBytes = 320L << 30,
            Kind = "checkpoint",
            Consistency = "контрольная точка Production, машина продолжала работать"
        });
        _copies.Add(new BackupCopyInfo
        {
            VmName = "Ubuntu-Dev",
            Folder = @"D:\Backups\Hyper-V\Ubuntu-Dev\2026-11-25_03-00-00",
            Created = new DateTime(2026, 11, 25, 3, 0, 0),
            SizeBytes = 20L << 30,
            Kind = "export",
            Consistency = "экспорт Hyper-V (машина была выключена)"
        });

        FillList(_copies[0].Folder);
        if (_mode != RecoveryMode.Restore) return;
        _txtName.Text = "Win10-Test";
        _txtDest.Text = @"D:\HyperV\Virtual Hard Disks\HvRestore\Win10-Test";
        _lblStatus.Text = "Машина «Win10-Test» будет восстановлена в D:\\HyperV\\…\\Win10-Test.";
    }

    /// <summary>Узнаёт пути хранения машин и дисков на хосте (нужны права администратора).</summary>
    private async Task LoadHostPathsAsync()
    {
        try
        {
            var (ok, _, vhdPath, _) = await Task.Run(() => HyperV.GetHostPaths()).ConfigureAwait(true);
            if (!ok || vhdPath.Length == 0) return;

            if (_closed || IsDisposed) return;
            _hostVhdPath = vhdPath;
            if (_destAuto) ApplyAutoDestination(_txtName.Text.Trim());
        }
        catch (Exception ex)
        {
            AppLog.Info("Пути Hyper-V недоступны: " + ex.Message);
        }
    }
}
