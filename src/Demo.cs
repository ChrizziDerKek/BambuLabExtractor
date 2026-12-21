using System.Text.Json;
namespace BambuLabExtractor;

internal static class Demo
{
    private sealed record Tray(string Id, string TrayType, string TrayColor, int Remain);
    private sealed record Extruder(int Id, int Temp);
    private sealed record Ams(string Id, double Temp, int Humidity, int HumidityRaw, int DryTime, Tray[] Tray);

    private static readonly JsonSerializerOptions SampleOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // One synthetic message per second. Feed the same projection and UTF-8 serializer as the live client.
    internal static (int Events, long Body, long Charge) Profile(Settings settings, int hours)
    {
        DateTimeOffset start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        Projection projector = new(settings, "bbl-0123456789ab");
        int count = 0;
        long body = 0, charge = 0;
        int duration = hours * 3600;
        Tray[] trays =
        [
            new("0", "PLA", "0033AAFF", 65),
            new("1", "PETG", "FFFFFFFF", 30),
            new("2", "PLA", "222222FF", 70),
            new("3", "ASA", "C29123FF", 81)
        ];
        for (int n = 0; n < 86400; n++)
        {
            bool active = n < duration;
            string state = active ? "RUNNING" : n == duration && hours != 0 ? "FINISH" : "IDLE";
            int layer = active ? n / 60 + 1 : 0;
            JsonElement msg;
            if (n % 60 == 0)
            {
                Extruder[] tools =
                [
                    new(0, active ? (175 << 16) + 174 : 22),
                    new(1, active ? (220 << 16) + 218 : 22)
                ];
                Ams[] units = [new("0", 23.2, 2, 25 + layer % 3, 0, trays)];
                msg = JsonSerializer.SerializeToElement(new
                {
                    print = new
                    {
                        command = "push_status",
                        gcode_state = state,
                        mc_percent = active ? (n * 100 / duration) : 0,
                        layer_num = layer,
                        total_layer_num = duration / 60,
                        mc_remaining_time = Math.Max(0, duration - n) / 60,
                        stg_cur = 0,
                        spd_mag = 100,
                        spd_lvl = 2,
                        wifi_signal = "-51dBm",
                        cooling_fan_speed = "8",
                        heatbreak_fan_speed = "12",
                        big_fan1_speed = "4",
                        big_fan2_speed = "6",
                        device = new
                        {
                            bed = new
                            {
                                info = new
                                {
                                    temp = active ? (60 << 16) + 60 : 21
                                }
                            },
                            ctc = new
                            {
                                info = new
                                {
                                    temp = active ? (35 << 16) + 34 : 21
                                }
                            },
                            extruder = new
                            {
                                state = 18,
                                info = tools
                            }
                        },
                        ams = new
                        {
                            tray_now = active ? 2 : 255,
                            ams = units
                        }
                    }
                }, SampleOptions);
            }
            else
            {
                msg = JsonSerializer.SerializeToElement(new
                {
                    print = new
                    {
                        gcode_state = state,
                        nozzle_temper = active ? 220 + n % 3 : 21,
                        nozzle_target_temper = active ? 220 : 0
                    }
                });
            }
            foreach (Report report in projector.Update(msg, start.AddSeconds(n)))
            {
                ++count;
                body += report.Payload.Length;
                charge += report.Charge;
            }
        }
        return (count, body, charge);
    }

    public static void Run(Settings cfg)
    {
        Console.WriteLine("Offline simulation for one X2D with four AMS slots. No network access.");
        Console.WriteLine("Print time   Events     HEC JSON   With overhead    Share of daily budget");
        int[] scenarios = [0, 8, 24];
        foreach (int hours in scenarios)
        {
            (int events, long bytes, long charged) = Profile(cfg, hours);
            Console.WriteLine($"{hours,7} h  {events,8} {bytes / 1e6,10:F2} MB {charged / 1e6,10:F2} MB {100.0 * charged / cfg.Limit,14:F2} %");
        }
        Console.WriteLine("Estimated volume before applying the budget limit. Uses simulated data and excludes retries.");
    }
}
