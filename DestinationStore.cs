using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HvBackup;

internal record DestinationInfo(string Kind, bool Enabled, int? Count, DateTime? Last, DateTime? Checked,
    string Error, bool CanRetry, string Path, string AfterRotation = "");

/// <summary>Снимки каталогов и очередь недоставленных копий. Пароли и параметры входа не сохраняются.</summary>
internal static class DestinationStore
{
    private sealed record Catalog(int? Count, DateTime? Last, DateTime? Checked, string Error);
    private sealed record Pending(string Target, string Folder, string Digest, string Error);
    private sealed class State
    {
        public Dictionary<string, Catalog> Catalogs { get; init; } = [];
        public List<Pending> Queue { get; init; } = [];
    }

    private static readonly AsyncLocal<string?> TestDirectory = new();
    private static string Root => TestDirectory.Value ?? Path.Combine(SettingsStore.DataDir, "destinations");
    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static string StatePath(string vm) => Path.Combine(Root, Hash(vm.ToUpperInvariant()) + ".json");

    internal static IDisposable UseTestDirectory() => new TestScope();

    private sealed class TestScope : IDisposable
    {
        private readonly string? _previous = TestDirectory.Value;
        private readonly string _path = Directory.CreateTempSubdirectory("hv-destinations-").FullName;
        public TestScope() => TestDirectory.Value = _path;
        public void Dispose()
        {
            TestDirectory.Value = _previous;
            Directory.Delete(_path, true);
        }
    }

