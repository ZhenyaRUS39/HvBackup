using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HvBackup;

/// <summary>Общие для хоста параметры MQTT. Правила копирования остаются у ВМ.</summary>
public sealed record MqttSettings
{
    public bool Publish { get; init; }
    public bool AllowStart { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; } = 8883;
    public bool Tls { get; init; } = true;
    public string Username { get; init; } = "";
    public string PasswordProtected { get; init; } = "";
    public string Topic { get; init; } = "hvbackup/" + Environment.MachineName;
    internal bool Enabled => Publish || AllowStart;
    internal string ClientId => "hvb" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Environment.MachineName + "/" + Topic)))[..20];

    internal string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host) == UriHostNameType.Unknown)
            return "Укажите имя или IP-адрес брокера без протокола и порта.";
        if (Port is < 1 or > 65535) return "Укажите порт от 1 до 65535.";
        if (string.IsNullOrWhiteSpace(Topic) || Encoding.UTF8.GetByteCount(Topic) > 256 ||
            Topic.Any(c => c is '#' or '+' || char.IsControl(c)) || Topic.Split('/').Any(string.IsNullOrWhiteSpace))
            return "Укажите базовый топик без +, # и пустых частей. Например, hvbackup/HV-01.";
        if (!string.IsNullOrEmpty(PasswordProtected) && string.IsNullOrWhiteSpace(Username))
            return "Укажите имя пользователя MQTT для этого пароля.";
        return null;
    }
}

internal sealed record MqttStart(string Vm, string? RequestId)
{
    internal MqttAck Reject(string reason) => new(RequestId, Vm, null, reason);

    // Команда может выбрать только существующую ВМ. Путь, сценарий и параметры правила не принимаются.
    internal static MqttStart? Parse(ReadOnlySequence<byte> payload)
    {
        if (payload.Length is 0 or > 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? vm = null, id = null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) return null;
                var value = p.Value.GetString();
                if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) return null;
                if (p.NameEquals("vm") && vm == null && value.Length <= 256) vm = value;
                else if (p.NameEquals("requestId") && id == null && value.Length <= 128) id = value;
                else return null;
            }
            return vm == null ? null : new(vm, id);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }
}

internal sealed record MqttAck(string? RequestId, string? Vm, string? JobId, string? Reason, bool Duplicate = false)
{
    public bool Accepted => JobId != null;
}

internal static class MqttProtocol
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    internal static string Json(object value) => JsonSerializer.Serialize(value, Options);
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
