using System.Text.Json.Nodes;

namespace HvBackup.Mcp;

/// <summary>
/// Набор инструментов сервера: чтение состояния, копирование, удаление копий,
/// работа с расписанием и восстановление.
/// <para>
/// Один и тот же набор доступен и в MCP-режиме (stdio), и в REST-режиме
/// с документацией OpenAPI/Swagger.
/// </para>
/// </summary>
public static class ToolRegistry
{
    /// <summary>Все инструменты сервера.</summary>
    public static IReadOnlyList<ToolDef> All { get; } = Build();

    public static ToolDef? Find(string name) =>
        All.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ToolDef> Build()
    {
        return new List<ToolDef>
        {
            ListVms(),
            ListBackups(),
            CreateBackup(),
            DeleteBackup(),
            DeleteAllBackups(),
            GetSchedule(),
            SetSchedule(),
            RestoreBackup(),
            GetSettings(),
            UpdateSettings(),
            GetStatus(),
            GetLogs(),
            GetJob(),
            ListJobs()
        };
    }

    // ─────────────────────────────── Чтение ───────────────────────────────

    private static ToolDef ListVms() => new()
    {
        Name = "list_vms",
        Title = "Список виртуальных машин",
        Description =
            "Возвращает список виртуальных машин Hyper-V на этом компьютере: имя, состояние, " +
            "процессоры, память, диски, тип контрольной точки, сетевой коммутатор, расписание и флаг автобэкапа. " +
            "Нужны права администратора: без них Hyper-V недоступен и приходит понятная ошибка.",
        Method = "GET",
        Path = "/api/vms",
        Tag = "Виртуальные машины",
        Schema = Schema.Object(),
        Handler = (ctx, _, _) =>
        {
            var (ok, vms, err) = HyperV.ListVms();
            if (!ok) return Task.FromResult(ToolResult.Fail(HyperVFriendly(err)));

            var settings = ctx.ReloadSettings();
            var items = new JsonArray();
            foreach (var vm in vms)
            {
                items.Add(new JsonObject
                {
                    ["name"] = vm.Name,
                    ["enabled"] = settings.SelectedVms.Contains(vm.Name, StringComparer.OrdinalIgnoreCase),
                    ["schedule"] = settings.PerVmSettings(vm.Name) is { } rule ? ScheduleToJson(rule) : null,
                    ["id"] = vm.Id,
                    ["state"] = vm.State,
                    ["generation"] = vm.Generation,
                    ["processorCount"] = vm.ProcessorCount,
                    ["memoryBytes"] = vm.MemoryStartupBytes,
                    ["memoryText"] = vm.MemoryText,
                    ["checkpointType"] = vm.CheckpointType,
                    ["switchName"] = vm.SwitchName,
                    ["macAddress"] = vm.MacAddress,
                    ["diskSizeBytes"] = vm.DiskSizeBytes,
                    ["diskSizeText"] = vm.DiskSizeText,
                    ["disks"] = new JsonArray(Array.ConvertAll(vm.Disks.ToArray(), d => (JsonNode?)d))
                });
            }

            return Task.FromResult(ToolResult.Success(new JsonObject
            {
                ["count"] = vms.Count,
                ["vms"] = items
            }));
        }
    };

    private static ToolDef ListBackups() => new()
    {
        Name = "list_backups",
        Title = "Список резервных копий",
        Description =
            "Ищет копии в папках ВМ и в прежней папке копий и возвращает " +
            "список: имя машины, дату, тип (экспорт Hyper-V или контрольная точка), объём, папку и " +
            "описание консистентности. Необязательный параметр vm ограничивает список копиями одной машины. " +
            "Находятся и копии машин, которых больше нет в Hyper-V.",
        Method = "GET",
        Path = "/api/backups",
        Tag = "Копии",
        Query = new[] { "vm" },
        Schema = Schema.Object(
            ("vm", Schema.Str("Имя виртуальной машины — показывать только её копии (необязательно)."), false)),
        Handler = (ctx, args, _) =>
        {
            var settings = ctx.ReloadSettings();
            var copies = RestoreEngine.Scan(settings);
            var vm = Str(args, "vm");

            if (vm.Length > 0)
                copies = copies.Where(c => string.Equals(c.VmName, vm, StringComparison.OrdinalIgnoreCase)).ToList();

            return Task.FromResult(ToolResult.Success(new JsonObject
            {
                ["count"] = copies.Count,
                ["backups"] = new JsonArray(copies.Select(c => (JsonNode)CopyToJson(c)).ToArray())
            }));
        }
    };

