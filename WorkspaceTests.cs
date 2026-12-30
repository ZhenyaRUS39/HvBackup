namespace HvBackup;

internal static class WorkspaceTests
{
    internal static void Run(Action<string, bool> check)
    {
        foreach (var name in new[] { "HvBackup.Windows.pdf", "HvBackup.HomeAssistant.pdf" })
        {
            using var pdf = typeof(WorkspaceTests).Assembly.GetManifestResourceStream(name);
            using var reader = pdf == null ? null : new BinaryReader(pdf);
            check("Встроенная инструкция " + name, reader != null && reader.ReadBytes(5).AsSpan().SequenceEqual("%PDF-"u8));
        }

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
        eff.NetworkEnabled = true;
        eff.NetworkPath = @"\\nas\backups\team";
        var net = WorkspacePlan.Space(eff, 100, path => path == eff.NetworkPath ? 90 : 500);
        check("Место на сетевой папке независимо от локального", net.Low && net.NasBytes == 90 && net.FreeBytes == 500);
        check("Нет доступа к NAS — нет подстановки локального диска",
            WorkspacePlan.Space(eff, 100, path => path == eff.NetworkPath ? null : 500).NasBytes == null);
        check("До первой копии место тоже известно", WorkspacePlan.Space(eff, 0, _ => 300).NasBytes == 300);
        eff.NetworkEnabled = false;
        check("Уведомления принимают только HTTPS без реквизитов в адресе",
            !WorkspaceAlerts.Valid("http://example.org") && WorkspaceAlerts.Valid("https://example.org/hook") &&
            !WorkspaceAlerts.Valid("https://user:pass@example.org"));
    }

