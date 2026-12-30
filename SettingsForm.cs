using System.Diagnostics;
using HvBackup.Mcp;
using HvBackup.Ui;

namespace HvBackup;

public sealed partial class SettingsForm : Form
{
    private readonly AppSettings _settings;

    // Основное
    private CheckBox _notify = null!;
    private ModernTextBox _webhook = null!;
    private NumericUpDown _numLogDays = null!;
    private CheckBox _chkTray = null!;
    private CheckBox _chkAutoStart = null!;

    // Сетевая папка
    private ModernTextBox _txtNetworkTestPath = null!;
    private ModernTextBox _txtNetworkUser = null!;
    private ModernTextBox _txtNetworkPass = null!;

    // FTP
    private ModernTextBox _txtFtpHost = null!;
    private NumericUpDown _numFtpPort = null!;
    private ModernTextBox _txtFtpUser = null!;
    private ModernTextBox _txtFtpPass = null!;
    private ModernTextBox _txtFtpTestDir = null!;
    private ComboBox _cmbFtpTls = null!;
    private CheckBox _chkFtpPassive = null!;
    private CheckBox _chkFtpSkipCert = null!;

    // MCP-сервер
    private CheckBox _chkMcp = null!;
    private NumericUpDown _numMcpPort = null!;
    private Label _lblMcpStatus = null!;
    private RoundedButton _btnMcpToggle = null!;

    private readonly McpHost? _mcp;
    private ModernTabHost? _tabs;

    public SettingsForm(AppSettings settings, McpHost? mcp = null, Func<string>? mqttState = null,
        Func<IReadOnlyList<string>>? vmNames = null, string? selectedVm = null)
    {
        _settings = settings;
        _mcp = mcp;
        _mqttState = mqttState;
        _vmNames = vmNames;
        _selectedVm = selectedVm;
        BuildUi();
        LoadValues();
    }

    /// <summary>Переключает вкладку окна настроек (для предпросмотра и проверки).</summary>
    public void SelectTab(int index) => _tabs?.Select(index);

    private void BuildUi()
    {
        Text = "Настройки — ГиперВ Резерв";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(730, 510);
        Font = Theme.Body;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;

        var tabs = new ModernTabHost { Dock = DockStyle.Fill };
        _tabs = tabs;
        tabs.AddPage("Основное", BuildGeneralTab());
        tabs.AddPage("Сетевая папка", BuildNetworkTab());
        tabs.AddPage("FTP / FTPS", BuildFtpTab());
        tabs.AddPage("MCP-сервер", BuildMcpTab());
        tabs.AddPage("MQTT", BuildMqttTab());

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            Height = 50,
            Padding = new Padding(12, 8, 12, 8),
            BackColor = Theme.Window
        };
        var btnOk = new RoundedButton
        {
            Text = "Сохранить",
            Appearance = RoundedButton.ButtonKind.Accent,
            Pill = true,
            Bold = true,
            Size = new Size(124, 34),
            Font = Theme.BodyBold
        };
        var btnCancel = new RoundedButton { Text = "Отмена", Size = new Size(104, 34) };
        var btnReset = new RoundedButton { Text = "По умолчанию", Glyph = "refresh", Appearance = RoundedButton.ButtonKind.Ghost, Size = new Size(146, 34) };
        btnReset.Click += (_, _) => ResetToDefaults();
        btnOk.Click += (_, _) => ApplyValues();
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        buttons.Controls.Add(btnOk);
        buttons.Controls.Add(btnCancel);
        buttons.Controls.Add(btnReset);

