using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    public static void CopyLabel(this Fields to, JsonElement e, string key, string name)
    {
        if (e.Get(key).ValueKind == JsonValueKind.Undefined)
            return;
        if (e.Text(key) is string label && Regex.IsMatch(label, @"\A[A-Za-z0-9 _+.-]{1,40}\z"))
            to[name] = label;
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
    private readonly DeviceInfo deviceInfo = new();
    private DateTimeOffset? sampled;
    private PrintObservation? observation;
    private DateTimeOffset? observationLastSeen;
    private string? publishedJobName;
    private DateTimeOffset? cooldownUntil;
    private string? state;
    private string? taskName;
    private string? previousIssue;
    private long machineError, printError;
    private string[] hms = [];
    private bool hmsKnown;

    public List<Report> Update(JsonElement root, DateTimeOffset time)
    {
        List<Report> result = [];
        JsonElement p = root.Get("print");
        bool statusReport = p.ValueKind == JsonValueKind.Object && p.Text("command") is (null or "push_status");
        if (statusReport)
            deviceInfo.ApplyPrint(p);
        deviceInfo.ApplyModules(root.Get("info"));
        if (!statusReport)
        {
            if (deviceInfo.Sample(time) is Fields moduleInfo)
                Add("device", moduleInfo);
            return result;
        }
        string? next = p.Text("gcode_state");
        bool changed = next is { Length: > 0 and <= 24 } && state != next && Regex.IsMatch(next, "^[A-Z_0-9]+$");
        if (changed && Active(next) && !Active(state) && state != null)
        {
            // Previous job counters must not leak into a new print that starts with a delta.
            telemetry.Remove("layer");
            telemetry.Remove("layers");
            telemetry.Remove("progress_pct");
            telemetry.Remove("remaining_min");
            telemetry.Remove("tray_now_raw");
            telemetry.Remove("tray_previous_raw");
            telemetry.Remove("tray_target_raw");
            telemetry.Remove("ams_status_raw");
            taskName = null;
        }
        UpdateSensors(p);
        if (cfg.IncludeNames && p.Text("subtask_name") is string name)
            taskName = name[..Math.Min(name.Length, 120)];
        bool startedObservation = false;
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
            if (Active(state))
            {
                bool sawStart = prev is ("IDLE" or "FINISH" or "FAILED") && state != "PAUSE";
                if (observation == null)
                {
                    observation = new(time, state!, sawStart);
                    startedObservation = true;
                }
                cooldownUntil = null;
            }
            Add("status", status);
            observation?.OnState(state!, time);
            if (state is ("FINISH" or "FAILED") && observation != null)
                cooldownUntil = time.AddMinutes(5);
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
        if (deviceInfo.Sample(time) is Fields hardware)
            Add("device", hardware);
        if (observation != null)
        {
            observationLastSeen = time;
            observation.Observe(telemetry);
            if (startedObservation)
            {
                Add("job", observation.Snapshot("start", state!, time, taskName));
                publishedJobName = taskName;
            }
            else if (Active(state) && taskName is { Length: > 0 } && taskName != publishedJobName)
            {
                // Some firmware reports the name only after the initial state change.
                Add("job", observation.Snapshot("update", state!, time, taskName));
                publishedJobName = taskName;
            }
            if (Active(state) || state is "FINISH" or "FAILED")
                observation.Filament.Observe(p, telemetry, units, change => Add("filament", change));
        }
        // HMS is a snapshot array. An empty array explicitly clears the current codes.
        string[] previousHms = hms;
        bool firstHms = !hmsKnown && p.Get("hms").ValueKind == JsonValueKind.Array;
        if (p.Get("hms").ValueKind == JsonValueKind.Array)
        {
            hmsKnown = true;
            hms = [.. p.Get("hms").Items().Where(x => x.Number("code") != null).Select(x => Hms(x.Number("attr") ?? 0, x.Number("code")!.Value)).Distinct().Order().Take(32)];
        }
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
                print_code_hex = printError.ToString("X8", CultureInfo.InvariantCulture),
                hms,
                hms_initial = firstHms,
                hms_added = hms.Except(previousHms),
                hms_cleared = previousHms.Except(hms),
                state
            });
        }
        previousIssue = signature;
        // FINISH can persist while the hotends cool. Sample incoming updates for five minutes.
        int gap = Active(state) || state == null ? 10 : time < cooldownUntil ? 15 : 300;
        if (telemetry.Count > 0 && (changed || sampled == null || time >= sampled.Value.AddSeconds(gap)))
        {
            Add("telemetry", telemetry);
            sampled = time;
        }
        foreach (AmsUnit u in units.Values)
            if (u.Sample(time) is Fields fields)
                Add("ams", fields);
        if (!Active(state) && observation != null)
        {
            if (state is "FINISH" or "FAILED")
                Add("job", observation.Snapshot("end", state, time, taskName));
            else
                Add("job", observation.Snapshot("interrupted", "INTERRUPTED", time, taskName, "state_ended_without_result"));
            observation = null;
            observationLastSeen = null;
        }
        if (state == "IDLE")
            taskName = null;
        return result;

        void Add(string kind, object data)
        {
            if (observation != null)
            {
                JsonObject jobData = JsonSerializer.SerializeToNode(data)!.AsObject();
                jobData["job_id"] = observation.Id;
                data = jobData;
            }
            result.Add(Report.Make(cfg.Index, host, kind, time, data));
        }
    }

    public Report? Interrupt()
    {
        if (observation == null || observationLastSeen is not DateTimeOffset last)
            return null;
        Fields data = observation.Snapshot("interrupted", "INTERRUPTED", last, taskName, "mqtt_reconnect");
        observation = null;
        observationLastSeen = null;
        return Report.Make(cfg.Index, host, "job", last, data);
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
        // A new job can briefly report the previous job's layer number.
        if (telemetry.GetValueOrDefault("layer") is double layer && telemetry.GetValueOrDefault("layers") is double layers && layers > 0 && layer > layers)
            telemetry.Remove("layer");
        telemetry.Copy(p, "stg_cur", "stage", -1);
        telemetry.Copy(p, "spd_mag", "speed_pct");
        telemetry.Copy(p, "spd_lvl", "speed_level");
        telemetry.Copy(p, "cooling_fan_speed", "fan_part_raw");
        telemetry.Copy(p, "big_fan1_speed", "fan_aux_raw");
        telemetry.Copy(p, "big_fan2_speed", "fan_exhaust_raw");
        telemetry.Copy(p, "heatbreak_fan_speed", "fan_heatbreak_raw");
        telemetry.Copy(p.Get("ams"), "tray_now", "tray_now_raw", 0, 255);
        telemetry.Copy(p.Get("ams"), "tray_pre", "tray_previous_raw", 0, 255);
        telemetry.Copy(p.Get("ams"), "tray_tar", "tray_target_raw", 0, 255);
        telemetry.Copy(p, "ams_status", "ams_status_raw", 0, uint.MaxValue);
        telemetry.Copy(p, "bed_temper", "bed_c", 0, 200);
        telemetry.Copy(p, "bed_target_temper", "bed_target_c", 0, 200);
        telemetry.Copy(p, "chamber_temper", "chamber_c", 0, 200);
        telemetry.Copy(p, "nozzle_temper", "nozzle_c", 0, 600);
        telemetry.Copy(p, "nozzle_target_temper", "nozzle_target_c", 0, 600);
        telemetry.Packed(d.Get("bed").Get("info").Number("temp") ?? d.Number("bed_temp"), "bed");
        telemetry.Packed(d.Get("ctc").Get("info").Number("temp"), "chamber");
        foreach (JsonElement tool in ex.Get("info").Items())
        {
            string? toolSide = tool.Number("id") switch
            {
                0 => "right",
                1 => "left",
                _ => null
            };
            if (toolSide == null)
                continue;
            telemetry.Packed(tool.Number("temp"), toolSide);
            telemetry.Copy(tool, "snow", toolSide + "_slot_word_raw", 0, 65535);
            telemetry.Copy(tool, "hnow", toolSide + "_hotend_raw", 0, 65535);
            telemetry.Copy(tool, "star", toolSide + "_target_slot_word_raw", 0, 65535);
            telemetry.Copy(tool, "htar", toolSide + "_target_hotend_raw", 0, 65535);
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
        if (telemetry.GetValueOrDefault("active_nozzle") is string side)
        {
            // The generic nozzle fields may describe a different tool during a switch.
            CopyActive(side, "_c");
            CopyActive(side, "_target_c");
        }
        if (p.Text("wifi_signal") is string wifi && int.TryParse(wifi.Replace("dBm", "").Trim(), out int dbm) && dbm is >= -130 and < 0)
            telemetry["wifi_dbm"] = dbm;

        void CopyActive(string side, string suffix)
        {
            if (telemetry.TryGetValue(side + suffix, out object? value))
                telemetry["active_nozzle" + suffix] = value;
            else
                telemetry.Remove("active_nozzle" + suffix);
        }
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
            bool empty = tray.EnumerateObject().Count() == 1 || tray.Text("tray_type") == "";
            bool replaced = Different(key + "material", tray.Text("tray_type")) || Different(key + "rgba", tray.Text("tray_color"));
            if (empty || replaced)
                foreach (string field in data.Keys.Where(k => k.StartsWith(key, StringComparison.Ordinal)).ToArray())
                    inventoryChange |= data.Remove(field);
            if (empty)
                continue;
            if (tray.Text("tray_type") is string material && Regex.IsMatch(material, @"\A[A-Za-z0-9 _+.-]{1,32}\z"))
                Set(key + "material", material);
            if (tray.Text("tray_color") is string color && Regex.IsMatch(color, @"\A[0-9a-fA-F]{8}\z"))
                Set(key + "rgba", color);
            data.Copy(tray, "remain", key + "remaining_pct", 0, 100);
            data.CopyLabel(tray, "tray_sub_brands", key + "sub_brand");
            data.Copy(tray, "tray_weight", key + "weight_raw");
            data.Copy(tray, "total_len", key + "total_length_raw");
            data.Copy(tray, "drying_temp", key + "drying_temp_raw");
            data.Copy(tray, "drying_time", key + "drying_time_raw");
        }
    }

    public void CopySlot(Fields target, int slot, string prefix)
    {
        string[] fields = ["material", "rgba", "sub_brand"];
        foreach (string field in fields)
            if (data.TryGetValue($"slot{slot}_{field}", out object? value))
                target[prefix + "_" + field] = value;
    }

    private bool Different(string key, string? next) => next != null && data.GetValueOrDefault(key) is string previous && previous != next;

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