    private static ToolDef CreateBackup() => new()
    {
        Name = "create_backup",
        Title = "Сделать резервную копию",
        Description =
            "Делает горячую резервную копию виртуальной машины — машина продолжает работать, " +
            "остановки нет. По умолчанию копирование идёт в фоне: возвращается идентификатор задания, " +
            "состояние которого смотрит инструмент get_job. Если задать wait=true, вызов дождётся " +
            "окончания копии (это может занять часы при большой машине). Нужны права администратора.",
        Method = "POST",
        Path = "/api/backups",
        Tag = "Копии",
        Schema = Schema.Object(
            ("vm", Schema.Str("Имя виртуальной машины для копирования."), true),
            ("wait", Schema.Bool("Ждать окончания копии (false — копировать в фоне)."), false)),
        Handler = async (ctx, args, ct) =>
        {
            var vm = Str(args, "vm");
            if (vm.Length == 0) return ToolResult.Fail("Не указано имя виртуальной машины (vm).");

            var wait = Bool(args, "wait");
            var settings = ctx.ReloadSettings();

            var job = ctx.Jobs.StartBackup(vm, settings);
            if (!wait)
            {
                return ToolResult.Success(new JsonObject
                {
                    ["jobId"] = job.Id,
                    ["status"] = job.StatusText,
                    ["vm"] = vm,
                    ["message"] = "Копирование запущено в фоне. Состояние — get_job."
                });
            }

            var result = await job.WaitAsync(ct).ConfigureAwait(false);
            return result.Ok
                ? ToolResult.Success(new JsonObject
                {
                    ["jobId"] = job.Id,
                    ["status"] = job.StatusText,
                    ["vm"] = vm,
                    ["folder"] = result.Folder,
                    ["bytes"] = result.Bytes,
                    ["sizeText"] = ThrottledCopier.FormatBytes(result.Bytes),
                    ["durationSeconds"] = Math.Round(result.Duration.TotalSeconds),
                    ["consistency"] = result.Consistency,
                    ["removedOldCopies"] = result.RemovedOld
                })
                : ToolResult.Fail(result.Error.Length > 0 ? result.Error : "Копирование не удалось.");
        }
    };

