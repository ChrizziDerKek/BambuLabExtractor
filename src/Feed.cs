using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Formatter;
namespace BambuLabExtractor;

readonly record struct Frame(string Alias, DateTimeOffset Time, int Generation, byte[] Payload);

static class Feed
{
    private const string Broker = "us.mqtt.bambulab.com";
    private const int MaxFrame = 512 * 1024;

    public static Task Run(string username, string token, Printer[] devices, bool requestSnapshot, Func<Frame, CancellationToken, Task> receive, CancellationToken ct, int snapshotIntervalSeconds = 0)
    {
        string clientId = "ble-" + Guid.NewGuid().ToString("N")[..18];
        MqttClientOptionsBuilder optionsBuilder = new();
        MqttClientOptions options = optionsBuilder
            .WithTcpServer(Broker, 8883)
            .WithTlsOptions(t => t.UseTls())
            .WithClientId(clientId)
            .WithCredentials(username, token)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(20))
            .Build();
        return RunSession(options, devices, requestSnapshot, receive, ct, snapshotIntervalSeconds);
    }

    internal static async Task RunSession(MqttClientOptions options, Printer[] devices, bool requestSnapshot, Func<Frame, CancellationToken, Task> receive, CancellationToken ct, int snapshotIntervalSeconds = 0)
    {
        BoundedChannelOptions bufferOptions = new(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        };
        Channel<Frame> buffer = Channel.CreateBounded<Frame>(bufferOptions);
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task producer = Pump(options, devices, requestSnapshot, buffer.Writer, lifetime.Token, snapshotIntervalSeconds);
        try
        {
            await foreach (Frame frame in buffer.Reader.ReadAllAsync(ct))
                await receive(frame, ct);
        }
        finally
        {
            lifetime.Cancel();
            try
            {
                await producer;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The consumer has stopped.
            }
        }
    }

    private static bool IsStatusReport(byte[] payload)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("print", out JsonElement print)
                && print.ValueKind == JsonValueKind.Object
                && (!print.TryGetProperty("command", out JsonElement command)
                    || command.ValueKind == JsonValueKind.Null
                    || (command.ValueKind == JsonValueKind.String && command.GetString() == "push_status"))
                && print.EnumerateObject().Any(field => field.Name is not ("command" or "sequence_id" or "result" or "reason"));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task RequestSnapshots(IMqttClient client, Printer[] devices, CancellationToken ct)
    {
        foreach (Printer printer in devices)
        {
            // Read-only status query. Never send print/control commands.
            MqttApplicationMessageBuilder queryBuilder = new();
            MqttApplicationMessage query = queryBuilder.WithTopic($"device/{printer.Serial}/request")
                .WithPayload("""{"pushing":{"sequence_id":"0","command":"pushall","version":1,"push_target":1}}""")
                .Build();
            await client.PublishAsync(query, ct);
        }
        Console.WriteLine($"MQTT status requested for {devices.Length} printer(s).");
    }

    private static async Task Pump(MqttClientOptions options, Printer[] devices, bool requestSnapshot, ChannelWriter<Frame> output, CancellationToken ct, int snapshotIntervalSeconds)
    {
        try
        {
            Dictionary<string, Printer> topics = devices.ToDictionary(p => p.Topic);
            MqttClientFactory factory = new();
            MqttClientSubscribeOptionsBuilder subscriptions = factory.CreateSubscribeOptionsBuilder();
            foreach (string topic in topics.Keys)
                subscriptions.WithTopicFilter(t => t.WithTopic(topic));
            MqttClientSubscribeOptions subscription = subscriptions.Build();
            int failures = 0, generation = 0;
            DateTimeOffset nextSnapshot = DateTimeOffset.MinValue;
            DateTimeOffset nextWatchdogReconnect = DateTimeOffset.MinValue;
            TimeSpan interval = TimeSpan.FromSeconds(snapshotIntervalSeconds > 0 ? snapshotIntervalSeconds : 300);
            while (!ct.IsCancellationRequested)
            {
                int current = ++generation;
                DateTimeOffset start = DateTimeOffset.UtcNow;
                using IMqttClient client = factory.CreateMqttClient();
                TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ConcurrentDictionary<string, long> statusCounts = new();
                Dictionary<string, long>? lastRequestCounts = null;
                int silentIntervals = 0;
                client.DisconnectedAsync += _ =>
                {
                    lost.TrySetResult();
                    return Task.CompletedTask;
                };
                client.ApplicationMessageReceivedAsync += async args =>
                {
                    MqttApplicationMessage m = args.ApplicationMessage;
                    if (topics.TryGetValue(m.Topic, out Printer? p) && m.Payload.Length is > 0 and <= MaxFrame)
                    {
                        byte[] payload = m.Payload.ToArray();
                        if (snapshotIntervalSeconds > 0 && IsStatusReport(payload))
                            statusCounts.AddOrUpdate(p.Alias, 1, (_, count) => count + 1);
                        await output.WriteAsync(new(p.Alias, DateTimeOffset.UtcNow, current, payload), ct);
                    }
                };
                try
                {
                    MqttClientConnectResult result = await client.ConnectAsync(options, ct);
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                        throw new OperatorError($"MQTT connection refused ({result.ResultCode}). Check your session.");
                    MqttClientSubscribeResult sub = await client.SubscribeAsync(subscription, ct);
                    if (sub.Items.Count != topics.Count || sub.Items.Any(i => (int)i.ResultCode >= 128))
                        throw new OperatorError("At least one status subscription was rejected.");
                    Console.WriteLine($"MQTT connected. Active status subscriptions: {devices.Length}.");
                    // Keep the connection alive even if the printer is idle or offline.
                    // MQTT PING only proves broker connectivity, not printer status delivery.
                    if (snapshotIntervalSeconds > 0)
                    {
                        while (!lost.Task.IsCompleted && !ct.IsCancellationRequested)
                        {
                            TimeSpan delay = nextSnapshot - DateTimeOffset.UtcNow;
                            if (delay > TimeSpan.Zero)
                            {
                                using CancellationTokenSource timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                Task waitForSnapshot = Task.Delay(delay, timer.Token);
                                Task completed = await Task.WhenAny(waitForSnapshot, lost.Task);
                                timer.Cancel();
                                if (completed == lost.Task || lost.Task.IsCompleted)
                                    break;
                                ct.ThrowIfCancellationRequested();
                            }
                            DateTimeOffset now = DateTimeOffset.UtcNow;
                            Dictionary<string, long> counts = devices.ToDictionary(p => p.Alias,
                                p => statusCounts.GetValueOrDefault(p.Alias));
                            if (lastRequestCounts != null)
                            {
                                int silent = counts.Count(entry => entry.Value == lastRequestCounts[entry.Key]);
                                silentIntervals = silent == devices.Length ? silentIntervals + 1 : 0;
                                if (silent > 0)
                                    Console.Error.WriteLine($"No printer status reports received for {silent}/{devices.Length} printer(s) since the previous request. A printer may be offline.");
                                else
                                    Console.WriteLine($"Status reports received for all {devices.Length} printer(s) since the previous request.");

                                // Do not disrupt a healthy printer because another printer is offline.
                                // Limit session refreshes even during prolonged printer downtime.
                                if (silentIntervals >= 2 && now >= nextWatchdogReconnect)
                                {
                                    nextWatchdogReconnect = now.AddMinutes(30);
                                    Console.Error.WriteLine("No printer status reports after two request intervals. Refreshing the MQTT subscription.");
                                    break;
                                }
                            }
                            lastRequestCounts = counts;
                            nextSnapshot = now + interval;
                            await RequestSnapshots(client, devices, ct);
                        }
                    }
                    else
                    {
                        // Preserve the legacy opt-in request on connection in passive mode.
                        if (requestSnapshot && DateTimeOffset.UtcNow >= nextSnapshot)
                        {
                            nextSnapshot = DateTimeOffset.UtcNow.AddMinutes(5);
                            await RequestSnapshots(client, devices, ct);
                        }
                        await lost.Task.WaitAsync(ct);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperatorError)
                {
                    if (ex is MQTTnet.Adapter.MqttConnectingFailedException)
                        throw new OperatorError("MQTT connection refused. Check your session and network connectivity.");
                    Console.Error.WriteLine($"MQTT connection lost ({ex.GetType().Name}).");
                }
                finally
                {
                    if (client.IsConnected)
                    {
                        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
                        try
                        {
                            await client.DisconnectAsync(new(), timeout.Token);
                        }
                        catch (Exception)
                        {
                            // Disposing the client closes the connection.
                        }
                    }
                }
                if (DateTimeOffset.UtcNow - start > TimeSpan.FromMinutes(2))
                    failures = 0;
                int wait = Math.Min(300, 5 << Math.Min(failures++, 6)) + Random.Shared.Next(5);
                Console.Error.WriteLine($"Reconnecting in {wait} s.");
                await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            }
        }
        finally
        {
            output.TryComplete();
        }
    }
}
