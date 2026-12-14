using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HvBackup;

public sealed class FtpEntry
{
    public string Name = "";
    public bool IsDirectory;
    public long Size;
}

public sealed class FtpException : Exception
{
    public int Code { get; }
    public FtpException(int code, string message) : base($"FTP {code}: {message}") => Code = code;
}

/// <summary>Минимальный FTP/FTPS-клиент без внешних зависимостей.</summary>
public sealed class FtpClient : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _user;
    private readonly string _password;
    private readonly bool _explicitTls;
    private readonly bool _implicitTls;

    private TcpClient? _tcp;
    private Stream? _control;
    private readonly List<byte> _pending = new();
    private bool _protPrivate;

    /// <summary>Пассивный режим (по умолчанию). В активном режиме сервер подключается к нам.</summary>
    public bool Passive { get; set; } = true;

    public int TimeoutMs { get; set; } = 60000;
    private TimeSpan Timeout => TimeSpan.FromMilliseconds(TimeoutMs);

    private async Task<TcpClient> OpenSocketAsync(string host, int port)
    {
        var socket = new TcpClient();
        try
        {
            using var limit = new CancellationTokenSource(TimeoutMs);
            await socket.ConnectAsync(host, port, limit.Token);
            return socket;
        }
        catch (Exception e)
        {
            socket.Dispose();
            if (e is OperationCanceledException) throw new TimeoutException("Сервер FTP не ответил вовремя.");
            throw;
        }
    }

    /// <summary>Не проверять сертификат сервера (для FTPS с самоподписанным сертификатом).</summary>
    public bool SkipCertificateValidation { get; set; }

    public FtpClient(string host, int port, string user, string password, bool explicitTls, bool implicitTls)
    {
        _host = host;
        _port = port;
        _user = user;
        _password = password;
        _explicitTls = explicitTls;
        _implicitTls = implicitTls;
    }

    internal static FtpClient FromSettings(AppSettings eff) =>
        new(eff.FtpHost, eff.FtpPort, eff.FtpUser, eff.FtpPassword, eff.FtpTlsMode == 1, eff.FtpTlsMode == 2)
        {
            Passive = eff.FtpPassive,
            SkipCertificateValidation = eff.FtpSkipCertificateValidation
        };

    // ─────────────────────────────── Подключение ───────────────────────────────

    public async Task ConnectAsync()
    {
        _tcp = await OpenSocketAsync(_host, _port);
        _control = _tcp.GetStream();

        if (_implicitTls)
        {
            _control = await UpgradeToTlsAsync(_control);
            _pending.Clear();
        }

        var greeting = await ReadReplyAsync();
        Expect(greeting, 220, "приветствие сервера");

        if (_explicitTls)
        {
            var auth = await SendCommandAsync("AUTH TLS", null);
            if (auth.Code != 234)
                throw new FtpException(auth.Code, "Сервер не поддержал AUTH TLS: " + auth.Text);
            _control = await UpgradeToTlsAsync(_control);
            _pending.Clear();
        }

        var user = await SendCommandAsync("USER " + _user, null);
        if (user.Code == 331)
        {
            var pass = await SendCommandAsync("PASS " + _password, null);
            if (pass.Code >= 400)
                throw new FtpException(pass.Code, "Ошибка входа: " + pass.Text);
        }
        else if (user.Code >= 400)
        {
            throw new FtpException(user.Code, "Ошибка входа: " + user.Text);
        }

        await SendCommandAsync("TYPE I", null);

        if (_explicitTls || _implicitTls)
        {
            var pbsz = await SendCommandAsync("PBSZ 0", null);
            if (pbsz.Code < 400)
            {
                var prot = await SendCommandAsync("PROT P", null);
                _protPrivate = prot.Code < 400;
            }
        }
    }

    private async Task<Stream> UpgradeToTlsAsync(Stream inner)
    {
        var ssl = new SslStream(new PrefixStream(_pending, inner), false,
            (sender, cert, chain, errors) => SkipCertificateValidation || errors == SslPolicyErrors.None);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = _host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }).WaitAsync(Timeout);
        return ssl;
    }

    // ─────────────────────────────── Команды ───────────────────────────────

    public sealed class Reply
    {
        public int Code;
        public string Text = "";
    }

    private async Task<Reply> SendCommandAsync(string command, int[]? expected)
    {
        if (command.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("Недопустимый символ в параметрах FTP.");
        var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
        await _control!.WriteAsync(bytes, 0, bytes.Length).WaitAsync(Timeout);
        await _control.FlushAsync();
        var reply = await ReadReplyAsync();
        if (expected != null && !expected.Contains(reply.Code))
            throw new FtpException(reply.Code, $"Команда «{command}» отклонена: {reply.Text}");
        return reply;
    }

    private async Task<Reply> ReadReplyAsync()
    {
        var first = await ReadLineAsync();
        if (first.Length < 3 || !int.TryParse(first[..3], out var code))
            throw new FtpException(0, "Некорректный ответ сервера: " + first);

        var text = first;
        if (first.Length > 3 && first[3] == '-')
        {
            // многострочный ответ
            while (true)
            {
                var line = await ReadLineAsync();
                text += "\n" + line;
                if (line.Length >= 4 && line.StartsWith(first[..3], StringComparison.Ordinal) && line[3] == ' ')
                    break;
            }
        }
        return new Reply { Code = code, Text = text.Length > 4 ? text[4..] : "" };
    }

    private async Task<string> ReadLineAsync()
    {
        while (true)
        {
            var idx = _pending.IndexOf((byte)'\n');
            if (idx >= 0)
            {
                var line = _pending.GetRange(0, idx);
                _pending.RemoveRange(0, idx + 1);
                if (line.Count > 0 && line[^1] == (byte)'\r') line.RemoveAt(line.Count - 1);
                return Encoding.UTF8.GetString(line.ToArray());
            }
            var buf = new byte[1024];
            var n = await ReadControlAsync(buf, 0, buf.Length);
            if (n <= 0) throw new FtpException(0, "Соединение закрыто сервером");
            for (var i = 0; i < n; i++) _pending.Add(buf[i]);
        }
    }

    private async Task<int> ReadControlAsync(byte[] buffer, int offset, int count)
    {
        var tcs = _control!.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask();
        var done = await Task.WhenAny(tcs, Task.Delay(TimeoutMs));
        if (done != tcs) throw new FtpException(0, "Превышено время ожидания ответа сервера.");
        return await tcs;
    }

    private static void Expect(Reply reply, int code, string what)
    {
        if (reply.Code != code)
            throw new FtpException(reply.Code, $"Ожидался код {code} ({what}), получен: {reply.Text}");
    }

    // ─────────────────────────────── Канал данных ───────────────────────────────

    private async Task<TcpClient> OpenDataConnectionAsync()
    {
        if (Passive)
        {
            var epsv = await SendCommandAsync("EPSV", null);
            if (epsv.Code == 229)
            {
                var port = ParseExtendedPassive(epsv.Text);
                return await OpenSocketAsync(_host, port);
            }

            var pasv = await SendCommandAsync("PASV", null);
            if (pasv.Code != 227)
                throw new FtpException(pasv.Code, "Сервер не дал пассивный канал: " + pasv.Text);
            var (ip, p) = ParsePassive(pasv.Text);
            return await OpenSocketAsync(ip.ToString(), p);
        }

        // Активный режим: мы слушаем, сервер подключается к нам.
        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        var localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var localIp = (_tcp!.Client.LocalEndPoint as IPEndPoint)?.Address ?? IPAddress.Loopback;
        var portBytes = new[]
        {
            (byte)(localIp.GetAddressBytes()[0]), (byte)(localIp.GetAddressBytes()[1]),
            (byte)(localIp.GetAddressBytes()[2]), (byte)(localIp.GetAddressBytes()[3]),
            (byte)(localPort >> 8), (byte)(localPort & 0xFF)
        };
        var portArg = string.Join(",", portBytes);
        var portReply = await SendCommandAsync("PORT " + portArg, new[] { 200, 500 });
        if (portReply.Code >= 400)
            throw new FtpException(portReply.Code, "Сервер отклонил PORT: " + portReply.Text);

        var acceptTask = listener.AcceptTcpClientAsync();
        var finished = await Task.WhenAny(acceptTask, Task.Delay(TimeoutMs));
        listener.Stop();
        if (finished != acceptTask) throw new FtpException(0, "Сервер не подключился к каналу данных.");
        return await acceptTask;
    }

    /// <summary>Разбор ответа PASV: "227 Entering Passive Mode (h1,h2,h3,h4,p1,p2)".</summary>
    public static (IPAddress Ip, int Port) ParsePassive(string text)
    {
        var open = text.IndexOf('(');
        var close = text.IndexOf(')', open + 1);
        if (open < 0 || close < 0) throw new FtpException(0, "Не удалось разобрать PASV-ответ: " + text);
        var parts = text[(open + 1)..close].Split(',');
        if (parts.Length < 6) throw new FtpException(0, "Неверный PASV-ответ: " + text);
        var ip = new IPAddress(new[] { byte.Parse(parts[0].Trim()), byte.Parse(parts[1].Trim()),
                                      byte.Parse(parts[2].Trim()), byte.Parse(parts[3].Trim()) });
        var port = int.Parse(parts[4].Trim()) * 256 + int.Parse(parts[5].Trim());
        return (ip, port);
    }

    /// <summary>Разбор ответа EPSV: "229 Entering Extended Passive Mode (|||port|)".</summary>
    public static int ParseExtendedPassive(string text)
    {
        var open = text.IndexOf('(');
        var close = text.IndexOf(')', open + 1);
        if (open < 0 || close < 0) throw new FtpException(0, "Не удалось разобрать EPSV-ответ: " + text);
        var inner = text[(open + 1)..close];
        var parts = inner.Split('|');
        var portPart = parts.Length >= 4 ? parts[3] : inner.Trim('|');
        if (!int.TryParse(portPart, out var port) || port <= 0)
            throw new FtpException(0, "Неверный EPSV-ответ: " + text);
        return port;
    }

    // ─────────────────────────────── Операции ───────────────────────────────

    public async Task UploadFileAsync(string localPath, string remotePath, long limitBytesPerSec,
        IProgress<long>? progress, CancellationToken ct)
    {
        var fi = new FileInfo(localPath);
        var data = await OpenDataConnectionAsync();
        try
        {
            var reply = await SendCommandAsync("STOR " + remotePath, null);
            if (reply.Code != 150 && reply.Code != 125)
                throw new FtpException(reply.Code, "Сервер не принял файл: " + reply.Text);

            Stream stream = data.GetStream();
            if (_protPrivate)
            {
                var ssl = new SslStream(stream, false,
                    (s, c, ch, e) => SkipCertificateValidation || e == SslPolicyErrors.None);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = _host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }).WaitAsync(Timeout);
                stream = ssl;
            }

            var buffer = new byte[256 * 1024];
            long sent = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                             256 * 1024, useAsync: true))
            {
                int read;
                while ((read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).AsTask().WaitAsync(Timeout, ct);
                    sent += read;
                    if (limitBytesPerSec > 0)
                    {
                        var expected = (double)sent / limitBytesPerSec;
                        var delay = (expected - sw.Elapsed.TotalSeconds) * 1000.0;
                        if (delay > 1) await Task.Delay((int)Math.Min(delay, 2000), ct);
                    }
                    progress?.Report(sent);
                }
            }
            await stream.FlushAsync(ct).WaitAsync(Timeout, ct);
            data.Close();

            var done = await ReadReplyAsync();
            if (done.Code >= 400)
                throw new FtpException(done.Code, "Ошибка загрузки файла: " + done.Text);
        }
        finally
        {
            data.Dispose();
        }
    }

    public async Task<long> GetSizeAsync(string remotePath)
    {
        var reply = await SendCommandAsync("SIZE " + remotePath, null);
        if (reply.Code == 550) return -1;
        var parts = reply.Text.Trim().Split(' ');
        if (reply.Code == 213 && long.TryParse(parts[^1], out var size) && size >= 0) return size;
        throw new FtpException(reply.Code, "Не удалось определить размер файла " + remotePath);
    }

    /// <summary>Создаёт каталог (и все родительские).</summary>
    public async Task EnsureDirectoryAsync(string remotePath)
    {
        var current = "";
        foreach (var segment in remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + segment;
            var reply = await SendCommandAsync("MKD " + current, null);
            if (reply.Code >= 400 &&
                !reply.Text.Contains("already exists", StringComparison.OrdinalIgnoreCase) &&
                reply.Code != 550)
                throw new FtpException(reply.Code, "Не удалось создать каталог " + current + ": " + reply.Text);
        }
    }

    public async Task<List<FtpEntry>> ListAsync(string remotePath) =>
        ParseListing(await ReadTextAsync(remotePath, directory: true));

    // Некоторые FTP-серверы скрывают точечные файлы даже в MLSD. При ротации
    // и скачивании такой ответ нельзя считать доказательством отсутствия защиты.
    internal async Task<List<FtpEntry>> BackupEntriesAsync(string remotePath, bool strict = false)
    {
        var entries = ParseListing(await ReadTextAsync(remotePath, directory: true), strict);
        foreach (var marker in new[] { CopySafety.ManifestFile, CopySafety.PinFile })
        {
            if (entries.Any(e => e.Name == marker)) continue;
            var size = await GetSizeAsync(remotePath.TrimEnd('/') + "/" + marker);
            if (size >= 0) entries.Add(new FtpEntry { Name = marker, Size = size });
        }
        return entries;
    }

    internal Task<string> ReadMetadataAsync(string remotePath, int maxBytes = 1024 * 1024) =>
        ReadTextAsync(remotePath, directory: false, maxBytes);

    private async Task<string> ReadTextAsync(string remotePath, bool directory, int maxBytes = 16 * 1024 * 1024)
    {
        using var ms = new MemoryStream();
        await ReceiveAsync(remotePath, directory, ms, maxBytes, CancellationToken.None);
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private async Task ReceiveAsync(string remotePath, bool directory, Stream target, long maxBytes, CancellationToken ct)
    {
        using var data = await OpenDataConnectionAsync();
        var reply = await SendCommandAsync((directory ? "MLSD " : "RETR ") + remotePath, null);
        if (directory && reply.Code >= 400)
            reply = await SendCommandAsync("LIST " + remotePath, null);
        if (reply.Code is not (125 or 150))
            throw new FtpException(reply.Code, "Не удалось прочитать " + remotePath + ": " + reply.Text);

        Stream stream = data.GetStream();
        if (_protPrivate)
        {
            var ssl = new SslStream(stream, false,
                (s, c, ch, e) => SkipCertificateValidation || e == SslPolicyErrors.None);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, ct).WaitAsync(Timeout);
            stream = ssl;
        }

        var buffer = new byte[128 * 1024];
        int read;
        long length = 0;
        while ((read = await stream.ReadAsync(buffer, ct).AsTask().WaitAsync(Timeout, ct)) > 0)
        {
            length += read;
            if (length > maxBytes) throw new InvalidDataException("Файл FTP слишком велик: " + remotePath);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        data.Close();
        var done = await ReadReplyAsync();
        if (done.Code is not (226 or 250)) throw new FtpException(done.Code, "Ошибка чтения: " + done.Text);
    }

    internal async Task<string> ChecksumAsync(string remotePath, long length, CancellationToken ct)
    {
        using var hash = SHA256.Create();
        using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        await ReceiveAsync(remotePath, false, sink, length, ct);
        await sink.FlushFinalBlockAsync(ct);
        return Convert.ToHexString(hash.Hash!);
    }

    internal async Task DownloadFileAsync(string remotePath, string localPath, CancellationToken ct)
    {
        await using var output = new FileStream(localPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 128 * 1024, useAsync: true);
        await ReceiveAsync(remotePath, false, output, long.MaxValue, ct);
    }

    /// <summary>Сначала скачивает в соседний каталог. Битая или отменённая копия не попадёт в список.</summary>
    internal async Task DownloadCopyAsync(string remoteFolder, string emptyLocalFolder, CancellationToken ct)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(emptyLocalFolder));
        CopySafety.RequireRegularFolder(Path.GetDirectoryName(target)!);
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("Папка назначения уже существует.");
        var partial = target + ".partial-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(partial);
        try
        {
            await FetchFolderAsync(remoteFolder, partial, 0, ct);
            if (!File.Exists(Path.Combine(partial, "vm-info.json")))
                throw new InvalidDataException("Нет описания копии vm-info.json.");
            if (File.Exists(Path.Combine(partial, CopySafety.ManifestFile)))
                await CopySafety.VerifyManifestAsync(partial, ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(partial, target);
        }
        catch
        {
            BackupEngine.TryDeleteFolder(partial);
            throw;
        }
    }

    private async Task FetchFolderAsync(string remote, string local, int depth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > 64) throw new InvalidDataException("Слишком много вложенных каталогов FTP.");
        CopySafety.RequireRegularFolder(local);
        var entries = depth == 0 ? await BackupEntriesAsync(remote, strict: true)
            : ParseListing(await ReadTextAsync(remote, directory: true), strict: true);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.Name;
            if (name is "" or "." or ".." || name.EndsWith(' ') || name.EndsWith('.') ||
                IsDeviceName(name) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !seen.Add(name))
                throw new InvalidDataException("Недопустимое имя в каталоге FTP: " + name);
            var path = Path.Combine(local, name);
            var child = remote.TrimEnd('/') + "/" + name;
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(path);
                await FetchFolderAsync(child, path, depth + 1, ct);
            }
            else
            {
                await DownloadFileAsync(child, path, ct);
                if (entry.Size > 0 && new FileInfo(path).Length != entry.Size)
                    throw new IOException("Не совпадает размер загруженного файла: " + name);
            }
        }
    }

    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3]));
    }

    /// <summary>Разбор листинга: поддерживаются форматы MLSD (type=...;size=...) и LIST (unix).</summary>
    public static List<FtpEntry> ParseListing(string text) => ParseListing(text, strict: false);

    private static List<FtpEntry> ParseListing(string text, bool strict)
    {
        var entries = new List<FtpEntry>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var separator = line.IndexOf(' ');
            if (separator > 0 && line[separator - 1] == ';' &&
                line[..separator].Contains("type=", StringComparison.OrdinalIgnoreCase))
            {
                var entry = new FtpEntry { Name = line[(separator + 1)..] };
                var facts = line[..separator].Split(';');
                var type = "";
                foreach (var fact in facts)
                {
                    var kv = fact.Split('=', 2);
                    if (kv.Length != 2) continue;
                    var key = kv[0].Trim();
                    var value = kv[1].Trim();
                    if (key.Equals("type", StringComparison.OrdinalIgnoreCase))
                        type = value;
                    else if (key.Equals("size", StringComparison.OrdinalIgnoreCase) && long.TryParse(value, out var size))
                        entry.Size = size;
                }
                entry.IsDirectory = type.Equals("dir", StringComparison.OrdinalIgnoreCase);
                if (strict && type.ToLowerInvariant() is not ("dir" or "file" or "cdir" or "pdir"))
                    throw new InvalidDataException("Ссылки и специальные файлы FTP не поддерживаются.");
                if (!entry.IsDirectory && !type.Equals("file", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(entry.Name)) entries.Add(entry);
            }
            else
            {
                var parts = line.Split(' ', 9, StringSplitOptions.RemoveEmptyEntries);
                if (strict && (parts.Length != 9 || parts[0][0] is not ('d' or '-')) &&
                    !line.StartsWith("total ", StringComparison.Ordinal))
                    throw new InvalidDataException("Неподдерживаемый формат каталога FTP.");
                if (parts.Length != 9 || parts[0][0] is not ('d' or '-')) continue;
                var entry = new FtpEntry
                {
                    Name = parts[^1],
                    IsDirectory = parts[0].StartsWith('d')
                };
                if (long.TryParse(parts[4], out var size)) entry.Size = size;
                entries.Add(entry);
            }
        }
        return entries;
    }

    public async Task DeleteFileAsync(string remotePath)
    {
        var reply = await SendCommandAsync("DELE " + remotePath, null);
        if (reply.Code >= 400)
            throw new FtpException(reply.Code, "Не удалось удалить файл " + remotePath + ": " + reply.Text);
    }

    public async Task RenameAsync(string from, string to)
    {
        await SendCommandAsync("RNFR " + from, new[] { 350 });
        await SendCommandAsync("RNTO " + to, new[] { 250 });
    }

    /// <summary>Удаляет каталог вместе со всем содержимым.</summary>
    public async Task DeleteDirectoryAsync(string remotePath, bool backupRoot = false)
    {
        var entries = backupRoot ? await BackupEntriesAsync(remotePath, strict: true) : await ListAsync(remotePath);
        if (backupRoot && entries.FirstOrDefault(e => e.Name == CopySafety.PinFile) is { } pin &&
            (pin.IsDirectory || pin.Size > 4096 || CopySafety.PinIsActive(
                await ReadMetadataAsync(remotePath.TrimEnd('/') + "/" + CopySafety.PinFile, 4096))))
            throw new InvalidDataException("Копия на FTP защищена от удаления.");
        foreach (var e in entries)
        {
            if (e.Name == "." || e.Name == "..") continue;
            if (e.Name.IndexOfAny(['/', '\\', '\r', '\n']) >= 0)
                throw new FtpException(0, "Недопустимое имя в списке файлов FTP.");
            var child = remotePath.TrimEnd('/') + "/" + e.Name;
            if (e.IsDirectory) await DeleteDirectoryAsync(child);
            else await DeleteFileAsync(child);
        }
        var reply = await SendCommandAsync("RMD " + remotePath, null);
        if (reply.Code >= 400)
            throw new FtpException(reply.Code, "Не удалось удалить каталог " + remotePath + ": " + reply.Text);
    }

    public async Task<bool> TestAsync()
    {
        await ConnectAsync();
        var reply = await SendCommandAsync("PWD", null);
        return reply.Code == 257;
    }

    public void Dispose()
    {
        try
        {
            if (_control != null)
            {
                var bytes = Encoding.ASCII.GetBytes("QUIT\r\n");
                _control.Write(bytes, 0, bytes.Length);
                _control.Flush();
            }
        }
        catch { /* не критично */ }

        _control?.Dispose();
        _tcp?.Dispose();
    }

    /// <summary>Поток, который сначала отдаёт накопленные байты, затем идёт во внутренний поток.</summary>
    private sealed class PrefixStream : Stream
    {
        private readonly byte[] _prefix;
        private int _pos;
        private readonly Stream _inner;

        public PrefixStream(List<byte> prefix, Stream inner)
        {
            _prefix = prefix.ToArray();
            _inner = inner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => _inner.Write(b, o, c);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            _inner.WriteAsync(buffer, ct);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < _prefix.Length)
            {
                var n = Math.Min(count, _prefix.Length - _pos);
                Array.Copy(_prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            return _inner.Read(buffer, offset, count);
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (_pos < _prefix.Length)
            {
                var n = Math.Min(count, _prefix.Length - _pos);
                Array.Copy(_prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            return await _inner.ReadAsync(buffer.AsMemory(offset, count), ct);
        }
    }
}
