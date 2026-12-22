using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using BambuLabExtractor;

using CancellationTokenSource stop = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
using PosixSignalRegistration? term = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.Cancel(); });
try
{
    string command = args.FirstOrDefault() ?? "help";
    if (command is "help" or "-h" or "--help")
    {
        Help();
        return 0;
    }
    Settings settings = Settings.Load();
    switch (command)
    {
        case "demo" when args.Length == 1:
            Demo.Run(settings);
            break;

        case "replay" when args.Length == 2:
            await Explorer.Replay(args[1], settings, stop.Token);
            break;

        case "init" when args.Length == 1:
            if (File.Exists(settings.Database))
                throw new OperatorError("The budget file already exists. All counters are unchanged.");
            Budget.Init(settings);
            Console.WriteLine($"Budget initialized. {settings.Limit:N0} B per day, time zone {settings.Zone.Id}.");
            break;

        case "budget" when args.Length == 1:
            using (Budget budget = new(settings))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                Console.WriteLine($"{budget.Day(now)} ({settings.Zone.Id})  {budget.Used(now):N0} / {budget.Limit:N0} B reserved");
            }
            break;

        case "hec-test" when args.Length == 1:
            await TestHec(settings, stop.Token);
            break;

        case "login" or "collect" when args.Length == 1:
        case "explore":
            await Live(command, settings, args, stop.Token);
            break;

        default:
            Help();
            return 2;
    }
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 0;
}
catch (OperatorError ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (Exception ex)
{
    // Do not leak credentials, paths, response bodies or printer identifiers to container logs.
    string hint = ex switch
    {
        JsonException => "Invalid JSON response or replay file.",
        Microsoft.Data.Sqlite.SqliteException => "The budget database is locked or corrupt. Check the persistent volume.",
        UnauthorizedAccessException or IOException => "Check the path, file permissions and whether another process is using the file.",
        HttpRequestException or TaskCanceledException => "Check the HTTPS connection, certificates and network.",
        _ => "Execution stopped safely."
    };
    Console.Error.WriteLine($"{ex.GetType().Name} – {hint}");
    return 1;
}

static async Task Live(string command, Settings settings, string[] args, CancellationToken ct)
{
    int minutes = 5;
    bool raw = args.Contains("--raw");
    string[] positional = [.. args.Skip(1).Where(x => x != "--raw")];
    if (positional.Length > 1 || (positional.Length == 1 && (!int.TryParse(positional[0], out minutes) || minutes is < 1 or > 120)))
        throw new OperatorError("The 'explore' command accepts a duration of 1 to 120 minutes and an optional --raw flag.");
    bool interactive = command == "login" || (command == "explore" && !File.Exists(settings.SessionFile));
    if (command == "collect" && !File.Exists(settings.SessionFile))
        throw new OperatorError("No session found. Run 'login' first or set BAMBU_TOKEN_FILE.");
    CookieContainer cookies = new();
    using HttpClient http = Cloud.NewClient(cookies);
    Cloud cloud = new(http, cookies);
    string token = interactive ? await cloud.SignIn(Secrets.Prompt("Bambu account email", false), Secrets.Prompt("Password (hidden)"), label => Secrets.Prompt(label), ct) : Secrets.Check(await File.ReadAllTextAsync(settings.SessionFile, ct), "Invalid session file.");
    Printer[] devices = await cloud.Devices(token, settings.PrinterFilter, ct);
    string username = await cloud.Username(token, ct);
    Console.WriteLine("Printers  " + string.Join(", ", devices.Select(d => d.Alias)));
    if (command == "login")
    {
        Secrets.Store(settings.SessionFile, token);
        Console.WriteLine("Session saved locally. Protect this file like a password.");
        return;
    }
    if (settings.SnapshotIntervalSeconds > 0)
        Console.WriteLine($"Periodic printer status requests enabled: every {settings.SnapshotIntervalSeconds} seconds.");
    else if (settings.RequestSnapshot)
        Console.WriteLine("A one-time printer status request is enabled on connection.");
    if (command == "explore")
    {
        using Explorer sample = new(settings, raw);
        using CancellationTokenSource window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromMinutes(minutes));
        Console.WriteLine($"Explorer started for {minutes} min. Press Ctrl+C to stop.");
        try
        {
            await Feed.Run(username, token, devices, settings.RequestSnapshot, sample.Receive, window.Token, settings.SnapshotIntervalSeconds);
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested)
        {
            // The requested capture window has ended.
        }
        return;
    }
    await Collect(settings, username, token, devices, ct);
}

