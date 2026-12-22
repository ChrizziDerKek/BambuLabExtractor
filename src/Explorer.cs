using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace BambuLabExtractor;

internal sealed class Pipeline(Settings cfg)
{
    private readonly Dictionary<string, Projection> states = [];
    private int generation;

    public List<Report> Handle(string alias, int connection, DateTimeOffset when, JsonElement message)
    {
        List<Report> reports = [];
        if (connection != generation)
        {
            // Close each previous observation at its last report, not at reconnect time.
            foreach (Projection previous in states.Values)
                if (previous.Interrupt() is Report interruption)
                    reports.Add(interruption);
            // No stale temperatures or job runtimes across lost connections.
            states.Clear();
            generation = connection;
        }
        if (!states.TryGetValue(alias, out Projection? state))
        {
            state = new(cfg, alias);
            states.Add(alias, state);
        }
        reports.AddRange(state.Update(message, when));
        return reports;
    }
}

internal sealed class Explorer : IDisposable
{
    private readonly FileStream projected;
    private readonly FileStream? capture;
    private readonly string folder;
    private readonly Pipeline pipeline;
    private readonly SortedDictionary<string, int> fields = new(StringComparer.Ordinal);
    private int count, projectedCount, invalid, limited;
    private long received, bytes, reserved;
    private const int FileLimit = 20_000_000;
    private static readonly JsonSerializerOptions FieldOptions = new() { WriteIndented = true };

    public Explorer(Settings settings, bool raw)
    {
        pipeline = new(settings);
        folder = Path.Combine(settings.DirectoryPath, "runs", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
        Secrets.EnsureFolder(folder);
        Console.WriteLine($"Saving local results in {folder}");
        projected = Secrets.Create(Path.Combine(folder, "events.ndjson"));
        if (raw)
        {
            Console.Error.WriteLine("Raw data capture enabled. Keep the file private and do not upload it.");
            capture = Secrets.Create(Path.Combine(folder, "private.ndjson"));
        }
    }

    public Task Receive(Frame frame, CancellationToken ct)
    {
        received += frame.Payload.Length;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(frame.Payload);
            JsonElement root = doc.RootElement;
            count++;
            Scan(root, "$", 0);
            if (capture != null)
            {
                WriteLine(capture, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    host = frame.Alias,
                    at = frame.Time,
                    connection = frame.Generation,
                    message = root
                }));
            }
            foreach (Report ev in pipeline.Handle(frame.Alias, frame.Generation, frame.Time, root))
            {
                WriteLine(projected, ev.Payload);
                bytes += ev.Payload.Length;
                reserved += ev.Charge;
                ++projectedCount;
            }
            if (count == 1 || count % 100 == 0)
                Console.WriteLine($"{count} messages, {fields.Count} field/type pairs, {reserved:N0} B of estimated budget usage.");
        }
        catch (JsonException)
        {
            invalid++;
        }
        return Task.CompletedTask;
    }

    private void WriteLine(Stream s, byte[] line)
    {
        if (s.Position + line.Length + 1 > FileLimit)
        {
            ++limited;
            return;
        }
        s.Write(line);
        s.WriteByte(10);
    }

    private static readonly Regex FieldName = new("^[A-Za-z0-9_-]{1,48}$", RegexOptions.CultureInvariant);

    private void Scan(JsonElement element, string path, int depth)
    {
        if (depth > 20 || fields.Count >= 10000)
            return;
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty item in element.EnumerateObject())
            {
                string key = FieldName.IsMatch(item.Name) ? item.Name : "<key>";
                Scan(item.Value, path + "." + key, depth + 1);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            if (element.GetArrayLength() == 0)
                Register(path, "EmptyArray");
            foreach (JsonElement child in element.EnumerateArray())
                Scan(child, path + "[]", depth + 1);
        }
        else
            Register(path, element.ValueKind is JsonValueKind.True or JsonValueKind.False ? "Boolean" : element.ValueKind.ToString());

        void Register(string name, string type)
        {
            string key = name + " | " + type;
            fields[key] = fields.GetValueOrDefault(key) + 1;
        }
    }

    public void Dispose()
    {
        projected.Dispose();
        capture?.Dispose();
        Secrets.Store(Path.Combine(folder, "fields.json"), JsonSerializer.Serialize(fields, FieldOptions));
        Console.WriteLine($"MQTT   {count} JSON messages, {received:N0} B, {invalid} invalid");
        Console.WriteLine($"Local  {projectedCount} events, {bytes:N0} B of HEC JSON, {reserved:N0} B including overhead");
        Console.WriteLine($"Splunk 0 B sent. Skipped {limited} lines due to the local file size limit.");
        if (count == 0)
            Console.Error.WriteLine("No data received. Check that the printer is online, try during a print and verify that the cloud accepts status requests.");
    }

    public static async Task Replay(string path, Settings cfg, CancellationToken ct)
    {
        using Explorer output = new(cfg, false);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await foreach (string line in File.ReadLinesAsync(path, ct))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (line.Length > 2_000_000)
                throw new OperatorError("A line in the replay file is too long.");
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement obj = doc.RootElement;
            JsonElement nested = obj.Get("message");
            JsonElement payload = nested.ValueKind == JsonValueKind.Object ? nested : obj;
            string alias = obj.Text("host") ?? "replay";
            if (!Regex.IsMatch(alias, "^bbl-[a-f0-9]{12}$"))
                alias = "replay";
            DateTimeOffset time = obj.Get("at").ValueKind == JsonValueKind.String && obj.Get("at").TryGetDateTimeOffset(out DateTimeOffset stamp)
                ? stamp : now;
            await output.Receive(new(alias, time, (int)(obj.Number("connection") ?? 1),
                Encoding.UTF8.GetBytes(payload.GetRawText())), ct);
            now = now.AddSeconds(1);
        }
    }
}
