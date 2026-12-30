using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HvBackup;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct = deadline.Token;
var rate = 1L;
var pace = new TransferPacer(rate, () => Interlocked.Read(ref rate));
var waiting = pace.WaitAsync(1024, ct).AsTask();
Require(!waiting.IsCompleted, "low limit throttles transfers");
Interlocked.Exchange(ref rate, 0);
await waiting.WaitAsync(TimeSpan.FromSeconds(3), ct);
Require(waiting.IsCompletedSuccessfully, "limit can be removed during a transfer");
using (var cancel = new CancellationTokenSource(50))
{
    try
    {
        await new TransferPacer(1, null).WaitAsync(1024, cancel.Token);
        throw new Exception("expected cancellation");
    }
    catch (OperationCanceledException) { Require(cancel.IsCancellationRequested, "stop interrupts throttling"); }
}
var port = FreePort();
var tlsPort = FreePort();
while (tlsPort == port) tlsPort = FreePort();
using var key = RSA.Create(2048);
var csr = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using var generated = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
// Schannel на Windows требует доступный закрытый ключ. Сертификат не добавляется в доверенные.
using var cert = new X509Certificate2(generated.Export(X509ContentType.Pfx));
var config = new MqttSettings
{
    Host = "127.0.0.1", Port = port, Tls = false, HomeAssistant = true, Publish = true, AllowStart = true, AllowControl = true, AllowRules = true,
    Username = "backup", PasswordProtected = Dpapi.Protect("test-password"), Topic = "hvbackup/test"
};
var serverOptions = new MqttServerOptionsBuilder().WithDefaultEndpoint()
    .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
    .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
    .WithDefaultEndpointPort(port)
    .WithEncryptedEndpoint().WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback)
    .WithEncryptedEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
    .WithEncryptedEndpointPort(tlsPort).WithEncryptionCertificate(cert).Build();
using var broker = new MqttServerFactory().CreateMqttServer(serverOptions);
var connectionAttempts = 0;
broker.ValidatingConnectionAsync += e =>
{
    Interlocked.Increment(ref connectionAttempts);
    if (e.UserName != "backup" || e.Password != "test-password")
        e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
    return Task.CompletedTask;
};
var received = new ConcurrentQueue<(string Topic, string Payload)>();
broker.InterceptingPublishAsync += e =>
{
    var msg = e.ApplicationMessage;
    received.Enqueue((msg.Topic, Encoding.UTF8.GetString(msg.Payload.ToArray())));
    return Task.CompletedTask;
};
await broker.StartAsync();
await MqttLink.ProbeAsync(config, ct);
var wrong = false;
try { await MqttLink.ProbeAsync(config with { Username = "invalid" }, ct); }
catch { wrong = true; }
Require(wrong, "broker rejects wrong credentials");
var invalidTls = false;
try { await MqttLink.ProbeAsync(config with { Tls = true, Port = tlsPort }, ct); }
catch (Exception e) when (e.GetBaseException() is System.Security.Authentication.AuthenticationException) { invalidTls = true; }
Require(invalidTls, "untrusted TLS certificate rejected");
using var sender = new MqttClientFactory().CreateMqttClient();
var publisher = new MqttClientOptionsBuilder().WithTcpServer(config.Host, port).WithClientId("sender")
    .WithProtocolVersion(MqttProtocolVersion.V311).WithCredentials("backup","test-password").Build();
var replies = new ConcurrentQueue<(string Topic, JsonElement Body)>();
sender.ApplicationMessageReceivedAsync += e =>
{
    var message = e.ApplicationMessage;
    replies.Enqueue((message.Topic, JsonSerializer.Deserialize<JsonElement>(message.Payload.ToArray())));
    return Task.CompletedTask;
};
await sender.ConnectAsync(publisher, ct);
await sender.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
    .WithTopicFilter(config.Topic + "/ack", MqttQualityOfServiceLevel.AtLeastOnce)
    .WithTopicFilter(config.Topic + "/events", MqttQualityOfServiceLevel.AtLeastOnce).Build(), ct);
