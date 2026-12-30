using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace HvBackup;

internal sealed record PendingJob(string Vm, string Kind, string? RequestId = null)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    private volatile int _limit;
    internal int LimitMBps { get => _limit; set => _limit = value; }
    internal long LimitBytes() => (long)_limit * 1024 * 1024;
    public bool Retry => Kind is "nas" or "ftp";
    public string Label => Kind switch
    {
        "nas" => "Повтор отправки на NAS", "ftp" => "Повтор отправки на FTP",
        "schedule" => "По расписанию", "startup" => "При запуске", "catchup" => "Пропущенная копия",
        "mqtt" => "Запуск по MQTT", "mcp" => "Запуск через MCP",
        _ => "Ручной запуск"
    };
}

internal sealed class BackupQueue
{
    private readonly List<PendingJob> _items = [];
    public IReadOnlyList<PendingJob> Items => _items;
    public bool Add(string vm, string kind) => Add(new PendingJob(vm, kind));
    public bool Add(PendingJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Vm)) return false;
        if (_items.Any(j => j.Vm.Equals(job.Vm, StringComparison.OrdinalIgnoreCase) &&
            (job.Retry ? j.Kind == job.Kind : !j.Retry))) return false;
        _items.Add(job);
        return true;
    }
    public PendingJob? Take()
    {
        if (_items.Count == 0) return null;
        var job = _items[0];
        _items.RemoveAt(0);
        return job;
    }
    public bool Remove(string id) => _items.RemoveAll(j => j.Id == id) > 0;

    public PendingJob? ControlTarget(MqttCommand request, PendingJob? active)
    {
        bool Matches(PendingJob job) => job.Id == request.JobId && job.Vm == request.Vm;
        return request.Action switch
        {
            "stop" when active != null && Matches(active) => active,
            "dequeue" => _items.FirstOrDefault(Matches),
            _ => null
        };
    }

    public MqttAck StartFromMqtt(MqttCommand request, IEnumerable<string> machines, PendingJob? active)
    {
        if (request.Action != "start") return request.Reject("invalid_payload");
        var vm = machines.FirstOrDefault(name => name.Equals(request.Vm, StringComparison.OrdinalIgnoreCase));
        if (vm == null) return request.Reject("unknown_vm");
        var job = new PendingJob(vm, "mqtt", request.RequestId);
        if (active?.Vm.Equals(vm, StringComparison.OrdinalIgnoreCase) == true || !Add(job))
            return request.Reject("busy");
        return new MqttAck(request.RequestId, vm, job.Id, null);
    }
}

internal sealed record DaySlot(int Start, int Length, string State, string Label)
{
    public bool Conflict { get; set; }
}
internal sealed record RunStamp(string Vm, DateTime Start, int Minutes, string Kind, string State, long Bytes, string Error);
internal sealed record RuleStart(string Schedule, DateTime Since);

internal sealed class JobHistory
{
    public List<RunStamp> Runs { get; set; } = [];
    public Dictionary<string, RuleStart> Rules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    private static string PathName => Path.Combine(SettingsStore.DataDir, "run-history.json");

    public static JobHistory Load(string? file = null)
    {
        try
        {
            if (!File.Exists(file ?? PathName)) return new();
            var data = JsonSerializer.Deserialize<JobHistory>(File.ReadAllText(file ?? PathName)) ?? new();
            data.Rules = new(data.Rules, StringComparer.OrdinalIgnoreCase);
            data.Runs = data.Runs.Where(r => r != null && !string.IsNullOrEmpty(r.Vm) && r.Minutes is > 0 and <= 43200).ToList();
            return data;
        }
        catch (Exception e) { AppLog.Warn("Не удалось прочитать историю запусков: " + e.Message); return new(); }
    }

