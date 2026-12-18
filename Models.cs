namespace HvBackup;

/// <summary>Режим копирования.</summary>
public enum CopyMode
{
    /// <summary>Контрольная точка Hyper-V + собственное копирование с ограничением скорости. ВМ продолжает работать.</summary>
    CheckpointThrottled = 0,

    /// <summary>Экспорт ВМ средствами Hyper-V (быстро, без ограничения скорости, на выходе готовый к импорту ВМ).</summary>
    VmExport = 1,

    /// <summary>
    /// Горячий экспорт Hyper-V: работающая ВМ выгружается целиком (конфигурация + диски),
    /// затем копия переносится в папку копий с ограничением скорости. Восстановление — Import-VM.
    /// </summary>
    HotExport = 2
}

/// <summary>Периодичность автоматических копий.</summary>
public enum ScheduleKind
{
    Disabled = 0,
    EveryMinutes = 1,
    Daily = 2,
    Weekly = 3
}

/// <summary>Время запусков. В корне старых настроек эти поля нужны для переноса правил.</summary>
public abstract class ScheduleSettings
{
    public ScheduleKind Schedule { get; set; } = ScheduleKind.Daily;
    public int EveryMinutes { get; set; } = 60;
    public int Hour { get; set; } = 3;
    public int Minute { get; set; }
    /// <summary>Второе время в минутах от полуночи. null означает один запуск.</summary>
    public int? SecondRunMinutes { get; set; }

    public int[] RunTimes()
    {
        var first = Hour * 60 + Minute;
        if (SecondRunMinutes is not (>= 0 and < 1440) || SecondRunMinutes.Value == first)
            return [first];
        var second = SecondRunMinutes.Value;
        return first < second ? [first, second] : [second, first];
    }

    internal void CopyScheduleFrom(ScheduleSettings source)
    {
        Schedule = source.Schedule;
        EveryMinutes = source.EveryMinutes;
        Hour = source.Hour;
        Minute = source.Minute;
        SecondRunMinutes = source.SecondRunMinutes;
        _legacyDay = source._legacyDay;
        _weeklyDays = source._weeklyDays;
    }

    private int _legacyDay;
    private IReadOnlyList<int>? _weeklyDays;

    // Старые файлы содержат только WeeklyDay. При наличии обоих полей список
    // имеет приоритет независимо от порядка полей в JSON.
    public int WeeklyDay
    {
        get => _weeklyDays is { Count: > 0 } ? _weeklyDays[0] : _legacyDay;
        set => _legacyDay = Math.Clamp(value, 0, 6);
    }

    public IReadOnlyList<int> WeeklyDays
    {
        get => _weeklyDays ?? [_legacyDay];
        set => _weeklyDays = value?.Where(day => day is >= 0 and <= 6).Distinct()
            .OrderBy(day => (day + 6) % 7).ToList().AsReadOnly();
    }
}

/// <summary>Настройки приложения (сохраняются в %ProgramData%\HvBackup\settings.json).</summary>
public sealed class AppSettings : ScheduleSettings
{
    /// <summary>Корневая папка для копий.</summary>
    public string BackupRoot { get; set; } = @"D:\Backups\Hyper-V";

    /// <summary>Сколько копий хранить на каждую ВМ (лишние самые старые удаляются).</summary>
    public int KeepCopies { get; set; } = 3;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool DeleteBeforeBackup { get; private set; }

    /// <summary>Ограничение скорости копирования, МБ/с. 0 — без ограничения.</summary>
    public int SpeedLimitMBps { get; set; } = 100;

    public CopyMode Mode { get; set; } = CopyMode.HotExport;

    /// <summary>
    /// Папка для временного экспорта Hyper-V (режим «горячий экспорт»).
    /// Пусто — используется системная временная папка. Нужно свободное место ≈ объёму ВМ.
    /// </summary>
    public string ExportTempRoot { get; set; } = "";

    /// <summary>Делать копию сразу при запуске программы.</summary>
    public bool RunOnStart { get; set; }

