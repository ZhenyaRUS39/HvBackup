using HvBackup.Ui;

namespace HvBackup;

public sealed partial class SettingsForm
{
    private readonly Func<string>? _mqttState;
    private readonly CheckBox _mqttPublish = new() { Text = "Отправлять статусы и события", AutoSize = true };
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
    private readonly RoundedButton _probe = new() { Text = "Проверить связь", Width = 164, Height = 32 };
    private CancellationTokenSource? _testing;

    private Panel BuildMqttTab()
    {
        var page = new Panel { Padding = new Padding(12, 4, 12, 8), BackColor = Theme.Window };
        var table = NewTable();
        AddRow(table, "Публикация", _mqttPublish, 29);
        AddRow(table, "Команды", _mqttCommands, 29);
        AddRow(table, "Адрес брокера", _mqttHost, 36);
        var endpoint = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        endpoint.Controls.AddRange([_mqttPort, _mqttTls]);
        _mqttTls.CheckedChanged += (_, _) =>
        {
            if (_mqttPort.Value == (_mqttTls.Checked ? 1883 : 8883))
                _mqttPort.Value = _mqttTls.Checked ? 8883 : 1883;
        };
        AddRow(table, "Порт", endpoint);
        AddRow(table, "Пользователь", _mqttUser, 36);
        AddRow(table, "Пароль", _mqttPass, 36);
        AddRow(table, "Базовый топик", _mqttTopic, 36);
        AddRow(table, "Подключение", _mqttStatus, 32);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        var copy = new RoundedButton { Text = "Скопировать топик запуска", Width = 224, Height = 32 };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(_mqttTopic.Text.Trim().TrimEnd('/') + "/command/start"); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Буфер обмена"); }
        };
        _probe.Click += async (_, _) => await ProbeMqttAsync();
        actions.Controls.AddRange([_probe, copy]);
        AddRow(table, "", actions, 40);
        AddRow(table, "Пример запуска", new Label
        {
            Dock = DockStyle.Fill, Font = Theme.Small, ForeColor = Theme.TextSecondary,
            Text = "Отправьте в <базовый топик>/command/start без Retain\n" +
                "{\"vm\":\"SQL-01\",\"requestId\":\"run-001\"}\n" +
                "Для нового запуска используйте новый requestId."
        }, 60);
        var timer = new System.Windows.Forms.Timer { Interval = 700 };
        void UpdateStatus() => _mqttStatus.Text = _mqttState?.Invoke() ?? "Настройки применяются после сохранения.";
        timer.Tick += (_, _) => UpdateStatus();
        page.VisibleChanged += (_, _) => { timer.Enabled = page.Visible; if (page.Visible) UpdateStatus(); };
        Disposed += (_, _) => { timer.Dispose(); _testing?.Cancel(); };
        page.Controls.Add(table);
        return page;
    }

    private void LoadMqtt(MqttSettings m)
    {
        _mqttPublish.Checked = m.Publish;
        _mqttCommands.Checked = m.AllowStart;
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
            Host = _mqttHost.Text.Trim(), Port = (int)_mqttPort.Value, Tls = _mqttTls.Checked,
            Publish = _mqttPublish.Checked, AllowStart = _mqttCommands.Checked,
            Username = _mqttUser.Text.Trim(), PasswordProtected = secret,
            Topic = _mqttTopic.Text.Trim().TrimEnd('/')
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
        if (_testing != null || ReadMqtt(true) is not { } config) return;
        using var timeout = _testing = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _probe.Enabled = false;
        _probe.Text = "Подключение…";
        try
        {
            await MqttLink.ProbeAsync(config, timeout.Token);
            if (!IsDisposed)
                MessageBox.Show(this, config.AllowStart ? "Брокер доступен. Подписка на команды разрешена." :
                    "Подключение к брокеру установлено.", "MQTT", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            if (!IsDisposed) MessageBox.Show(this, MqttLink.Describe(ex), "MQTT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _testing = null;
            if (!IsDisposed) { _probe.Text = "Проверить связь"; _probe.Enabled = true; }
        }
    }
}
