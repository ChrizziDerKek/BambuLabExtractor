using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Data.Sqlite;
namespace BambuLabExtractor;

class Budget : IDisposable
{
    private readonly SqliteConnection db;
    private readonly Settings settings;

    public long Limit => settings.Limit;
    public long StandardLimit => Limit * 96 / 100;
    public string Day(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, settings.Zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static void Init(Settings s)
    {
        Secrets.EnsureFolder(s.DirectoryPath);
        // Create the file exclusively, then release it before SQLite opens it.
        Secrets.Create(s.Database).Dispose();
        using Budget ledger = new(s, true);
    }

    public Budget(Settings s)
        : this(s, false)
    { }

    private Budget(Settings s, bool init)
    {
        settings = s;
        if (!File.Exists(s.Database))
            throw new OperatorError("The budget file is missing. For a new installation, run 'init' once. Otherwise, check the storage volume.");
        SqliteConnectionStringBuilder connection = new()
        {
            DataSource = s.Database,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5
        };
        db = new(connection.ToString());
        try
        {
            db.Open();
            using SqliteCommand cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous=FULL;";
            cmd.ExecuteNonQuery();
            if (init)
            {
                cmd.CommandText = """
                    CREATE TABLE config(id INTEGER PRIMARY KEY CHECK(id=1), zone TEXT NOT NULL);
                    CREATE TABLE usage(day TEXT PRIMARY KEY, used INTEGER NOT NULL CHECK(used >= 0)) STRICT;
                    INSERT INTO config VALUES(1, $zone);
                    """;
                cmd.Parameters.AddWithValue("$zone", s.Zone.Id);
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "SELECT zone FROM config WHERE id=1";
            if (cmd.ExecuteScalar() as string != s.Zone.Id)
                throw new OperatorError("The time zone differs from the one used to initialize the budget. Sending is disabled.");
            cmd.CommandText = "PRAGMA quick_check";
            if (cmd.ExecuteScalar() as string != "ok")
                throw new OperatorError("The budget database is corrupt. Sending is disabled.");
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public long Used(DateTimeOffset t) => Read(Day(t), null);

    private long Read(string day, SqliteTransaction? tx)
    {
        using SqliteCommand cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT used FROM usage WHERE day=$day";
        cmd.Parameters.AddWithValue("$day", day);
        return (long?)cmd.ExecuteScalar() ?? 0L;
    }

    public bool Reserve(DateTimeOffset now, int bytes, bool priority)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        long ceiling = priority ? Limit : StandardLimit;
        string today = Day(now), soon = Day(now.AddSeconds(30));
        using SqliteTransaction tx = db.BeginTransaction(deferred: false);
        if (!Add(today) || (soon != today && !Add(soon)))
            return false;
        tx.Commit(); // Even if the process dies after delivery, the debit is durable.
        return true;

        bool Add(string day)
        {
            if (Read(day, tx) > ceiling - bytes)
                return false;
            using SqliteCommand cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO usage(day,used) VALUES($day,$bytes)
                ON CONFLICT(day) DO UPDATE SET used=used+$bytes
                """;
            cmd.Parameters.AddWithValue("$day", day);
            cmd.Parameters.AddWithValue("$bytes", bytes);
            cmd.ExecuteNonQuery();
            return true;
        }
    }

    public void Dispose() => db.Dispose();
}

record Report(string Kind, byte[] Payload)
{
    public bool Priority => Kind is "error" or "status" or "job" or "filament";
    public int Charge => checked(Payload.Length + 128);

    public static Report Make(string index, string host, string kind, DateTimeOffset time, object values) => new(kind, JsonSerializer.SerializeToUtf8Bytes(new
    {
        time = time.ToUnixTimeMilliseconds() / 1000m,
        host,
        index,
        source = "bambu-cloud",
        sourcetype = "bambu:" + kind,
        @event = values
    }));
}

class HecWriter(HttpClient http, Uri endpoint, string token, Budget budget, TimeProvider clock)
{
    private string? lastStandardNotice, lastPriorityNotice;

    public long Sent { get; private set; }
    public long Skipped { get; private set; }

    public async Task Send(Report report, CancellationToken ct)
    {
        int attempts = report.Kind == "test" ? 1 : 2;
        for (int attempt = 0; attempt < attempts; ++attempt)
        {
            ct.ThrowIfCancellationRequested();
            using HttpRequestMessage req = new(HttpMethod.Post, endpoint);
            req.Headers.Authorization = new("Splunk", token);
            ByteArrayContent content = new(report.Payload);
            req.Content = content;
            content.Headers.ContentType = new("application/json");
            TimeSpan delay = TimeSpan.FromSeconds(2);
            DateTimeOffset now = clock.GetUtcNow();
            if (!budget.Reserve(now, report.Charge, report.Priority))
            {
                ++Skipped;
                string day = budget.Day(now);
                if (day != (report.Priority ? lastPriorityNotice : lastStandardNotice))
                {
                    Console.Error.WriteLine($"Budget limit reached for {report.Kind}. Event dropped ({budget.Used(now)} B reserved).");
                    if (report.Priority)
                        lastPriorityNotice = day;
                    else
                        lastStandardNotice = day;
                }
                return;
            }
            // Do not start a slow, delayed send outside the accounted window.
            if (clock.GetUtcNow() - now > TimeSpan.FromSeconds(10))
                continue;
            try
            {
                using HttpResponseMessage response = await http.SendAsync(req, ct);
                if (response.IsSuccessStatusCode)
                {
                    using JsonDocument ack = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                    if (!ack.RootElement.TryGetProperty("code", out JsonElement code) || code.GetInt32() != 0)
                        throw new OperatorError("HEC did not confirm the event. Sending stopped.");
                    ++Sent;
                    return;
                }
                if (attempts == 1 || ((int)response.StatusCode < 500 && response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)))
                    throw new OperatorError($"HEC HTTP {(int)response.StatusCode}. Check the index, token and HTTPS path.");
                RetryConditionHeaderValue? retry = response.Headers.RetryAfter;
                if (retry is not null)
                {
                    TimeSpan? requested = retry.Delta ?? (retry.Date - clock.GetUtcNow());
                    if (requested is TimeSpan retryDelay && retryDelay > delay)
                        delay = retryDelay;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                // A timeout may already have reached the indexer. Keep the reservation.
                if (attempts == 1)
                    throw;
            }
            if (attempt + 1 < attempts)
                await Task.Delay(delay, clock, ct);
        }
        ++Skipped;
        if (attempts > 1)
            Console.Error.WriteLine("HEC is unreachable. Event dropped after two attempts.");
    }
}