    public void Save(string? file = null)
    {
        try
        {
            var target = file ?? PathName;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (Runs.Count > 5000) Runs.RemoveRange(0, Runs.Count - 5000);
            var temp = target + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, target, true);
        }
        catch (Exception e) { AppLog.Warn("Не удалось сохранить историю запусков: " + e.Message); }
    }

    // Контроль пропусков начинается при первом наблюдении именно этого расписания.
    public bool Track(AppSettings settings, DateTime now)
    {
        var keys = settings.SelectedVms.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (var name in Rules.Keys.Where(k => !keys.Contains(k)).ToArray()) changed |= Rules.Remove(name);
        foreach (var name in keys)
        {
            var rule = settings.PerVmSettings(name);
            if (rule == null) continue;
            var schedule = ScheduleText.Describe(rule);
            if (Rules.TryGetValue(name, out var prior) && prior.Schedule == schedule) continue;
            Rules[name] = new(schedule, now);
            changed = true;
        }
        return changed;
    }

    public IEnumerable<RunStamp> For(string vm) => Runs.Where(r => r.Vm.Equals(vm, StringComparison.OrdinalIgnoreCase));
    public int Estimate(string vm)
    {
        var sample = For(vm).Where(r => r.Kind is not ("nas" or "ftp") && r.State == "ok").TakeLast(5);
        return (int)Math.Ceiling(sample.Select(r => (double)r.Minutes).DefaultIfEmpty(30).Average());
    }

    public bool IsLate(string vm, VmSettings rule, DateTime now)
    {
        if (!Rules.TryGetValue(vm, out var observed) || rule.Schedule == ScheduleKind.Disabled) return false;
        var last = For(vm).LastOrDefault(r => r.Kind is not ("nas" or "ftp"))?.Start ?? DateTime.MinValue;
        var since = last > observed.Since ? last : observed.Since;
        var next = rule.Schedule == ScheduleKind.EveryMinutes
            ? since.AddMinutes(Math.Max(1, rule.EveryMinutes)) : BackupScheduler.NextScheduledTime(since, rule);
        return next.HasValue && next.Value.AddMinutes(15) <= now;
    }

    public List<DaySlot> Day(string vm, VmSettings? rule, DateTime day, DateTime now, DateTime? next, DateTime? running)
    {
        day = day.Date;
        var end = day.AddDays(1);
        var slots = new List<DaySlot>();
        var starts = new List<DateTime>();
        void Add(DateTime start, int duration, string state)
        {
            var left = (int)Math.Floor((start - day).TotalMinutes);
            var length = Math.Min(1440, left + duration) - Math.Max(0, left);
            if (length > 0) slots.Add(new(Math.Max(0, left), length, state, start.ToString("HH:mm")));
        }
        foreach (var r in For(vm).Where(r => r.Kind is not ("nas" or "ftp") && r.Start < end && r.Start.AddMinutes(r.Minutes) > day))
        {
            starts.Add(r.Start);
            Add(r.Start, r.Minutes, r.State);
        }
        var estimate = Estimate(vm);
        if (running.HasValue)
        {
            starts.Add(running.Value);
            Add(running.Value, Math.Max(estimate, (int)(now - running.Value).TotalMinutes + 1), "busy");
        }
        if (rule != null)
        {
            var since = Rules.TryGetValue(vm, out var observed) ? observed.Since : now;
            foreach (var planned in WorkspacePlan.Starts(rule, day, next))
            {
                if (planned < since || starts.Any(s => s >= planned && s < planned.AddMinutes(estimate))) continue;
                if (planned >= now || planned.AddMinutes(15) > now) Add(planned, estimate, "plan");
                else if (!starts.Any(s => s >= planned && s < (BackupScheduler.NextScheduledTime(planned, rule) ?? end)))
                    Add(planned, estimate, "missed");
            }
        }
        return slots.OrderBy(s => s.Start).ToList();
    }
}

internal static class WorkspacePlan
{
    internal static IEnumerable<DateTime> Starts(ScheduleSettings rule, DateTime day, DateTime? anchor = null)
    {
        day = day.Date;
        if (rule.Schedule == ScheduleKind.EveryMinutes)
        {
            if (anchor == null) yield break;
            var step = Math.Max(1, rule.EveryMinutes);
            var first = anchor.Value;
            if (first < day) first = first.AddMinutes(Math.Ceiling((day - first).TotalMinutes / step) * step);
            for (var t = first; t < day.AddDays(1); t = t.AddMinutes(step)) yield return t;
        }
        else if (rule.Schedule == ScheduleKind.Daily ||
            rule.Schedule == ScheduleKind.Weekly && rule.WeeklyDays.Contains((int)day.DayOfWeek))
            foreach (var minutes in rule.RunTimes()) yield return day.AddMinutes(minutes);
    }

