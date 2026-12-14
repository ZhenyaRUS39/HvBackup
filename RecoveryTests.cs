namespace HvBackup;

internal static class RecoveryTests
{
    internal static void Run(Action<string, bool> check)
    {
        using var isolated = DestinationStore.UseTestDirectory();
        var root = Directory.CreateTempSubdirectory("hv-recovery-");
        try
        {
            var vm = Path.Combine(root.FullName, "VM");
            var folder = Path.Combine(vm, "2026-12-10_01-02-03");
            var disks = Directory.CreateDirectory(Path.Combine(folder, "Disks"));
            var file = Path.Combine(disks.FullName, "Система.vhdx");
            var meta = Path.Combine(folder, "vm-info.json");
            const string metadata = """
                {"vmName":"VM","topDiskFile":"Система.vhdx","generation":2,"memoryStartupBytes":1073741824,"processorCount":1,
                 "disks":[{"file":"Система.vhdx","sizeBytes":3,"isTop":true,"parentFile":""}]}
                """;
            File.WriteAllText(file, "abc");
            File.WriteAllText(meta, metadata);
            void Verify() => CopySafety.VerifyManifestAsync(folder, default).GetAwaiter().GetResult();
            void Create() => CopySafety.WriteManifestAsync(folder, default).GetAwaiter().GetResult();

            check("нет исходных сумм — нет положительного результата", Rejected(Verify));
            var manifest = Path.Combine(folder, CopySafety.ManifestFile);
            try { CopySafety.WriteManifestAsync(folder, new CancellationToken(true)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            check("отмена не публикует манифест", !File.Exists(manifest));
            Create();
            Verify();
            var original = File.ReadAllText(manifest);
            check("SHA-256 соответствует эталону для abc",
                original.Contains("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"));
            File.WriteAllText(file, "xyz");
            check("изменение без изменения длины обнаружено", Rejected(Verify));
            check("повторная запись не подменяет исходный хеш", Rejected(Create) && File.ReadAllText(manifest) == original);
            File.WriteAllText(file, "abc");
            var extra = Path.Combine(folder, "лишний.txt");
            File.WriteAllText(extra, "x");
            check("лишний файл выявлен", Rejected(Verify));
            File.Delete(extra);
            File.WriteAllText(manifest, original.Replace("Disks/", "../", StringComparison.Ordinal));
            check("путь вне копии не принимается", Rejected(Verify));
            File.WriteAllText(manifest, original);
            check("поиск из папки машины и из самой версии без дублей",
                RestoreEngine.ScanFolders([vm, folder]).Count == 1);
            CheckPartial(vm, check);
            var preview = RestoreEngine.Describe(folder);
            File.WriteAllText(extra, "x");
            check("изменившаяся после предпросмотра копия остаётся на месте",
                preview != null && !RestoreEngine.DeleteCopy(folder, preview: preview) && Directory.Exists(folder));
            File.Delete(extra);

            CopySafety.SetPin(folder, null);
            check("защита от ручного удаления", CopySafety.IsPinned(folder) && !RestoreEngine.DeleteCopy(folder));
            CopySafety.SetPin(folder, DateTimeOffset.UtcNow.AddDays(1));
            Verify();
            var next = Path.Combine(vm, "2026-12-11_01-02-03");
            var config = Directory.CreateDirectory(Path.Combine(next, "Virtual Machines"));
            File.WriteAllText(Path.Combine(config.FullName, "VM.vmcx"), "config");
            var drives = Directory.CreateDirectory(Path.Combine(next, "Virtual Hard Disks"));
            File.WriteAllText(Path.Combine(drives.FullName, "VM.vhdx"), "disk");
            File.WriteAllText(Path.Combine(next, "vm-info.json"), """{"vmName":"VM","mode":"HotExport"}""");
            check("ротация пропускает защищённую версию",
                BackupEngine.Rotate(vm, 1, "VM") == 0 && Directory.Exists(folder));
            var pin = Path.Combine(folder, CopySafety.PinFile);
            File.WriteAllText(pin, "!");
            check("повреждение маркера сохраняет защиту", CopySafety.IsPinned(folder));
            File.WriteAllText(pin, """{"untilUtc":"2000-01-01T00:00:00Z"}""");
            check("истёкший срок больше не блокирует очистку", !CopySafety.IsPinned(folder));
            CopySafety.ClearPin(folder);
            check("защита снимается отдельно от контрольных сумм", !File.Exists(pin) && File.ReadAllText(manifest) == original);
            RecoveryChecks.ValidateCheckpoint(folder, disks.GetFiles());
            File.WriteAllText(meta, metadata.Replace("\"parentFile\":\"\"", "\"parentFile\":\"Система.vhdx\""));
            check("цикл в цепочке обнаружен до обращения к Hyper-V",
                Rejected(() => RecoveryChecks.ValidateCheckpoint(folder, disks.GetFiles())));
            File.WriteAllText(meta, metadata);
            check("для пробы нельзя автоматически выбирать одну из двух вершин",
                Rejected(() => RecoveryChecks.SingleChain([new("base", ""), new("a", "base"), new("b", "base")])));
            var when = DateTimeOffset.UtcNow;
            new RecoveryCheckResult(when, true, "SHA").Save(folder, RecoveryCheck.Hash, root.FullName);
            new RecoveryCheckResult(when, false, "VHD").Save(folder, RecoveryCheck.Chain, root.FullName);
            check("результаты проверок хранятся раздельно с датой",
                RecoveryCheckResult.Read(folder, RecoveryCheck.Hash, root.FullName) is { Ok: true } result && result.When == when
                && RecoveryCheckResult.Read(folder, RecoveryCheck.Chain, root.FullName) is { Ok: false }
                && RecoveryCheckResult.Read(folder, RecoveryCheck.Boot, root.FullName) == null);
            var plan = RecoveryChecks.CheckpointScript(folder, Path.Combine(vm, "test"), "VM-2", false);
            check("план восстановления из метаданных работает без restore.ps1", Ps.CheckSyntax(plan).Ok &&
                !File.Exists(Path.Combine(folder, "restore.ps1")) && plan.Contains("Get-VMHardDiskDrive"));
            File.WriteAllText(manifest, "{}");
            check("замена манифеста сбрасывает результаты", RecoveryCheckResult.Read(folder, RecoveryCheck.Hash, root.FullName) == null);
            File.WriteAllText(manifest, original);
            var script = RecoveryChecks.BootScript;
            check("синтаксис сценариев проверки без запуска Hyper-V",
                Ps.CheckSyntax(RecoveryChecks.ReadLinks).Ok && Ps.CheckSyntax(script).Ok);
            var boot = script.IndexOf("Start-VM -VM", StringComparison.Ordinal);
            var disconnect = script.IndexOf("Remove-VMNetworkAdapter", StringComparison.Ordinal);
            var assert = script.IndexOf(").Count -ne 0", StringComparison.Ordinal);
            check("новая ВМ проверяется до загрузки, сеть удаляется до запуска",
                disconnect > 0 && assert > disconnect && boot > assert && script.Contains("$before.Id")
                && script.Contains("$plan.sourceId") && !script.Contains("restore.ps1") && !script.Contains("Remove-VM -"));
        }
        finally { root.Delete(true); }
    }

    private static void CheckPartial(string vm, Action<string, bool> check)
    {
        var dir = Path.Combine(vm, "2026-12-09_00-00-00.partial-123");
        Directory.CreateDirectory(Path.Combine(dir, "Disks"));
        check("незавершённая передача не предлагается для восстановления", RestoreEngine.Describe(dir) == null);
    }

    private static bool Rejected(Action action)
    {
        try { action(); return false; }
        catch (InvalidDataException) { return true; }
    }
}