static HttpClient HecClient(Settings settings)
{
    HttpClientHandler handler = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false
    };
    if (settings.SkipHecTlsVerify)
    {
        Console.Error.WriteLine("Warning: TLS certificate verification for Splunk HEC is disabled.");
        handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
    }
    return new(handler)
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 64 * 1024
    };
}

static async Task TestHec(Settings settings, CancellationToken ct)
{
    using Budget ledger = new(settings);
    Uri endpoint = Settings.HecEndpoint();
    Console.WriteLine($"Testing HTTPS delivery to {endpoint.Authority} for index {settings.Index}.");
    string token = Environment.GetEnvironmentVariable("SPLUNK_HEC_TOKEN_FILE") == null && Environment.GetEnvironmentVariable("SPLUNK_HEC_TOKEN") == null
        ? Secrets.Check(Secrets.Prompt("Splunk HEC token (hidden)"), "Invalid HEC token.")
        : Settings.HecToken();
    using HttpClient client = HecClient(settings);
    HecWriter writer = new(client, endpoint, token, ledger, TimeProvider.System);
    string id = Guid.NewGuid().ToString("N");
    Report test = Report.Make(settings.Index, "bambulab-extractor", "test", DateTimeOffset.UtcNow, new { test_id = id, synthetic = true });
    Console.WriteLine("Search for this event in Splunk using the following query.");
    Console.WriteLine($"index={settings.Index} sourcetype=bambu:test earliest=-15m \"{id}\"");
    await writer.Send(test, ct);
    if (writer.Sent != 1)
        throw new OperatorError("HEC did not confirm the test. Check Splunk before trying again.");
    Console.WriteLine($"HEC accepted the test event ({test.Charge} B reserved). Verify that it appears in search.");
}

static async Task Collect(Settings settings, string username, string token, Printer[] devices, CancellationToken ct)
{
    using Budget ledger = new(settings);
    using FileStream instance = File.Open(Path.Combine(settings.DirectoryPath, "collector.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    using HttpClient client = HecClient(settings);
    HecWriter writer = new(client, Settings.HecEndpoint(), Settings.HecToken(), ledger, TimeProvider.System);
    Pipeline state = new(settings);
    DateTimeOffset nextCheck = DateTimeOffset.MinValue;
    long invalid = 0;
    Console.WriteLine($"HEC enabled. Daily budget of {ledger.Limit:N0} B with {ledger.Used(DateTimeOffset.UtcNow):N0} B reserved ({settings.Zone.Id}).");
    await Feed.Run(username, token, devices, settings.RequestSnapshot, Receive, ct, settings.SnapshotIntervalSeconds);

    async Task Receive(Frame frame, CancellationToken cancel)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frame.Payload);
        }
        catch (JsonException)
        {
            ++invalid;
            return;
        }
        using (doc)
        {
            foreach (Report report in state.Handle(frame.Alias, frame.Generation, frame.Time, doc.RootElement))
                await writer.Send(report, cancel);
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now >= nextCheck)
        {
            Console.WriteLine($"{ledger.Day(now)}  reserved {ledger.Used(now):N0} B  |  sent {writer.Sent}  |  dropped {writer.Skipped}  |  invalid {invalid}");
            nextCheck = now.AddMinutes(15);
        }
    }
}

static void Help() => Console.WriteLine("""
    BambuLabExtractor 0.3.2   ·   X2D and AMS 2 Pro
    demo                      Simulate data volume offline
    explore [minutes] [--raw] Monitor cloud reports and save locally (default 5 min)
    replay <file.ndjson>      Analyze a recording offline
    login                     Sign in interactively and save the session
    init                      Initialize the budget database once
    budget                    Show reserved bytes
    hec-test                  Send one synthetic event to Splunk HEC without contacting Bambu
    collect                   Continuously send events to Splunk HEC (explicit opt-in)
    See helm/BambuLabExtractor/README.md for Kubernetes installation instructions.
    """);
