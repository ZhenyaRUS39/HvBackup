using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HvBackup;

internal enum RecoveryCheck { Hash, Chain, Boot }

/// <summary>Последние результаты хранятся на хосте, отдельно для каждого источника и версии.</summary>
internal sealed record RecoveryCheckResult(DateTimeOffset When, bool Ok, string Details)
{
    public string Summary => $"{(Ok ? "Пройдено" : "Не пройдено")} · {When.ToLocalTime():dd.MM.yy HH:mm}";

    private static string FilePath(string folder, RecoveryCheck kind, string? dataDir)
    {
        var id = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant();
        if (File.Exists(Path.Combine(folder, CopySafety.ManifestFile))) id += "|" + DestinationStore.Digest(folder);
        else if (File.Exists(Path.Combine(folder, "vm-info.json")))
        {
            var info = new FileInfo(Path.Combine(folder, "vm-info.json"));
            id += $"|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        return Path.Combine(dataDir ?? SettingsStore.DataDir, "checks", key + "." + kind + ".json");
    }

    internal static RecoveryCheckResult? Read(string folder, RecoveryCheck kind, string? dataDir = null)
    {
        try
        {
            var path = FilePath(folder, kind, dataDir);
            return File.Exists(path) && new FileInfo(path).Length <= 64 * 1024
                ? JsonSerializer.Deserialize<RecoveryCheckResult>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Не удалось прочитать результат проверки: " + ex.Message);
            return null;
        }
    }

    internal void Save(string folder, RecoveryCheck kind, string? dataDir = null)
    {
        var path = FilePath(folder, kind, dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CopySafety.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(this), true);
    }
}

/// <summary>Только чтение цепочек в копии. Пробный запуск использует свои диски и новую ВМ.</summary>
internal static class RecoveryChecks
{
    private sealed record DiskMeta(string File, string? ParentFile, long SizeBytes, bool IsTop,
        string? ControllerType, int ControllerNumber, int ControllerLocation);
    private sealed record VmMeta(string VmId, int Generation, long MemoryStartupBytes, int ProcessorCount,
        string? TopDiskFile, DiskMeta[]? Disks, string[]? SourceDiskPaths, string? SwitchName, string? MacAddress);
    internal sealed record Link(string Path, string Parent);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    // Значения путей поступают в PowerShell как данные, без подстановки в код.
    private static string Script(string body, object payload)
    {
        var json = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload));
        var script = "$plan = ConvertFrom-Json ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" +
            json + "')))\n" + body;
        if (script.Length > 10800)
            throw new InvalidOperationException("Слишком много путей для автоматической проверки. Проверьте диски в Hyper-V.");
        return script;
    }

    internal const string ReadLinks = """
        $links = @()
        foreach ($path in @($plan.paths)) {
            $disk = Get-VHD -Path $path -ErrorAction Stop
            if (!$disk -or $disk.Path -ne $path) { throw "Не удалось открыть диск $path" }
            $parent = [string]$disk.ParentPath
            if ($disk.VhdType -eq 'Differencing' -and !$parent) { throw "Нет родителя $path" }
            if ($parent -and @($plan.paths) -notcontains $parent) { throw "Родитель вне копии: $parent" }
            $links += [PSCustomObject]@{ Path=$path; Parent=$parent }
        }
        foreach ($path in @($plan.paths)) {
            if ((Test-VHD -Path $path -ErrorAction Stop) -ne $true) { throw "Test-VHD не пройден: $path" }
        }
        $__hv = @($links)
        """;

    internal static Link[] VerifyChains(BackupCopyInfo copy, CancellationToken ct)
    {
        var disks = CopySafety.Inventory(copy.Folder, ct).Values
            .Where(x => x.Extension.ToLowerInvariant() is ".vhd" or ".vhdx" or ".avhd" or ".avhdx")
            .ToArray();
        if (disks.Length == 0 || disks.Any(d => d.Length == 0))
            throw new InvalidDataException("Нет виртуальных дисков или найден пустой диск.");
        if (copy.HasManifest) CopySafety.CheckManifest(copy.Folder);
        if (!copy.IsExport) ValidateCheckpoint(copy.Folder, disks);
        else if (File.Exists(Path.Combine(copy.Folder, "vm-info.json")) &&
                 ReadMetadata(copy.Folder).SourceDiskPaths is { Length: > 0 } source &&
                 source.Any(path => !disks.Any(d => Names.Equals(d.Name, Path.GetFileName(path)))))
            throw new InvalidDataException("В экспорте нет одного из дисков, перечисленных в vm-info.json.");
        ct.ThrowIfCancellationRequested();
        var paths = disks.Select(f => f.FullName).ToArray();
        var (ok, links, error) = Ps.RunJson<Link[]>(Script(ReadLinks, new { paths }));
        ct.ThrowIfCancellationRequested();
        if (!ok || links == null) throw new InvalidOperationException("Проверка Get-VHD / Test-VHD не пройдена. " + error);
        if (links.Length != disks.Length || !new HashSet<string>(paths, Names).SetEquals(links.Select(x => x.Path)))
            throw new InvalidDataException("Получены неполные сведения о дисках.");
        if (!copy.IsExport) ValidateCheckpoint(copy.Folder, disks, links);
        return links;
    }

    private static VmMeta ReadMetadata(string folder)
    {
        var path = Path.Combine(folder, "vm-info.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024)
            throw new InvalidDataException("Требуется корректный vm-info.json.");
        return JsonSerializer.Deserialize<VmMeta>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidDataException("Некорректные метаданные ВМ.");
    }

    internal static void ValidateCheckpoint(string folder, FileInfo[] files, Link[]? actual = null)
    {
        ValidateDisks(folder, files, ReadMetadata(folder), actual);
    }

    internal static string CheckpointScript(string folder, string destination, string vmName, bool start)
    {
        var meta = ReadMetadata(folder);
        var files = CopySafety.Inventory(folder).Values.Where(f =>
            f.Extension.ToLowerInvariant() is ".vhd" or ".vhdx" or ".avhd" or ".avhdx").ToArray();
        ValidateDisks(folder, files, meta, null);
        if (meta.Generation is not (1 or 2) || meta.MemoryStartupBytes <= 0 || meta.ProcessorCount <= 0)
            throw new InvalidDataException("Нет параметров ВМ для автоматического восстановления.");
        return Script(PsScripts.RunRestoreScript, new
        {
            source = Path.Combine(folder, "Disks"), destination, vmName, start,
            meta.Generation, meta.MemoryStartupBytes, meta.ProcessorCount, meta.SwitchName,
            meta.MacAddress, meta.TopDiskFile, disks = meta.Disks
        });
    }

    private static void ValidateDisks(string folder, FileInfo[] files, VmMeta meta, Link[]? actual)
    {
        if (meta.Disks == null || meta.Disks.Length != files.Length || files.Length == 0)
            throw new InvalidDataException("Набор дисков не совпадает с vm-info.json.");
        var dir = Path.GetFullPath(Path.Combine(folder, "Disks"));
        var expected = meta.Disks.ToDictionary(d => d.File, Names);
        if (string.IsNullOrWhiteSpace(meta.TopDiskFile) || !expected.TryGetValue(meta.TopDiskFile, out var top) || !top.IsTop)
            throw new InvalidDataException("Не определён подключаемый диск.");
        foreach (var file in files)
        {
            if (!Names.Equals(file.DirectoryName, dir) || !expected.TryGetValue(file.Name, out var item)
                || file.Length != item.SizeBytes || file.Length <= 0)
                throw new InvalidDataException("Размер или путь не совпадает с vm-info.json: " + file.Name);
            var visited = new HashSet<string>(Names) { file.Name };
            var parent = item.ParentFile;
            while (!string.IsNullOrEmpty(parent))
            {
                if (!visited.Add(parent) || !expected.TryGetValue(parent, out var link))
                    throw new InvalidDataException("Разрыв или цикл в цепочке: " + file.Name);
                parent = link.ParentFile;
            }
            if (actual == null) continue;
            var found = actual.Single(l => Names.Equals(l.Path, file.FullName));
            var expectedParent = string.IsNullOrEmpty(item.ParentFile) ? "" : Path.Combine(dir, item.ParentFile);
            if (!Names.Equals(found.Parent, expectedParent))
                throw new InvalidDataException("Родитель не совпадает с vm-info.json: " + file.Name);
        }
    }

    // Никакие сценарии и конфигурации из проверяемой копии не исполняются.
    internal const string BootScript = """
        $before = @(Get-VM -ErrorAction Stop)
        if (@($before | Where-Object Name -eq $plan.name).Count) { throw "Имя ВМ занято" }
        foreach ($disk in @($plan.links)) {
            if ($disk.Parent) {
                Set-VHD -Path $disk.Path -ParentPath $disk.Parent -ErrorAction Stop
            }
            $check = Get-VHD -Path $disk.Path -ErrorAction Stop
            if (!$check -or $check.Path -ne $disk.Path -or [string]$check.ParentPath -ne $disk.Parent) {
                throw "Пробный диск ссылается на другую папку"
            }
        }
        if ((Test-VHD -Path $plan.top -ErrorAction Stop) -ne $true) { throw "Цепочка клона повреждена" }
        $vm = New-VM -Name $plan.name -Path $plan.dest -Generation $plan.generation -MemoryStartupBytes $plan.memory -VHDPath $plan.top -ErrorAction Stop
        if (!$vm -or !$vm.Id -or $vm.Id -eq [Guid]::Empty -or $vm.Id -eq [Guid]$plan.sourceId -or
            @($before.Id) -contains $vm.Id -or $vm.Name -ne $plan.name -or $vm.State -ne 'Off' -or
            !$vm.Path.StartsWith(($plan.dest + '\'), [StringComparison]::OrdinalIgnoreCase)) {
            throw "Не удалось подтвердить создание отдельной ВМ"
        }
        Set-VM -VM $vm -AutomaticStartAction Nothing -AutomaticCheckpointsEnabled $false -ErrorAction Stop
        Set-VMProcessor -VM $vm -Count $plan.cpu -ErrorAction Stop
        foreach ($nic in @(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop)) {
            Remove-VMNetworkAdapter -VMNetworkAdapter $nic -Confirm:$false -ErrorAction Stop
        }
        $vm = Get-VM -Id $vm.Id -ErrorAction Stop
        $drives = @(Get-VMHardDiskDrive -VM $vm -ErrorAction Stop)
        if ($vm.State -ne 'Off' -or $vm.AutomaticStartAction -ne 'Nothing' -or $drives.Count -ne 1 -or
            $drives[0].Path -ne $plan.top -or @(Get-VMNetworkAdapter -VM $vm -ErrorAction Stop).Count -ne 0) {
            throw "Изоляция клона не подтверждена. Запуск отменён"
        }
        Start-VM -VM $vm -ErrorAction Stop | Out-Null
        $until = (Get-Date).AddSeconds(120)
        do {
            Start-Sleep -Seconds 3
            $vm = Get-VM -Id $vm.Id -ErrorAction Stop
            if ($vm.State -ne 'Running') { throw "Пробная машина остановилась" }
            if ([string]$vm.Heartbeat -in @('OkApplicationsHealthy','OkApplicationsUnknown')) { break }
        } while ((Get-Date) -lt $until)
        if ([string]$vm.Heartbeat -notin @('OkApplicationsHealthy','OkApplicationsUnknown')) {
            throw "Нет сигнала Heartbeat за 120 секунд. Проверьте загрузку гостевой ОС вручную"
        }
        $__hv = [string]$vm.Id
        """;

    internal static async Task<string> BootAsync(BackupCopyInfo copy, Link[] links, string dest,
        Action<string> phase, CancellationToken ct)
    {
        var name = Path.GetFileName(dest);
        var meta = ReadMetadata(copy.Folder);
        if (!Guid.TryParse(meta.VmId, out var sourceId) || sourceId == Guid.Empty || meta.Generation is not (1 or 2)
            || meta.MemoryStartupBytes <= 0 || meta.ProcessorCount <= 0)
            throw new InvalidDataException("Параметры ВМ для пробного запуска не определены.");
        // Не угадываем загрузочный диск и порядок контроллеров при нескольких вершинах.
        var ordered = SingleChain(links);
        var leaf = Path.GetFileName(ordered[^1].Path);
        if (copy.IsExport ? meta.SourceDiskPaths is not { Length: 1 } || !Names.Equals(leaf, Path.GetFileName(meta.SourceDiskPaths[0]))
                          : !Names.Equals(leaf, meta.TopDiskFile))
            throw new InvalidDataException("Не удалось однозначно определить системный диск.");

        var parent = Path.GetDirectoryName(dest)!;
        CopySafety.RequireRegularFolder(parent);
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(copy.Folder)) + Path.DirectorySeparatorChar;
        var drive = new DriveInfo(Path.GetPathRoot(dest)!);
        if (drive.DriveType != DriveType.Fixed || dest.StartsWith(source, StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(dest) || File.Exists(dest) || Path.GetFullPath(dest) != dest)
            throw new IOException("Для клона нужна новая папка на локальном диске вне копии.");
        if (drive.AvailableFreeSpace < ordered.Sum(x => new FileInfo(x.Path).Length))
            throw new IOException("Недостаточно места на диске для клона.");
        ct.ThrowIfCancellationRequested();
        var disks = Directory.CreateDirectory(Path.Combine(dest, "Disks"));
        CopySafety.RequireRegularFolder(disks.FullName);
        var copies = new List<Link>();
        foreach (var link in ordered)
        {
            ct.ThrowIfCancellationRequested();
            phase("Копирование пробного диска · " + Path.GetFileName(link.Path));
            var path = Path.Combine(disks.FullName, Path.GetFileName(link.Path));
            await using var input = new FileStream(link.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, true);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1048576, true);
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
            copies.Add(new Link(path, copies.LastOrDefault()?.Path ?? ""));
        }
        ct.ThrowIfCancellationRequested();
        phase("Пробная загрузка без сети · ожидание Heartbeat до 120 с");
        var script = Script(BootScript, new
        {
            name, dest, sourceId, generation = meta.Generation, memory = meta.MemoryStartupBytes,
            cpu = meta.ProcessorCount, top = copies[^1].Path, links = copies
        });
        var (ok, id, error) = Ps.RunJson<string>(script, 300);
        if (!ok || !Guid.TryParse(id, out var vmId) || vmId == Guid.Empty || vmId == sourceId)
            throw new InvalidOperationException("Загрузка не подтверждена. " + error);
        return $"Получен Heartbeat гостевой ОС. Клон «{name}» · {id}\n{dest}";
    }

    internal static List<Link> SingleChain(Link[] links)
    {
        var ordered = new List<Link>();
        var parent = "";
        while (ordered.Count < links.Length)
        {
            var matches = links.Where(l => Names.Equals(l.Parent, parent)).ToList();
            if (matches.Count != 1 || ordered.Any(x => Names.Equals(x.Path, matches[0].Path)))
                throw new InvalidDataException("Пробный запуск поддерживает одну однозначную цепочку системного диска.");
            ordered.Add(matches[0]);
            parent = matches[0].Path;
        }
        if (ordered.Count == 0) throw new InvalidDataException("Нет дисков для пробного запуска.");
        return ordered;
    }
}
