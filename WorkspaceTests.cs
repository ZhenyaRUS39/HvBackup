namespace HvBackup;

internal static class WorkspaceTests
{
    internal static void Run(Action<string, bool> check)
    {
        var friday = new DateTime(2026, 12, 11);
        var rule = new VmSettings { Schedule = ScheduleKind.Weekly, WeeklyDays = [1,5],
            Hour = 16, Minute = 30, SecondRunMinutes = 270 };
        var times = WorkspacePlan.Starts(rule, friday).ToArray();
        check("Шкала — два упорядоченных запуска в пятницу", times.SequenceEqual([friday.AddMinutes(270), friday.AddMinutes(990)]));
        check("Шкала — выбранные дни соблюдаются", !WorkspacePlan.Starts(rule, friday.AddDays(1)).Any());
        var interval = new VmSettings { Schedule = ScheduleKind.EveryMinutes, EveryMinutes = 120 };
        check("Шкала — интервал от ближайшего запуска", WorkspacePlan.Starts(interval, friday, friday.AddMinutes(30)).Count() == 12);
        check("Шкала — интервал не выдумывает прошедшие запуски", WorkspacePlan.Starts(interval, friday, friday.AddHours(13)).First() == friday.AddHours(13));
        var schedule = new AppSettings { SelectedVms = ["interval"] };
        schedule.SetPerVm("interval", interval);
        using var scheduler = new BackupScheduler(schedule);
        scheduler.Recalculate(friday);
        scheduler.Recalculate(friday.AddHours(1));
        check("Изменение других настроек не сдвигает первый интервальный запуск",
            scheduler.NextRunFor("interval") == friday.AddHours(2));
        schedule.PerVmSettings("interval")!.EveryMinutes = 30;
        scheduler.Recalculate(friday.AddHours(1));
        check("Смена интервала пересчитывает срок", scheduler.NextRunFor("interval") == friday.AddMinutes(90));
        var queue = new BackupQueue();
        check("Очередь различает задания и повторы", queue.Add("VM","manual") && !queue.Add("vm","manual") &&
            queue.Add("VM","nas") && queue.Add("VM","ftp") && !queue.Add("VM","ftp"));
        var first = queue.Take();
        check("Очередь — FIFO и удаление только ожидающего задания", first?.Kind == "manual" &&
            !queue.Remove(first.Id) && queue.Remove(queue.Items[1].Id) && queue.Take()?.Kind == "nas" && queue.Take() == null);
        var planned = new Dictionary<string, List<DaySlot>> {
            ["A"] = [new(180, 30, "plan", "03:00"), new(600, 30, "plan", "10:00")],
            ["B"] = [new(209, 30, "plan", "03:29"), new(630, 30, "plan", "10:30")]
        };
        WorkspacePlan.MarkConflicts(planned);
        check("На шкале выделены обе стороны пересечения, примыкающие задания не конфликтуют",
            planned.Values.All(list => list[0].Conflict && !list[1].Conflict));
        var s = new AppSettings { SelectedVms = ["VM"] };
        s.SetPerVm("VM", rule);
        var past = new JobHistory();
        var now = friday.AddHours(12);
        past.Track(s, friday);
        check("Пропуск виден только после срока и льготного периода",
            past.IsLate("VM", rule, now) && !past.IsLate("VM", rule, friday.AddMinutes(272)));
        past.Runs.Add(new("VM", friday.AddMinutes(271), 23, "manual", "ok", 500, ""));
        check("Ручной запуск закрывает пропуск", !past.IsLate("VM", rule, now));
        var day = past.Day("VM", rule, friday, now, null, null);
        check("На шкале видны завершённое задание и будущий запуск", day.Count == 2 && day[0].State == "ok" && day[1].State == "plan");
        rule.Hour = 11;
        past.Track(s, now);
        check("Новое правило не создаёт ложные пропуски задним числом", !past.IsLate("VM", rule, now));
        var nightRule = new VmSettings { Schedule = ScheduleKind.Daily, Hour = 0, Minute = 10 };
        var night = new JobHistory();
        night.Runs.Add(new("VM", friday.AddMinutes(-10), 45, "manual", "ok", 90, ""));
        var overnight = night.Day("VM", nightRule, friday, now, null, null);
        check("Шкала учитывает продолжение копии после полуночи", overnight.Any(x => x.Start == 0 && x.Length == 35));
        var tmp = Path.Combine(Path.GetTempPath(), $"workspace-{Guid.NewGuid():N}");
        try
        {
            past.Save(tmp);
            var back = JobHistory.Load(tmp);
            check("История сохраняет результат и длительность", back.Runs.Count == 1 && back.Estimate("vm") == 23);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        var eff = new AppSettings { BackupRoot = @"D:\Copies", ExportTempRoot = @"D:\Temp", Mode = CopyMode.HotExport, SpeedLimitMBps = 20 };
        var space = WorkspacePlan.Space(eff, 100, _ => 180);
        check("Временный экспорт на том же диске требует места для двух экземпляров", space.Low && space.Text.Contains("200"));
        check("Проверка предупреждает, если нет десятипроцентного запаса", WorkspacePlan.Space(eff, 100, _ => 210).Low);
        eff.ExportTempRoot = @"E:\Temp";
        check("Место на разных дисках вычисляется независимо", !WorkspacePlan.Space(eff, 100, _ => 180).Low);
        check("Неизвестная ёмкость не приравнивается к нулю", !WorkspacePlan.Space(eff, 100, _ => null).Low);
        check("Уведомления принимают только HTTPS без реквизитов в адресе",
            !WorkspaceAlerts.Valid("http://example.org") && WorkspaceAlerts.Valid("https://example.org/hook") &&
            !WorkspaceAlerts.Valid("https://user:pass@example.org"));
    }
}