    // Один писатель на ВМ во всех процессах (включая MCP и Планировщик). Интерфейс
    // всегда может читать предыдущий атомарно опубликованный снимок.
    internal static IDisposable Acquire(string vm)
    {
        Directory.CreateDirectory(Root);
        try { return File.Open(StatePath(vm) + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
        {
            throw new InvalidOperationException($"Для «{vm}» уже выполняется операция с копиями.");
        }
    }

    private static State Read(string vm)
    {
        try
        {
            using var file = File.Open(StatePath(vm), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<State>(file) is { Catalogs: not null, Queue: not null } state
                ? state : throw new InvalidDataException("Не удалось прочитать состояние хранилищ.");
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    private static void Save(string vm, State data) =>
        CopySafety.WriteAtomic(StatePath(vm), JsonSerializer.SerializeToUtf8Bytes(data), true);

    internal static IEnumerable<string> Remotes(AppSettings eff)
    {
        if (eff.NetworkEnabled) yield return "nas";
        if (eff.FtpEnabled) yield return "ftp";
    }

    private static string Location(AppSettings eff, string vm, string kind) => kind switch
    {
        "disk" => Path.Combine(eff.BackupRoot, BackupEngine.SafeName(vm)),
        "nas" => Path.Combine(eff.NetworkPath, BackupEngine.SafeName(vm)),
        "ftp" => $"{(eff.FtpTlsMode == 0 ? "ftp" : "ftps")}://{eff.FtpHost}:{eff.FtpPort}" +
                 "/" + BackupEngine.FtpVmPath(eff, vm).TrimStart('/'),
        _ => throw new ArgumentException("Неизвестное хранилище.")
    };

    // При смене адреса, корневой папки или учётной записи старые задания
    // не отправляются в новое место. Смена пароля повтору не мешает.
    private static string Key(AppSettings eff, string vm, string kind)
    {
        var path = Location(eff, vm, kind);
        return kind switch
        {
            "ftp" => Hash($"{kind}\n{path}\n{eff.FtpUser}\n{eff.FtpTlsMode}"),
            "nas" => Hash($"{kind}\n{path.ToUpperInvariant()}\n{eff.NetworkUser.ToUpperInvariant()}"),
            _ => Hash($"{kind}\n{Path.GetFullPath(path).ToUpperInvariant()}")
        };
    }

    private static Catalog Summarize(IEnumerable<string> names)
    {
        var copies = names.ToList();
        var last = copies.Count == 0 ? (DateTime?)null : DateTime.ParseExact(copies.Max(StringComparer.Ordinal)!,
            "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);
        return new(copies.Count, last, DateTime.Now, "");
    }

    internal static string[] Scan(string folder, string vm)
    {
        try { return BackupEngine.CompletedCopies(folder, vm).Select(d => d.Name).ToArray(); }
        catch (DirectoryNotFoundException) when (Directory.Exists(Path.GetDirectoryName(folder))) { return []; }
    }

    internal static string Digest(string folder)
    {
        var file = new FileInfo(Path.Combine(folder, CopySafety.ManifestFile));
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > 16 * 1024 * 1024)
            throw new IOException("Недопустимый список SHA-256.");
        using var stream = file.OpenRead();
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // Сначала фиксируем все адреса. После остановки процесса между двумя
    // отправками можно продолжить каждую из них отдельно, без нового экспорта.
    internal static void Begin(AppSettings eff, string vm, string folder)
    {
        var data = Read(vm);
        var digest = Digest(folder);
        foreach (var kind in Remotes(eff))
        {
            var id = Key(eff, vm, kind);
            var existing = data.Queue.FirstOrDefault(p => p.Target == id && BackupEngine.SamePath(p.Folder, folder));
            if (existing == null)
                data.Queue.Add(new(id, Path.GetFullPath(folder), digest, "Отправка не завершена."));
            else if (existing.Digest != digest)
                throw new InvalidDataException("Список SHA-256 ожидающей отправки копии изменился.");
        }
        data.Catalogs[Key(eff, vm, "disk")] = Summarize(Scan(Path.GetDirectoryName(folder)!, vm));
        Save(vm, data);
    }

    internal static bool IsPending(string vm, string folder) =>
        Read(vm).Queue.Any(p => BackupEngine.SamePath(p.Folder, folder));

    // Снятие ожидающих отправок не удаляет исходную копию.
    internal static bool CancelPending(string vm, string folder)
    {
        using var lease = Acquire(vm);
        var data = Read(vm);
        var items = data.Queue.Where(p => BackupEngine.SamePath(p.Folder, folder)).ToArray();
        if (items.Length == 0) return false;
        foreach (var item in items)
        {
            data.Queue.Remove(item);
            if (data.Catalogs.TryGetValue(item.Target, out var cat) && cat.Error == item.Error)
                data.Catalogs[item.Target] = cat with { Error = "" };
        }
        Save(vm, data);
        return true;
    }

    internal static string Forecast(IEnumerable<string> names, int keep, Func<string, bool> protectedCopy)
    {
        var remaining = names.OrderByDescending(n => n, StringComparer.Ordinal)
            .Where((n, index) => index < Math.Max(0, keep - 1) || protectedCopy(n)).ToArray();
        if (remaining.Length == 0) return "Только новая копия";
        var first = DateTime.ParseExact(remaining[^1], "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        return $"Самая ранняя от {first:dd.MM.yyyy HH:mm} · версий {remaining.Length + 1}";
    }

    // При ошибке не подменяем последнее известное число копий нулём.
    internal static void Record(AppSettings eff, string vm, string kind, IEnumerable<string>? names,
        string error = "", string? sentFolder = null)
    {
        var data = Read(vm);
        var id = Key(eff, vm, kind);
        var catalog = names != null ? Summarize(names) : data.Catalogs.GetValueOrDefault(id) ?? new(null, null, null, "");
        data.Catalogs[id] = catalog with { Error = error, Checked = DateTime.Now };
        if (sentFolder != null)
        {
            var index = data.Queue.FindIndex(p => p.Target == id && BackupEngine.SamePath(p.Folder, sentFolder));
            if (index >= 0)
            {
                var pending = data.Queue[index];
                data.Queue.RemoveAt(index);
                // Неудачная версия останется под защитой, но не перекроет следующие повторы.
                if (error.Length > 0) data.Queue.Add(pending with { Error = error });
            }
        }
        Save(vm, data);
    }

    private static bool RemoteRoot(string path)
    {
        if (path.StartsWith(@"\\") || path.StartsWith("//")) return true;
        return Path.IsPathFullyQualified(path) && new DriveInfo(path).DriveType == DriveType.Network;
    }

    private static Pending? FindSource(State data, AppSettings eff, string vm, string kind, bool checkDisk = true)
    {
        var id = Key(eff, vm, kind);
        var root = Location(eff, vm, "disk");
        foreach (var pending in data.Queue.Where(p => p.Target == id))
        {
            // Никогда не используем произвольный сохранённый путь как источник.
            if (!BackupEngine.SamePath(Path.GetDirectoryName(pending.Folder) ?? "", root)) continue;
            var name = Path.GetFileName(pending.Folder);
            if (name.Length != 19 || !BackupEngine.IsCopyFolderName(name)) continue;
            var folder = Path.Combine(root, name);
            if (!checkDisk) return pending;
            try
            {
                if (BackupEngine.IsComplete(new DirectoryInfo(folder), vm) && Digest(folder) == pending.Digest)
                    return pending with { Folder = folder };
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    public static IReadOnlyList<DestinationInfo> Snapshot(AppSettings settings, string vmName)
    {
        var eff = settings.ForVm(vmName);
        State data;
        string stateError = "";
        try { data = Read(vmName); }
        catch (Exception ex) { data = new(); stateError = ex.Message; }
        var result = new List<DestinationInfo>();
        var local = Location(eff, vmName, "disk");
        bool remoteRoot = RemoteRoot(local);
        foreach (var kind in new[] { "disk", "nas", "ftp" })
        {
            var path = Location(eff, vmName, kind);
            var enabled = kind == "disk" ? eff.KeepLocalCopy || !Remotes(eff).Any() : Remotes(eff).Contains(kind);
            var catalog = new Catalog(null, null, null, stateError);
            bool retry = false;
            var forecast = "";
            try
            {
                var id = Key(eff, vmName, kind);
                if (enabled || kind == "disk") catalog = data.Catalogs.GetValueOrDefault(id) ?? catalog;
                if (kind == "disk" && !remoteRoot)
                {
                    var names = Scan(path, vmName);
                    catalog = Summarize(names) with { Error = catalog.Error };
                    if (eff.KeepLocalCopy || !Remotes(eff).Any())
                        forecast = Forecast(names, eff.KeepCopies, n =>
                        {
                            var copy = Path.Combine(path, n);
                            return data.Queue.Any(p => BackupEngine.SamePath(p.Folder, copy)) || CopySafety.IsPinned(copy);
                        });
                }
                if (enabled && kind != "disk" && data.Queue.Any(p => p.Target == id))
                {
                    var job = FindSource(data, eff, vmName, kind, checkDisk: !remoteRoot);
                    retry = job != null;
                    if (catalog.Error.Length == 0)
                        catalog = catalog with { Error = job?.Error ?? "Исходная копия недоступна или изменилась." };
                }
            }
            catch (Exception ex) { catalog = catalog with { Error = ex.Message, Checked = DateTime.Now }; }
            if (kind == "disk" && (catalog.Count > 0 || catalog.Error.Length > 0)) enabled = true;
            result.Add(new(kind, enabled, catalog.Count, catalog.Last, catalog.Checked,
                enabled ? catalog.Error : "", retry, path, forecast));
        }
        return result;
    }

    public static Task<IReadOnlyList<DestinationInfo>> RefreshAsync(AppSettings settings, string vmName,
        CancellationToken ct) => Task.Run(async () =>
    {
        var eff = settings.ForVm(vmName);
        using var lease = Acquire(vmName);
        var local = Location(eff, vmName, "disk");
        if (RemoteRoot(local))
        {
            try { Record(eff, vmName, "disk", Scan(local, vmName)); }
            catch (Exception ex) { Record(eff, vmName, "disk", null, ex.Message); }
        }
        foreach (var kind in Remotes(eff))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var names = await BackupEngine.ScanRemoteAsync(eff, vmName, kind, ct);
                Record(eff, vmName, kind, names);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Record(eff, vmName, kind, null, ex.Message); }
        }
        return Snapshot(settings, vmName);
    }, ct);

    public static Task<BackupResult> RetryAsync(AppSettings settings, string vmName, string kind, Action<string> log,
        Action<BackupProgress> progress, CancellationToken ct, Func<long>? liveLimit = null) => Task.Run(async () =>
    {
        var timer = Stopwatch.StartNew();
        var result = new BackupResult();
        try
        {
            var eff = settings.ForVm(vmName);
            using var lease = Acquire(vmName);
            ct.ThrowIfCancellationRequested();
            if (!Remotes(eff).Contains(kind)) throw new InvalidOperationException("Хранилище отключено.");
            var item = FindSource(Read(vmName), eff, vmName, kind)
                ?? throw new InvalidOperationException("Нет готовой копии для повтора. Проверьте адрес и исходную папку.");
            result.Folder = item.Folder;
            log($"Повтор отправки «{vmName}» из {item.Folder} в {Location(eff, vmName, kind)}.");
            const string phase = "Проверка исходной копии перед отправкой";
            progress(new() { Phase = phase, Indeterminate = true });
            try
            {
                await CopySafety.VerifyManifestAsync(item.Folder, ct, (done, total) =>
                    progress(new() { Phase = phase, Done = done, Total = total }));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Record(eff, vmName, kind, null, ex.Message, item.Folder);
                throw;
            }
            result.Bytes = BackupEngine.DirectorySize(item.Folder);
            var engine = new BackupEngine(eff, log, progress, liveLimit);
            result.Error = await engine.SendAsync(vmName, kind, item.Folder, ct);
            result.Ok = result.Error.Length == 0;
            if (result.Ok) engine.FinishLocal(vmName, result);
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            result.Error = "Повтор отправки отменён.";
        }
        catch (Exception ex) { result.Error = ex.Message; }
        result.Duration = timer.Elapsed;
        if (!result.Ok) log(result.Error);
        return result;
    });
}
