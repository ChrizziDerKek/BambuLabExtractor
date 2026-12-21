using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fields = System.Collections.Generic.Dictionary<string, object>;
namespace BambuLabExtractor;

// MQTT reports can contain deltas. Update only known members of the current
// printer, nozzle and AMS unit. Never forward the source report as a fallback.
static class Read
{
    public static JsonElement Get(this JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out JsonElement item) ? item : default;
    public static IEnumerable<JsonElement> Items(this JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];
    public static string? Text(this JsonElement e, string key) => Cloud.Value(e, key);
    public static long? Number(this JsonElement e, string key) => long.TryParse(e.Text(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : null;

    public static void Copy(this Fields to, JsonElement e, string key, string name, double min = 0, double max = int.MaxValue)
    {
        if (e.Get(key).ValueKind == JsonValueKind.Undefined)
            return;
        if (double.TryParse(e.Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n >= min && n <= max)
            to[name] = Math.Round(n, 2);
        else
            to.Remove(name);
    }

    public static void Packed(this Fields to, long? value, string name)
    {
        if (value is not (>= 0 and <= uint.MaxValue))
            return;
        long current = value.Value & 65535, target = (value.Value >> 16) & 65535;
        if (current <= 600)
            to[name + "_c"] = current;
        else
            to.Remove(name + "_c");
        if (target <= 600)
            to[name + "_target_c"] = target;
        else
            to.Remove(name + "_target_c");
    }
}

class Projection(Settings cfg, string host)
{
    private readonly Fields telemetry = [];
    private readonly Dictionary<int, AmsUnit> units = [];
    private DateTimeOffset? sampled;
    private DateTimeOffset? jobObserved;
    private string? state;
    private string? taskName;
    private string? previousIssue;
    private long machineError, printError;
    private string[] hms = [];

    public List<Report> Update(JsonElement root, DateTimeOffset time)
    {
        List<Report> result = [];
        JsonElement p = root.Get("print");
        if (p.ValueKind != JsonValueKind.Object || p.Text("command") is not (null or "push_status"))
            return result;
        UpdateSensors(p);
        if (cfg.IncludeNames && p.Text("subtask_name") is string name)
            taskName = name[..Math.Min(name.Length, 120)];
        string? next = p.Text("gcode_state");
        bool changed = next is { Length: > 0 and <= 24 } && state != next && Regex.IsMatch(next, "^[A-Z_0-9]+$");
        if (changed)
        {
            string? prev = state;
            state = next;
            telemetry["state"] = state!;
            Fields status = new()
            {
                ["state"] = state!,
                ["initial"] = prev == null
            };
            if (prev != null)
                status["previous"] = prev;
            if (taskName is { Length: > 0 })
                status["name"] = taskName;
            Add("status", status);
            if (Active(state))
                jobObserved ??= time;
            else
            {
                if (jobObserved is DateTimeOffset start && state is "FINISH" or "FAILED")
                {
                    Fields job = new()
                    {
                        ["outcome"] = state,
                        ["observed_s"] = Math.Max(0, (long)(time - start).TotalSeconds),
                        ["observed_from"] = start.ToUnixTimeSeconds()
                    };
                    if (telemetry.TryGetValue("layer", out object? layer))
                        job["last_layer"] = layer;
                    if (taskName is { Length: > 0 })
                        job["name"] = taskName;
                    Add("job", job);
                }
                jobObserved = null;
                if (state == "IDLE")
                    taskName = null;
            }
        }
        // HMS is a snapshot array. An empty array explicitly clears the current codes.
        if (p.Get("hms").ValueKind == JsonValueKind.Array)
            hms = [.. p.Get("hms").Items().Where(x => x.Number("code") != null).Select(x => Hms(x.Number("attr") ?? 0, x.Number("code")!.Value)).Distinct().Order().Take(32)];
        machineError = p.Number("mc_print_error_code") ?? machineError;
        printError = p.Number("print_error") ?? printError;
        bool issue = machineError != 0 || printError != 0 || hms.Length != 0;
        string signature = machineError + "/" + printError + "/" + string.Join(',', hms);
        if (signature != previousIssue && (issue || previousIssue != null))
        {
            Add("error", new
            {
                active = issue,
                mc_code = machineError,
                print_code = printError,
                hms,
                state
            });
        }
        previousIssue = signature;
        int gap = Active(state) ? 10 : 300;
        if (telemetry.Count > 0 && (changed || sampled == null || time >= sampled.Value.AddSeconds(gap)))
        {
            Add("telemetry", telemetry);
            sampled = time;
        }
        JsonElement ams = p.Get("ams");
        foreach (JsonElement unit in ams.Get("ams").Items())
        {
            if (unit.Number("id") is not long id || id is < 0 or > 255)
                continue;
            if (!units.TryGetValue((int)id, out AmsUnit? u))
            {
                u = new((int)id);
                units.Add((int)id, u);
            }
            u.Apply(unit);
        }
        foreach (AmsUnit u in units.Values)
            if (u.Sample(time) is Fields fields)
                Add("ams", fields);
        return result;

        void Add(string kind, object data) => result.Add(Report.Make(cfg.Index, host, kind, time, data));
    }

    private static bool Active(string? s) => s is "RUNNING" or "PREPARE" or "PAUSE" or "SLICING" or "INIT";
    private static string Hms(long a, long c) => $"{(a >> 16) & 65535:X4}_{a & 65535:X4}_{(c >> 16) & 65535:X4}_{c & 65535:X4}";

    private void UpdateSensors(JsonElement p)
    {
        JsonElement d = p.Get("device");
        JsonElement ex = d.Get("extruder");
        telemetry.Copy(p, "mc_percent", "progress_pct", 0, 100);
        telemetry.Copy(p, "mc_remaining_time", "remaining_min");
        telemetry.Copy(p.Get("3D"), "layer_num", "layer");
        telemetry.Copy(p.Get("3D"), "total_layer_num", "layers");
        telemetry.Copy(p, "layer_num", "layer");
        telemetry.Copy(p, "total_layer_num", "layers");
        telemetry.Copy(p, "stg_cur", "stage", -1);
        telemetry.Copy(p, "spd_mag", "speed_pct");
        telemetry.Copy(p, "spd_lvl", "speed_level");
        telemetry.Copy(p, "cooling_fan_speed", "fan_part_raw");
        telemetry.Copy(p, "big_fan1_speed", "fan_aux_raw");
        telemetry.Copy(p, "big_fan2_speed", "fan_exhaust_raw");
        telemetry.Copy(p, "heatbreak_fan_speed", "fan_heatbreak_raw");
        telemetry.Copy(p.Get("ams"), "tray_now", "tray_now_raw");
        telemetry.Copy(p, "bed_temper", "bed_c", 0, 200);
        telemetry.Copy(p, "bed_target_temper", "bed_target_c", 0, 200);
        telemetry.Copy(p, "chamber_temper", "chamber_c", 0, 200);
        telemetry.Copy(p, "nozzle_temper", "nozzle_c", 0, 600);
        telemetry.Copy(p, "nozzle_target_temper", "nozzle_target_c", 0, 600);
        telemetry.Packed(d.Get("bed").Get("info").Number("temp") ?? d.Number("bed_temp"), "bed");
        telemetry.Packed(d.Get("ctc").Get("info").Number("temp"), "chamber");
        foreach (JsonElement tool in ex.Get("info").Items())
        {
            if (tool.Number("id") == 0)
                telemetry.Packed(tool.Number("temp"), "right");
            if (tool.Number("id") == 1)
                telemetry.Packed(tool.Number("temp"), "left");
        }
        if (ex.Number("state") is long flags)
        {
            telemetry["active_nozzle"] = ((flags >> 4) & 15) switch
            {
                0 => "right",
                1 => "left",
                _ => "unknown"
            };
        }
        if (p.Text("wifi_signal") is string wifi && int.TryParse(wifi.Replace("dBm", "").Trim(), out int dbm) && dbm is >= -130 and < 0)
            telemetry["wifi_dbm"] = dbm;
    }
}

class AmsUnit(int id)
{
    private readonly Fields data = new() { ["ams_id"] = id };
    private DateTimeOffset? last;
    private string? sent;
    private bool inventoryChange, updated;

    public void Apply(JsonElement unit)
    {
        updated = true;
        data.Copy(unit, "humidity", "humidity_level", 1, 5);
        data.Copy(unit, "humidity_raw", "humidity_pct", 1, 100);
        data.Copy(unit, "temp", "temp_c", 0, 100);
        data.Copy(unit, "dry_time", "dry_remaining_min");
        data.Copy(unit.Get("dry_setting"), "dry_temperature", "dry_target_c", 0, 100);
        data.Copy(unit.Get("dry_setting"), "dry_duration", "dry_duration_raw");
        foreach (JsonElement tray in unit.Get("tray").Items())
        {
            if (tray.Number("id") is not long slot || slot is < 0 or > 3)
                continue;
            string key = $"slot{slot + 1}_";
            // Bambu can represent an empty slot as just its id.
            if (tray.EnumerateObject().Count() == 1 || tray.Text("tray_type") == "")
            {
                inventoryChange |= data.Remove(key + "material");
                inventoryChange |= data.Remove(key + "rgba");
                inventoryChange |= data.Remove(key + "remaining_pct");
                continue;
            }
            if (tray.Text("tray_type") is string material && Regex.IsMatch(material, @"\A[A-Za-z0-9 _+.-]{1,32}\z"))
                Set(key + "material", material);
            if (tray.Text("tray_color") is string color && Regex.IsMatch(color, @"\A[0-9a-fA-F]{8}\z"))
                Set(key + "rgba", color);
            data.Copy(tray, "remain", key + "remaining_pct", 0, 100);
        }
    }

    private void Set(string key, string value)
    {
        if (data.GetValueOrDefault(key) as string != value)
            inventoryChange = true;
        data[key] = value;
    }

    public Fields? Sample(DateTimeOffset t)
    {
        if (!updated || (last.HasValue && !inventoryChange && t < last.Value.AddMinutes(1)))
            return null;
        updated = inventoryChange = false;
        string snapshot = JsonSerializer.Serialize(data);
        if (snapshot == sent && last.HasValue && t < last.Value.AddMinutes(15))
            return null;
        sent = snapshot;
        last = t;
        return data;
    }
}
