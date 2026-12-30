using System.Buffers;
using System.Text;
using System.Text.Json;

namespace HvBackup;

internal static class MqttTests
{
    internal static void Run(Action<string, bool> check)
    {
        static MqttCommand? Read(string json) => MqttCommand.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));
        var defaults = SettingsStore.Normalize(JsonSerializer.Deserialize<AppSettings>("{}")!).Mqtt;
        check("MQTT выключен для прежних установок, выбран TLS", !defaults.Enabled && defaults.Tls && defaults.Port == 8883);
        var legacy = JsonSerializer.Deserialize<MqttSettings>(
            """{"Host":"broker.test","Publish":true,"AllowStart":true}""")!;
        check("Прежние активные подключения MQTT остаются включёнными", legacy.Enabled);
        var disabled = JsonSerializer.Deserialize<MqttSettings>(
            """{"Enabled":false,"Host":"broker.test","Publish":true,"AllowStart":true}""")!;
        check("Общий выключатель MQTT имеет приоритет над обеими функциями", !disabled.Enabled);
        check("После перезапуска MQTT остаётся выключенным с сохранёнными параметрами",
            JsonSerializer.Deserialize<MqttSettings>(JsonSerializer.Serialize(disabled)) is
                { Enabled: false, Host: "broker.test", Publish: true, AllowStart: true });
        check("Миграция флага MQTT сохраняет равенство конфигурации при повторном сохранении",
            SettingsStore.Normalize(new AppSettings { Mqtt = legacy }).Mqtt == legacy with { Enabled = true });
        var valid = defaults with { Enabled = true, Host = "broker.example.org", Publish = true, Topic = "hvbackup/test" };
        check("MQTT не подписывается на команды без разрешения", valid.Validate() == null && !valid.AllowStart);
        check("MQTT проверяет адрес, порт и топик", (valid with { Host = "mqtt://host" }).Validate() != null &&
            (valid with { Port = 0 }).Validate() != null &&
            new[] { "+", "test/#", "a//b", "/first", "bad\0name", " " }.All(t => (valid with { Topic = t }).Validate() != null));
        var secret = Dpapi.Protect("test-mqtt-secret");
        var saved = JsonSerializer.Serialize(valid with { Username = "tester", PasswordProtected = secret });
        check("Пароль MQTT защищён в JSON", !saved.Contains("test-mqtt-secret") &&
            Dpapi.Unprotect(JsonSerializer.Deserialize<MqttSettings>(saved)!.PasswordProtected) == "test-mqtt-secret");
        check("MQTT понимает имя ВМ в UTF-8 без requestId", Read("""{"vm":"Сервер 1"}""") is { Vm: "Сервер 1", RequestId: null });
        var vm = "Сервер \"База\" \\ 1";
        var payload = MqttCommand.CreatePayload(vm);
        var parsed = Read(payload);
        check("Команда из справки MQTT читается приёмником с точным именем ВМ", parsed?.Vm == vm &&
            parsed.RequestId is { Length: > 0 } && payload.Contains("Сервер"));
        check("Новый запуск из справки получает свой requestId",
            Read(MqttCommand.CreatePayload(vm))?.RequestId != parsed?.RequestId);
        check("Справка MQTT не выдаёт команду с недопустимым именем",
            MqttCommand.CreatePayload("") == "" && MqttCommand.CreatePayload(new string('x', 257)) == "");
        check("Топик в справке совпадает с подпиской при пользовательском префиксе",
            MqttProtocol.StartTopic("дом/сервер") == "дом/сервер/command/start");
        check("MQTT отклоняет пустые, неоднозначные и посторонние команды", new[]
        {
            "", "{", "[]", "null", "{}", """{"vm":false}""", """{"vm":""}""",
            """{"vm":"A","vm":"B"}""", """{"vm":"A","requestId":1}""", """{"vm":"A","requestId":" "}""",
            """{"vm":"A","delete":true}""", """{"vm":"A","args":{}}""", """{"vm":"\u0000"}""",
            new string(' ', 1024) + """{"vm":"VM"}"""
        }.All(x => Read(x) == null));
        static MqttCommand? Parse(string action, string json) =>
            MqttCommand.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)), action);
        var queue = new BackupQueue();
        var running = new PendingJob("VM", "schedule");
        var waiting = new PendingJob("VM", "mqtt");
        queue.Add(waiting);
        var stop = new MqttCommand("VM", "s", "stop", running.Id);
        var remove = stop with { Action = "dequeue", JobId = waiting.Id };
        check("Остановка и очередь привязаны к заданию и ВМ",
            Parse("stop", MqttProtocol.Json(stop)) == stop &&
            queue.ControlTarget(stop, running) == running && queue.ControlTarget(remove, running) == waiting &&
            queue.ControlTarget(stop with { Vm = "other" }, running) == null &&
            queue.ControlTarget(stop with { JobId = waiting.Id }, running) == null &&
            queue.ControlTarget(remove with { JobId = running.Id }, running) == null &&
            queue.Remove(waiting.Id) && queue.ControlTarget(remove, waiting) == null);
        check("Управление требует отдельного разрешения", !legacy.CanControl &&
            (legacy with { AllowControl = true }).CanControl && !(disabled with { AllowControl = true }).CanControl);
        var speed = new MqttCommand("VM", "l", "speed", SpeedLimitMBps: 20);
        var body = MqttProtocol.Json(speed);
        check("Числовой лимит только в команде скорости", Parse("speed", body) == speed &&
            Parse("start", body) == null && Parse("stop", body) == null &&
            new[] { "-1", "1.5", "100001", "null", "true", "\"1\"", "0,\"speedLimitMBps\":12" }
                .All(x => Parse("speed", body.Replace(":20", ":" + x)) == null));
        var config = new AppSettings();
        config.SetPerVm("VM", new VmSettings { SpeedLimitMBps = 3, KeepCopies = 7 });
        config.SetPerVm("B", new VmSettings { SpeedLimitMBps = 9 });
        running.LimitMBps = 3;
        check("При сбое записи лимит не изменяется", !speed.SaveSpeed(config, _ => false, running).Accepted &&
            config.ForVm("VM").SpeedLimitMBps == 3 && running.LimitMBps == 3);
        check("Индивидуальный лимит действует сразу и не меняет расписание",
            speed.SaveSpeed(config, _ => true, running).Accepted && running.LimitBytes() == 20L * 1024 * 1024 &&
            config.ForVm("VM").SpeedLimitMBps == 20 && config.ForVm("VM").KeepCopies == 7 &&
            config.ForVm("B").SpeedLimitMBps == 9 && config.SelectedVms.Count == 0);
        check("Ноль убирает ограничение", (speed with { SpeedLimitMBps = 0 }).SaveSpeed(config, _ => true, running).Accepted &&
            running.LimitBytes() == 0 && config.ForVm("VM").SpeedLimitMBps == 0);
        check("Редактирование расписаний требует явного разрешения", !legacy.CanEditRules &&
            (legacy with { AllowRules = true }).CanEditRules && !(disabled with { AllowRules = true }).CanEditRules);
        check("Обновление без ВМ только с requestId", Parse("refresh", """{"requestId":"r"}""")?.Action == "refresh" &&
            Parse("refresh", """{"vm":"VM","requestId":"r"}""") == null && Parse("refresh", "{}") == null);
        var weekly = new MqttCommand("VM", "r", "rule", Rule: new("weekly", "03:07", "20:01", "1,3,0"));
        check("Сбой записи сохраняет прежний график", !weekly.SaveRule(config, _ => false).Accepted &&
            config.SelectedVms.Count == 0 && config.ForVm("VM").Schedule != ScheduleKind.Weekly);
        check("Сохраняем дни и два времени только у выбранной ВМ",
            Parse("rule", MqttProtocol.Json(weekly)) == weekly && weekly.SaveRule(config, _ => true).Accepted &&
            config.SelectedVms.SequenceEqual(["VM"]) && MqttRule.From(config.PerVmSettings("VM")!) == weekly.Rule &&
            config.ForVm("VM").KeepCopies == 7 && config.ForVm("B").SpeedLimitMBps == 9);
        check("Неверные правила и лишние поля отклоняются", new[]
        {
            """{"mode":"interval","minutes":0}""", """{"mode":"interval","minutes":43201}""",
            """{"mode":"weekly","days":"1,1","time":"01:00"}""", """{"mode":"weekly","days":"7","time":"01:00"}""",
            """{"mode":"daily","time":"24:00"}""", """{"mode":"daily","time":"05:60"}""",
            """{"mode":"daily","time":"01:00","second":"01:00"}""", """{"mode":"off","path":"x"}""",
            """{"mode":"off","mode":"off"}""", """{"mode":"weekly","time":"03:00"}"""
        }.All(x => Parse("rule", "{\"requestId\":\"r\",\"vm\":\"VM\",\"rule\":" + x + "}") == null));
        using var scheduler = new BackupScheduler(config);
        var monday = new DateTime(2026, 12, 28, 4, 0, 0);
        scheduler.Recalculate(monday);
        check("Следующий бэкап сегодня вечером", scheduler.NextRunFor("VM") == monday.Date.AddHours(20).AddMinutes(1));
        var interval = weekly with { Vm = "B", Rule = new("interval", Minutes: 75) };
        interval.SaveRule(config, _ => true);
        scheduler.RecalculateFor("B", monday);
        var off = weekly with { Rule = new("off") };
        off.SaveRule(config, _ => true);
        scheduler.RecalculateFor("VM", monday.AddMinutes(10));
        check("Пауза сохраняет часы и не отодвигает соседнюю ВМ", scheduler.NextRunFor("VM") == null &&
            scheduler.NextRunFor("B") == monday.AddMinutes(75) && MqttRule.From(config.PerVmSettings("VM")!) == weekly.Rule);
        var daily = weekly with { Rule = new("daily", "00:00") };
        daily.SaveRule(config, _ => true);
        scheduler.RecalculateFor("VM", monday);
        check("Ежедневно в полночь без второго запуска", scheduler.NextRunFor("VM") == monday.Date.AddDays(1) &&
            MqttRule.From(config.PerVmSettings("VM")!) == daily.Rule);
        var start = new MqttCommand("vm", "test");
        check("MQTT исключает активную ВМ", queue.StartFromMqtt(start, ["VM"], new("VM", "manual")).Reason == "busy");
        check("MQTT отклоняет неизвестную ВМ", queue.StartFromMqtt(start, ["VM1"], null).Reason == "unknown_vm" && queue.Items.Count == 0);
        queue.Add("OTHER", "manual");
        var ack = queue.StartFromMqtt(start, ["VM"], null);
        check("MQTT добавляет задание в общую очередь без дубликатов", ack.Accepted && ack.Vm == "VM" &&
            queue.StartFromMqtt(start, ["VM"], null).Reason == "busy" && queue.Items.Count == 2 &&
            queue.Take()?.Vm == "OTHER" && queue.Take()?.Id == ack.JobId);
        var result = new BackupResult { Error = "private test", Folder = @"C:\private", Bytes = 100 };
        var evt = MqttProtocol.Event(MqttProtocol.Result(result), new PendingJob("VM","schedule"), result);
        check("В MQTT нет путей и текста ошибок", !evt.Contains("private") && evt.Contains("\"event\":\"failed\"") &&
            evt.Contains("\"source\":\"schedule\""));
        check("MQTT различает отмену и сбой", MqttProtocol.Result(new() { Cancelled = true }) == "cancelled");
        var progress = MqttProtocol.Json(MqttProtocol.Progress(new()
            { Phase = "Копирование: private.vhdx", Done = 27, Total = 100 }));
        check("В MQTT передаётся процент без имени файла", progress.Contains("\"percent\":27") && !progress.Contains("private"));
    }
}
