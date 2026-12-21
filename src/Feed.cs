using System.Buffers;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Formatter;
namespace BambuLabExtractor;

readonly record struct Frame(string Alias, DateTimeOffset Time, int Generation, byte[] Payload);

static class Feed
{
    private const string Broker = "us.mqtt.bambulab.com";
    private const int MaxFrame = 512 * 1024;

    public static Task Run(string username, string token, Printer[] devices, bool requestSnapshot, Func<Frame, CancellationToken, Task> receive, CancellationToken ct)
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
        return RunSession(options, devices, requestSnapshot, receive, ct);
    }

    internal static async Task RunSession(MqttClientOptions options, Printer[] devices, bool requestSnapshot, Func<Frame, CancellationToken, Task> receive, CancellationToken ct)
    {
        BoundedChannelOptions bufferOptions = new(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        };
        Channel<Frame> buffer = Channel.CreateBounded<Frame>(bufferOptions);
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task producer = Pump(options, devices, requestSnapshot, buffer.Writer, lifetime.Token);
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

    private static async Task Pump(MqttClientOptions options, Printer[] devices, bool requestSnapshot, ChannelWriter<Frame> output, CancellationToken ct)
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
            while (!ct.IsCancellationRequested)
            {
                int current = ++generation;
                DateTimeOffset start = DateTimeOffset.UtcNow;
                using IMqttClient client = factory.CreateMqttClient();
                TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
                client.DisconnectedAsync += _ =>
                {
                    lost.TrySetResult();
                    return Task.CompletedTask;
                };
                client.ApplicationMessageReceivedAsync += async args =>
                {
                    MqttApplicationMessage m = args.ApplicationMessage;
                    if (topics.TryGetValue(m.Topic, out Printer? p) && m.Payload.Length is > 0 and <= MaxFrame)
                        await output.WriteAsync(new(p.Alias, DateTimeOffset.UtcNow, current, m.Payload.ToArray()), ct);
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
                    if (requestSnapshot && DateTimeOffset.UtcNow >= nextSnapshot)
                    {
                        nextSnapshot = DateTimeOffset.UtcNow.AddMinutes(5);
                        foreach (Printer p in devices)
                        {
                            // Only an optional status query. Never send print/control commands.
                            MqttApplicationMessageBuilder queryBuilder = new();
                            MqttApplicationMessage query = queryBuilder.WithTopic($"device/{p.Serial}/request").WithPayload("""{"pushing":{"sequence_id":"0","command":"pushall","version":1,"push_target":1}}""").Build();
                            await client.PublishAsync(query, ct);
                        }
                    }
                    await lost.Task.WaitAsync(ct);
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
