using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace HvBackup;

/// <summary>Переносимые вместе с копией контрольные суммы и защита от удаления.</summary>
internal static class CopySafety
{
    internal const string ManifestFile = ".hvbackup-sha256.json";
    internal const string PinFile = ".hvbackup-pin.json";
    private const int MaxManifestBytes = 16 * 1024 * 1024;
    private sealed record Entry(string Path, long Size, string Sha256);
    private sealed record Manifest(int Version, Entry[] Files);

    public static bool IsPinned(string folder) => PinStatus(folder).Active;

    // Ни повреждение маркера, ни ошибка чтения не дают права удалять копию.
    internal static (bool Active, string Text) PinStatus(string folder)
    {
        try
        {
            var path = Path.Combine(folder, PinFile);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) || new FileInfo(path).Length > 4096)
                return (true, "Проверьте защиту");
            return ParsePin(File.ReadAllText(path));
        }
        catch (FileNotFoundException) { return (false, "Нет"); }
        catch { return (true, "Нет доступа"); }
    }

    internal static bool PinIsActive(string json) => ParsePin(json).Active;

    private static (bool Active, string Text) ParsePin(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            var field = doc.RootElement.GetProperty("untilUtc");
            if (field.ValueKind == JsonValueKind.Null) return (true, "Бессрочно");
            var until = field.GetDateTimeOffset();
            return until > DateTimeOffset.UtcNow
                ? (true, "До " + until.ToLocalTime().ToString("dd.MM.yy HH:mm"))
                : (false, "Истекла");
        }
        catch { return (true, "Проверьте защиту"); }
    }

    internal static void SetPin(string folder, DateTimeOffset? until)
    {
        RequireRegularFolder(folder);
        if (until <= DateTimeOffset.UtcNow)
            throw new ArgumentException("Выберите будущую дату окончания защиты.");
        WriteAtomic(Path.Combine(folder, PinFile),
            JsonSerializer.SerializeToUtf8Bytes(new { untilUtc = until?.ToUniversalTime() }), true);
    }

    internal static void ClearPin(string folder)
    {
        RequireRegularFolder(folder);
        File.Delete(Path.Combine(folder, PinFile));
    }

    internal static void WriteAtomic(string path, byte[] content, bool overwrite)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                output.Write(content);
                output.Flush(true);
            }
            File.Move(tmp, path, overwrite);
            created = false;
        }
        finally
        {
            if (created) try { File.Delete(tmp); } catch (IOException) { }
        }
    }

    internal static void RequireRegularFolder(string folder)
    {
        for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            if ((File.GetAttributes(dir.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Путь недоступен или содержит ссылку: " + dir.FullName);
    }

    // Идём по реальным именам файлов в каталоге, никогда не открываем пути из JSON.
    internal static Dictionary<string, FileInfo> Inventory(string folder, CancellationToken ct = default)
    {
        RequireRegularFolder(folder);
        var result = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(folder));
        while (pending.TryPop(out var dir))
        {
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("В копии найдена ссылка: " + item.FullName);
                if (item is DirectoryInfo sub) pending.Push(sub);
                else result.Add(Path.GetRelativePath(folder, item.FullName).Replace('\\', '/'), (FileInfo)item);
            }
        }
        return result;
    }

    private static Dictionary<string, FileInfo> Payload(string folder, CancellationToken ct)
    {
        var files = Inventory(folder, ct);
        files.Remove(ManifestFile);
        files.Remove(PinFile);
        if (files.Count == 0) throw new InvalidDataException("В копии нет файлов.");
        return files;
    }

    public static async Task WriteManifestAsync(string folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(folder, ManifestFile);
        if (File.Exists(path))
        {
            // Повторная отправка не должна переопределять исходные суммы.
            await VerifyManifestAsync(folder, ct).ConfigureAwait(false);
            return;
        }
        var files = Payload(folder, ct);
        var entries = new List<Entry>();
        foreach (var (relative, file) in files.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var hash = await HashAsync(file, null, ct).ConfigureAwait(false);
            entries.Add(new Entry(relative, file.Length, hash));
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Manifest(1, entries.ToArray()));
        if (bytes.Length > MaxManifestBytes) throw new InvalidDataException("Слишком много файлов для списка SHA-256.");
        ct.ThrowIfCancellationRequested();
        WriteAtomic(path, bytes, false);
    }

    public static void CheckManifest(string folder) => ReadEntries(folder, CancellationToken.None);

    private static List<(FileInfo File, Entry Expected)> ReadEntries(string folder, CancellationToken ct)
    {
        var files = Payload(folder, ct);
        var path = Path.Combine(folder, ManifestFile);
        if (!File.Exists(path)) throw new InvalidDataException("В копии нет исходных сумм SHA-256. Сверка невозможна.");
        using var input = File.OpenRead(path);
        if (input.Length > MaxManifestBytes) throw new InvalidDataException("Слишком большой список SHA-256.");
        var manifest = JsonSerializer.Deserialize<Manifest>(input);
        if (manifest is not { Version: 1, Files.Length: > 0 })
            throw new InvalidDataException("Некорректный список SHA-256.");
        var result = new List<(FileInfo, Entry)>();
        foreach (var e in manifest.Files)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.Path) || e.Sha256 is not { Length: 64 } ||
                !e.Sha256.All(Uri.IsHexDigit) || !files.Remove(e.Path, out var file) || file.Length != e.Size)
                throw new InvalidDataException("Отсутствует файл, изменён размер или повреждена запись SHA-256: " + e?.Path);
            result.Add((file, e));
        }
        if (files.Count != 0) throw new InvalidDataException("В копии лишний файл: " + files.Keys.First());
        return result;
    }

    internal static async Task VerifyFtpAsync(FtpClient ftp, string local, string remote, CancellationToken ct)
    {
        var remoteList = await ftp.ReadMetadataAsync(remote + "/" + ManifestFile, MaxManifestBytes);
        if (remoteList != await File.ReadAllTextAsync(Path.Combine(local, ManifestFile), ct))
            throw new InvalidDataException("Список SHA-256 на FTP отличается от исходного.");
        foreach (var (file, entry) in ReadEntries(local, ct))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(local, file.FullName).Replace('\\', '/');
            var hash = await ftp.ChecksumAsync(remote + "/" + relative, entry.Size, ct);
            if (!string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Не совпадает SHA-256 на FTP: " + relative);
        }
    }

    public static async Task VerifyManifestAsync(string folder, CancellationToken ct, Action<long, long>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var entries = ReadEntries(folder, ct);
        long done = 0, total = entries.Sum(x => x.Expected.Size);
        var timer = Stopwatch.StartNew();
        foreach (var (file, expected) in entries)
        {
            var hash = await HashAsync(file, read =>
            {
                done += read;
                if (timer.ElapsedMilliseconds < 200) return;
                progress?.Invoke(done, total);
                timer.Restart();
            }, ct).ConfigureAwait(false);
            if (!string.Equals(hash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Не совпадает SHA-256: " + expected.Path);
        }
        progress?.Invoke(done, total);
    }

    private static async Task<string> HashAsync(FileInfo file, Action<int>? report, CancellationToken ct)
    {
        await using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length != file.Length) throw new IOException("Изменился размер: " + file.Name);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, count);
                report?.Invoke(count);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }
}
