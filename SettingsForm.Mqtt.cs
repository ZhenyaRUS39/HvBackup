using HvBackup.Ui;

namespace HvBackup;

public sealed partial class SettingsForm
{
    private readonly Func<string>? _mqttState;
    private readonly Func<IReadOnlyList<string>>? _vmNames;
    private readonly string? _selectedVm;
    private string MqttTopic => _mqttTopic.Text.Trim().TrimEnd('/');
    private readonly CheckBox _mqttEnabled = new() { Text = "Включить MQTT", AutoSize = true, Font = Theme.BodyBold };
    private readonly CheckBox _haDiscovery = new() { Text = "Интеграция с Home Assistant · автообнаружение", AutoSize = true };
    private readonly CheckBox _mqttPublish = new() { Text = "Отправлять статусы и события", AutoSize = true };
    private readonly CheckBox _mqttControl = new() { Text = "Остановка, очередь и скорость", AutoSize = true };
    private readonly CheckBox _mqttRules = new() { Text = "Разрешить менять расписания ВМ по MQTT", AutoSize = true };
    private readonly CheckBox _mqttCommands = new() { Text = "Разрешить запуск бэкапов по MQTT", AutoSize = true };
    private readonly CheckBox _mqttTls = new() { Text = "TLS с проверкой сертификата", AutoSize = true };
    private readonly ModernTextBox _mqttHost = new() { Dock = DockStyle.Fill, Placeholder = "broker.example.org" };
    private readonly ModernTextBox _mqttTopic = new() { Dock = DockStyle.Fill };
    private readonly ModernTextBox _mqttUser = new() { Dock = DockStyle.Fill };
    private readonly ModernTextBox _mqttPass = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly NumericUpDown _mqttPort = new()
    {
        Minimum = 1, Maximum = 65535, Width = 90, BackColor = Theme.Card, ForeColor = Theme.Text
    };
    private readonly Label _mqttStatus = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly RoundedButton _probe = new() { Text = "Проверить связь", Width = 136, Height = 32 };
    private CancellationTokenSource? _testing;

    private Panel BuildMqttTab()
    {
        var page = new Panel { Padding = new Padding(12, 4, 12, 8), BackColor = Theme.Window };
        var table = NewTable();
        AddRow(table, "Интеграция", _mqttEnabled, 28);
        AddRow(table, "Публикация", _mqttPublish, 27);
        var permissions = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        permissions.Controls.AddRange([_mqttCommands, _mqttControl]);
        AddRow(table, "Команды", permissions, 27);
        AddRow(table, "Расписание", _mqttRules, 27);
        AddRow(table, "Home Assistant", _haDiscovery, 27);
        _haDiscovery.CheckedChanged += (_, _) => { if (_haDiscovery.Checked) _mqttPublish.Checked = true; };
        AddRow(table, "Адрес брокера", _mqttHost, 33);
        var endpoint = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        endpoint.Controls.AddRange([_mqttPort, _mqttTls]);
        _mqttTls.CheckedChanged += (_, _) =>
        {
            if (_mqttPort.Value == (_mqttTls.Checked ? 1883 : 8883))
                _mqttPort.Value = _mqttTls.Checked ? 8883 : 1883;
        };
        AddRow(table, "Порт", endpoint);
        AddRow(table, "Пользователь", _mqttUser, 33);
        AddRow(table, "Пароль", _mqttPass, 33);
        AddRow(table, "Базовый топик", _mqttTopic, 33);
        AddRow(table, "Подключение", _mqttStatus, 28);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        var guide = new RoundedButton { Text = "Команды и легенда", Width = 174,
            Appearance = RoundedButton.ButtonKind.Accent, Bold = true };
        guide.Click += (_, _) =>
        {
            using var dialog = new MqttGuideForm(MqttTopic, _mqttCommands.Checked, _mqttPublish.Checked,
                _vmNames?.Invoke() ?? [], _selectedVm);
            dialog.ShowDialog(this);
        };
        var copy = new RoundedButton { Text = "Копировать топик запуска", Width = 186, Height = 32 };
        copy.Click += (_, _) =>
        {
            if (MqttSettings.TopicError(MqttTopic) is { } error)
            {
                MessageBox.Show(this, error, "MQTT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try { Clipboard.SetText(MqttProtocol.StartTopic(MqttTopic)); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Буфер обмена"); }
        };
        _probe.Click += async (_, _) => await ProbeMqttAsync();
        actions.Controls.AddRange([guide, copy, _probe]);
        AddRow(table, "", actions, 38);
        AddRow(table, "Как запустить", new Label
        {
            Dock = DockStyle.Fill, Font = Theme.Small, ForeColor = Theme.TextSecondary, TextAlign = ContentAlignment.MiddleLeft,
            Text = "Выберите ВМ в окне «Команды и легенда». Скопируйте топик и JSON.\n" +
                "Сохраните настройки и отправьте JSON из MQTT-клиента на тот же брокер.\n" +
                "Для каждой новой копии нажимайте «Новый запрос»."
        }, 45);
        var timer = new System.Windows.Forms.Timer { Interval = 700 };
        void UpdateStatus() => _mqttStatus.Text = !_mqttEnabled.Checked
            ? _settings.Mqtt.Enabled ? "MQTT отключится после сохранения." : "MQTT выключен."
            : !_settings.Mqtt.Enabled ? "MQTT включится после сохранения."
            : _mqttState?.Invoke() ?? "Настройки применяются после сохранения.";
        void UpdateControls()
        {
            bool enabled = _mqttEnabled.Checked;
            if (!enabled) _testing?.Cancel();
            _mqttRules.Enabled = enabled && _mqttCommands.Checked && _mqttPublish.Checked;
            _mqttControl.Enabled = _mqttCommands.Checked;
            _haDiscovery.Enabled = _mqttPublish.Enabled = permissions.Enabled = _mqttHost.Enabled = endpoint.Enabled =
                _mqttUser.Enabled = _mqttPass.Enabled = _mqttTopic.Enabled = actions.Enabled = enabled;
            UpdateStatus();
        }
        _mqttCommands.CheckedChanged += (_, _) => UpdateControls();
        _mqttPublish.CheckedChanged += (_, _) => UpdateControls();
        _mqttEnabled.CheckedChanged += (_, _) => UpdateControls();
        UpdateControls();
        timer.Tick += (_, _) => UpdateStatus();
        page.VisibleChanged += (_, _) => { timer.Enabled = page.Visible; if (page.Visible) UpdateStatus(); };
        Disposed += (_, _) => { timer.Dispose(); _testing?.Cancel(); };
        page.Controls.Add(table);
        return page;
    }

