using System.Text.Json;
using Fields = System.Collections.Generic.Dictionary<string, object>;
namespace BambuLabExtractor;

// Record reported source and tool transitions from incoming status messages before telemetry sampling.
class FilamentObservation
{
    private static readonly string[] ContextFields = ["state", "layer", "layers", "progress_pct", "active_nozzle", "stage", "tray_target_raw", "ams_status_raw"];
    private long? tray, lastSelectedTray;
    private string? activeTool;
    private readonly Dictionary<string, (long Slot, long Hotend)> assignments = [];
    private int sourceSwitches, toolSwitches, assignmentChanges;

    public void Observe(JsonElement print, Fields telemetry, IReadOnlyDictionary<int, AmsUnit> units, Action<Fields> emit)
    {
        JsonElement ams = print.Get("ams");
        if (ams.Number("tray_now") is long reported && reported is >= 0 and <= 255 && tray != reported)
        {
            long? previous = tray;
            bool unloaded = reported == 255;
            bool switched = !unloaded && lastSelectedTray.HasValue && lastSelectedTray.Value != reported;
            string action = previous == null ? "source_initial" : unloaded ? "source_unloaded" : switched ? "source_switched" : "source_loaded";
            Fields change = Context(telemetry, action, "ams");
            AddSource(change, "to", reported, units);
            if (previous != null)
                AddSource(change, "previous", previous.Value, units);
            if (switched)
            {
                AddSource(change, "from", lastSelectedTray!.Value, units);
                change["via_unload"] = previous == 255;
                ++sourceSwitches;
            }
            if (!unloaded)
                lastSelectedTray = reported;
            tray = reported;
            emit(change);
        }

        JsonElement extruder = print.Get("device").Get("extruder");
        if (extruder.Number("state") is long flags && ((flags >> 4) & 15) is 0 or 1)
        {
            string tool = ((flags >> 4) & 15) == 0 ? "right" : "left";
            if (tool != activeTool)
            {
                Fields change = Context(telemetry, activeTool == null ? "tool_initial" : "tool_switched", "tool");
                if (activeTool != null)
                {
                    change["from_tool"] = activeTool;
                    ++toolSwitches;
                }
                change["to_tool"] = tool;
                activeTool = tool;
                emit(change);
            }
        }

        foreach (JsonElement info in extruder.Get("info").Items())
        {
            if (info.Number("id") is not long id || id is < 0 or > 1
                || info.Number("snow") is not long slot || slot is < 0 or > 65535
                || info.Number("hnow") is not long hotend || hotend is < 0 or > 65535)
                continue;
            string tool = id == 0 ? "right" : "left";
            (long Slot, long Hotend) current = (slot, hotend);
            bool seen = assignments.TryGetValue(tool, out (long Slot, long Hotend) previous);
            if (seen && current == previous)
                continue;
            Fields change = Context(telemetry, seen ? "assignment_changed" : "assignment_initial", "extruder");
            change["tool"] = tool;
            change["to_slot_word_raw"] = current.Slot;
            change["to_hotend_raw"] = current.Hotend;
            if (seen)
            {
                change["from_slot_word_raw"] = previous.Slot;
                change["from_hotend_raw"] = previous.Hotend;
                ++assignmentChanges;
            }
            // Per-extruder words are retained as firmware evidence until their X2D routing is validated.
            if (info.Number("star") is long target && target is >= 0 and <= 65535)
                change["target_slot_word_raw"] = target;
            assignments[tool] = current;
            emit(change);
        }
    }

    public void Summarize(Fields job)
    {
        if (tray.HasValue)
            job["ams_source_switches"] = sourceSwitches;
        if (activeTool != null)
            job["tool_switches"] = toolSwitches;
        if (assignments.Count > 0)
            job["extruder_assignment_changes"] = assignmentChanges;
    }

    private static Fields Context(Fields telemetry, string action, string channel)
    {
        Fields change = new()
        {
            ["action"] = action,
            ["channel"] = channel
        };
        foreach (string field in ContextFields)
            if (telemetry.TryGetValue(field, out object? value))
                change[field] = value;
        return change;
    }

    private static void AddSource(Fields change, string prefix, long value, IReadOnlyDictionary<int, AmsUnit> units)
    {
        change[prefix + "_tray_raw"] = value;
        // The conventional AMS numbering maps four trays per unit. Preserve all unfamiliar values.
        if (value is >= 0 and <= 15)
        {
            int unit = (int)value / 4, slot = (int)value % 4 + 1;
            change[prefix + "_source"] = $"AMS {unit + 1}, slot {slot}";
            if (units.TryGetValue(unit, out AmsUnit? inventory))
                inventory.CopySlot(change, slot, prefix);
        }
        else
            change[prefix + "_source"] = value switch
            {
                254 => "External spool",
                255 => "No tray reported",
                _ => $"Raw tray {value}"
            };
    }
}
