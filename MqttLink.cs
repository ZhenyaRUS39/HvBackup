using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace HvBackup;

/// <summary>Один клиент на хост. Работа с брокером не блокирует интерфейс и резервное копирование.</summary>
internal sealed class MqttLink : IAsyncDisposable
{
    private const MqttQualityOfServiceLevel Qos = MqttQualityOfServiceLevel.AtLeastOnce;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly Action<Action> _post;
    private readonly Func<MqttCommand, MqttAck> _submit;
    private readonly Dictionary<string, (MqttCommand Request, MqttAck Reply)> _requests = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly record struct Packet(string Topic, string Body, bool Retain = false);
    private readonly Channel<Packet> _outbox = Channel.CreateBounded<Packet>(new BoundedChannelOptions(256)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private volatile string? _snapshot;
    private volatile bool _connected;
    private volatile bool _withdrawDiscovery;
    private volatile string _state = "Подключение…";
    public string State => _state;
    public MqttSettings Config { get; }

    public MqttLink(MqttSettings config, Action<Action> post, Func<MqttCommand, MqttAck> submit, Task? previous = null)
    {
        if (!config.Enabled) throw new InvalidOperationException("MQTT выключен.");
        Config = config;
        _post = post;
        _submit = submit;
        _worker = Task.Run(async () =>
        {
            if (previous != null) await previous;
            await RunAsync(_stop.Token);
        });
    }

    public void Status(object state)
    {
        if (!Config.Publish) return;
        _snapshot = MqttProtocol.Json(state);
        // Во время отключения сохраняем только последний срез состояния.
        if (_connected) _outbox.Writer.TryWrite(new("status", "", true));
    }

    public void Event(string name, PendingJob job, BackupResult? result = null)
    {
        if (Config.Publish) _outbox.Writer.TryWrite(new("events", MqttProtocol.Event(name, job, result)));
    }

    private static MqttClientOptions Options(MqttSettings config, bool probe)
    {
        if (config.Validate() is { } error) throw new ArgumentException(error);
        var builder = new MqttClientOptionsBuilder()
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithClientId(probe ? "test" + Guid.NewGuid().ToString("N")[..16] : config.ClientId)
            .WithTcpServer(config.Host, config.Port).WithCleanSession()
            .WithTimeout(TimeSpan.FromSeconds(10)).WithKeepAlivePeriod(TimeSpan.FromSeconds(25));
        if (config.Tls) builder.WithTlsOptions(t => t.UseTls(true));
        if (!string.IsNullOrEmpty(config.Username))
        {
            var password = Dpapi.Unprotect(config.PasswordProtected);
            if (!string.IsNullOrEmpty(config.PasswordProtected) && password.Length == 0)
                throw new InvalidOperationException("Не удалось прочитать пароль MQTT.");
            builder.WithCredentials(config.Username, password);
        }
        if (!probe && config.Publish)
            builder.WithWillTopic(config.Topic + "/availability").WithWillPayload("offline")
                .WithWillRetain().WithWillQualityOfServiceLevel(Qos);
        return builder.Build();
    }

    private static IEnumerable<string> Commands(MqttSettings config)
    {
        yield return "start";
        if (config.Publish) yield return "refresh";
        if (config.CanEditRules) yield return "rule";
        if (!config.CanControl) yield break;
        yield return "stop";
        yield return "dequeue";
        yield return "speed";
    }

    private static async Task ConnectAsync(IMqttClient client, MqttSettings config, bool probe, CancellationToken ct)
    {
        var result = await client.ConnectAsync(Options(config, probe), ct);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new IOException("Брокер отклонил подключение.");
        if (!config.CanStart) return;
        var commands = Commands(config).ToArray();
        var subscribe = new MqttClientSubscribeOptionsBuilder();
        foreach (var action in commands)
            subscribe.WithTopicFilter(config.Topic + "/command/" + action, Qos);
        var reply = await client.SubscribeAsync(subscribe.Build(), ct);
        if (reply.Items.Count != commands.Length || reply.Items.Any(x => (int)x.ResultCode >= 128))
            throw new UnauthorizedAccessException("Брокер запретил подписку на команды.");
    }

    // Отдельный идентификатор, нет обработчика входящих команд, публикаций или Last Will.
    public static async Task ProbeAsync(MqttSettings config, CancellationToken ct)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        await ConnectAsync(client, config, true, ct);
        await client.DisconnectAsync(new MqttClientDisconnectOptions(), ct);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = 2;
        string? previousError = null;
        while (!ct.IsCancellationRequested)
        {
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = session.Token;
            using var client = new MqttClientFactory().CreateMqttClient();
            client.DisconnectedAsync += _ =>
            {
                if (!token.IsCancellationRequested) session.Cancel();
                return Task.CompletedTask;
            };
            if (Config.CanStart)
                client.ApplicationMessageReceivedAsync += e => ReceiveAsync(e.ApplicationMessage, token);
            try
            {
                _state = "Подключение…";
                await ConnectAsync(client, Config, false, ct);
                if (Config.Publish) await SendAsync(client, new("availability", "online", true), session.Token);
                if (Config.HomeAssistant)
                    await SendDiscoveryAsync(client, false, session.Token);
                _state = "Подключено";
                _connected = true;
                delay = 2;
                previousError = null;
                AppLog.Info("MQTT подключён.");
                string? sent = null;
                async Task SendStatus()
                {
                    var current = _snapshot;
                    if (current == null || current == sent) return;
                    await SendAsync(client, new("status", current, true), session.Token);
                    sent = current;
                }
                await SendStatus();
                await foreach (var item in _outbox.Reader.ReadAllAsync(session.Token))
                {
                    if (item.Topic == "status") await SendStatus();
                    else await SendAsync(client, item, session.Token);
                }
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                var message = Describe(ex);
                _state = message + $" Повтор через {delay} с.";
                if (message != previousError) AppLog.Warn("MQTT. " + _state);
                previousError = message;
            }
            finally
            {
                _connected = false;
                session.Cancel();
                if (client.IsConnected)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        if (Config.Publish) await SendAsync(client, new("availability", "offline", true), timeout.Token);
                        if (Config.HomeAssistant && _withdrawDiscovery)
                            await SendDiscoveryAsync(client, true, timeout.Token);
                        await client.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token);
                    }
                    catch { /* При разрыве соединения брокер опубликует Last Will. */ }
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); }
            catch (OperationCanceledException) { break; }
            delay = Math.Min(60, delay * 2);
        }
    }

    internal static string Describe(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Нет доступа к топику команд.",
        OperationCanceledException => "Нет связи с брокером.",
        _ when ex.GetBaseException() is System.Security.Authentication.AuthenticationException =>
            "Проверьте TLS и сертификат брокера.",
        _ => "Ошибка подключения. Проверьте адрес, порт, TLS и доступ."
    };

    private async Task SendAsync(IMqttClient client, Packet packet, CancellationToken ct)
    {
        var message = new MqttApplicationMessageBuilder().WithTopic(Config.Topic + "/" + packet.Topic)
            .WithPayload(packet.Body).WithQualityOfServiceLevel(Qos).WithRetainFlag(packet.Retain).Build();
        var reply = await client.PublishAsync(message, ct);
        if (!reply.IsSuccess) throw new IOException("Брокер не принял сообщение MQTT.");
    }

    private async Task ReceiveAsync(MqttApplicationMessage message, CancellationToken ct)
    {
        var prefix = Config.Topic + "/command/";
        if (!Config.CanStart || message.Retain || ct.IsCancellationRequested ||
            !message.Topic.StartsWith(prefix, StringComparison.Ordinal)) return;
        string action = message.Topic[prefix.Length..];
        if (!Commands(Config).Contains(action)) return;
        var command = MqttCommand.Parse(message.Payload, action);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _post(() =>
        {
            try
            {
                if (ct.IsCancellationRequested) return;
                MqttAck reply;
                try
                {
                    reply = command == null ? new(null, null, null, "invalid_payload") : Accept(command);
                }
                catch { reply = new(command?.RequestId, command?.Vm, null, "unavailable"); }
                _outbox.Writer.TryWrite(new("ack", MqttProtocol.Json(reply)));
            }
            finally { done.TrySetResult(); }
        });
        try { await done.Task.WaitAsync(ct); }
        catch (OperationCanceledException) { }
    }

    private MqttAck Accept(MqttCommand command)
    {
        var id = command.RequestId;
        if (id != null && _requests.TryGetValue(id, out var previous))
            return previous.Request == command
                ? previous.Reply with { Duplicate = true } : command.Reject("request_id_conflict");
        var reply = _submit(command);
        if (reply.Accepted && id != null)
        {
            if (_order.Count >= 512) _requests.Remove(_order.Dequeue());
            _order.Enqueue(id);
            _requests.Add(id, (command, reply));
        }
        return reply;
    }

    private async Task SendDiscoveryAsync(IMqttClient client, bool remove, CancellationToken token)
    {
        var payload = remove ? "" : MqttProtocol.Json(new
        {
            host = Environment.MachineName, topic = Config.Topic, version = AppVersion.Value
        });
        var message = new MqttApplicationMessageBuilder().WithTopic(Config.DiscoveryTopic)
            .WithPayload(payload).WithRetainFlag().WithQualityOfServiceLevel(Qos).Build();
        await client.PublishAsync(message, token);
    }

    public Task ChangeSettingsAsync()
    {
        _withdrawDiscovery = true;
        return DisposeAsync().AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _worker.ConfigureAwait(false);
        _stop.Dispose();
    }
}