    private void LoadMqtt(MqttSettings m)
    {
        _mqttEnabled.Checked = m.Enabled;
        _haDiscovery.Checked = m.HomeAssistant;
        _mqttPublish.Checked = m.Publish;
        _mqttCommands.Checked = m.AllowStart;
        _mqttControl.Enabled = m.AllowStart;
        _mqttControl.Checked = m.AllowControl;
        _mqttRules.Checked = m.AllowRules;
        _mqttHost.Text = m.Host;
        _mqttTls.Checked = m.Tls;
        _mqttPort.Value = Math.Clamp(m.Port, 1, 65535);
        _mqttUser.Text = m.Username;
        _mqttPass.Text = Dpapi.Unprotect(m.PasswordProtected);
        _mqttTopic.Text = m.Topic;
    }

    private MqttSettings? ReadMqtt(bool probe)
    {
        var previous = _settings.Mqtt.PasswordProtected;
        var password = _mqttPass.Text;
        var secret = password == Dpapi.Unprotect(previous) ? previous : Dpapi.Protect(password);
        var settings = new MqttSettings
        {
            Enabled = _mqttEnabled.Checked,
            Host = _mqttHost.Text.Trim(), Port = (int)_mqttPort.Value, Tls = _mqttTls.Checked,
            HomeAssistant = _haDiscovery.Checked, Publish = _mqttPublish.Checked, AllowStart = _mqttCommands.Checked,
            AllowControl = _mqttControl.Checked, AllowRules = _mqttRules.Checked,
            Username = _mqttUser.Text.Trim(), PasswordProtected = secret,
            Topic = MqttTopic
        };
        var error = password.Length != 0 && string.IsNullOrEmpty(secret) ? "Не удалось защитить пароль MQTT." :
            probe || settings.Enabled ? settings.Validate() : null;
        if (error == null) return settings;
        SelectTab(4);
        MessageBox.Show(this, error, "MQTT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return null;
    }

    private async Task ProbeMqttAsync()
    {
        if (!_mqttEnabled.Checked || _testing != null || ReadMqtt(true) is not { } config) return;
        using var timeout = _testing = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _probe.Enabled = false;
        _probe.Text = "Подключение…";
        try
        {
            await MqttLink.ProbeAsync(config, timeout.Token);
            if (!IsDisposed && !timeout.IsCancellationRequested)
                MessageBox.Show(this, config.AllowStart ? "Брокер доступен. Подписка на команды разрешена." :
                    "Подключение к брокеру установлено.", "MQTT", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            if (!IsDisposed && _mqttEnabled.Checked)
                MessageBox.Show(this, MqttLink.Describe(ex), "MQTT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _testing = null;
            if (!IsDisposed) { _probe.Text = "Проверить связь"; _probe.Enabled = true; }
        }
    }
}
