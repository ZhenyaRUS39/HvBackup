using System.Globalization;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace HvBackup;

public sealed partial class MainForm
{
    private readonly JobHistory _history;
    private readonly BackupQueue _queue = new();
    private readonly WorkspaceAlerts _alerts = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 350 };
    private readonly List<LogLine> _journal = [];
    private readonly Dictionary<string, StorageRow> _storage = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<VmInfo> _machines = [];
    private PendingJob? _active;
    private DateTime _started;
    private WebView2? _web;
    private bool _ready, _loading, _restoring, _dirty, _progressDirty;
    private int _version, _view;
    private DateTime _day = DateTime.Today, _sent, _refreshed = DateTime.Today;
    private string _error = "", _selected = "";
    private object? _progress;
    private readonly HashSet<string> _probing = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static string Profile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HvBackup");
    private static string ViewFile => Path.Combine(Profile, "view.txt");

    private sealed record LogLine(string Time, string Level, string Vm, string Storage, string Message, string Run);
    private sealed record StorageRow(IReadOnlyList<DestinationInfo> Destinations, bool Low, string Capacity, long? FreeBytes = null, long? NasBytes = null);
    private static string Stamp(DateTime? d) => d?.ToString("dd.MM.yyyy HH:mm") ?? "";

    private async Task OpenWorkspaceAsync()
    {
        if (!_preview && int.TryParse(ReadView(), out int view) && view is >= 0 and <= 2) _view = view;
        _clock.Tick += (_, _) => RefreshClock();
        _clock.Start();
        try
        {
            using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("HvBackup.Workspace.html")
                ?? throw new InvalidOperationException("Встроенное окно не найдено.");
            using var reader = new StreamReader(stream);
            var html = await reader.ReadToEndAsync();
            if (IsDisposed) return;
            var web = new WebView2
            {
                Dock = DockStyle.Fill, AllowExternalDrop = false,
                CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = Path.Combine(Profile, "WebView2") }
            };
            _web = web;
            Controls.Add(web);
            web.BringToFront();
            await web.EnsureCoreWebView2Async().WaitAsync(TimeSpan.FromSeconds(15));
            if (IsDisposed || web.IsDisposed) return;
            var core = web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            bool first = true;
            core.NavigationStarting += (_, e) =>
            {
                // NavigateToString передаёт сам документ как data: URI, origin документа — about:blank.
                e.Cancel = !first || (e.Uri != "about:blank" &&
                    e.Uri != "data:text/html;charset=utf-8;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(html)));
                first = false;
            };
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    PostToUi(() => FallBack("WebView2 завершил работу."));
            };
            core.WebMessageReceived += (_, e) =>
            {
                if (e.Source != "about:blank") return;
                var json = e.WebMessageAsJson;
                if (json.Length <= 65536) PostToUi(() => OnWorkspaceCommand(json));
            };
            web.NavigateToString(html);
            await Task.Delay(12000, _lifetime.Token);
            if (!_ready && !IsDisposed) FallBack("Интерфейс не ответил.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (!IsDisposed) FallBack(ex.Message); }
    }

    private static string ReadView()
    {
        try { return File.Exists(ViewFile) ? File.ReadAllText(ViewFile) : ""; }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private void PostToUi(Action action)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        try { BeginInvoke((Action)(() => { if (!IsDisposed && !Disposing) action(); })); }
        catch (InvalidOperationException) { }
    }

    private void FallBack(string reason)
    {
        _ready = false;
        var web = _web;
        _web = null;
        web?.Dispose();
        _classic.Visible = true;
        AppLog.Warn("Классическое окно. Не удалось открыть WebView2: " + reason);
        if (_preview) { _error = reason; return; }
        if (_machines.Count > 0) PopulateClassic(_machines);
        SetStatus("Классический вид. Для трёх представлений нужен Microsoft Edge WebView2 Runtime.");
    }

    private void OnWorkspaceCommand(string json)
    {
        if (_web == null) return;
        try
        {
            using var message = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 5 });
            var obj = message.RootElement;
            string Field(string key) => obj.TryGetProperty(key, out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? "" : "";
            var action = Field("action");
            var vm = _machines.FirstOrDefault(m => m.Name.Equals(Field("vm"), StringComparison.OrdinalIgnoreCase))?.Name;
            if (!_ready && action != "ready" || _preview && action != "ready") return;
            switch (action)
            {
                case "ready":
                    _classic.Visible = false;
                    _ready = true;
                    SendState();
                    break;
                case "view" when obj.TryGetProperty("value", out var val) && val.TryGetInt32(out var view) && view is >= 0 and <= 2:
                    _view = view;
                    Directory.CreateDirectory(Profile);
                    File.WriteAllText(ViewFile, view.ToString(CultureInfo.InvariantCulture));
                    break;
                case "day" when DateTime.TryParseExact(Field("value"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    && day.Year is >= 2000 and <= 2100:
                    _day = day;
                    break;
                case "select" when vm != null: _selected = vm; return;
                case "refresh": _ = RefreshVmsAsync(); break;
                case "checkStores" when vm != null: _ = CheckStoresAsync(vm); break;
                case "settings": ShowSettings(); break;
                case "rule" when vm != null: OpenVmSettings(vm); break;
                case "restore" or "manage" or "verify" when vm != null || Field("vm") == "":
                    ShowRestore(vm == null ? null : [vm], action == "verify" ? RecoveryMode.Verify :
                        action == "manage" ? RecoveryMode.Manage : RecoveryMode.Restore);
                    break;
                case "folder" when vm != null: OpenBackupFolder(vm); break;
                case "logfile": OpenLog(); break;
                case "backup":
                    var names = obj.TryGetProperty("names", out var list) && list.ValueKind == JsonValueKind.Array
                        ? list.EnumerateArray().Where(j => j.ValueKind == JsonValueKind.String)
                            .Select(j => j.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>([vm ?? ""], StringComparer.OrdinalIgnoreCase);
                    Enqueue(_machines.Where(m => names.Contains(m.Name)).Select(m => m.Name), "manual");
                    break;
                case "catchup" when vm != null: Enqueue([vm], "catchup"); break;
                case "retry" when vm != null && Field("kind") is "nas" or "ftp":
                    var kind = Field("kind");
                    if (_storage.TryGetValue(vm, out var row) && row.Destinations.Any(d => d.Kind == kind && d.CanRetry))
                        Enqueue([vm], kind);
                    break;
                case "stop" when _busy:
                    if (MessageBox.Show(this, "Прервать текущее задание? Остальные останутся в очереди.", "Остановить копирование",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                        _cts?.Cancel();
                    break;
                case "dequeue":
                    var waiting = _queue.Items.FirstOrDefault(item => item.Id == Field("id"));
                    if (waiting != null && _queue.Remove(waiting.Id))
                    {
                        _mqtt?.Event("removed", waiting);
                        PublishMqttStatus();
                        SetStatus("Задание удалено из очереди.");
                    }
                    break;
            }
            _dirty = true;
        }
        catch (Exception ex) { AppLog.Warn("Ошибка команды окна: " + ex.Message); }
    }

    private void RefreshClock()
    {
        if (_mqtt?.Config.Publish == true && Environment.TickCount64 >= _nextMqttStatus) PublishMqttStatus();
        if (!_preview && !_loading && _machines.Count > 0 && _settings.Mqtt.HomeAssistant &&
            _mqtt?.Config.Publish == true && Environment.TickCount64 >= _nextCapacityCheck)
            _ = ReadStorageAsync();
        var now = DateTime.Now;
        if (!_preview && _refreshed.Date != now.Date)
        {
            if (_day == _refreshed.Date) _day = now.Date;
            _refreshed = now;
            _dirty = true;
        }
        if (!_ready) return;
        if ((now - _sent).TotalSeconds >= (_dirty ? 1 : 25)) SendState();
        else if (_progressDirty) Post(new { type = "progress", active = _active?.Vm ?? "", progress = _progress });
        _progressDirty = false;
    }

    private void Post(object message)
    {
        if (!_ready || _web == null || IsDisposed) return;
        try { _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, WebJson)); }
        catch (InvalidOperationException ex) { FallBack(ex.Message); }
    }

    private void TrackSchedules()
    {
        if (!_preview && _history.Track(_settings, DateTime.Now)) _history.Save();
    }

    private void SendState()
    {
        if (!_ready) return;
        var now = _preview ? _day.AddHours(12).AddMinutes(24) : DateTime.Now;
        var slots = new Dictionary<string, List<DaySlot>>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<object>();
        var eta = _active == null ? now : _started.AddMinutes(_history.Estimate(_active.Vm));
        if (eta < now) eta = now;
        var queued = _queue.Items.Select(j =>
        {
            var expected = eta;
            eta = eta.AddMinutes(_history.Estimate(j.Vm));
            return new { j.Id, j.Vm, j.Label, eta = expected.ToString("HH:mm") };
        }).ToList();
        foreach (var vm in _machines)
        {
            var name = vm.Name;
            var enabled = _settings.SelectedVms.Contains(name, StringComparer.OrdinalIgnoreCase);
            var rule = _settings.PerVmSettings(name);
            var running = _active?.Vm == name;
            var next = enabled ? _scheduler.NextRunFor(name) : null;
            var storage = _storage.GetValueOrDefault(name);
            var destinations = storage?.Destinations ?? [];
            var last = destinations.Where(d => d.Enabled).Select(d => d.Last).DefaultIfEmpty().Max();
            var history = _history.For(name).LastOrDefault();
            var error = destinations.FirstOrDefault(d => d.Enabled && d.Error.Length > 0)?.Error ??
                (history?.State == "fail" ? history.Error : "");
            var late = enabled && rule != null && _history.IsLate(name, rule, now) && !_queue.Items.Any(j => j.Vm == name);
            var status = running ? "busy" : error != "" ? "fail" : !enabled ? "off" : late ? "late"
                : last == null || destinations.Any(d => d.Enabled && d.Count == null) ? "unknown" : "ok";
            if (!_preview && !_loading) _alerts.Update(_settings, _tray, name, status);
            var daySlots = _history.Day(name, enabled ? rule : null, _day, now, next, running && _active?.Retry == false ? _started : null);
            slots[name] = daySlots;
            var times = rule?.Schedule is ScheduleKind.Daily or ScheduleKind.Weekly
                ? rule.RunTimes().Select(m => $"{m / 60:00}:{m % 60:00}").ToArray() : [];
            rows.Add(new
            {
                name, role = $"{vm.State} · {vm.ProcessorCount} ЦП · {vm.MemoryText}", size = vm.DiskSizeText,
                enabled, rule = !enabled || rule == null ? "Автобэкап выключен" : ScheduleText.Describe(rule),
                next = next?.ToString(next?.Date == now.Date ? "'Сегодня' HH:mm" : "dd.MM HH:mm") ?? "—",
                nextDate = next?.ToString("s"), status, error, last = Stamp(last), keep = rule?.KeepCopies ?? _settings.KeepCopies,
                days = rule?.Schedule == ScheduleKind.Weekly ? rule.WeeklyDays : Enumerable.Range(0,7).ToArray(),
                times, duration = _history.Estimate(name), capacity = storage?.Capacity ?? "Оценка места…",
                forecast = destinations.FirstOrDefault(d => d.Kind == "disk")?.AfterRotation,
                slots = daySlots, destinations = destinations.Select(d => new
                {
                    d.Kind, d.Enabled, d.Count, last = Stamp(d.Last), @checked = Stamp(d.Checked),
                    d.Error, d.CanRetry, d.Path, label = d.Kind == "disk" ? "Диск" : d.Kind == "nas" ? "NAS" : _settings.FtpTlsMode == 0 ? "FTP" : "FTPS"
                })
            });
        }
        WorkspacePlan.MarkConflicts(slots);
        Post(new
        {
            type = "state", view = _view, host = _preview ? "HV-01" : Environment.MachineName, now = now.ToString("s"),
            day = _day.ToString("yyyy-MM-dd"), loading = _loading, error = _error, status = _lblStatus.Text,
            busy = _busy, active = _active?.Vm ?? "", progress = _progress, queue = queued, logs = _journal, vms = rows
        });
        _dirty = false;
        _sent = now;
    }

    private async Task RefreshVmsAsync(string? refreshId = null)
    {
        if (_loading || IsDisposed) return;
        _loading = true;
        _dirty = true;
        _btnRefresh.Enabled = false;
        try
        {
            var (ok, machines, error) = await Task.Run(HyperV.ListVms);
            if (IsDisposed) return;
            if (!ok)
            {
                _error = "Нет доступа к Hyper-V: " + error;
                SetStatus(_error);
                AppLog.Warn(_error);
                return;
            }
            _error = "";
            _machines = machines.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (!_machines.Any(m => m.Name == _selected)) _selected = _machines.FirstOrDefault()?.Name ?? "";
            if (_web == null) PopulateClassic(_machines);
            TrackSchedules();
            await ReadStorageAsync();
            if (IsDisposed) return;
            SetStatus($"Найдено виртуальных машин: {_machines.Count}");
            UpdateStatus();
        }
        catch (Exception ex) { _error = ex.Message; AppLog.Warn("Обновление списка ВМ: " + ex.Message); }
        finally
        {
            _loading = false;
            _refreshId = refreshId;
            if (!IsDisposed) { _btnRefresh.Enabled = !_busy; _dirty = true; }
            if (!IsDisposed) PublishMqttStatus();
        }
    }

    private AppSettings FrozenSettings()
    {
        var copy = new AppSettings();
        copy.CopyFrom(_settings);
        return copy;
    }

    private long _nextCapacityCheck;

    private async Task ReadStorageAsync()
    {
        _nextCapacityCheck = Environment.TickCount64 + 300_000;
        var version = ++_version;
        var settings = FrozenSettings();
        var vms = _machines.Select(m => (m.Name, Bytes: _history.For(m.Name)
            .LastOrDefault(r => r.Bytes > 0 && r.State == "ok" && r.Kind is not ("nas" or "ftp"))?.Bytes ?? m.DiskSizeBytes)).ToArray();
        // Share a single bounded wait across all SMB targets, including disconnected servers.
        var rules = vms.ToDictionary(vm => vm.Name, vm => settings.ForVm(vm.Name));
        static (string, string, string) Target(AppSettings s) =>
            (s.NetworkPath, s.NetworkUser, s.NetworkPasswordProtected);
        var probes = rules.Values.Where(r => r.NetworkEnabled).DistinctBy(Target)
            .ToDictionary(Target, r => Task.Run<long?>(() =>
            {
                try { return WorkspacePlan.NetworkAvailable(r); }
                catch { return null; }
            }));
        if (probes.Count > 0)
            await Task.WhenAny(Task.WhenAll(probes.Values), Task.Delay(2500));
        if (IsDisposed || version != _version) return;
        var data = await Task.Run(() =>
        {
            var result = new Dictionary<string, StorageRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var vm in vms)
            {
                try
                {
                    var storage = DestinationStore.Snapshot(settings, vm.Name);
                    var rule = rules[vm.Name];
                    var space = WorkspacePlan.Space(rule, vm.Bytes, nasProbe: () =>
                        probes.TryGetValue(Target(rule), out var p) && p.IsCompletedSuccessfully ? p.Result : null);
                    var note = rule.DeleteBeforeBackup && space.Low
                        ? " Оценка до удаления старых копий по лимиту." : "";
                    result[vm.Name] = new(storage, space.Low, space.Text + note, space.FreeBytes, space.NasBytes);
                }
                catch (Exception ex) { AppLog.Warn($"Не удалось прочитать состояние «{vm.Name}»: {ex.Message}"); }
            }
            return result;
        });
        if (IsDisposed || version != _version) return;
        _storage.Clear();
        foreach (var row in data) _storage.Add(row.Key, row.Value);
        _dirty = true;
    }

    private async Task CheckStoresAsync(string vm)
    {
        if (_busy || _restoring || !_probing.Add(vm))
        {
            SetStatus("Дождитесь завершения текущей операции.");
            return;
        }
        try
        {
            SetStatus($"Проверка хранилищ «{vm}»…");
            var rows = await DestinationStore.RefreshAsync(FrozenSettings(), vm, _lifetime.Token);
            if (IsDisposed) return;
            await ReadStorageAsync();
            if (IsDisposed) return;
            var message = rows.FirstOrDefault(d => d.Enabled && !string.IsNullOrEmpty(d.Error))?.Error;
            SetStatus(message == null ? $"Хранилища «{vm}» проверены." : $"«{vm}»: {message}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!IsDisposed) SetStatus("Проверка хранилища: " + ex.Message); }
        finally { _probing.Remove(vm); StartQueue(); }
    }

    private void Enqueue(IEnumerable<string> machines, string kind)
    {
        foreach (var vm in machines)
        {
            var pending = new PendingJob(vm, kind);
            if (_active?.Vm == vm && _active.Kind == kind && kind != "schedule" || !_queue.Add(pending))
            {
                SetStatus($"«{vm}» уже выполняется или ожидает запуска.");
                continue;
            }
            AppLog.Info($"«{vm}» добавлена в очередь.");
            _mqtt?.Event("queued", pending);
        }
        _dirty = true;
        PublishMqttStatus();
        StartQueue();
    }

    private void StartQueue()
    {
        if (!_busy && !_restoring && !IsDisposed && !_lifetime.IsCancellationRequested &&
            _queue.Items.Count != 0 && !_probing.Contains(_queue.Items[0].Vm))
            _ = RunQueueAsync();
    }

    private async Task RunQueueAsync()
    {
        _busy = true;
        _btnBackup.Enabled = _btnRefresh.Enabled = _btnRestore.Enabled = false;
        _btnStop.Visible = true;
        int ok = 0, failed = 0;
        try
        {
            while (!IsDisposed && _queue.Items.Count > 0 && !_probing.Contains(_queue.Items[0].Vm) && _queue.Take() is { } job)
            {
                if (job.Kind == "schedule" && !_settings.SelectedVms.Contains(job.Vm, StringComparer.OrdinalIgnoreCase) ||
                    job.Kind == "mqtt" && !_settings.Mqtt.CanStart)
                {
                    _mqtt?.Event("skipped", job);
                    continue;
                }
                _active = job;
                _started = DateTime.Now;
                _progress = null;
                _mqttProgress = null;
                _btnStop.Enabled = true;
                _btnStop.Text = "Остановить";
                _cts?.Dispose();
                _cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                var token = _cts.Token;
                var id = _progressGate.Begin();
                var settings = FrozenSettings();
                job.LimitMBps = settings.PerVmSettings(job.Vm)?.SpeedLimitMBps ?? settings.SpeedLimitMBps;
                SetStatus($"{job.Label} · {job.Vm}");
                var result = new BackupResult();
                try
                {
                    if (!job.Retry && _storage.TryGetValue(job.Vm, out var info) && info.Low)
                    {
                        AppLog.Warn($"{job.Vm}. {info.Capacity}");
                        if (job.Kind == "manual" && MessageBox.Show(this, info.Capacity + "\nПродолжить копирование?",
                            job.Vm, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                        {
                            result.Cancelled = true;
                            continue;
                        }
                    }
                    AppLog.Info($"{job.Label}: {job.Vm}.");
                    _mqtt?.Event("started", job);
                    PublishMqttStatus();
                    result = await Task.Run(() => job.Retry
                        ? DestinationStore.RetryAsync(settings, job.Vm, job.Kind, AppLog.Info, p => PostProgress(p, id), token, job.LimitBytes)
                        : new BackupEngine(settings, AppLog.Info, p => PostProgress(p, id), job.LimitBytes).RunAsync(job.Vm, token), token);
                }
                catch (OperationCanceledException) { result.Cancelled = true; }
                catch (Exception ex) { result.Error = ex.Message; }
                finally
                {
                    _progressGate.End();
                    _progress = null;
                    if (!IsDisposed)
                    {
                        if (result.Ok) ok++;
                        else if (!result.Cancelled)
                        {
                            failed++;
                            if (result.Error.Length == 0) result.Error = "Задание завершилось с ошибкой.";
                            AppLog.Error($"{job.Vm}: {result.Error}");
                        }
                        else AppLog.Warn($"Задание «{job.Vm}» отменено.");
                        var spent = Math.Max(1, (int)Math.Ceiling((DateTime.Now - _started).TotalMinutes));
                        _history.Runs.Add(new(job.Vm, _started, spent, job.Kind, result.Ok ? "ok" : "fail",
                            result.Bytes, result.Cancelled ? "Задание отменено." : result.Error));
                        _history.Save();
                        _mqtt?.Event(MqttProtocol.Result(result), job, result);
                        _active = null;
                        await ReadStorageAsync();
                        if (!IsDisposed) PublishMqttStatus();
                    }
                }
            }
        }
        finally
        {
            _busy = false;
            _active = null;
            _cts?.Dispose();
            _cts = null;
            if (!IsDisposed)
            {
                _btnBackup.Enabled = _btnRefresh.Enabled = _btnRestore.Enabled = true;
                _btnStop.Visible = false;
                _pb.Reset();
                _lblPhase.Text = "Готов к работе";
                _lblSpeed.Text = _lblEta.Text = _lblVolume.Text = "—";
                SetStatus($"Успешно: {ok}, с ошибкой: {failed}.");
                PublishMqttStatus();
                if (_web == null) _ = RefreshVmsAsync();
                else SendState();
            }
        }
    }

    private void RememberLog(AppLog.Entry entry, PendingJob? job)
    {
        var msg = entry.Message;
        var storage = msg.Contains("FTP", StringComparison.OrdinalIgnoreCase) ? "ftp" :
            msg.Contains("сетев", StringComparison.OrdinalIgnoreCase) || msg.Contains("NAS", StringComparison.OrdinalIgnoreCase) ? "nas" :
            job == null ? "" : "disk";
        _journal.Add(new(entry.Time.ToString("dd.MM.yyyy HH:mm:ss"), entry.Level.Trim(), job?.Vm ?? "",
            storage, msg, job?.Id[..8] ?? ""));
        if (_journal.Count > 500) _journal.RemoveRange(0, _journal.Count - 500);
        _dirty = true;
    }
}