    /// <summary>
    /// Временно выставлять ВМ тип контрольной точки Production (VSS, без копии памяти).
    /// Исходное значение возвращается после копии.
    /// </summary>
    public bool UseProductionCheckpoint { get; set; } = true;

    /// <summary>Сворачивать окно в трей вместо закрытия.</summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>Запускать программу автоматически при входе в Windows.</summary>
    public bool AutoStart { get; set; }

    // ───────────────────────────── MCP-сервер ─────────────────────────────

    /// <summary>
    /// Встроенный MCP-сервер включён. Сервер работает внутри программы
    /// (с правами администратора) и слушает только 127.0.0.1.
    /// </summary>
    public bool McpEnabled { get; set; }

    /// <summary>Порт встроенного MCP-сервера.</summary>
    public int McpPort { get; set; } = 8787;

    public MqttSettings Mqtt { get; set; } = new();

    // ─────────────────────────── Сетевая папка (UNC) ───────────────────────────

    public bool NetworkEnabled { get; set; }
    public string NetworkPath { get; set; } = @"\\server\share\Hyper-V";
    public string NetworkUser { get; set; } = "";

    /// <summary>Пароль в зашифрованном виде (DPAPI, машинный уровень).</summary>
    public string NetworkPasswordProtected { get; set; } = "";

    // ─────────────────────────────── FTP / FTPS ───────────────────────────────

    public bool FtpEnabled { get; set; }
    public string FtpHost { get; set; } = "";
    public int FtpPort { get; set; } = 21;
    public string FtpUser { get; set; } = "anonymous";
    public string FtpRemoteDir { get; set; } = "/backup";

    /// <summary>Пароль в зашифрованном виде (DPAPI, машинный уровень).</summary>
    public string FtpPasswordProtected { get; set; } = "";

    /// <summary>Пассивный режим (true) или активный (false).</summary>
    public bool FtpPassive { get; set; } = true;

    /// <summary>0 — без шифрования, 1 — явный FTPS (AUTH TLS), 2 — неявный FTPS (обычно порт 990).</summary>
    public int FtpTlsMode { get; set; }

    /// <summary>Не проверять TLS-сертификат сервера.</summary>
    public bool FtpSkipCertificateValidation { get; set; }

    // ──────────────────────────────────────────────────────────────────────────

    /// <summary>Хранить локальную копию после успешной отправки в сеть/FTP.</summary>
    public bool KeepLocalCopy { get; set; } = true;

    /// <summary>Срок хранения файлов журнала в днях. 0 — хранить всё.</summary>
    public int LogRetentionDays { get; set; } = 30;
    public bool NotifyProblems { get; set; } = true;
    public string AlertUrlProtected { get; set; } = "";

    /// <summary>ВМ, включённые в автоматическое копирование.</summary>
    public List<string> SelectedVms { get; set; } = new();

