namespace HvBackup;

public sealed partial class MainForm
{
    private MqttLink? _mqtt;
    private Task _closingMqtt = Task.CompletedTask;
    private long _nextMqttStatus;
    private object? _mqttProgress;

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
        _mqtt = new MqttLink(config, PostToUi, StartFromMqtt, _closingMqtt);
        PublishMqttStatus();
    }

    // Метод вызывается в UI-потоке, как и обычная кнопка создания копии.
    private MqttAck StartFromMqtt(MqttStart request)
    {
        if (_preview || _lifetime.IsCancellationRequested || !_settings.Mqtt.CanStart ||
            _mqtt?.Config != _settings.Mqtt || _error.Length != 0 || _loading && _machines.Count == 0)
            return request.Reject("unavailable");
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
                commandsEnabled = _settings.Mqtt.CanStart,
                state = busy ? "running" : _restoring ? "restoring" : _error.Length > 0 ? "error" :
                    _loading ? "loading" : _queue.Items.Count > 0 ? "queued" : "idle",
                active = _active == null ? null : new
                {
                    vm = _active.Vm, jobId = _active.Id, source = _active.Kind, _active.RequestId,
                    startedUtc = _started.ToUniversalTime(), progress = _mqttProgress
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
