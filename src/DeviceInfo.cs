using System.Text.Json;
using System.Text.RegularExpressions;
using Fields = System.Collections.Generic.Dictionary<string, object>;
namespace BambuLabExtractor;

// Merge partial reports. Only export known settings, hardware values and version numbers.
class DeviceInfo
{
    private readonly Fields data = [];
    private DateTimeOffset? sentAt;
    private string? lastSnapshot;
    private bool pending;

    public void ApplyPrint(JsonElement print)
    {
        JsonElement device = print.Get("device");
        if (device.Get("nozzle").ValueKind == JsonValueKind.Undefined && device.Get("plate").ValueKind == JsonValueKind.Undefined &&
            print.Get("xcam").ValueKind == JsonValueKind.Undefined && print.Get("lights_report").ValueKind == JsonValueKind.Undefined &&
            print.Get("upgrade_state").ValueKind == JsonValueKind.Undefined && !print.EnumerateObject().Any(item => item.Name.StartsWith("queue", StringComparison.Ordinal)))
            return;
        foreach (JsonElement nozzle in device.Get("nozzle").Get("info").Items())
        {
            if (nozzle.Number("id") is not long id || id is < 0 or > 15)
                continue;
            string prefix = $"nozzle_{id}_";
            data.CopyLabel(nozzle, "type", prefix + "type");
            data.Copy(nozzle, "diameter", prefix + "diameter_raw", 0, 1000);
            data.Copy(nozzle, "wear", prefix + "wear_raw", 0, uint.MaxValue);
            data.Copy(nozzle, "tm", prefix + "tm_raw", 0, uint.MaxValue);
        }
        data.Copy(device.Get("plate"), "mat", "plate_material_raw");
        data.Copy(print, "queue", "queue_raw", -1);
        data.Copy(print, "queue_number", "queue_number_raw", -1);
        data.Copy(print, "queue_total", "queue_total_raw", -1);
        data.Copy(print, "queue_sts", "queue_status_raw", -1);
        data.Copy(print, "queue_est", "queue_estimate_raw", -1);
        JsonElement camera = print.Get("xcam");
        Flag(camera, "spaghetti_detector");
        Flag(camera, "printing_monitor");
        Flag(camera, "first_layer_inspector");
        Flag(camera, "buildplate_marker_detector");
        foreach (JsonElement light in print.Get("lights_report").Items())
        {
            string? node = light.Text("node");
            string? mode = light.Text("mode");
            if (node is ("chamber_light" or "work_light") && mode is ("on" or "off" or "flashing"))
                data[node] = mode;
        }
        JsonElement upgrade = print.Get("upgrade_state");
        data.Copy(upgrade, "new_version_state", "new_version_state_raw", -1);
        Flag(upgrade, "force_upgrade");
        Version(upgrade, "ota_new_version_number", "ota_new_version");
        Version(upgrade, "ams_new_version_number", "ams_new_version");
        pending = true;
    }

    public void ApplyModules(JsonElement info)
    {
        foreach (JsonElement module in info.Get("module").Items())
        {
            // Neither module serials nor arbitrary module names become event fields.
            string? name = module.Text("name");
            if (name == null || !Regex.IsMatch(name, @"\A(?:ota|ap|mc|th|ahb|ams|ams_f1|ams_ht|n3f|n3s)(?:/[0-9]{1,2})?\z"))
                continue;
            Version(module, "sw_ver", "firmware_" + name.Replace('/', '_'));
            pending = true;
        }
    }

    private void Flag(JsonElement element, string key)
    {
        JsonElement value = element.Get(key);
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            data[key] = value.GetBoolean();
        else if (value.ValueKind != JsonValueKind.Undefined)
            data.Remove(key);
    }

    private void Version(JsonElement element, string key, string field)
    {
        if (element.Get(key).ValueKind == JsonValueKind.Undefined)
            return;
        if (element.Text(key) is string value && Regex.IsMatch(value, @"\A[0-9]{1,5}(?:\.[0-9]{1,5}){1,5}\z"))
            data[field] = value;
        else
            data.Remove(field);
    }

    public Fields? Sample(DateTimeOffset time)
    {
        if (!pending || data.Count == 0 || (sentAt.HasValue && time < sentAt.Value.AddMinutes(1)))
            return null;
        pending = false;
        string snapshot = JsonSerializer.Serialize(data);
        if (snapshot == lastSnapshot && sentAt.HasValue && time < sentAt.Value.AddMinutes(15))
            return null;
        lastSnapshot = snapshot;
        sentAt = time;
        return data;
    }
}