        Controls.Add(tabs);
        Controls.Add(buttons);
        AcceptButton = btnOk;
        CancelButton = btnCancel;
    }

    // ─────────────────────────────── Вкладка «Основное» ───────────────────────────────
    private Panel BuildGeneralTab()
    {
        var page = new Panel { Padding = new Padding(12, 4, 12, 12), BackColor = Theme.Window };
        var table = NewTable();

        _numLogDays = new NumericUpDown { Minimum = 0, Maximum = 3650, Value = 30, Width = 90, Margin = new Padding(0, 2, 6, 2), BackColor = Theme.Card, ForeColor = Theme.Text };
        var logBox = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), AutoSize = false };
        logBox.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        logBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logBox.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        var logHint = new Label { Text = "0 — хранить все файлы журнала", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        logBox.Controls.Add(_numLogDays, 0, 0);
        logBox.Controls.Add(logHint, 1, 0);
        AddRow(table, "Хранить журнал, дней", logBox);

        _chkTray = new CheckBox { Text = "Сворачивать в трей вместо закрытия", AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        AddRow(table, "", _chkTray);

        _chkAutoStart = new CheckBox { Text = "Запускать программу при входе в Windows", AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        AddRow(table, "", _chkAutoStart);

        _notify = new CheckBox { Text = "Уведомлять в Windows о сбоях, пропусках и восстановлении", AutoSize = true, Dock = DockStyle.Fill };
        AddRow(table, "", _notify);
        _webhook = new ModernTextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
        AddRow(table, "Webhook (HTTPS)", _webhook);
        AddRow(table, "", new Label
        {
            Dock = DockStyle.Fill, ForeColor = Theme.TextSecondary,
            Text = "Необязательно. На этот адрес будут отправляться имя ВМ, время и состояние. Оставьте поле пустым, чтобы отключить отправку."
        }, 50);

        AddRow(table, "", new Label
        {
            Dock = DockStyle.Fill,
            Height = 68,
            ForeColor = Theme.TextSecondary,
            Text = "Для каждой ВМ можно задать свой график, режим и место хранения копий. " +
                   "Чтобы изменить правило, откройте настройки нужной машины в списке."
        });

        var guides = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        var windows = new RoundedButton { Text = "Работа с HvBackup", Width = 170, Height = 32 };
        var homeAssistant = new RoundedButton { Text = "Подключение Home Assistant", Width = 220, Height = 32 };
        windows.Click += (_, _) => OpenGuide("HvBackup.Windows.pdf");
        homeAssistant.Click += (_, _) => OpenGuide("HvBackup.HomeAssistant.pdf");
        guides.Controls.AddRange([windows, homeAssistant]);
        AddRow(table, "Инструкции (PDF)", guides, 42);
        // Свободная высота остаётся под кнопками, не растягивая строку с подписью.
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.RowCount = table.RowStyles.Count;

        page.Controls.Add(table);
        return page;
    }

    private void OpenGuide(string name)
    {
        try
        {
            using var pdf = typeof(SettingsForm).Assembly.GetManifestResourceStream(name)
                ?? throw new FileNotFoundException("Встроенная инструкция не найдена.", name);
            var dir = Directory.CreateDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HvBackup", "Guides"));
            var path = Path.Combine(dir.FullName, name);
            // Не заменяем уже открытую копию, если содержимое не изменилось.
            var bytes = new byte[pdf.Length];
            pdf.ReadExactly(bytes);
            var cached = new FileInfo(path);
            if (!cached.Exists || cached.Length != bytes.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            {
                var temp = Path.Combine(dir.FullName, Path.GetRandomFileName());
                try
                {
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                        output.Write(bytes);
                    File.Move(temp, path, overwrite: true);
                }
                finally { File.Delete(temp); }
            }
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось открыть инструкцию. " + ex.Message,
                "HvBackup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ─────────────────────────── Вкладка «Сетевая папка» ───────────────────────────
    private Panel BuildNetworkTab()
    {
        var page = new Panel { Padding = new Padding(12, 4, 12, 12), BackColor = Theme.Window };
        var table = NewTable();

        var netBox = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), AutoSize = false };
        netBox.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        netBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        netBox.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 85));
        _txtNetworkTestPath = new ModernTextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 6, 2) };
        var btnNetFolder = new RoundedButton { Text = "Обзор…", Dock = DockStyle.Fill, Height = 28, Appearance = RoundedButton.ButtonKind.Neutral };
        btnNetFolder.Click += (_, _) => BrowseNetworkPath();
        netBox.Controls.Add(_txtNetworkTestPath, 0, 0);
        netBox.Controls.Add(btnNetFolder, 1, 0);
        AddRow(table, "Путь для проверки", netBox, 34);

        _txtNetworkUser = new ModernTextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2) };
        AddRow(table, "Пользователь", _txtNetworkUser);

        _txtNetworkPass = new ModernTextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2), UseSystemPasswordChar = true };
        AddRow(table, "Пароль", _txtNetworkPass);

        var btnNetTest = new RoundedButton { Text = "Проверить подключение", Glyph = "shield", Width = 190, Height = 30 };
        btnNetTest.Click += async (_, _) => await TestNetworkAsync();
        AddRow(table, "", btnNetTest);

        AddRow(table, "", new Label
        {
            Dock = DockStyle.Fill, Height = 85, ForeColor = Theme.TextSecondary,
            Text = @"Введите путь вида \\сервер\папка. Он нужен только для проверки записи и не сохраняется." +
                   "\nУчётная запись используется для всех ВМ. Папку назначения выберите в правиле каждой машины."
        });

        page.Controls.Add(table);
        return page;
    }

    // ─────────────────────────────── Вкладка «FTP» ───────────────────────────────
    private Panel BuildFtpTab()
    {
        var page = new Panel { Padding = new Padding(12, 4, 12, 12), BackColor = Theme.Window };
        var table = NewTable();

        _txtFtpHost = new ModernTextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2) };
        AddRow(table, "Сервер", _txtFtpHost);

        _numFtpPort = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = 21, Width = 90, Margin = new Padding(0, 2, 0, 2) };
        AddRow(table, "Порт", _numFtpPort);

        _txtFtpUser = new ModernTextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2) };
        AddRow(table, "Пользователь", _txtFtpUser);

        _txtFtpPass = new ModernTextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2), UseSystemPasswordChar = true };
        AddRow(table, "Пароль", _txtFtpPass);

        _txtFtpTestDir = new ModernTextBox { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2) };
        AddRow(table, "Каталог для проверки", _txtFtpTestDir);

        _cmbFtpTls = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2), BackColor = Theme.Card, ForeColor = Theme.Text, FlatStyle = FlatStyle.Flat };
        _cmbFtpTls.Items.AddRange(new object[] { "Без шифрования (FTP)", "FTPS сразу (AUTH TLS)", "FTPS implicit (обычно порт 990)" });
        AddRow(table, "Шифрование", _cmbFtpTls);

        _chkFtpPassive = new CheckBox { Text = "Пассивный режим (рекомендуется)", AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        AddRow(table, "", _chkFtpPassive);

        _chkFtpSkipCert = new CheckBox { Text = "Не проверять TLS-сертификат сервера", AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
        AddRow(table, "", _chkFtpSkipCert);

        var btnFtpTest = new RoundedButton { Text = "Проверить подключение", Glyph = "shield", Width = 190, Height = 30 };
        btnFtpTest.Click += async (_, _) => await TestFtpAsync();
        AddRow(table, "", btnFtpTest);

        AddRow(table, "", new Label
        {
            Dock = DockStyle.Fill, Height = 78, ForeColor = Theme.TextSecondary,
            Text = "Каталог для проверки можно оставить пустым. Если он указан и отсутствует на сервере, проверка создаст его. Путь не сохраняется." +
                   "\nСервер и учётная запись используются для всех ВМ. Каталог для копий выберите в правиле машины."
        });

        page.Controls.Add(table);
        return page;
    }

    // ─────────────────────────── Вкладка «MCP-сервер» ───────────────────────────
    private Panel BuildMcpTab()
    {
        var page = new Panel { Padding = new Padding(12, 4, 12, 12), BackColor = Theme.Window };
        var table = NewTable();

        _chkMcp = new CheckBox
        {
            Text = "Включить встроенный MCP-сервер (управление копиями через ИИ-клиент)",
            AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4)
        };
        AddRow(table, "", _chkMcp);

        _numMcpPort = new NumericUpDown
        {
            Minimum = 1024, Maximum = 65535, Value = 8787, Width = 90,
            Margin = new Padding(0, 2, 6, 2), BackColor = Theme.Card, ForeColor = Theme.Text
        };
        var portBox = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), AutoSize = false };
        portBox.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        portBox.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        portBox.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var portHint = new Label { Text = "сервер слушает только 127.0.0.1", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        portBox.Controls.Add(_numMcpPort, 0, 0);
        portBox.Controls.Add(portHint, 1, 0);
        AddRow(table, "Порт", portBox);

        _lblMcpStatus = new Label
        {
            Dock = DockStyle.Fill, AutoSize = false, Height = 30,
            TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.TextSecondary
        };
        AddRow(table, "Состояние", _lblMcpStatus);

        _btnMcpToggle = new RoundedButton { Text = "Включить сейчас", Glyph = "refresh", Width = 132, Height = 28, Margin = new Padding(0, 2, 8, 2) };
        _btnMcpToggle.Click += (_, _) => ToggleMcp();

        var btnCopy = new RoundedButton { Text = "Конфигурация клиента", Glyph = "copy", Width = 190, Height = 28, Margin = new Padding(0, 2, 8, 2) };
        btnCopy.Click += (_, _) => CopyMcpConfig();

        var btnOpen = new RoundedButton { Text = "Открыть Swagger", Glyph = "folder", Width = 160, Height = 28, Margin = new Padding(0, 2, 8, 2) };
        btnOpen.Click += (_, _) => OpenSwagger();

        var mcpButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = false, Height = 34,
            FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0)
        };
        mcpButtons.Controls.Add(_btnMcpToggle);
        mcpButtons.Controls.Add(btnCopy);
        mcpButtons.Controls.Add(btnOpen);
        AddRow(table, "", mcpButtons, 34);

        AddRow(table, "", new Label
        {
            Dock = DockStyle.Fill, AutoSize = false, Height = 132, ForeColor = Theme.TextSecondary,
            Text = "Сервер встроен в программу и работает с правами администратора — операции с Hyper-V доступны.\n" +
                   "Адрес: http://127.0.0.1:порт/mcp — доступен только с этого компьютера, извне закрыт.\n" +
                   "ИИ-клиент (Claude Desktop, Cursor и другие) получает 14 инструментов: список машин и копий,\n" +
                   "копирование, удаление копии, расписание, восстановление, настройки, состояние и журнал.\n" +
                   "Кнопка «Включить сейчас» действует сразу. Чтобы сервер поднимался при запуске программы,\n" +
                   "включите его и нажмите «Сохранить»."
        });

        page.Controls.Add(table);
        return page;
    }

    /// <summary>Включение и выключение встроенного MCP-сервера прямо из окна настроек.</summary>
    private void ToggleMcp()
    {
        if (_mcp == null)
        {
            MessageBox.Show(this,
                "Сервер запускается только в работающей программе «ГиперВ Резерв».",
                "MCP-сервер", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_mcp.IsRunning)
        {
            _mcp.Stop();
            _chkMcp.Checked = false;
            AppLog.Info("MCP-сервер выключен пользователем.");
            UpdateMcpStatus();
            return;
        }

        var port = (int)_numMcpPort.Value;
        if (_mcp.Start(port, out var error))
        {
            _chkMcp.Checked = true;
            _numMcpPort.Value = port;
            AppLog.Info("MCP-сервер включён: " + _mcp.McpUrl);
        }
        else
        {
            MessageBox.Show(this, "Не удалось запустить MCP-сервер: " + error,
                "MCP-сервер", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        UpdateMcpStatus();
    }

    /// <summary>Обновляет строку состояния сервера и текст кнопки.</summary>
    private void UpdateMcpStatus()
    {
        if (_lblMcpStatus == null) return;

        var running = _mcp?.IsRunning == true;

        _lblMcpStatus.Text = _mcp == null
            ? "сервер запускается в работающей программе"
            : running ? "работает: " + _mcp.McpUrl : "выключен";
        _lblMcpStatus.ForeColor = running ? Theme.Success : Theme.TextSecondary;

        if (_btnMcpToggle != null)
        {
            _btnMcpToggle.Text = running ? "Выключить сейчас" : "Включить сейчас";
            _btnMcpToggle.Glyph = running ? "stop" : "refresh";
        }
    }

    /// <summary>Копирует в буфер обмена готовую конфигурацию MCP-клиента.</summary>
    private void CopyMcpConfig()
    {
        try
        {
            var config = _mcp?.ClientConfigJson() ?? ClientConfig((int)_numMcpPort.Value);
            Clipboard.SetText(config);
            MessageBox.Show(this,
                "Конфигурация скопирована в буфер обмена. Вставьте её в файл настроек MCP-клиента:\n\n" + config,
                "MCP-сервер", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось скопировать конфигурацию: " + ex.Message,
                "MCP-сервер", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Открывает документацию Swagger в браузере.</summary>
    private void OpenSwagger()
    {
        try
        {
            var url = _mcp?.IsRunning == true
                ? _mcp.SwaggerUrl
                : "http://127.0.0.1:" + (int)_numMcpPort.Value + "/swagger";
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось открыть браузер: " + ex.Message,
                "MCP-сервер", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Конфигурация клиента для указанного порта (используется, когда сервер не запущен).</summary>
    internal static string ClientConfig(int port)
    {
        var config = new System.Text.Json.Nodes.JsonObject
        {
            ["mcpServers"] = new System.Text.Json.Nodes.JsonObject
            {
                ["hvbackup"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "http",
                    ["url"] = "http://127.0.0.1:" + port + "/mcp"
                }
            }
        };

        return config.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    // ─────────────────────────────── Вспомогательное ───────────────────────────────
    private static TableLayoutPanel NewTable()
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoScroll = true,
            BackColor = Theme.Window
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 166));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return table;
    }

    private static void AddRow(TableLayoutPanel table, string label, Control control, int? height = null)
    {
        var r = table.RowStyles.Count;
        var rowHeight = height ?? (control is Label { AutoSize: false } l ? l.Height : 34);
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight));
        if (!string.IsNullOrEmpty(label))
            table.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, r);
        table.Controls.Add(control, 1, r);
    }

    private void BrowseNetworkPath()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Сетевая папка для проверки записи",
            SelectedPath = _txtNetworkTestPath.Text,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) _txtNetworkTestPath.Text = dlg.SelectedPath;
    }

    private async Task TestNetworkAsync()
    {
        var path = _txtNetworkTestPath.Text.Trim();
        if (NetworkShare.UncRoot(path).Length == 0)
        {
            MessageBox.Show(this, @"Укажите сетевую папку вида \\сервер\папка.", "Проверка", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        UseWaitCursor = true;
        try
        {
            var (ok, err) = NetworkShare.Connect(path, _txtNetworkUser.Text.Trim(), _txtNetworkPass.Text);
            if (!ok)
            {
                MessageBox.Show(this, "Не удалось подключиться: " + err, "Проверка сетевой папки",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var probe = Path.Combine(path, ".hvbackup-" + Path.GetRandomFileName());
            try
            {
                Directory.CreateDirectory(path);
                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                    stream.WriteByte(1);
                MessageBox.Show(this, "Подключение работает, папка доступна для записи.", "Проверка сетевой папки",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Подключиться удалось, но запись не удалась: " + ex.Message,
                    "Проверка сетевой папки", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                NetworkShare.Disconnect(path);
            }
        }
        finally
        {
            UseWaitCursor = false;
        }
        await Task.CompletedTask;
    }

    private async Task TestFtpAsync()
    {
        var host = _txtFtpHost.Text.Trim();
        if (host.Length == 0)
        {
            MessageBox.Show(this, "Укажите адрес FTP-сервера.", "Проверка", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        UseWaitCursor = true;
        try
        {
            using var ftp = new FtpClient(host, (int)_numFtpPort.Value, _txtFtpUser.Text, _txtFtpPass.Text,
                _cmbFtpTls.SelectedIndex == 1, _cmbFtpTls.SelectedIndex == 2)
            {
                Passive = _chkFtpPassive.Checked,
                SkipCertificateValidation = _chkFtpSkipCert.Checked
            };
            await ftp.ConnectAsync();
            var dir = _txtFtpTestDir.Text.Trim();
            if (dir.Length > 0) await ftp.EnsureDirectoryAsync(dir);
            MessageBox.Show(this, dir.Length > 0 ? "Подключение установлено, каталог доступен." : "Подключение к FTP-серверу установлено.",
                "Проверка FTP", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Не удалось подключиться: " + ex.Message, "Проверка FTP",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    private void LoadValues()
    {
        LoadMqtt(_settings.Mqtt);
        _numLogDays.Value = Math.Clamp(_settings.LogRetentionDays, 0, 3650);
        _notify.Checked = _settings.NotifyProblems;
        _webhook.Text = Dpapi.Unprotect(_settings.AlertUrlProtected);
        _chkTray.Checked = _settings.MinimizeToTray;
        _chkAutoStart.Checked = _settings.AutoStart;

        _txtNetworkUser.Text = _settings.NetworkUser;
        _txtNetworkPass.Text = _settings.NetworkPassword;

        _txtFtpHost.Text = _settings.FtpHost;
        _numFtpPort.Value = Math.Clamp(_settings.FtpPort, 1, 65535);
        _txtFtpUser.Text = _settings.FtpUser;
        _txtFtpPass.Text = _settings.FtpPassword;
        _cmbFtpTls.SelectedIndex = Math.Clamp(_settings.FtpTlsMode, 0, 2);
        _chkFtpPassive.Checked = _settings.FtpPassive;
        _chkFtpSkipCert.Checked = _settings.FtpSkipCertificateValidation;

        _chkMcp.Checked = _settings.McpEnabled;
        _numMcpPort.Value = Math.Clamp(_settings.McpPort, 1024, 65535);
        UpdateMcpStatus();
    }

    private void ApplyValues()
    {
        var url = _webhook.Text.Trim();
        if (url.Length != 0 && !WorkspaceAlerts.Valid(url))
        {
            MessageBox.Show(this, "Укажите адрес HTTPS без имени пользователя и пароля или очистите поле.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (ReadMqtt(false) is not { } mqtt) return;
        _settings.Mqtt = mqtt;
        _settings.NotifyProblems = _notify.Checked;
        _settings.AlertUrlProtected = Dpapi.Protect(url);
        _settings.LogRetentionDays = (int)_numLogDays.Value;
        _settings.MinimizeToTray = _chkTray.Checked;
        _settings.AutoStart = _chkAutoStart.Checked;

        _settings.NetworkUser = _txtNetworkUser.Text.Trim();
        _settings.NetworkPasswordProtected = Dpapi.Protect(_txtNetworkPass.Text);

        _settings.FtpHost = _txtFtpHost.Text.Trim();
        _settings.FtpPort = (int)_numFtpPort.Value;
        _settings.FtpUser = _txtFtpUser.Text;
        _settings.FtpPasswordProtected = Dpapi.Protect(_txtFtpPass.Text);
        _settings.FtpTlsMode = _cmbFtpTls.SelectedIndex;
        _settings.FtpPassive = _chkFtpPassive.Checked;
        _settings.FtpSkipCertificateValidation = _chkFtpSkipCert.Checked;

        _settings.McpEnabled = _chkMcp.Checked;
        _settings.McpPort = (int)_numMcpPort.Value;
        DialogResult = DialogResult.OK;
    }

    private void ResetToDefaults()
    {
        LoadMqtt(new MqttSettings());
        _notify.Checked = true;
        _webhook.Text = "";
        _numLogDays.Value = 30;
        _chkTray.Checked = true;
        _chkAutoStart.Checked = false;
        _cmbFtpTls.SelectedIndex = 0;
        _chkFtpPassive.Checked = true;
        _chkFtpSkipCert.Checked = false;
        _chkMcp.Checked = false;
        _numMcpPort.Value = 8787;
    }
}