var command = MqttCommand.CreatePayload("Файлы");
var requestId = MqttCommand.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(command)))!.RequestId;
await Send(command, true);
var queue = new BackupQueue();
var accepted = 0;
var rules = new AppSettings();
var saved = 0;
MqttAck Submit(MqttCommand request)
{
    if (request.Action == "refresh") return new(request.RequestId, null, null, null, Action: "refresh");
    if (request.Action == "rule") return request.SaveRule(rules, _ => Interlocked.Increment(ref saved) > 0);
    if (request.Action == "speed") return new(request.RequestId, request.Vm, null, null, SpeedLimitMBps: request.SpeedLimitMBps);
    if (request.Action is "stop" or "dequeue") return new(request.RequestId, request.Vm, request.JobId, null);
    var answer = queue.StartFromMqtt(request, ["Файлы"], null);
    if (answer.Accepted) Interlocked.Increment(ref accepted);
    return answer;
}
var link = new MqttLink(config, action => action(), Submit);
try
{
    link.Status(new { state = "idle", vms = new[] { "Файлы" } });
    await Until(() => Seen("availability", "online") && Seen("status", "idle"));
    Require(received.Any(x => x.Topic == config.DiscoveryTopic && x.Payload.Contains(config.Topic)),
        "Home Assistant receives the base topic without credentials");
    await Send("""{"vm":"missing","requestId":"unknown"}""");
    await Until(() => Seen("ack", "unknown_vm"));
    Require(accepted == 0, "retained and unknown commands cannot start jobs");
    await Send("""{"vm":"Файлы","path":"D:/other"}""");
    await Until(() => Seen("ack", "invalid_payload"));
    await Send(command);
    await Until(() => replies.Any(r => r.Topic == config.Topic + "/ack" && r.Body.GetProperty("accepted").GetBoolean()));
    var confirmation = replies.Single(r => r.Topic == config.Topic + "/ack" && r.Body.GetProperty("accepted").GetBoolean()).Body;
    await Send("""{"vm":"Файлы","requestId":"other-request"}""");
    await Until(() => Seen("ack", "busy"));
    await Send(MqttProtocol.Json(new MqttCommand("Other", requestId)));
    await Until(() => Seen("ack", "request_id_conflict"));
    var job = queue.Take() ?? throw new Exception("job missing");
    Require(job.Kind == "mqtt" && job.Vm == "Файлы" && job.RequestId == requestId &&
        confirmation.GetProperty("jobId").GetString() == job.Id &&
        confirmation.GetProperty("requestId").GetString() == requestId, "guide JSON goes through the queue and returns the job id");
    link.Event("started", job);
    link.Event("succeeded", job, new BackupResult { Ok = true, Bytes = 123 });
    await Until(() => replies.Any(r => r.Topic == config.Topic + "/events" &&
        r.Body.GetProperty("event").GetString() == "succeeded" &&
        r.Body.GetProperty("jobId").GetString() == confirmation.GetProperty("jobId").GetString()));
    Require(Seen("events", "started"), "subscriber matches completion to ack by jobId");
    var retained = await broker.GetRetainedMessagesAsync();
    Require(retained.Any(x => x.Topic == config.Topic + "/status") && retained.Any(x => x.Topic == config.Topic + "/availability") &&
        !retained.Any(x => x.Topic == config.Topic + "/events" || x.Topic == config.Topic + "/ack"), "retained status, transient events and replies");
    await Send(command);
    await Until(() => Seen("ack", @"""duplicate"":true"));
    Require(accepted == 1, "duplicate id cannot start a second job after completion");
    await broker.DisconnectClientAsync(config.ClientId, new MqttServerClientDisconnectOptionsBuilder().Build());
    await Until(() => received.Count(x => x.Topic == config.Topic + "/availability" && x.Payload == "online") >= 2);
    await Send(command);
    await Until(() => received.Count(x => x.Topic == config.Topic + "/ack" && x.Payload.Contains("duplicate\":true")) >= 2);
    Require(accepted == 1, "reconnect, resubscription and duplicate protection");
    await Send(MqttProtocol.Json(new MqttCommand("Файлы", "speed-id", "speed", SpeedLimitMBps: 12)), action: "speed");
    await Until(() => Seen("ack", "speed-id") && Seen("ack", "speedLimitMBps"));
    foreach (string action in new[] { "stop", "dequeue" })
    {
        var req = new MqttCommand("Файлы", action + "-id", action, job.Id);
        await Send(MqttProtocol.Json(req), action: action);
        await Until(() => Seen("ack", action + "-id"));
    }
    await Send(MqttProtocol.Json(new MqttCommand("Файлы", "speed-id", "stop", job.Id)), action: "stop");
    await Until(() => received.Any(x => x.Payload.Contains("speed-id") && x.Payload.Contains("request_id_conflict")));
    await Send("""{"requestId":"refresh-id"}""", action: "refresh");
    await Until(() => Seen("ack", "refresh-id"));
    var weekly = new MqttCommand("Файлы", "week-id", "rule", Rule: new("weekly", "02:45", "21:15", "1,5"));
    await Send(MqttProtocol.Json(weekly), action: "rule");
    await Send(MqttProtocol.Json(weekly), action: "rule");
    await Until(() => received.Any(x => x.Topic.EndsWith("/ack") && x.Payload.Contains("week-id") && x.Payload.Contains("duplicate\":true")));
    Require(saved == 1 && MqttRule.From(rules.PerVmSettings("Файлы")!) == weekly.Rule, "refresh and idempotent per-VM schedule");
    await Send("", true);
}
finally { await link.ChangeSettingsAsync(); }
Require(await broker.GetRetainedMessageAsync(config.DiscoveryTopic) == null, "discovery removed on settings change");
var offline = await broker.GetRetainedMessageAsync(config.Topic + "/availability");
Require(offline != null && Encoding.UTF8.GetString(offline.Payload.ToArray()) == "offline", "offline after shutdown");
var disabled = config with { Enabled = false };
var before = Volatile.Read(ref connectionAttempts);
var blocked = false;
try { await MqttLink.ProbeAsync(disabled, ct); }
catch (ArgumentException) { blocked = true; }
Require(blocked && !disabled.CanStart, "master switch blocks probes and remote starts with both modes selected");
var prevented = false;
try { await using var unexpected = new MqttLink(disabled, action => action(), Submit); }
catch (InvalidOperationException) { prevented = true; }
await Send("""{"vm":"Файлы","requestId":"disabled-request"}""");
await Task.Delay(250, ct);
Require(prevented && Volatile.Read(ref connectionAttempts) == before && accepted == 1 &&
    !Seen("ack", "disabled-request"), "disabled MQTT makes no broker connections and accepts no commands");
var readOnly = new MqttLink(config with { AllowStart = false }, a => a(), Submit);
try
{
    readOnly.Status(new { state = "read_only" });
    await Until(() => Seen("status", "read_only"));
    await Send("""{"vm":"Файлы","requestId":"ignored"}""");
    await Task.Delay(300, ct);
    Require(accepted == 1 && !Seen("ack", "ignored"), "read-only connection");
    Require(received.All(x => !x.Payload.Contains("test-password")), "no password in messages");
}
finally { await readOnly.DisposeAsync(); }
var commandOnly = new MqttLink(config with { Publish = false, HomeAssistant = false }, a => a(), Submit);
try
{
    await Until(() => commandOnly.State == "Подключено");
    commandOnly.Status(new { state = "silent" });
    commandOnly.Event("started", new PendingJob("silent", "manual"));
    await Send("""{"vm":"Файлы","requestId":"silent-mode"}""");
    await Until(() => Seen("ack", "silent-mode"));
    Require(accepted == 2 && !Seen("status", "silent") && !Seen("events", "silent"), "commands without telemetry");
}
finally { await commandOnly.DisposeAsync(); }
await broker.StopAsync(new MqttServerStopOptionsBuilder().Build());
Console.WriteLine("PASS MQTT integration");

async Task Send(string json, bool retain = false, string action = "start") =>
    await sender.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(config.Topic + "/command/" + action)
        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainFlag(retain).WithPayload(json).Build(), ct);

bool Seen(string topic, string value) => received.Any(x => x.Topic == config.Topic + "/" + topic && x.Payload.Contains(value));
async Task Until(Func<bool> predicate)
{
    while (!predicate()) await Task.Delay(40, ct);
}

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

static void Require(bool ok, string description)
{
    if (!ok) throw new Exception(description);
    Console.WriteLine("PASS " + description);
}
