using System.Buffers;
using System.Text;
using System.Text.Json;

namespace HvBackup;

internal static class MqttTests
{
    internal static void Run(Action<string, bool> check)
    {
        static MqttStart? Read(string json) => MqttStart.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json)));
        var defaults = SettingsStore.Normalize(JsonSerializer.Deserialize<AppSettings>("{}")!).Mqtt;
        check("MQTT выключен для прежних установок, выбран TLS", !defaults.Enabled && defaults.Tls && defaults.Port == 8883);
        var valid = defaults with { Host = "broker.example.org", Publish = true, Topic = "hvbackup/test" };
        check("MQTT не подписывается на команды без разрешения", valid.Validate() == null && !valid.AllowStart);
        check("MQTT проверяет адрес, порт и топик", (valid with { Host = "mqtt://host" }).Validate() != null &&
            (valid with { Port = 0 }).Validate() != null &&
            new[] { "+", "test/#", "a//b", "/first", "bad\0name", " " }.All(t => (valid with { Topic = t }).Validate() != null));
        var secret = Dpapi.Protect("test-mqtt-secret");
        var saved = JsonSerializer.Serialize(valid with { Username = "tester", PasswordProtected = secret });
        check("Пароль MQTT защищён в JSON", !saved.Contains("test-mqtt-secret") &&
            Dpapi.Unprotect(JsonSerializer.Deserialize<MqttSettings>(saved)!.PasswordProtected) == "test-mqtt-secret");
        check("MQTT понимает имя ВМ в UTF-8 без requestId", Read("""{"vm":"Сервер 1"}""") is { Vm: "Сервер 1", RequestId: null });
        check("MQTT отклоняет пустые, неоднозначные и посторонние команды", new[]
        {
            "", "{", "[]", "null", "{}", """{"vm":false}""", """{"vm":""}""",
            """{"vm":"A","vm":"B"}""", """{"vm":"A","requestId":1}""", """{"vm":"A","requestId":" "}""",
            """{"vm":"A","delete":true}""", """{"vm":"A","args":{}}""", """{"vm":"\u0000"}""",
            new string(' ', 1024) + """{"vm":"VM"}"""
        }.All(x => Read(x) == null));
        var queue = new BackupQueue();
        var start = new MqttStart("vm", "test");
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
