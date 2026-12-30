using System.Globalization;
using System.Text.Json;

namespace HvBackup;

// Часы сервера Hyper-V. Воскресенье = 0, как в ScheduleSettings.WeeklyDays.
internal sealed record MqttRule(string Mode, string? Time = null, string? Second = null,
    string? Days = null, int? Minutes = null)
{
    internal static MqttRule From(VmSettings rule)
    {
        static string Clock(int minutes) => TimeOnly.MinValue.AddMinutes(minutes).ToString("HH:mm", CultureInfo.InvariantCulture);
        if (rule.Schedule == ScheduleKind.EveryMinutes) return new("interval", Minutes: rule.EveryMinutes);
        if (rule.Schedule is not (ScheduleKind.Daily or ScheduleKind.Weekly)) return new("off");
        var times = rule.RunTimes();
        var weekly = rule.Schedule == ScheduleKind.Weekly;
        return new(weekly ? "weekly" : "daily", Clock(times[0]), times.Length == 2 ? Clock(times[1]) : null,
            weekly ? string.Join(",", rule.WeeklyDays) : null);
    }

    internal static MqttRule? Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var seen = new HashSet<string>();
        foreach (var p in element.EnumerateObject())
        {
            if (!seen.Add(p.Name)) return null;
            if (p.Name == "minutes")
            {
                if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out _)) return null;
            }
            else if (p.Name is not ("mode" or "time" or "second" or "days") || p.Value.ValueKind != JsonValueKind.String)
                return null;
        }
        var rule = new MqttRule(
            Read("mode") ?? "", Read("time"), Read("second"), Read("days"),
            element.TryGetProperty("minutes", out var value) ? value.GetInt32() : null);
        return rule.Valid() ? rule : null;

        string? Read(string key) => element.TryGetProperty(key, out var v) ? v.GetString() : null;
    }

    private static bool Clock(string? text) => text?.Length == 5 &&
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal bool Valid()
    {
        if (Mode == "off") return this == new MqttRule("off");
        if (Mode == "interval") return Minutes is >= 1 and <= 43200 && Time == null && Second == null && Days == null;
        if (Minutes != null || !Clock(Time) || Second != null && (!Clock(Second) || Second == Time)) return false;
        if (Mode == "daily") return Days == null;
        if (Mode != "weekly" || Days == null) return false;
        var days = Days.Split(',');
        return days.Length <= 7 && days.All(d => d.Length == 1 && d[0] is >= '0' and <= '6') &&
            days.Distinct().Count() == days.Length;
    }

    internal void Apply(AppSettings settings, string vm)
    {
        settings.SetAutoBackup(vm, Mode != "off");
        if (Mode == "off") return; // Сохраняем часы и места хранения для повторного включения.
        var rule = settings.PerVmSettings(vm)!;
        rule.UseOwnSchedule = true;
        if (Mode == "interval")
        {
            rule.Schedule = ScheduleKind.EveryMinutes;
            rule.EveryMinutes = Minutes!.Value;
            return;
        }
        rule.Schedule = Mode == "weekly" ? ScheduleKind.Weekly : ScheduleKind.Daily;
        if (Days != null) rule.WeeklyDays = Days.Split(',').Select(d => d[0] - '0').ToArray();
        var first = TimeOnly.ParseExact(Time!, "HH:mm", CultureInfo.InvariantCulture);
        rule.Hour = first.Hour;
        rule.Minute = first.Minute;
        rule.SecondRunMinutes = Second == null ? null :
            (int)TimeOnly.ParseExact(Second, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan().TotalMinutes;
    }
}