    internal static void MarkConflicts(Dictionary<string, List<DaySlot>> rows)
    {
        DaySlot? longest = null;
        foreach (var slot in rows.Values.SelectMany(x => x).Where(x => x.State is "plan" or "busy").OrderBy(x => x.Start))
        {
            if (longest != null && longest.Start + longest.Length > slot.Start)
                longest.Conflict = slot.Conflict = true;
            if (longest == null || slot.Start + slot.Length > longest.Start + longest.Length) longest = slot;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out long available, out long total, out long free);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool LogonUser(string user, string? domain, string password, int type, int provider,
        out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

    private static long? Available(string path) =>
        GetDiskFreeSpaceEx(path.TrimEnd('\\', '/') + "\\",
            out var bytes, out _, out _) && bytes >= 0 ? bytes : null;

    internal static long? NetworkAvailable(AppSettings s)
    {
        if (NetworkShare.UncRoot(s.NetworkPath).Length == 0) return null;
        if (string.IsNullOrEmpty(s.NetworkUser)) return Available(s.NetworkPath);
        // NEW_CREDENTIALS / WINNT50: isolated outbound identity; never disconnect a running copy.
        var parts = s.NetworkUser.Split('\\', 2);
        if (!LogonUser(parts[^1], parts.Length == 2 ? parts[0] : null, s.NetworkPassword, 9, 3, out var token))
            return null;
        using (token)
            return System.Security.Principal.WindowsIdentity.RunImpersonated(token, () => Available(s.NetworkPath));
    }

    internal static (bool Low, string Text, long? FreeBytes, long? NasBytes) Space(AppSettings s, long bytes, Func<string,long?>? available = null, Func<long?>? nasProbe = null)
    {
        bytes = Math.Max(0, bytes);
        var drives = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Add(string path)
        {
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root)) drives[root] = drives.GetValueOrDefault(root) + bytes;
        }
        Add(s.BackupRoot);
        if (s.Mode == CopyMode.HotExport && s.SpeedLimitMBps > 0)
            Add(string.IsNullOrWhiteSpace(s.ExportTempRoot) ? Path.GetTempPath() : s.ExportTempRoot);
        long? backupFree = null;
        var low = false;
        var lines = new List<string>();
        foreach (var (root, need) in drives)
        {
            long? free;
            try { free = available != null ? available(root) : Available(root); }
            catch { free = null; }
            if (string.Equals(root, Path.GetPathRoot(s.BackupRoot), StringComparison.OrdinalIgnoreCase)) backupFree = free;
            var reserve = (long)Math.Ceiling(need * 0.10);
            if (free < need + reserve) low = true;
            var left = free.HasValue ? "свободно " + ThrottledCopier.FormatBytes(free.Value) : "свободное место неизвестно";
            if (bytes == 0) { lines.Add($"{root.TrimEnd('\\')} {left}, размер копии неизвестен"); continue; }
            lines.Add($"{root.TrimEnd('\\')} {left}, нужно ≈ {ThrottledCopier.FormatBytes(need)} + 10% запаса");
        }
        long? nas = null;
        if (s.NetworkEnabled)
        {
            try { nas = nasProbe != null ? nasProbe() : available != null ? available(s.NetworkPath) : NetworkAvailable(s); }
            catch { nas = null; }
            var shortfall = nas < bytes * 1.1m;
            low |= shortfall;
            lines.Add("Сетевая папка: " + (nas.HasValue ? "свободно " + ThrottledCopier.FormatBytes(nas.Value)
                : "нет данных") + (shortfall ? " (мало места с учётом запаса 10%)" : ""));
        }
        return (low, (low ? "Возможно, не хватит места. " : "") + string.Join(" · ", lines), backupFree, nas);
    }
}
internal sealed class WorkspaceAlerts
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(12) };
    private readonly Dictionary<string, string> _last = new(StringComparer.OrdinalIgnoreCase);

    public static bool Valid(string text) => Uri.TryCreate(text, UriKind.Absolute, out var u)
        && u.Scheme == Uri.UriSchemeHttps && u.Host.Length != 0 && u.UserInfo.Length == 0;

    public void Update(AppSettings settings, NotifyIcon tray, string vm, string state)
    {
        if (state is not ("late" or "fail" or "ok")) return;
        if (_last.GetValueOrDefault(vm, "ok") == state) return;
        _last[vm] = state;
        var label = state switch { "late" => "Пропущена плановая копия", "fail" => "Ошибка задания или хранилища", _ => "Копирование снова работает" };
        if (settings.NotifyProblems)
            tray.ShowBalloonTip(6000, "ГиперВ Резерв · " + vm, label, state == "ok" ? ToolTipIcon.Info : ToolTipIcon.Warning);
        if (!string.IsNullOrEmpty(settings.AlertUrlProtected))
        {
            var url = Dpapi.Unprotect(settings.AlertUrlProtected);
            if (Valid(url)) _ = SendAsync(url, vm, state);
        }
    }

    private static async Task SendAsync(string url, string vm, string state)
    {
        try
        {
            using var reply = await Client.PostAsJsonAsync(url, new { vm, state, at = DateTimeOffset.Now });
            if (!reply.IsSuccessStatusCode) AppLog.Warn($"Webhook вернул HTTP {(int)reply.StatusCode}.");
        }
        catch (Exception) { AppLog.Warn("Не удалось доставить уведомление на webhook."); }
    }
}