    /// <summary>Отдельные настройки конкретных ВМ (ключ — имя виртуальной машины).</summary>
    public Dictionary<string, VmSettings> PerVm { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTime? LastRunUtc { get; set; }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    /// <summary>
    /// Переносит значения из другого набора настроек в этот.
    /// <para>
    /// Нужно, когда файл настроек изменили извне (например, через MCP-сервер):
    /// программа читает файл заново и обновляет свои значения по месту —
    /// так работает и планировщик, он смотрит в тот же объект настроек.
    /// </para>
    /// </summary>
    public void CopyFrom(AppSettings other)
    {
        if (other == null) return;

        BackupRoot = other.BackupRoot;
        KeepCopies = other.KeepCopies;
        SpeedLimitMBps = other.SpeedLimitMBps;
        Mode = other.Mode;
        ExportTempRoot = other.ExportTempRoot;
        CopyScheduleFrom(other);
        RunOnStart = other.RunOnStart;
        UseProductionCheckpoint = other.UseProductionCheckpoint;
        MinimizeToTray = other.MinimizeToTray;
        AutoStart = other.AutoStart;

        McpEnabled = other.McpEnabled;
        McpPort = other.McpPort;
        Mqtt = other.Mqtt;

        NetworkEnabled = other.NetworkEnabled;
        NetworkPath = other.NetworkPath;
        NetworkUser = other.NetworkUser;
        NetworkPasswordProtected = other.NetworkPasswordProtected;

        FtpEnabled = other.FtpEnabled;
        FtpHost = other.FtpHost;
        FtpPort = other.FtpPort;
        FtpUser = other.FtpUser;
        FtpRemoteDir = other.FtpRemoteDir;
        FtpPasswordProtected = other.FtpPasswordProtected;
        FtpPassive = other.FtpPassive;
        FtpTlsMode = other.FtpTlsMode;
        FtpSkipCertificateValidation = other.FtpSkipCertificateValidation;

        KeepLocalCopy = other.KeepLocalCopy;
        LogRetentionDays = other.LogRetentionDays;
        NotifyProblems = other.NotifyProblems;
        AlertUrlProtected = other.AlertUrlProtected;
        LastRunUtc = other.LastRunUtc;

        SelectedVms = new List<string>(other.SelectedVms ?? new List<string>());

        var perVm = new Dictionary<string, VmSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in other.PerVm ?? new Dictionary<string, VmSettings>())
            perVm[pair.Key] = pair.Value?.Clone() ?? new VmSettings();
        PerVm = perVm;
    }

    /// <summary>Пароль сетевой папки (расшифрованный, для работы).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string NetworkPassword => Dpapi.Unprotect(NetworkPasswordProtected);

    /// <summary>Пароль FTP (расшифрованный, для работы).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FtpPassword => Dpapi.Unprotect(FtpPasswordProtected);

    /// <summary>Сохранённое правило ВМ, если оно уже создано.</summary>
    public VmSettings? PerVmSettings(string vmName)
    {
        if (string.IsNullOrWhiteSpace(vmName)) return null;
        if (PerVm == null) return null;
        return PerVm.TryGetValue(vmName, out var v) ? v : null;
    }

    /// <summary>Независимая копия правила для редактирования или первого включения ВМ.</summary>
    public VmSettings CreateRule(string vmName)
    {
        var existing = PerVmSettings(vmName);
        var rule = existing?.Clone() ?? new VmSettings();
        if (existing is { UseOwnSchedule: false }) rule.CopyScheduleFrom(this);
        rule.UseOwnSchedule = true;
        rule.KeepCopies ??= KeepCopies;
        rule.SpeedLimitMBps ??= SpeedLimitMBps;
        rule.Mode ??= Mode;
        rule.UseProductionCheckpoint ??= UseProductionCheckpoint;
        rule.KeepLocalCopy ??= KeepLocalCopy;
        rule.ExportTempRoot ??= ExportTempRoot;
        if (string.IsNullOrWhiteSpace(rule.BackupRoot)) rule.BackupRoot = BackupRoot;
        if (string.IsNullOrWhiteSpace(rule.NetworkPath)) rule.NetworkPath = NetworkPath;
        if (string.IsNullOrWhiteSpace(rule.FtpRemoteDir)) rule.FtpRemoteDir = FtpRemoteDir;
        rule.NetworkEnabled ??= existing != null && NetworkEnabled;
        rule.FtpEnabled ??= existing != null && FtpEnabled;
        rule.RunOnStart ??= existing != null && RunOnStart;
        return rule;
    }

