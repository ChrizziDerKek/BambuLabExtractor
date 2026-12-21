using Fields = System.Collections.Generic.Dictionary<string, object>;
namespace BambuLabExtractor;

// An MQTT session can start in the middle of a print. Only count what this connection saw.
class PrintObservation(DateTimeOffset start, string firstState, bool startObserved)
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public FilamentObservation Filament { get; } = new();

    private DateTimeOffset? pauseStart;
    private TimeSpan paused;
    private int pauseCount;
    private readonly Fields measurements = [];

    public void OnState(string state, DateTimeOffset time)
    {
        if (state == "PAUSE")
        {
            if (pauseStart == null)
            {
                pauseStart = time;
                ++pauseCount;
            }
        }
        else if (pauseStart is DateTimeOffset from)
        {
            if (time > from)
                paused += time - from;
            pauseStart = null;
        }
    }

    public void Observe(Fields telemetry)
    {
        if (telemetry.TryGetValue("layers", out object? layers) && layers is double total && total > 0)
        {
            measurements["total_layers"] = total;
            // The total may arrive after an invalid layer number in a partial report.
            if (measurements.GetValueOrDefault("first_layer") is double first && first > total)
                measurements.Remove("first_layer");
            if (measurements.GetValueOrDefault("last_layer") is double last && last > total)
                measurements.Remove("last_layer");
        }
        if (telemetry.TryGetValue("layer", out object? layer) && layer is double current && current > 0
            && (measurements.GetValueOrDefault("total_layers") is not double known || current <= known))
        {
            measurements.TryAdd("first_layer", current);
            measurements["last_layer"] = current;
        }
        if (telemetry.TryGetValue("progress_pct", out object? progress))
            measurements.TryAdd("first_progress_pct", progress);
    }

    public Fields Complete(string outcome, DateTimeOffset time, string? name)
    {
        Fields job = new(measurements)
        {
            ["outcome"] = outcome,
            ["observed_s"] = Math.Max(0, (long)(time - start).TotalSeconds),
            ["observed_from"] = start.ToUnixTimeSeconds(),
            ["observed_from_ms"] = start.ToUnixTimeMilliseconds(),
            ["first_state"] = firstState,
            ["start_observed"] = startObserved,
            ["pause_count"] = pauseCount,
            ["observed_pause_ms"] = paused.Ticks / TimeSpan.TicksPerMillisecond
        };
        if (name is { Length: > 0 })
            job["name"] = name;
        Filament.Summarize(job);
        return job;
    }
}