    private static ToolDef DeleteBackup() => new()
    {
        Name = "delete_backup",
        Title = "Удалить резервную копию",
        Description =
            "Удаляет конкретную резервную копию. Копию можно указать папкой (folder — точный путь, " +
            "его возвращает list_backups) либо парой «имя машины + дата копии» (vm и date в формате " +
            "ГГГГ-ММ-ДД_ЧЧ-ММ-СС). Действие необратимо.",
        Method = "DELETE",
        Path = "/api/backups",
        Tag = "Копии",
        Schema = Schema.Object(
            ("folder", Schema.Str("Папка копии (точный путь)."), false),
            ("vm", Schema.Str("Имя машины — вместе с параметром date."), false),
            ("date", Schema.Str("Дата копии в формате ГГГГ-ММ-ДД_ЧЧ-ММ-СС."), false)),
        Handler = (ctx, args, _) =>
        {
            var settings = ctx.ReloadSettings();
            var folder = Str(args, "folder");
            var vm = Str(args, "vm");
            var date = Str(args, "date");

            if (folder.Length == 0 && (vm.Length == 0 || date.Length == 0))
                return Task.FromResult(ToolResult.Fail(
                    "Укажите папку копии (folder) либо имя машины (vm) и дату копии (date)."));

            if (folder.Length == 0)
            {
                var copies = RestoreEngine.Scan(settings)
                    .Where(c => string.Equals(c.VmName, vm, StringComparison.OrdinalIgnoreCase))
                    .Where(c => c.Created.ToString("yyyy-MM-dd_HH-mm-ss").Equals(date, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (copies.Count == 0)
                    return Task.FromResult(ToolResult.Fail($"Копия не найдена: {vm}, {date}."));
                folder = copies[0].Folder;
            }

            var removed = RestoreEngine.DeleteCopy(folder, msg => ctx.Log(msg));
            return Task.FromResult(removed
                ? ToolResult.Success(new JsonObject { ["deleted"] = true, ["folder"] = folder })
                : ToolResult.Fail("Не удалось удалить копию: " + folder));
        }
    };

    private static ToolDef DeleteAllBackups() => new()
    {
        Name = "delete_all_backups",
        Title = "Удалить все копии виртуальной машины",
        Description =
            "Удаляет все найденные копии указанной виртуальной машины (либо все копии, если vm не задан — " +
            "тогда нужно указать all=true). Действие необратимо.",
        Method = "DELETE",
        Path = "/api/backups/all",
        Tag = "Копии",
        Schema = Schema.Object(
            ("vm", Schema.Str("Имя виртуальной машины, чьи копии удалить."), false),
            ("all", Schema.Bool("Удалить вообще все копии, независимо от машины."), false)),
        Handler = (ctx, args, _) =>
        {
            var settings = ctx.ReloadSettings();
            var vm = Str(args, "vm");
            var all = Bool(args, "all");

            if (vm.Length == 0 && !all)
                return Task.FromResult(ToolResult.Fail("Укажите имя машины (vm) или all=true."));

            var copies = RestoreEngine.Scan(settings);
            if (vm.Length > 0)
                copies = copies.Where(c => string.Equals(c.VmName, vm, StringComparison.OrdinalIgnoreCase)).ToList();

            var deleted = 0;
            var failed = new JsonArray();
            foreach (var copy in copies)
                if (RestoreEngine.DeleteCopy(copy.Folder, msg => ctx.Log(msg))) deleted++;
                else failed.Add(copy.Folder);

            return Task.FromResult(ToolResult.Success(new JsonObject
            {
                ["deleted"] = deleted,
                ["failed"] = failed.Count,
                ["failedFolders"] = failed
            }));
        }
    };

    // ─────────────────────────────── Расписание ───────────────────────────────

    private static ToolDef GetSchedule() => new()
    {
        Name = "get_schedule",
        Title = "Показать расписание копирования",
        Description =
            "Возвращает расписание и флаг автобэкапа одной ВМ (vm) или список всех правил (rules). " +
            "Если у машины нет правила, schedule равен null. Для daily и weekly доступны два времени запуска.",
        Method = "GET",
        Path = "/api/schedule",
        Tag = "Расписание",
        Query = new[] { "vm" },
        Schema = Schema.Object(
            ("vm", Schema.Str("Имя виртуальной машины. Без имени выдаются все расписания."), false)),
        Handler = (ctx, args, _) => ReadRules(ctx, args, includeSettings: false)
    };

    private static ToolDef SetSchedule() => new()
    {
        Name = "set_schedule",
        Title = "Изменить расписание копирования ВМ",
        Description =
            "Меняет расписание одной ВМ. Ежедневно (daily) и по дням недели (weekly) можно задать " +
            "второй запуск в те же дни. Также доступны интервал (every_minutes) и отключение расписания (disabled). " +
            "Без enabled состояние автобэкапа не меняется. Для новой ВМ укажите enabled=true, чтобы включить его.",
        Method = "PUT",
        Path = "/api/schedule",
        Tag = "Расписание",
        Schema = Schema.Object(
            ("vm", Schema.Str("Имя виртуальной машины."), true),
            ("kind", Schema.Enum("Вид расписания.", new[] { "daily", "weekly", "every_minutes", "disabled" }), true),
            ("enabled", Schema.Bool("Включить или выключить автобэкап этой ВМ.", null), false),
            ("hour", Schema.Int("Час запуска (0-23).", null, 0, 23), false),
            ("minute", Schema.Int("Минута запуска (0-59).", null, 0, 59), false),
            ("secondTime", Schema.Str("Второй запуск в формате HH:mm, например 19:30. Пустая строка отменяет его."), false),
            ("everyMinutes", Schema.Int("Интервал в минутах для вида every_minutes.", null, 1, 43200), false),
            ("weeklyDay", Schema.Int("Один день недели. 0 — воскресенье, 6 — суббота.", null, 0, 6), false),
            ("weeklyDays", new JsonObject
            {
                ["type"] = "array", ["minItems"] = 1,
                ["items"] = Schema.Int("День недели", null, 0, 6),
                ["description"] = "Дни запуска, например [1, 3, 5] для пн, ср, пт. Имеет приоритет над weeklyDay."
            }, false)),
        Handler = (ctx, args, _) =>
        {
            if (ValidateRuleArgs("set_schedule", args) is { } error)
                return Task.FromResult(ToolResult.Fail(error));
            var vm = Str(args, "vm").Trim();
            if (vm.Length == 0) return Task.FromResult(ToolResult.Fail("Укажите имя виртуальной машины (vm)."));
            if (!TryParseKind(Str(args, "kind"), out var kind))
                return Task.FromResult(ToolResult.Fail("Укажите kind: disabled, daily, every_minutes или weekly."));

            var settings = ctx.ReloadSettings();
            var rule = settings.CreateRule(vm);
            rule.Schedule = kind;
            rule.Hour = args["hour"]?.GetValue<int>() ?? rule.Hour;
            rule.Minute = args["minute"]?.GetValue<int>() ?? rule.Minute;
            rule.EveryMinutes = args["everyMinutes"]?.GetValue<int>() ?? rule.EveryMinutes;
            if (args["weeklyDays"] is JsonArray days)
            {
                if (days.Count == 0 || days.Any(node => node is not JsonValue value ||
                    !value.TryGetValue<int>(out var day) || day is < 0 or > 6))
                    return Task.FromResult(ToolResult.Fail("Укажите в weeklyDays хотя бы один день недели, целые числа от 0 до 6."));
                rule.WeeklyDays = days.Select(day => day!.GetValue<int>()).ToArray();
            }
            else if (args["weeklyDay"] is { } day)
                rule.WeeklyDays = [day.GetValue<int>()];
            if (kind == ScheduleKind.Weekly && rule.WeeklyDays.Count == 0)
                return Task.FromResult(ToolResult.Fail("Выберите хотя бы один день недели."));

            if (args["secondTime"] is { } second)
            {
                var text = second.GetValue<string>();
                if (text.Length == 0)
                    rule.SecondRunMinutes = null;
                else if (kind is not (ScheduleKind.Daily or ScheduleKind.Weekly))
                    return Task.FromResult(ToolResult.Fail("Второй запуск доступен только для daily и weekly."));
                else if (TimeSpan.TryParseExact(text, @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture, out var time))
                    rule.SecondRunMinutes = (int)time.TotalMinutes;
                else
                    return Task.FromResult(ToolResult.Fail("Укажите secondTime в формате HH:mm или пустую строку."));
            }
            if (kind is not (ScheduleKind.Daily or ScheduleKind.Weekly))
                rule.SecondRunMinutes = null;
            if (rule.SecondRunMinutes == rule.Hour * 60 + rule.Minute)
                return Task.FromResult(ToolResult.Fail("Время первого и второго запуска должно различаться."));

            SaveRule(ctx, settings, vm, rule, args);
            return Task.FromResult(ToolResult.Success(RuleToJson(settings, vm, includeSettings: false)));
        }
    };

    // ─────────────────────────────── Восстановление ───────────────────────────────

    private static ToolDef RestoreBackup() => new()
    {
        Name = "restore_backup",
        Title = "Восстановить виртуальную машину из копии",
        Description =
            "Восстанавливает виртуальную машину из найденной копии средствами Hyper-V. Копию задают " +
            "папкой (folder, её возвращает list_backups). Имя новой машины — vmName (если не указать, " +
            "возьмётся имя из копии). destination — папка, куда развернуть машину; внутри неё программа " +
            "сама разложит диски и конфигурацию. generateNewId создаёт машину с новым идентификатором " +
            "(исходная ВМ может остаться на месте). Нужны права администратора.",
        Method = "POST",
        Path = "/api/restore",
        Tag = "Восстановление",
        Schema = Schema.Object(
            ("folder", Schema.Str("Папка копии, из которой восстанавливаем."), true),
            ("vmName", Schema.Str("Имя восстанавливаемой машины (необязательно)."), false),
            ("destination", Schema.Str("Папка для восстановления (необязательно)."), false),
            ("generateNewId", Schema.Bool("Создать машину с новым идентификатором."), false),
            ("start", Schema.Bool("Запустить машину после восстановления."), false)),
        Handler = async (ctx, args, ct) =>
        {
            var folder = Str(args, "folder");
            if (folder.Length == 0) return ToolResult.Fail("Не указана папка копии (folder).");

            var settings = ctx.ReloadSettings();
            var copies = RestoreEngine.Scan(settings);
            var copy = copies.FirstOrDefault(c => string.Equals(c.Folder, folder, StringComparison.OrdinalIgnoreCase));
            if (copy == null)
                return ToolResult.Fail("Копия не найдена: " + folder + ". Посмотрите список list_backups.");

            var name = Str(args, "vmName");
            if (name.Length == 0) name = copy.VmName;

            var destination = Str(args, "destination");
            if (destination.Length == 0)
            {
                var (okPaths, _, hostVhdPath, _) = await Task.Run(() => HyperV.GetHostPaths()).ConfigureAwait(false);
                if (!okPaths || hostVhdPath.Length == 0)
                    return ToolResult.Fail(
                        "Не удалось узнать папку дисков Hyper-V. Укажите destination вручную " +
                        "и запустите сервер от имени администратора.");

                destination = Path.Combine(hostVhdPath, "HvRestore", BackupEngine.SafeName(name));
            }

            destination = RestoreEngine.UniqueFolder(destination);
            var (vhdPath, vmPath) = RestoreEngine.SplitDestination(destination, copy.IsExport);

            var options = new RestoreOptions
            {
                VmName = name,
                VhdPath = vhdPath,
                VmPath = vmPath,
                GenerateNewId = Bool(args, "generateNewId", true),
                StartAfter = Bool(args, "start")
            };

            var result = await RestoreEngine
                .RestoreAsync(copy, options, msg => ctx.Log(msg), null, ct)
                .ConfigureAwait(false);

            return result.Ok
                ? ToolResult.Success(new JsonObject
                {
                    ["vmName"] = result.VmName,
                    ["vmId"] = result.VmId,
                    ["destination"] = destination,
                    ["kind"] = copy.KindText
                })
                : ToolResult.Fail(result.Error);
        }
    };

    // ─────────────────────────────── Настройки и состояние ───────────────────────────────

    private static ToolDef GetSettings() => new()
    {
        Name = "get_settings",
        Title = "Показать настройки программы или правило ВМ",
        Description =
            "С параметром vm возвращает правило одной ВМ. Без vm показывает настройки программы, " +
            "параметры подключений без паролей и список правил (rules) с флагами автобэкапа.",
        Method = "GET",
        Path = "/api/settings",
        Tag = "Настройки",
        Query = new[] { "vm" },
        Schema = Schema.Object(
            ("vm", Schema.Str("Имя виртуальной машины, если нужно только её правило."), false)),
        Handler = (ctx, args, _) => ReadRules(ctx, args, includeSettings: true)
    };

    private static ToolDef UpdateSettings() => new()
    {
        Name = "update_settings",
        Title = "Изменить настройки программы или правило ВМ",
        Description =
            "С параметром vm меняет только указанные поля правила этой ВМ. Чтобы включить автобэкап, " +
            "укажите enabled=true. Время и дни задаются через set_schedule. Без vm можно изменить " +
            "только срок хранения журнала (logRetentionDays), отдельным запросом.",
        Method = "PUT",
        Path = "/api/settings",
        Tag = "Настройки",
        Schema = Schema.Object(
            ("vm", Schema.Str("Имя виртуальной машины. Обязательно при изменении её правила."), false),
            ("enabled", Schema.Bool("Включить или выключить автобэкап ВМ.", null), false),
            ("backupRoot", Schema.Str("Папка для копий ВМ."), false),
            ("keepCopies", Schema.Int("Сколько копий хранить для ВМ.", null, 1, 999), false),
            ("deleteBeforeBackup", Schema.Bool("Удалять старые версии до записи новой. При лимите 1 можно потерять последнюю копию.", null), false),
            ("speedLimitMBps", Schema.Int("Ограничение скорости копирования, МБ/с (0 — без ограничения).", null, 0, 100000), false),
            ("mode", Schema.Enum("Режим копирования.", new[] { "checkpoint_throttled", "vm_export", "hot_export" }), false),
            ("exportTempRoot", Schema.Str("Папка временного экспорта. Пустая строка — системная папка."), false),
            ("useProductionCheckpoint", Schema.Bool("Использовать контрольную точку Production.", null), false),
            ("runOnStart", Schema.Bool("Копировать ВМ при запуске программы.", null), false),
            ("keepLocalCopy", Schema.Bool("Сохранить локальную копию после отправки в сеть или на FTP.", null), false),
            ("networkEnabled", Schema.Bool("Передавать копии ВМ в сетевую папку.", null), false),
            ("networkPath", Schema.Str("Сетевая папка ВМ в формате UNC."), false),
            ("ftpEnabled", Schema.Bool("Передавать копии ВМ на настроенный FTP-сервер.", null), false),
            ("ftpRemoteDir", Schema.Str("Каталог этой ВМ на FTP-сервере."), false),
            ("logRetentionDays", Schema.Int("Срок хранения журнала в днях, без vm (0 — хранить всё).", null, 0, 3650), false)),
        Handler = (ctx, args, _) =>
        {
            if (ValidateRuleArgs("update_settings", args) is { } error)
                return Task.FromResult(ToolResult.Fail(error));
            var vm = Str(args, "vm").Trim();
            var changed = new JsonArray(args.Where(p => p.Key != "vm").Select(p => (JsonNode?)p.Key).ToArray());
            if (changed.Count == 0)
                return Task.FromResult(ToolResult.Fail("Не указано ни одно поле для изменения."));

            var settings = ctx.ReloadSettings();
            if (vm.Length == 0)
            {
                if (changed.Count != 1 || args["logRetentionDays"] == null)
                    return Task.FromResult(ToolResult.Fail("Для изменения правила укажите имя виртуальной машины (vm)."));
                settings.LogRetentionDays = args["logRetentionDays"]!.GetValue<int>();
                ctx.SaveSettings(settings);
            }
            else
            {
                if (args.ContainsKey("logRetentionDays"))
                    return Task.FromResult(ToolResult.Fail("Измените logRetentionDays отдельным запросом без vm."));
                var rule = settings.CreateRule(vm);
                if (args["mode"] is { } mode)
                {
                    if (!TryParseMode(mode.GetValue<string>(), out var parsed))
                        return Task.FromResult(ToolResult.Fail("Укажите mode: checkpoint_throttled, vm_export или hot_export."));
                    rule.Mode = parsed;
                }
                rule.BackupRoot = args["backupRoot"]?.GetValue<string>().Trim() ?? rule.BackupRoot;
                rule.KeepCopies = args["keepCopies"]?.GetValue<int>() ?? rule.KeepCopies;
                rule.DeleteBeforeBackup = args["deleteBeforeBackup"]?.GetValue<bool>() ?? rule.DeleteBeforeBackup;
                rule.SpeedLimitMBps = args["speedLimitMBps"]?.GetValue<int>() ?? rule.SpeedLimitMBps;
                rule.ExportTempRoot = args["exportTempRoot"]?.GetValue<string>().Trim() ?? rule.ExportTempRoot;
                rule.UseProductionCheckpoint = args["useProductionCheckpoint"]?.GetValue<bool>() ?? rule.UseProductionCheckpoint;
                rule.RunOnStart = args["runOnStart"]?.GetValue<bool>() ?? rule.RunOnStart;
                rule.KeepLocalCopy = args["keepLocalCopy"]?.GetValue<bool>() ?? rule.KeepLocalCopy;
                rule.NetworkEnabled = args["networkEnabled"]?.GetValue<bool>() ?? rule.NetworkEnabled;
                rule.NetworkPath = args["networkPath"]?.GetValue<string>().Trim() ?? rule.NetworkPath;
                rule.FtpEnabled = args["ftpEnabled"]?.GetValue<bool>() ?? rule.FtpEnabled;
                rule.FtpRemoteDir = args["ftpRemoteDir"]?.GetValue<string>().Trim() ?? rule.FtpRemoteDir;

                if (string.IsNullOrWhiteSpace(rule.BackupRoot))
                    return Task.FromResult(ToolResult.Fail("Укажите папку для копий ВМ (backupRoot)."));
                if (rule.NetworkEnabled == true && (args.ContainsKey("networkEnabled") || args.ContainsKey("networkPath")) &&
                    NetworkShare.UncRoot(rule.NetworkPath).Length == 0)
                    return Task.FromResult(ToolResult.Fail("Укажите сетевую папку ВМ (networkPath) в формате UNC."));
                if (args["ftpEnabled"]?.GetValue<bool>() == true && string.IsNullOrWhiteSpace(settings.FtpHost))
                    return Task.FromResult(ToolResult.Fail("Сначала задайте FTP-сервер в настройках подключений."));
                if (rule.FtpEnabled == true && (args.ContainsKey("ftpEnabled") || args.ContainsKey("ftpRemoteDir")) &&
                    string.IsNullOrWhiteSpace(rule.FtpRemoteDir))
                    return Task.FromResult(ToolResult.Fail("Укажите каталог ВМ на FTP-сервере (ftpRemoteDir)."));

                SaveRule(ctx, settings, vm, rule, args);
            }

            return Task.FromResult(ToolResult.Success(new JsonObject
            {
                ["changed"] = changed,
                ["settings"] = vm.Length == 0 ? SettingsToJson(settings) : RuleToJson(settings, vm, includeSettings: true)
            }));
        }
    };

    private static ToolDef GetStatus() => new()
    {
        Name = "get_status",
        Title = "Состояние программы и доступ к Hyper-V",
        Description =
            "Показывает, запущена ли программа, есть ли доступ к Hyper-V (без прав администратора " +
            "операции с Hyper-V работать не будут), где лежат настройки и копии, сколько копий найдено " +
            "и какие фоновые задания выполняются.",
        Method = "GET",
        Path = "/api/status",
        Tag = "Состояние",
        Schema = Schema.Object(),
        Handler = (ctx, _, _) =>
        {
            var settings = ctx.ReloadSettings();
            var (okAccess, accessError) = HyperV.CheckAccess();
            var copies = RestoreEngine.Scan(settings);

            return Task.FromResult(ToolResult.Success(new JsonObject
            {
                ["version"] = McpVersion.Value,
                ["elevated"] = IsElevated(),
                ["hyperVAvailable"] = okAccess,
                ["hyperVError"] = okAccess ? "" : HyperVFriendly(accessError),
                ["settingsPath"] = SettingsStore.SettingsPath,
                ["backupRoots"] = new JsonArray(settings.PerVm.Values.Select(rule => rule.BackupRoot)
                    .Prepend(settings.BackupRoot).Where(path => !string.IsNullOrWhiteSpace(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => (JsonNode?)path).ToArray()),
                ["copiesFound"] = copies.Count,
                ["runningJobs"] = ctx.Jobs.Count,
                ["note"] = okAccess
                    ? "Доступ к Hyper-V есть."
                    : "Операции с Hyper-V требуют запуска сервера от имени администратора."
            }));
        }
    };

    private static ToolDef GetLogs() => new()
    {
        Name = "get_logs",
        Title = "Показать журнал работы",
        Description =
            "Возвращает последние строки журнала программы (файл %ProgramData%\\HvBackup\\log-ГГГГ-ММ.txt). " +
            "Строки отдаются в порядке возрастания времени; по умолчанию — последние 100.",
        Method = "GET",
        Path = "/api/logs",
        Tag = "Журнал",
        Query = new[] { "lines" },
        Schema = Schema.Object(
            ("lines", Schema.Int("Сколько последних строк вернуть.", 100, 1, 5000), false)),
        Handler = (ctx, args, _) =>
        {
            var lines = Math.Clamp(Int(args, "lines", 100), 1, 5000);
            var file = Path.Combine(SettingsStore.DataDir, $"log-{DateTime.Now:yyyy-MM}.txt");

            var all = new List<string>();
            try
            {
                if (File.Exists(file))
                    all.AddRange(File.ReadAllLines(file));
            }
            catch (Exception ex)
            {
                return Task.FromResult(ToolResult.Fail("Не удалось прочитать журнал: " + ex.Message));
            }

            var tail = all.Skip(Math.Max(0, all.Count - lines)).ToList();
            return Task.FromResult(ToolResult.Success(new JsonObject
            {
                ["file"] = file,
                ["totalLines"] = all.Count,
                ["lines"] = new JsonArray(tail.Select(l => (JsonNode?)l).ToArray())
            }));
        }
    };

    private static ToolDef GetJob() => new()
    {
        Name = "get_job",
        Title = "Состояние фоновой операции",
        Description =
            "Возвращает состояние фонового задания (например, запущенной копии): текущая фаза, " +
            "сколько байтов скопировано, скорость, признак успеха и текст ошибки, если что-то пошло не так.",
        Method = "GET",
        Path = "/api/jobs/{jobId}",
        Tag = "Копии",
        Schema = Schema.Object(
            ("jobId", Schema.Str("Идентификатор задания (его вернул create_backup)."), true)),
        Handler = (ctx, args, _) =>
        {
            var id = Str(args, "jobId");
            var job = ctx.Jobs.Find(id);
            return Task.FromResult(job == null
                ? ToolResult.Fail("Задание не найдено: " + id)
                : ToolResult.Success(job.ToJson()));
        }
    };

    private static ToolDef ListJobs() => new()
    {
        Name = "list_jobs",
        Title = "Список фоновых операций",
        Description = "Возвращает список фоновых заданий сервера (запущенных копий) и их состояние.",
        Method = "GET",
        Path = "/api/jobs",
        Tag = "Копии",
        Schema = Schema.Object(),
        Handler = (ctx, _, _) =>
        {
            var items = new JsonArray();
            foreach (var job in ctx.Jobs.All) items.Add(job.ToJson());
            return Task.FromResult(ToolResult.Success(new JsonObject
            {
                ["count"] = items.Count,
                ["jobs"] = items
            }));
        }
    };

    // ─────────────────────────────── Помощники ───────────────────────────────

    public static bool TryParseKind(string text, out ScheduleKind kind)
    {
        switch (text.ToLowerInvariant())
        {
            case "disabled": kind = ScheduleKind.Disabled; return true;
            case "daily": kind = ScheduleKind.Daily; return true;
            case "every_minutes": kind = ScheduleKind.EveryMinutes; return true;
            case "weekly": kind = ScheduleKind.Weekly; return true;
            default: kind = ScheduleKind.Daily; return false;
        }
    }

    public static bool TryParseMode(string text, out CopyMode mode)
    {
        switch (text.ToLowerInvariant())
        {
            case "checkpoint_throttled": mode = CopyMode.CheckpointThrottled; return true;
            case "vm_export": mode = CopyMode.VmExport; return true;
            case "hot_export": mode = CopyMode.HotExport; return true;
            default: mode = CopyMode.HotExport; return false;
        }
    }

    private static JsonObject CopyToJson(BackupCopyInfo c) => new()
    {
        ["vmName"] = c.VmName,
        ["folder"] = c.Folder,
        ["created"] = c.Created == default ? "" : c.Created.ToString("yyyy-MM-dd HH:mm:ss"),
        ["createdStamp"] = c.Created == default ? "" : c.Created.ToString("yyyy-MM-dd_HH-mm-ss"),
        ["sizeBytes"] = c.SizeBytes,
        ["sizeText"] = c.SizeText,
        ["kind"] = c.Kind,
        ["kindText"] = c.KindText,
        ["consistency"] = c.Consistency
    };

    private static JsonObject ScheduleToJson(ScheduleSettings s)
    {
        return new JsonObject
        {
            ["kind"] = KindName(s.Schedule),
            ["hour"] = s.Hour,
            ["minute"] = s.Minute,
            ["secondTime"] = s.SecondRunMinutes is int time ? $"{time / 60:00}:{time % 60:00}" : "",
            ["everyMinutes"] = s.EveryMinutes,
            ["weeklyDay"] = s.WeeklyDay,
            ["weeklyDays"] = new JsonArray(s.WeeklyDays.Select(day => (JsonNode?)day).ToArray()),
            ["weekDayName"] = ScheduleText.DayFull(s.WeeklyDay),
            ["description"] = ScheduleText.Describe(s)
        };
    }

    public static string KindName(ScheduleKind kind) => kind switch
    {
        ScheduleKind.Disabled => "disabled",
        ScheduleKind.Daily => "daily",
        ScheduleKind.EveryMinutes => "every_minutes",
        ScheduleKind.Weekly => "weekly",
        _ => "disabled"
    };

    public static string ModeName(CopyMode mode) => mode switch
    {
        CopyMode.CheckpointThrottled => "checkpoint_throttled",
        CopyMode.VmExport => "vm_export",
        CopyMode.HotExport => "hot_export",
        _ => "hot_export"
    };

    private static Task<ToolResult> ReadRules(ToolContext ctx, JsonObject args, bool includeSettings)
    {
        if (ValidateRuleArgs(includeSettings ? "get_settings" : "get_schedule", args) is { } error)
            return Task.FromResult(ToolResult.Fail(error));
        var settings = ctx.ReloadSettings();
        var vm = Str(args, "vm").Trim();
        if (vm.Length > 0)
            return Task.FromResult(ToolResult.Success(RuleToJson(settings, vm, includeSettings)));

        var result = includeSettings
            ? SettingsToJson(settings)
            : new JsonObject { ["rules"] = RulesToJson(settings, includeSettings: false) };
        return Task.FromResult(ToolResult.Success(result));
    }

    private static void SaveRule(ToolContext ctx, AppSettings settings, string vm, VmSettings rule, JsonObject args)
    {
        settings.SetPerVm(vm, rule);
        if (args["enabled"] is { } enabled) settings.SetAutoBackup(vm, enabled.GetValue<bool>());
        ctx.SaveSettings(settings);
    }

    private static JsonArray RulesToJson(AppSettings settings, bool includeSettings) =>
        new(settings.PerVm.Keys.Select(vm => (JsonNode)RuleToJson(settings, vm, includeSettings)).ToArray());

    private static JsonObject RuleToJson(AppSettings settings, string vm, bool includeSettings)
    {
        var rule = settings.PerVmSettings(vm);
        var result = new JsonObject
        {
            ["vm"] = vm,
            ["enabled"] = settings.SelectedVms.Contains(vm, StringComparer.OrdinalIgnoreCase),
            ["schedule"] = rule == null ? null : ScheduleToJson(rule)
        };
        if (!includeSettings || rule == null) return result;

        var s = settings.ForVm(vm);
        result["backupRoot"] = s.BackupRoot;
        result["keepCopies"] = s.KeepCopies;
        result["deleteBeforeBackup"] = s.DeleteBeforeBackup;
        result["speedLimitMBps"] = s.SpeedLimitMBps;
        result["mode"] = ModeName(s.Mode);
        result["exportTempRoot"] = s.ExportTempRoot;
        result["useProductionCheckpoint"] = s.UseProductionCheckpoint;
        result["runOnStart"] = s.RunOnStart;
        result["keepLocalCopy"] = s.KeepLocalCopy;
        result["networkEnabled"] = s.NetworkEnabled;
        result["networkPath"] = s.NetworkPath;
        result["ftpEnabled"] = s.FtpEnabled;
        result["ftpRemoteDir"] = s.FtpRemoteDir;
        return result;
    }

    private static JsonObject SettingsToJson(AppSettings s) => new()
    {
        ["logRetentionDays"] = s.LogRetentionDays,
        ["minimizeToTray"] = s.MinimizeToTray,
        ["autoStart"] = s.AutoStart,
        ["mcpEnabled"] = s.McpEnabled,
        ["mcpPort"] = s.McpPort,
        ["networkUser"] = s.NetworkUser,
        ["ftpHost"] = s.FtpHost,
        ["ftpPort"] = s.FtpPort,
        ["ftpUser"] = s.FtpUser,
        ["ftpPassive"] = s.FtpPassive,
        ["ftpTlsMode"] = s.FtpTlsMode,
        ["ftpSkipCertificateValidation"] = s.FtpSkipCertificateValidation,
        ["rules"] = RulesToJson(s, includeSettings: true),
        ["settingsPath"] = SettingsStore.SettingsPath
    };

    // Оба транспорта передают аргументы без проверки по схеме. Ошибки в полях
    // правила нельзя молча заменять значениями по умолчанию или пропускать.
    private static string? ValidateRuleArgs(string toolName, JsonObject args)
    {
        var properties = Find(toolName)!.Schema["properties"]!.AsObject();
        foreach (var (key, node) in args)
        {
            if (properties[key] is not JsonObject schema)
                return $"Неизвестное поле {key}.";
            var valid = schema["type"]!.GetValue<string>() switch
            {
                "string" => node is JsonValue text && text.TryGetValue<string>(out _),
                "boolean" => node is JsonValue flag && flag.TryGetValue<bool>(out _),
                "integer" => node is JsonValue number && number.TryGetValue<int>(out var n) &&
                    n >= schema["minimum"]!.GetValue<int>() && n <= schema["maximum"]!.GetValue<int>(),
                "array" => node is JsonArray,
                _ => false
            };
            if (!valid) return $"Некорректное значение {key}. {schema["description"]}";
        }
        return args.ContainsKey("vm") && string.IsNullOrWhiteSpace(Str(args, "vm"))
            ? "Укажите непустое имя виртуальной машины (vm)." : null;
    }

    private static string Str(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return "";
        return node.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => node.GetValue<string>(),
            System.Text.Json.JsonValueKind.Number => node.ToJsonString(),
            System.Text.Json.JsonValueKind.True => "true",
            System.Text.Json.JsonValueKind.False => "false",
            _ => ""
        };
    }

    private static int Int(JsonObject args, string name, int fallback)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return fallback;
        try
        {
            if (node.GetValueKind() == System.Text.Json.JsonValueKind.Number) return node.GetValue<int>();
            if (int.TryParse(node.ToString(), out var parsed)) return parsed;
        }
        catch
        {
            // не число — берём значение по умолчанию
        }
        return fallback;
    }

    private static bool Bool(JsonObject args, string name, bool fallback = false)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node == null) return fallback;
        try
        {
            return node.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.True => true,
                System.Text.Json.JsonValueKind.False => false,
                System.Text.Json.JsonValueKind.String => bool.TryParse(node.GetValue<string>(), out var parsed) && parsed,
                System.Text.Json.JsonValueKind.Number => node.GetValue<int>() != 0,
                _ => fallback
            };
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>Понятный текст ошибки Hyper-V (в том числе про права администратора).</summary>
    internal static string HyperVFriendly(string error)
    {
        var text = (error ?? "").Trim();
        var low = text.ToLowerInvariant();

        if (low.Contains("access is denied") || low.Contains("нет разрешения") || low.Contains("не разрешено") ||
            low.Contains("accessdenied") || low.Contains("отказано в доступе"))
            return "Нет прав доступа к Hyper-V. Запустите сервер от имени администратора: " + Short(text);

        if (low.Contains("no hyper-v") || low.Contains("hyper-v не установлен"))
            return "Hyper-V не установлен на этом компьютере: " + Short(text);

        return Short(text);
    }

    private static string Short(string text) =>
        text.Length > 400 ? text[..400] + "…" : text;

    /// <summary>Запущена ли программа с правами администратора.</summary>
    internal static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