    public void SetAutoBackup(string vmName, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(vmName)) return;
        if (enabled)
        {
            if (PerVmSettings(vmName) == null) SetPerVm(vmName, CreateRule(vmName));
            if (!SelectedVms.Contains(vmName, StringComparer.OrdinalIgnoreCase)) SelectedVms.Add(vmName);
        }
        else
        {
            SelectedVms.RemoveAll(name => string.Equals(name, vmName, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Параметры приложения и подключения с правилом конкретной машины.</summary>
    public AppSettings ForVm(string vmName)
    {
        var v = PerVmSettings(vmName);
        var s = Clone();
        s.DeleteBeforeBackup = v?.DeleteBeforeBackup == true;
        s.Schedule = ScheduleKind.Disabled;
        s.RunOnStart = v?.RunOnStart == true;
        s.NetworkEnabled = v?.NetworkEnabled == true;
        s.FtpEnabled = v?.FtpEnabled == true;
        s.LastRunUtc = v?.LastRunUtc;
        if (v == null) return s;
        s.ExportTempRoot = v.ExportTempRoot ?? ExportTempRoot;
        if (v.SpeedLimitMBps.HasValue) s.SpeedLimitMBps = v.SpeedLimitMBps.Value;
        if (v.KeepCopies.HasValue) s.KeepCopies = v.KeepCopies.Value;
        if (v.Mode.HasValue) s.Mode = v.Mode.Value;
        if (v.UseProductionCheckpoint.HasValue) s.UseProductionCheckpoint = v.UseProductionCheckpoint.Value;
        if (v.KeepLocalCopy.HasValue) s.KeepLocalCopy = v.KeepLocalCopy.Value;
        if (!string.IsNullOrWhiteSpace(v.BackupRoot)) s.BackupRoot = v.BackupRoot.Trim();
        if (!string.IsNullOrWhiteSpace(v.NetworkPath)) s.NetworkPath = v.NetworkPath.Trim();
        if (!string.IsNullOrWhiteSpace(v.FtpRemoteDir)) s.FtpRemoteDir = v.FtpRemoteDir.Trim();

        s.CopyScheduleFrom(v);
        return s;
    }

    /// <summary>Записывает индивидуальные настройки ВМ (null — удалить их).</summary>
    public void SetPerVm(string vmName, VmSettings? value)
    {
        if (PerVm == null) PerVm = new Dictionary<string, VmSettings>(StringComparer.OrdinalIgnoreCase);
        if (value == null) PerVm.Remove(vmName);
        else PerVm[vmName] = value;
    }
}

/// <summary>
/// Индивидуальные настройки одной виртуальной машины.
/// Неуказанные в старых файлах параметры заполняются при загрузке.
/// </summary>
public sealed class VmSettings : ScheduleSettings
{
    /// <summary>В версиях до 1.21 это поле отличало индивидуальный график от унаследованного.</summary>
    public bool UseOwnSchedule { get; set; }
    public bool? RunOnStart { get; set; }
    public bool? NetworkEnabled { get; set; }
    public bool? FtpEnabled { get; set; }
    public string? ExportTempRoot { get; set; }

    /// <summary>Ограничение скорости, МБ/с.</summary>
    public int? SpeedLimitMBps { get; set; }

    /// <summary>Сколько копий хранить.</summary>
    public int? KeepCopies { get; set; }

    /// <summary>Освободить место до записи новой версии в каждое хранилище.</summary>
    public bool DeleteBeforeBackup { get; set; }

    /// <summary>Режим копирования.</summary>
    public CopyMode? Mode { get; set; }

    /// <summary>Своя папка для копий этой ВМ.</summary>
    public string BackupRoot { get; set; } = "";

    /// <summary>Production-контрольная точка.</summary>
    public bool? UseProductionCheckpoint { get; set; }

    /// <summary>Хранить локальную копию после отправки в сеть/FTP.</summary>
    public bool? KeepLocalCopy { get; set; }

    /// <summary>Своя сетевая папка для этой ВМ.</summary>
    public string NetworkPath { get; set; } = "";

    /// <summary>Свой каталог FTP для этой ВМ.</summary>
    public string FtpRemoteDir { get; set; } = "";

    /// <summary>Время последнего запуска по расписанию (якорь для «каждые N минут»).</summary>
    public DateTime? LastRunUtc { get; set; }

    public VmSettings Clone() => (VmSettings)MemberwiseClone();
}
