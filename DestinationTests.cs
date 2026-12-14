namespace HvBackup;

internal static class DestinationTests
{
    public static void Run(Action<string, bool> check)
    {
        using var scope = DestinationStore.UseTestDirectory();
        var root = Directory.CreateTempSubdirectory("hv-delivery-");
        try { Task.Run(() => CheckAsync(root.FullName, check)).GetAwaiter().GetResult(); }
        catch (Exception ex) { check("Проверка хранилищ: " + ex.Message, false); }
        finally { root.Delete(true); }
    }

    private static async Task CheckAsync(string root, Action<string, bool> check)
    {
        const string vm = "VM";
        var local = Path.Combine(root, "local");
        var vmRoot = Directory.CreateDirectory(Path.Combine(local, vm)).FullName;
        await using var server = new MiniFtpServer(Path.Combine(root, "remote"));
        var settings = new AppSettings
        {
            BackupRoot = local, FtpHost = "127.0.0.1", FtpPort = server.Port, SpeedLimitMBps = 0,
            KeepCopies = 1, KeepLocalCopy = false
        };
        var rule = new VmSettings { FtpEnabled = true, NetworkEnabled = true, NetworkPath = "invalid" };
        settings.SetPerVm(vm, rule);
        var ct = CancellationToken.None;
        var remote = Path.Combine(server.Root, "backup", vm);
        DestinationInfo Info(string kind) => DestinationStore.Snapshot(settings, vm).Single(d => d.Kind == kind);
        Task<BackupResult> Retry(string kind) => DestinationStore.RetryAsync(settings, vm, kind, _ => { }, _ => { }, ct);
        string MakeCopy(int day)
        {
            var path = Path.Combine(vmRoot, $"2026-02-{day:00}_12-00-00");
            var disks = Directory.CreateDirectory(Path.Combine(path, "Virtual Hard Disks"));
            File.WriteAllText(Path.Combine(disks.FullName, "VM.vhdx"), "test");
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(path, "Virtual Machines")).FullName, "VM.vmcx"), "config");
            File.WriteAllText(Path.Combine(path, "vm-info.json"), """{"vmName":"VM","mode":"HotExport"}""");
            return path;
        }
        async Task<BackupResult> Send(string folder)
        {
            var engine = new BackupEngine(settings.ForVm(vm), _ => { }, _ => { });
            var result = new BackupResult { Folder = folder };
            await engine.CompleteCopyAsync(new VmInfo { Name = vm }, result, ct);
            return result;
        }

        var versions = new[] { "2026-12-11_04-30-00", "2026-12-10_16-30-00", "2026-12-10_04-30-00" };
        check("Прогноз учитывает добавление одной версии и закреплённые копии",
            DestinationStore.Forecast(versions, 2, _ => false).Contains("11.12.2026 04:30") &&
            DestinationStore.Forecast(versions, 2, n => n == versions[2]).Contains("10.12.2026 04:30"));
        check("Неизвестное число копий отличается от нуля", Info("ftp") is { Enabled: true, Count: null, Checked: null }
            && Info("disk").Count == 0);
        server.RejectUploadName = "VM.vhdx";
        var first = MakeCopy(1);
        var result = await Send(first);
        check("Две неудачные доставки сохраняют источник и отдельные повторы", !result.Ok &&
            Info("disk") is { Enabled: true, Count: 1 } && Info("nas").CanRetry &&
            Info("ftp") is { CanRetry: true, Error.Length: > 0, Checked: not null });
        rule.FtpRemoteDir = "/changed";
        check("Смена каталога не перенаправляет старую копию", !Info("ftp").CanRetry &&
            !(await Retry("ftp")).Ok && !Directory.Exists(Path.Combine(server.Root, "changed")));
        rule.FtpRemoteDir = "";
        rule.FtpEnabled = false;
        check("Отключённое назначение нельзя повторить", Info("ftp") is { Enabled: false, CanRetry: false }
            && !(await Retry("ftp")).Ok);
        rule.FtpEnabled = true;
        await DestinationStore.RefreshAsync(settings, vm, ct);
        check("Перечитывание пустого каталога не теряет ожидающую отправку",
            Info("ftp") is { Count: 0, CanRetry: true });
        server.RejectUploadName = null;
        var source = Path.Combine(first, "Virtual Hard Disks", "VM.vhdx");
        File.WriteAllText(source, "bad!");
        check("До повтора сверяются контрольные суммы", !(await Retry("ftp")).Ok &&
            !Directory.Exists(Path.Combine(remote, Path.GetFileName(first))));
        File.WriteAllText(source, "test");
        result = await Retry("ftp");
        check("Повтор FTP не затрагивает ошибку сети или локальную копию", result.Ok && Directory.Exists(first)
            && Info("nas").CanRetry && Info("ftp") is { Count: 1, CanRetry: false, Error.Length: 0 }
            && Info("ftp").Last == new DateTime(2026, 2, 1, 12, 0, 0) && !(await Retry("ftp")).Ok);

        // Имитируем остановку между публикацией каталога FTP и записью квитанции.
        rule.NetworkEnabled = false;
        DestinationStore.Begin(settings.ForVm(vm), vm, first);
        server.RejectUploadName = "VM.vhdx";
        var deliveredDisk = Path.Combine(remote, Path.GetFileName(first), "Virtual Hard Disks", "VM.vhdx");
        File.WriteAllText(deliveredDisk, "bad!");
        check("FTP не принимает повреждённый файл прежнего размера за доставленный",
            !(await Retry("ftp")).Ok && File.Exists(source) && Info("ftp").CanRetry);
        File.WriteAllText(deliveredDisk, "test");
        check("После перезапуска уже доставленная копия не загружается второй раз",
            (await Retry("ftp")).Ok && Directory.GetDirectories(remote).Length == 1);
        server.RejectUploadName = null;
        var pinned = MakeCopy(2);
        CopySafety.SetPin(pinned, null);
        var third = MakeCopy(3);
        check("Ротация пропускает защищённые и ожидающие отправки копии",
            BackupEngine.Rotate(vmRoot, 1, vm) == 0 && Directory.Exists(first) && Directory.Exists(pinned));
        var remoteFirst = Path.Combine(remote, Path.GetFileName(first));
        CopySafety.SetPin(remoteFirst, null);
        server.HideDotFiles = true;
        result = await Send(third);
        check("Ротация FTP учитывает защиту, счётчик соответствует каталогу",
            result.Ok && !Directory.Exists(third) && Directory.Exists(remoteFirst) && Info("ftp").Count == 2);
        server.RejectUploadName = "VM.vhdx";
        var fourth = MakeCopy(4);
        result = await Send(fourth);
        check("Ошибка новой передачи сохраняет предыдущее число копий",
            !result.Ok && Info("ftp") is { Count: 2, CanRetry: true, Error.Length: > 0 });
        server.RejectUploadName = null;
        using (DestinationStore.Acquire(vm))
            check("Блокировка ВМ исключает одновременные повторы", !(await Retry("ftp")).Ok);
        var cancelled = await DestinationStore.RetryAsync(settings, vm, "ftp", _ => { }, _ => { }, new(true));
        check("После отмены источник сохранён", cancelled.Cancelled && Directory.Exists(fourth) && Info("ftp").CanRetry);
        result = await Retry("ftp");
        check("После последнего повтора действует правило хранения", result.Ok && !Directory.Exists(fourth) &&
            Info("ftp") is { Count: 2, CanRetry: false } && Directory.Exists(remoteFirst) &&
            !Directory.Exists(Path.Combine(remote, Path.GetFileName(third))));
        check("Явная отмена снимает только ожидание отправки и оставляет файлы",
            DestinationStore.IsPending(vm, first) && DestinationStore.CancelPending(vm, first) &&
            !DestinationStore.IsPending(vm, first) && File.Exists(source));
        using var ftp = FtpClient.FromSettings(settings.ForVm(vm));
        await ftp.ConnectAsync();
        try { await ftp.DeleteDirectoryAsync(BackupEngine.FtpVmPath(settings.ForVm(vm), vm) + "/" + Path.GetFileName(first), backupRoot: true); }
        catch (InvalidDataException) { }
        check("FTP повторно проверяет защиту перед удалением", File.Exists(deliveredDisk));
        var destination = Path.Combine(root, "download");
        var remotePath = BackupEngine.FtpVmPath(settings.ForVm(vm), vm) + "/" + Path.GetFileName(first);
        await ftp.DownloadCopyAsync(remotePath, destination, ct);
        check("Загрузка с FTP проверяет состав и SHA-256",
            File.ReadAllText(Path.Combine(destination, "Virtual Hard Disks", "VM.vhdx")) == "test");
        File.WriteAllText(Path.Combine(remoteFirst, "Virtual Hard Disks", "VM.vhdx"), "bad!");
        try { await ftp.DownloadCopyAsync(remotePath, destination + "-broken", ct); }
        catch (InvalidDataException) { }
        check("Битая загрузка не публикуется", !Directory.Exists(destination + "-broken") &&
            !Directory.EnumerateDirectories(root, "*.partial-*").Any());
    }
}
