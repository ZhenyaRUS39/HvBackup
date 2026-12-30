namespace HvBackup;

/// <summary>
/// Планировщик периодических копий.
/// <para>
/// Для каждой ВМ используется её собственное правило. Планировщик вычисляет, какие
/// машины «должны» запуститься, и передаёт их список в событие <see cref="Due"/>.
/// </para>
/// <para>
/// Время следующего запуска по каждой ВМ считается один раз и хранится.
/// Проверка «пора ли» сравнивает текущее время с <b>сохранённым</b> временем запуска,
/// а не с новым расчётом: новый расчёт всегда возвращает будущий момент
/// (иначе он «прыгал» бы назад), поэтому сравнение с ним никогда не срабатывало бы
/// и копирование по расписанию не запускалось.
/// </para>
/// </summary>
public sealed class BackupScheduler : IDisposable
{
    private readonly AppSettings _settings;
    private System.Windows.Forms.Timer? _timer;

    /// <summary>Время следующего запуска по каждой ВМ (null — запусков не будет).</summary>
    private readonly Dictionary<string, DateTime?> _nextByVm = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (int Minutes, DateTime? Last)> _intervals = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Машины, которым пора копироваться.</summary>
    public event Action<IReadOnlyList<string>>? Due;

    public BackupScheduler(AppSettings settings)
    {
        _settings = settings;
    }

    /// <summary>Ближайший запуск по любой из машин (null — запусков не будет).</summary>
    public DateTime? NextRun
    {
        get
        {
            DateTime? next = null;
            foreach (var value in _nextByVm.Values)
            {
                if (value is not { } v) continue;
                if (next is null || v < next) next = v;
            }
            return next;
        }
    }

    /// <summary>Время следующего запуска по конкретной ВМ (null — у этой ВМ автобэкапа нет).</summary>
    public DateTime? NextRunFor(string vmName) =>
        _nextByVm.TryGetValue(vmName, out var value) ? value : null;

    public void Start()
    {
        Recalculate();
        _timer?.Dispose();
        // Новые задания попадают в очередь даже во время копирования или восстановления.
        _timer = new System.Windows.Forms.Timer { Interval = 5000 };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>Пересчитать время следующих запусков (после изменения настроек или выполнения копии).</summary>
    public void Recalculate() => Recalculate(DateTime.Now);

    /// <summary>Пересчитать время запуска от указанного момента (для проверок и тестов).</summary>
    internal void Recalculate(DateTime now)
    {
        var names = _settings.SelectedVms.ToList();
        foreach (var stale in _nextByVm.Keys.Where(k => !names.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            _nextByVm.Remove(stale);
            _intervals.Remove(stale);
        }

        foreach (var vm in names) RecalculateFor(vm, now);
    }

    internal void RecalculateFor(string vm, DateTime now)
    {
        if (!_settings.SelectedVms.Contains(vm, StringComparer.OrdinalIgnoreCase))
        {
            _nextByVm.Remove(vm);
            _intervals.Remove(vm);
            return;
        }
        // Не отодвигаем уже назначенный интервал при сохранении прежнего правила.
        if (_settings.PerVmSettings(vm) is { Schedule: ScheduleKind.EveryMinutes } rule)
        {
            var signature = (rule.EveryMinutes, rule.LastRunUtc);
            if (_intervals.TryGetValue(vm, out var previous) && previous == signature && _nextByVm.ContainsKey(vm))
                return;
            _intervals[vm] = signature;
        }
        else _intervals.Remove(vm);
        _nextByVm[vm] = ComputeNextFor(now, vm);
    }

    private void Tick()
    {
        var due = CollectDue(DateTime.Now);
        if (due.Count == 0) return;

        var now = DateTime.Now;
        foreach (var vm in due)
        {
            var rule = _settings.PerVmSettings(vm);
            if (rule != null) rule.LastRunUtc = now.ToUniversalTime();
            if (rule?.Schedule == ScheduleKind.EveryMinutes) _intervals[vm] = (rule.EveryMinutes, rule.LastRunUtc);
            _nextByVm[vm] = ComputeNextFor(now, vm);
        }
        SettingsStore.Save(_settings);
        Due?.Invoke(due);
    }

    /// <summary>
    /// Машины, которым пора копироваться на момент <paramref name="now"/>.
    /// Сравнение идёт с сохранённым временем запуска — так условие срабатывает,
    /// когда подошёл час, и не срабатывает задним числом при каждом тике.
    /// </summary>
    internal List<string> CollectDue(DateTime now)
    {
        var due = new List<string>();

        foreach (var vm in _settings.SelectedVms.ToList())
        {
            if (!_nextByVm.TryGetValue(vm, out var stored))
            {
                // Время ещё не посчитано (например, машину только отметили галочкой).
                stored = ComputeNextFor(now, vm);
                _nextByVm[vm] = stored;
            }

            if (stored is not { } next) continue;   // расписание выключено
            if (now < next) continue;              // ещё рано
            if (next.Date < now.Date)
            {
                var effective = _settings.ForVm(vm);
                if (effective.Schedule == ScheduleKind.Weekly)
                {
                    // После сна запускаем пропущенную копию только в выбранный день
                    // и только когда подошло время сегодняшнего запуска.
                    stored = NextScheduledTime(now.Date.AddTicks(-1), effective);
                    _nextByVm[vm] = stored;
                    if (stored == null || now < stored) continue;
                }
            }
            due.Add(vm);
        }

        return due;
    }

    /// <summary>Без правила машина не участвует в плановом копировании.</summary>
    public DateTime? ComputeNextFor(DateTime now, string vmName)
    {
        var rule = _settings.PerVmSettings(vmName);
        return rule == null ? null : NextScheduledTime(now, rule);
    }

    public static DateTime? NextScheduledTime(DateTime now, ScheduleSettings rule)
    {
        if (rule.Schedule == ScheduleKind.EveryMinutes)
        {
            var last = (rule as VmSettings)?.LastRunUtc?.ToLocalTime();
            var next = last?.AddMinutes(rule.EveryMinutes);
            return next > now ? next : now.AddMinutes(rule.EveryMinutes);
        }
        if (rule.Schedule is not (ScheduleKind.Daily or ScheduleKind.Weekly)) return null;
        var times = rule.RunTimes();
        var days = rule.WeeklyDays;
        for (var offset = 0; offset <= 7; offset++)
        {
            var date = now.Date.AddDays(offset);
            if (rule.Schedule == ScheduleKind.Weekly && !days.Contains((int)date.DayOfWeek)) continue;
            foreach (var minutes in times)
            {
                var candidate = date.AddMinutes(minutes);
                if (candidate > now) return candidate;
            }
        }
        return null;
    }

    public void Dispose() => _timer?.Dispose();
}