    internal static void CheckForms(Action<string, bool> check)
    {
        static IEnumerable<Control> Children(Control root) =>
            root.Controls.Cast<Control>().SelectMany(child => Children(child).Prepend(child));

        Ui.Theme.Init();
        using var options = new SettingsForm(new AppSettings());
        options.SelectTab(4);
        check("Вкладка MQTT и отдельное разрешение команд", Children(options)
            .OfType<CheckBox>().Any(c => c.Text.Contains("запуск бэкапов по MQTT") && !c.Checked));
        check("Управление заданиями MQTT требует дополнительного разрешения", Children(options)
            .OfType<CheckBox>().Any(c => c.Text.Contains("Остановка, очередь и скорость") && !c.Checked && !c.Enabled));
        check("В настройках MQTT доступна легенда команд", Children(options)
            .OfType<Ui.RoundedButton>().Any(b => b.Text == "Команды и легенда"));
        check("Общий выключатель MQTT по умолчанию снят и проверка связи недоступна",
            Children(options).OfType<CheckBox>().Any(c => c.Text == "Включить MQTT" && !c.Checked) &&
            Children(options).OfType<Ui.RoundedButton>().Any(b => b.Text == "Проверить связь" && !b.Enabled));
        var savedMqtt = new AppSettings { Mqtt = new MqttSettings
        {
            Host = "broker.test", Publish = true, AllowStart = true, Topic = "test/hv",
            Username = "user", PasswordProtected = Dpapi.Protect("test-password")
        } };
        using (var edit = new SettingsForm(savedMqtt))
        {
            edit.SelectTab(4);
            var master = Children(edit).OfType<CheckBox>().SingleOrDefault(c => c.Text == "Включить MQTT");
            var commands = Children(edit).OfType<CheckBox>().Single(c => c.Text.Contains("запуск бэкапов по MQTT"));
            if (master != null) master.Checked = false;
            check("При отключении MQTT команды заблокированы и выбор сохранён", !commands.Enabled && commands.Checked);
            edit.AcceptButton!.PerformClick();
            check("Сохранение выключает MQTT без потери адреса, пароля и режимов",
                savedMqtt.Mqtt is { Enabled: false, Host: "broker.test", Publish: true, AllowStart: true, Topic: "test/hv" }
                && Dpapi.Unprotect(savedMqtt.Mqtt.PasswordProtected) == "test-password");
        }
        using (var edit = new SettingsForm(savedMqtt))
        {
            edit.SelectTab(4);
            var master = Children(edit).OfType<CheckBox>().SingleOrDefault(c => c.Text == "Включить MQTT");
            if (master != null) master.Checked = true;
            edit.AcceptButton!.PerformClick();
            check("После включения MQTT прежние режимы снова доступны",
                master != null && savedMqtt.Mqtt is { Enabled: true, Publish: true, AllowStart: true });
        }
        using (var guide = new MqttGuideForm("дом/копии", true, true, ["VM-A", "База"], "База"))
        {
            var controls = Children(guide).ToList();
            var payload = controls.OfType<TextBox>().Single(t => t.AccessibleName == "Payload");
            var first = payload.Text;
            check("В MQTT выбрана ВМ из диспетчера и указан пользовательский топик",
                first.Contains("База") && controls.OfType<TextBox>().Any(t => t.Text == "дом/копии/command/start"));
            controls.OfType<Ui.RoundedButton>().Single(b => b.Text == "Новый запрос").PerformClick();
            check("Новый запрос MQTT меняет идентификатор для выбранной ВМ",
                payload.Text != first && payload.Text.Contains("База"));
            controls.OfType<ComboBox>().Single().SelectedItem = "VM-A";
            check("Команда MQTT обновляется при выборе другой ВМ", payload.Text.Contains("VM-A") && !payload.Text.Contains("База"));
            check("Легенда MQTT показывает все топики для текущего хоста",
                new[] { "ack", "events", "status", "availability", "command/start" }
                    .All(path => controls.OfType<TextBox>().Any(t => t.Text == "дом/копии/" + path)));
        }
        using (var empty = new MqttGuideForm("test", false, false, [], null))
            check("Нет фиктивной команды MQTT при пустом списке ВМ",
                Children(empty).OfType<TextBox>().Single(t => t.AccessibleName == "Payload").TextLength == 0 &&
                !Children(empty).OfType<Ui.RoundedButton>().Single(b => b.Text == "Копировать JSON").Enabled);
        using (var invalid = new MqttGuideForm("bad/+", true, true, ["VM-A"], "VM-A"))
            check("При ошибке в топике MQTT справка не предлагает копировать команду",
                Children(invalid).OfType<TextBox>().All(t => t.TextLength == 0));
        var mqtt = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            """{"Mqtt":{"Publish":true,"Host":"broker.test","Topic":"vm/hv1","AllowStart":false}}""")!;
        var clone = new AppSettings();
        clone.CopyFrom(mqtt);
        check("MQTT сохраняется при обновлении настроек", System.Text.Json.JsonSerializer.Serialize(clone).Contains("broker.test"));
        var settings = new AppSettings();
        settings.SetPerVm("VM-A", new VmSettings { KeepCopies = 3 });
        settings.SetPerVm("VM-B", new VmSettings { KeepCopies = 7 });
        using var editor = new VmSettingsForm(settings, "VM-B", ["VM-A", "VM-B", "VM-C"])
            { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-5000, -5000) };
        editor.Show();
        var fields = Children(editor).ToList();
        var vm = fields.OfType<ComboBox>().SingleOrDefault(c => c.AccessibleName == "Виртуальная машина");
        var keep = fields.OfType<NumericUpDown>().Single(c => c.AccessibleName == "Хранить копий");
        check("В правиле выбрана та же ВМ, что и в диспетчере", vm?.Text == "VM-B" && keep.Value == 7);
        if (vm != null) vm.SelectedItem = "VM-A";
        check("При смене ВМ открывается её собственный лимит", keep.Value == 3);
        var early = fields.OfType<CheckBox>().Single(c => c.Text.StartsWith("Удалять старые копии до"));
        check("Удаление до копирования выключено по умолчанию", !early.Checked);
        check("Можно настроить машину без сохранённого правила", vm?.Items.Contains("VM-C") == true);
        early.Checked = true;
        editor.AcceptButton!.PerformClick();
        check("Сохранение меняет только выбранную в окне ВМ",
            settings.ForVm("VM-A").DeleteBeforeBackup && !settings.ForVm("VM-B").DeleteBeforeBackup &&
            settings.ForVm("VM-B").KeepCopies == 7);

        foreach (var mode in Enum.GetValues<RecoveryMode>())
        {
            using var form = new RestoreForm(settings, mode: mode)
            {
                SkipHostPaths = true, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
                Location = new Point(-5000, -5000)
            };
            form.Show();
            form.ApplyPreviewData();
            var list = Children(form).OfType<Ui.IconListView>().Single();
            check($"Корзина в списке копий ({mode})", list.RowIcon != null && list.IconColumn > 0 &&
                list.IconColumn < list.Columns.Count);
            var icons = list.IconRects();
            check($"Корзина соответствует своей строке, даже когда выделена другая ({mode})",
                icons.Count >= 2 && ReferenceEquals(form.CopyAtTrash(new Point(icons[1].Left + 5, icons[1].Top + 5)),
                    list.Items[1].Tag) && form.CopyAtTrash(new Point(15, icons[1].Top + 5)) == null);
        }
    }
}
