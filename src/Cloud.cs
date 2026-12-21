using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace BambuLabExtractor;

record Printer(string Serial)
{
    public string Alias { get; } = "bbl-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Serial)), 0, 6).ToLowerInvariant();
    public string Topic => $"device/{Serial}/report";
    public override string ToString() => Alias;
}

// Keep Bambu credentials on fixed HTTPS endpoints. Never print HTTP response bodies or tokens.
class Cloud(HttpClient http, CookieContainer cookies)
{
    private const string Api = "https://api.bambulab.com/v1/";
    private const string LoginUrl = Api + "user-service/user/login";
    private const string Web = "https://bambulab.com/api/";
    private const string NoToken = "No valid Bambu session. Run 'login' again.";

    public static HttpClient NewClient(CookieContainer cookies)
    {
        HttpClientHandler handler = new()
        {
            AllowAutoRedirect = false,
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.All
        };
        HttpClient client = new(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 2_000_000
        };
        HttpRequestHeaders headers = client.DefaultRequestHeaders;
        headers.UserAgent.ParseAdd("BambuLabExtractor/0.2.0");
        headers.Accept.ParseAdd("application/json");
        headers.Add("X-BBL-Client-Name", "BambuLabExtractor");
        headers.Add("X-BBL-Client-Type", "homeautomation");
        headers.Add("X-BBL-Client-Version", "00.02.00.00");
        headers.Add("X-BBL-Agent-Version", "00.02.00.00");
        headers.Add("X-BBL-Language", "en-US");
        headers.Add("X-BBL-OS-Type", OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux");
        headers.Add("X-BBL-OS-Version", Environment.OSVersion.Version.ToString());
        headers.Add("X-BBL-Executable-info", "{}");
        return client;
    }

    private async Task<JsonElement> Request(string url, CancellationToken ct, object? data = null, string? bearer = null, string? csrf = null)
    {
        using HttpRequestMessage request = new(data == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (data != null)
            request.Content = JsonContent.Create(data);
        if (bearer != null)
            request.Headers.Authorization = new("Bearer", bearer);
        if (csrf != null)
            request.Headers.Add("x-bbl-csrf-token", csrf);
        using HttpResponseMessage httpResponse = await http.SendAsync(request, ct);
        if (!httpResponse.IsSuccessStatusCode)
        {
            string hint = httpResponse.StatusCode switch
            {
                HttpStatusCode.BadRequest => "Check your credentials or verification code.",
                HttpStatusCode.Unauthorized => NoToken,
                HttpStatusCode.Forbidden => "Access denied. The request will not be retried automatically.",
                HttpStatusCode.TooManyRequests => "Rate limit reached. Try again later.",
                _ => "The cloud endpoint is currently unavailable."
            };
            throw new OperatorError($"Bambu Cloud HTTP {(int)httpResponse.StatusCode}. {hint}");
        }
        byte[] raw = await httpResponse.Content.ReadAsByteArrayAsync(ct);
        return raw.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(raw);
    }

    internal static string? Value(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement item) && item.ValueKind is JsonValueKind.String or JsonValueKind.Number ? item.ToString() : null;

    public async Task<string> SignIn(string email, string password, Func<string, string> prompt, CancellationToken ct)
    {
        if (!email.Contains('@') || string.IsNullOrEmpty(password))
            throw new OperatorError("Email and password are required.");
        JsonElement response = await Request(LoginUrl, ct, new
        {
            account = email,
            password,
            apiError = ""
        });
        string? token = Value(response, "accessToken");
        if (string.IsNullOrEmpty(token))
        {
            switch (Value(response, "loginType"))
            {
                case "verifyCode":
                    string code = prompt("Enter the code from your email (leave blank to request a new email)");
                    if (code.Length == 0)
                    {
                        await Request(Api + "user-service/user/sendemail/code", ct, new
                        {
                            email,
                            type = "codeLogin"
                        });
                        code = prompt("New email verification code");
                    }
                    if (code.Length == 0)
                        throw new OperatorError("No code entered.");
                    response = await Request(LoginUrl, ct, new
                    {
                        account = email,
                        code
                    });
                    token = Value(response, "accessToken");
                    break;
                case "tfa":
                    string key = Value(response, "tfaKey") ?? throw new OperatorError("Unexpected 2FA response.");
                    Uri webHost = new(Web);
                    await Request(Web + "csrf", ct);
                    string csrf = cookies.GetCookies(webHost)["bbl_csrf_token"]?.Value ?? throw new OperatorError("No 2FA session received.");
                    string otp = prompt("Code from your authenticator app");
                    if (otp.Length == 0)
                        throw new OperatorError("No code entered.");
                    JsonElement verified = await Request(Web + "sign-in/tfa", ct, new
                    {
                        tfaKey = key,
                        tfaCode = otp
                    }, csrf: csrf);
                    token = Value(verified, "accessToken") ?? cookies.GetCookies(webHost)["token"]?.Value;
                    break;
                default:
                    throw new OperatorError("Unexpected sign-in request from Bambu. Sign-in canceled.");
            }
        }
        return Secrets.Check(token, NoToken);
    }

    public async Task<string> Username(string token, CancellationToken ct)
    {
        // Only a routing hint. Authentication is always done remotely by the MQTT broker.
        string[] parts = token.Split('.');
        if (parts.Length == 3)
        {
            try
            {
                string encoded = parts[1].Replace('-', '+').Replace('_', '/');
                byte[] data = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
                string? name = Value(JsonSerializer.Deserialize<JsonElement>(data), "username");
                if (name != null && Regex.IsMatch(name, @"\Au_[0-9]+\z"))
                    return name;
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                // Use the account endpoint when the token has no readable username.
            }
        }
        string? uid = Value(await Request(Api + "design-user-service/my/preference", ct, bearer: token), "uid");
        if (uid == null || !Regex.IsMatch(uid, @"\A[0-9]+\z"))
            throw new OperatorError("Could not determine the MQTT username.");
        return "u_" + uid;
    }

    public async Task<Printer[]> Devices(string token, string? filter, CancellationToken ct)
    {
        JsonElement response = await Request(Api + "iot-service/api/user/bind", ct, bearer: token);
        if (!response.TryGetProperty("devices", out JsonElement devices) || devices.ValueKind != JsonValueKind.Array)
            throw new OperatorError("No device list received. Check your sign-in details.");
        Printer[] printers = [.. devices.EnumerateArray().Select(device => Value(device, "dev_id")).OfType<string>().Where(id => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{4,64}\z")).Distinct().Select(id => new Printer(id)).Where(printer => filter == null || filter == printer.Alias || filter == printer.Serial)];
        if (printers.Length == 0)
            throw new OperatorError("No matching printer found. Check BAMBU_PRINTER and the printers linked to your account.");
        return printers;
    }
}
