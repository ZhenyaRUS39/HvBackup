using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HvBackup;

/// <summary>Общие для хоста параметры MQTT. Правила копирования остаются у ВМ.</summary>
public sealed record MqttSettings
{
    // В 1.24.0 флага не было. Для таких настроек сохраняем прежний выбор режимов.
    private readonly bool? _enabled;
    public bool Enabled { get => _enabled ?? (Publish || AllowStart); init => _enabled = value; }
    public bool HomeAssistant { get; init; }
    internal string DiscoveryTopic => "hvbackup/discovery/" + ClientId;
    public bool Publish { get; init; }
    public bool AllowRules { get; init; }
    internal bool CanEditRules => CanStart && AllowRules && Publish;
    public bool AllowControl { get; init; }
    internal bool CanControl => CanStart && AllowControl;
    public bool AllowStart { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; } = 8883;
    public bool Tls { get; init; } = true;
    public string Username { get; init; } = "";
    public string PasswordProtected { get; init; } = "";
    public string Topic { get; init; } = "hvbackup/" + Environment.MachineName;
    internal bool CanStart => Enabled && AllowStart;
    internal string ClientId => "hvb" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Environment.MachineName + "/" + Topic)))[..20];

    internal string? Validate()
    {
        if (!Enabled) return "MQTT выключен.";
        if (HomeAssistant && !Publish) return "Для Home Assistant включите отправку статусов и событий.";
        if (!Publish && !AllowStart) return "Выберите публикацию, приём команд или выключите MQTT.";
        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host) == UriHostNameType.Unknown)
            return "Укажите имя или IP-адрес брокера без протокола и порта.";
        if (Port is < 1 or > 65535) return "Укажите порт от 1 до 65535.";
        if (TopicError(Topic) is { } topicError) return topicError;
        if (!string.IsNullOrEmpty(PasswordProtected) && string.IsNullOrWhiteSpace(Username))
            return "Укажите имя пользователя MQTT для этого пароля.";
        return null;
    }

    internal static string? TopicError(string topic) =>
        string.IsNullOrWhiteSpace(topic) || Encoding.UTF8.GetByteCount(topic) > 256 ||
        topic.Any(c => c is '#' or '+' || char.IsControl(c)) || topic.Split('/').Any(string.IsNullOrWhiteSpace)
            ? "Укажите базовый топик без +, # и пустых частей. Например, hvbackup/HV-01." : null;
}

internal sealed record MqttCommand(string Vm, string? RequestId,
    [property: JsonIgnore] string Action = "start",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? JobId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SpeedLimitMBps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MqttRule? Rule = null)
{
    internal MqttAck Reject(string reason) => new(RequestId, Vm, null, reason);

    internal MqttAck SaveRule(AppSettings settings, Func<AppSettings, bool> save)
    {
        if (Action != "rule" || Rule?.Valid() != true) return Reject("invalid_payload");
        var updated = new AppSettings();
        updated.CopyFrom(settings);
        Rule.Apply(updated, Vm);
        if (!save(updated)) return Reject("save_failed");
        Rule.Apply(settings, Vm);
        return new(RequestId, Vm, null, null, Action: "rule", Rule: Rule);
    }

    internal MqttAck SaveSpeed(AppSettings settings, Func<AppSettings, bool> save, PendingJob? active)
    {
        if (Action != "speed" || SpeedLimitMBps is not (>= 0 and <= 100000)) return Reject("invalid_payload");
        var updated = new AppSettings();
        updated.CopyFrom(settings);
        var rule = updated.PerVmSettings(Vm)?.Clone() ?? updated.CreateRule(Vm);
        rule.SpeedLimitMBps = SpeedLimitMBps;
        updated.SetPerVm(Vm, rule);
        if (!save(updated)) return Reject("save_failed");
        settings.SetPerVm(Vm, rule);
        if (active?.Vm == Vm) active.LimitMBps = SpeedLimitMBps.Value;
        return new(RequestId, Vm, null, null, SpeedLimitMBps: SpeedLimitMBps);
    }

    // Показываем кириллицу без \\uXXXX. Проверяем готовое сообщение тем же парсером, что и при получении.
    private static readonly JsonSerializerOptions CommandOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
    };

    internal static string CreatePayload(string vm)
    {
        var start = new MqttCommand(vm, Guid.NewGuid().ToString("N"));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(start, CommandOptions);
        return Parse(new ReadOnlySequence<byte>(bytes)) == start ? Encoding.UTF8.GetString(bytes) : "";
    }

    // Команда может выбрать только существующую ВМ. Строгий набор полей для каждого топика.
    internal static MqttCommand? Parse(ReadOnlySequence<byte> payload, string action = "start")
    {
        if (payload.Length is 0 or > 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? vm = null, id = null, job = null;
            int? speed = null;
            MqttRule? rule = null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (action == "rule" && p.NameEquals("rule") && rule == null)
                {
                    rule = MqttRule.Parse(p.Value);
                    if (rule == null) return null;
                    continue;
                }
                if (action == "speed" && p.NameEquals("speedLimitMBps") && speed == null &&
                    p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int n) && n is >= 0 and <= 100000)
                {
                    speed = n;
                    continue;
                }
                if (p.Value.ValueKind != JsonValueKind.String) return null;
                var value = p.Value.GetString();
                if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) return null;
                if (p.NameEquals("vm") && vm == null && value.Length <= 256) vm = value;
                else if (p.NameEquals("requestId") && id == null && value.Length <= 128) id = value;
                else if (action is ("stop" or "dequeue") && p.NameEquals("jobId") && job == null &&
                         Guid.TryParseExact(value, "N", out _)) job = value;
                else return null;
            }
            if (action == "refresh" && id != null && vm == null) return new("", id, action);
            if (vm == null) return null;
            return action switch
            {
                "start" => new(vm, id),
                "rule" when id != null && rule != null => new(vm, id, action, Rule: rule),
                "stop" or "dequeue" when id != null && job != null => new(vm, id, action, job),
                "speed" when id != null && speed != null => new(vm, id, action, SpeedLimitMBps: speed),
                _ => null
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }
}

internal sealed record MqttAck(string? RequestId, string? Vm, string? JobId, string? Reason, bool Duplicate = false, int? SpeedLimitMBps = null, string? Action = null, MqttRule? Rule = null)
{
    public bool Accepted => Reason == null && (JobId != null || SpeedLimitMBps != null || Action == "refresh" || Action == "rule" && Rule != null);
}

internal static class MqttProtocol
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static string Json(object value) => JsonSerializer.Serialize(value, Options);
    internal static string StartTopic(string topic) => topic + "/command/start";
    // В тексте этапа после двоеточия может быть имя файла виртуального диска.
    internal static object Progress(BackupProgress p) => new
    {
        phase = p.Phase.Split(':', 2)[0],
        percent = p.Indeterminate || p.Total <= 0 ? (int?)null : (int)Math.Clamp(p.Done * 100d / p.Total, 0, 100),
        doneBytes = p.Done, totalBytes = p.Total, bytesPerSecond = p.Speed
    };
    internal static string Result(BackupResult result) => result.Cancelled ? "cancelled" : result.Ok ? "succeeded" : "failed";
    internal static string Event(string name, PendingJob job, BackupResult? result) => Json(new
    {
        time = DateTimeOffset.UtcNow, host = Environment.MachineName, @event = name,
        vm = job.Vm, jobId = job.Id, source = job.Kind, job.RequestId,
        bytes = result?.Bytes, durationSeconds = result?.Duration.TotalSeconds, removedOld = result?.RemovedOld
    });
}
