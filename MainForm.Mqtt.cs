namespace HvBackup;

public sealed partial class MainForm
{
    private MqttLink? _mqtt;
    private Task _closingMqtt = Task.CompletedTask;
    private long _nextMqttStatus;
    private object? _mqttProgress;
    private string? _refreshId;

    private void ApplyMqttSettings()
    {
        var config = _settings.Mqtt;
        if (_preview || IsDisposed || _mqtt?.Config == config) return;
        if (_mqtt != null)
        {
            // Команды старого брокера не переносим на другое подключение.
            foreach (var job in _queue.Items.Where(j => j.Kind == "mqtt").ToList())
            {
                _queue.Remove(job.Id);
                AppLog.Warn($"Отменён ожидающий запуск «{job.Vm}» после изменения настроек MQTT.");
            }
            _closingMqtt = _mqtt.ChangeSettingsAsync();
            _mqtt = null;
            _dirty = true;
        }
        if (!config.Enabled) return;
        if (config.Validate() is { } error)
        {
            AppLog.Warn("MQTT отключён. " + error);
            return;
        }
        _mqtt = new MqttLink(config, PostToUi, SubmitMqtt, _closingMqtt);
        PublishMqttStatus();
    }

    // Метод вызывается в UI-потоке, как и обычная кнопка создания копии.
    private MqttAck SubmitMqtt(MqttCommand request)
    {
        if (_preview || _lifetime.IsCancellationRequested || !_settings.Mqtt.CanStart ||
            _mqtt?.Config != _settings.Mqtt)
            return request.Reject("unavailable");
        if (request.Action == "refresh")
        {
            if (_loading || !_settings.Mqtt.Publish) return request.Reject("busy");
            _ = RefreshVmsAsync(request.RequestId);
            return new(request.RequestId, null, null, null, Action: "refresh");
        }
        if (_error.Length != 0 || _loading && _machines.Count == 0)
            return request.Reject("unavailable");
        if (request.Action == "rule")
        {
            if (!_settings.Mqtt.CanEditRules) return request.Reject("rules_disabled");
            if (_loading || _restoring || Application.OpenForms.OfType<VmSettingsForm>().Any(f => f.VmName == request.Vm))
                return request.Reject("settings_busy");
            if (!_machines.Any(m => m.Name == request.Vm)) return request.Reject("unknown_vm");
            var saved = request.SaveRule(_settings, SettingsStore.TrySave);
            if (!saved.Accepted) return saved;
            _scheduler.RecalculateFor(request.Vm, DateTime.Now);
            TrackSchedules();
            SyncVmSelection();
            UpdateScheduleBadges();
            UpdateStatus();
            _dirty = true;
            AppLog.Info($"MQTT. Расписание «{request.Vm}» изменено. Режим {request.Rule!.Mode}.");
            PublishMqttStatus();
            return saved;
        }
        if (request.Action != "start")
        {
            if (!_settings.Mqtt.CanControl) return request.Reject("control_disabled");
            if (request.Action == "speed")
            {
                if (!_machines.Any(m => m.Name == request.Vm)) return request.Reject("unknown_vm");
                if (Application.OpenForms.OfType<VmSettingsForm>().Any(f => f.VmName == request.Vm))
                    return request.Reject("settings_busy");
                var ack = request.SaveSpeed(_settings, SettingsStore.TrySave, _active);
                if (!ack.Accepted) return ack;
                AppLog.Info($"MQTT. Лимит копирования «{request.Vm}» — {ack.SpeedLimitMBps} МБ/с (0 — без лимита).");
                _dirty = true;
                PublishMqttStatus();
                return ack;
            }
            var target = _queue.ControlTarget(request, _active);
            if (target == null) return request.Reject("job_changed");
            if (request.Action == "stop")
            {
                if (_cts == null || _cts.IsCancellationRequested) return request.Reject("job_changed");
                _btnStop.Enabled = false;
                _btnStop.Text = "Завершение…";
                _cts.Cancel();
                _mqtt.Event("stopping", target);
                AppLog.Info($"MQTT. Запрошена остановка «{target.Vm}», задание {target.Id}.");
            }
            else
            {
                if (!_queue.Remove(target.Id)) return request.Reject("job_changed");
                _mqtt.Event("removed", target);
                AppLog.Info($"MQTT. Задание {target.Id} для «{target.Vm}» снято с очереди.");
                PostToUi(StartQueue);
            }
            _dirty = true;
            PublishMqttStatus();
            return new(request.RequestId, target.Vm, target.Id, null);
        }
        if (_mcp.Jobs.All.Any(j => j.Status == "running" &&
            j.VmName.Equals(request.Vm, StringComparison.OrdinalIgnoreCase))) return request.Reject("busy");
        var reply = _queue.StartFromMqtt(request, _machines.Select(m => m.Name), _active);
        if (reply.Accepted)
        {
            var job = _queue.Items[^1];
            AppLog.Info($"Запуск по MQTT. ВМ «{job.Vm}» в очереди, задание {job.Id}.");
            _mqtt.Event("queued", job);
            _dirty = true;
            PublishMqttStatus();
            PostToUi(StartQueue);
        }
        return reply;
    }

