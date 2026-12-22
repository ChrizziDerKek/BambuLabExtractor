using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
namespace BambuLabExtractor;

class OperatorError(string message) : Exception(message);

record Settings(string DirectoryPath, string SessionFile, string Index, TimeZoneInfo Zone, long Limit, string? PrinterFilter, bool IncludeNames, bool RequestSnapshot, bool SkipHecTlsVerify, int SnapshotIntervalSeconds = 300)
{
    public string Database => Path.Combine(DirectoryPath, "budget.sqlite3");

    public static Settings Load()
    {
        static string? Env(string name) => Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } s ? s : null;
        static bool Flag(string name) => Env(name) switch
        {
            "1" or "true" => true,
            null or "0" or "false" => false,
            _ => throw new OperatorError($"{name} must be 1 or 0.")
        };
        string dir = Path.GetFullPath(Env("BAMBU_DATA_DIR") ?? ".bambu");
        string index = Env("BAMBU_INDEX") ?? "bambulab_data";
        if (!Regex.IsMatch(index, "^[a-z][a-z0-9_-]{0,62}$"))
            throw new OperatorError("BAMBU_INDEX contains an invalid index name.");
        if (!int.TryParse(Env("BAMBU_DAILY_MB") ?? "250", NumberStyles.None, CultureInfo.InvariantCulture, out int limit) || limit is < 1 or > 300)
            throw new OperatorError("BAMBU_DAILY_MB must be between 1 and 300.");
        if (!int.TryParse(Env("BAMBU_SNAPSHOT_INTERVAL_SECONDS") ?? "300", NumberStyles.None, CultureInfo.InvariantCulture, out int snapshotInterval) || (snapshotInterval != 0 && snapshotInterval is < 300 or > 3600))
            throw new OperatorError("BAMBU_SNAPSHOT_INTERVAL_SECONDS must be 0 (disabled) or between 300 and 3600.");
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(Env("BAMBU_DAY_ZONE") ?? "UTC", out TimeZoneInfo? zone))
            throw new OperatorError("BAMBU_DAY_ZONE specifies an unknown time zone.");
        return new(dir, Path.GetFullPath(Env("BAMBU_TOKEN_FILE") ?? Path.Combine(dir, "cloud.token")), index, zone, limit * 1_000_000L, Env("BAMBU_PRINTER"), Flag("BAMBU_INCLUDE_NAMES"), Flag("BAMBU_SNAPSHOT"), Flag("SPLUNK_HEC_SKIP_TLS_VERIFY"), snapshotInterval);
    }

    public static Uri HecEndpoint()
    {
        if (!Uri.TryCreate(Environment.GetEnvironmentVariable("SPLUNK_HEC_URL"), UriKind.Absolute, out Uri? u) || u.Scheme != "https" || u.UserInfo.Length != 0 || u.Query.Length != 0 || u.Fragment.Length != 0 || !u.AbsolutePath.EndsWith("/services/collector/event", StringComparison.Ordinal))
            throw new OperatorError("SPLUNK_HEC_URL must be an HTTPS URL ending in /services/collector/event.");
        return u;
    }

    public static string HecToken()
    {
        string? path = Environment.GetEnvironmentVariable("SPLUNK_HEC_TOKEN_FILE");
        return Secrets.Check(path is not null ? File.ReadAllText(path) : Environment.GetEnvironmentVariable("SPLUNK_HEC_TOKEN"), "Missing HEC token. Set SPLUNK_HEC_TOKEN_FILE or SPLUNK_HEC_TOKEN.");
    }
}

static class Secrets
{
    public static string Check(string? secret, string error)
    {
        if (secret?.Trim() is not { Length: > 0 and <= 32768 } value || value.Any(c => c < 33 || c > 126))
            throw new OperatorError(error);
        return value;
    }

    public static string Prompt(string label, bool hide = true)
    {
        if (Console.IsInputRedirected || !Environment.UserInteractive)
            throw new OperatorError("Sign in from an interactive terminal.");
        Console.Write(label + "  ");
        if (!hide)
            return Console.ReadLine()?.Trim() ?? "";
        StringBuilder text = new();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Backspace && text.Length > 0)
                text.Length--;
            if (!char.IsControl(key.KeyChar) && text.Length < 4096)
                text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }

    public static void EnsureFolder(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static FileStream Create(string path)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new(path, options);
    }

    public static void Store(string path, string value)
    {
        EnsureFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream stream = Create(tmp))
            {
                stream.Write(Encoding.UTF8.GetBytes(value));
                stream.Flush(true);
            }
            File.Move(tmp, path, true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}