    private void OnMcpBackup(Mcp.Job job, BackupResult? result) => PostToUi(() =>
    {
        if (_mqtt == null) return;
        var pending = new PendingJob(job.VmName, "mcp") { Id = job.Id };
        _mqtt.Event(result == null ? "started" : MqttProtocol.Result(result), pending, result);
        PublishMqttStatus();
    });

    // Не зависит от WebView2, работает при сворачивании в трей и в классическом окне.
    private void PublishMqttStatus()
    {
        if (_mqtt?.Config.Publish != true || _lifetime.IsCancellationRequested) return;
        _nextMqttStatus = Environment.TickCount64 + 30000;
        try
        {
            var running = _mcp.Jobs.All.Where(j => j.Status == "running").ToArray();
            var busy = _active != null || running.Length > 0;
            if (busy) _nextMqttStatus = Environment.TickCount64 + 2000;
            var enabled = _settings.SelectedVms.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var last = new Dictionary<string, RunStamp>(StringComparer.OrdinalIgnoreCase);
            foreach (var run in _history.Runs) last[run.Vm] = run;
            _mqtt.Status(new
            {
                time = DateTimeOffset.UtcNow, host = Environment.MachineName, version = AppVersion.Value,
                commandsEnabled = _settings.Mqtt.CanStart, controlEnabled = _settings.Mqtt.CanControl,
                rulesEnabled = _settings.Mqtt.CanEditRules, refreshEnabled = _settings.Mqtt.CanStart,
                refreshId = _refreshId, refreshFailed = _error.Length > 0, timeZone = TimeZoneInfo.Local.Id,
                state = busy ? "running" : _restoring ? "restoring" : _error.Length > 0 ? "error" :
                    _loading ? "loading" : _queue.Items.Count > 0 ? "queued" : "idle",
                active = _active == null ? null : new
                {
                    vm = _active.Vm, jobId = _active.Id, source = _active.Kind, _active.RequestId,
                    startedUtc = _started.ToUniversalTime(), progress = _mqttProgress,
                    stopping = _cts?.IsCancellationRequested == true, speedLimitMBps = _active.LimitMBps
                },
                mcp = running.Select(j => new { vm = j.VmName, jobId = j.Id, startedUtc = j.Started.ToUniversalTime() }),
                queue = _queue.Items.Select(j => new { vm = j.Vm, jobId = j.Id, source = j.Kind, j.RequestId }),
                vms = _machines.Select(m =>
                {
                    var auto = enabled.Contains(m.Name);
                    var previous = last.GetValueOrDefault(m.Name);
                    var storage = _storage.GetValueOrDefault(m.Name);
                    return new
                    {
                        vm = m.Name, power = m.State, auto, nextUtc = auto ? _scheduler.NextRunFor(m.Name)?.ToUniversalTime() : null,
                        rule = MqttRule.From(_settings.PerVmSettings(m.Name) ?? _settings.CreateRule(m.Name)),
                        speedLimitMBps = _settings.PerVmSettings(m.Name)?.SpeedLimitMBps ?? _settings.SpeedLimitMBps,
                        lastStartUtc = previous?.Start.ToUniversalTime(), lastResult = previous?.State,
                        lowSpace = storage?.Low, freeBytes = _settings.Mqtt.HomeAssistant ? storage?.FreeBytes : null,
                        destinations = storage?.Destinations.Where(d => d.Enabled).Select(d => new
                        {
                            d.Kind, d.Count,
                            freeBytes = !_settings.Mqtt.HomeAssistant ? null : d.Kind switch
                            {
                                "disk" => storage?.FreeBytes, "nas" => storage?.NasBytes, _ => null
                            },
                            lastUtc = d.Last?.ToUniversalTime(), failed = !string.IsNullOrEmpty(d.Error)
                        })
                    };
                })
            });
        }
        catch (Exception ex) { AppLog.Warn("Не удалось сформировать статус MQTT. " + ex.GetType().Name); }
    }

    private void StopMqtt()
    {
        if (_mqtt != null) _closingMqtt = _mqtt.DisposeAsync().AsTask();
        _mqtt = null;
        // Если сеть уже недоступна, брокер сообщит о разрыве сам (Last Will).
        try { _closingMqtt.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { AppLog.Warn("Не удалось закрыть подключение MQTT."); }
    }
}
