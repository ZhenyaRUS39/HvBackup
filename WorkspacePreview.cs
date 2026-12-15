using Microsoft.Web.WebView2.Core;

namespace HvBackup;

public sealed partial class MainForm
{
    // Рендерится встроенная страница и штатный протокол. Машины и результаты полностью вымышлены.
    internal static int RenderWorkspacePreview(string path, int view)
    {
        var settings = new AppSettings { FtpTlsMode = 1 };
        var day = new DateTime(2026, 12, 11);
        using var form = new MainForm(settings, preview: true)
        {
            StartPosition = FormStartPosition.Manual, Location = new Point(-5000, -5000),
            ClientSize = new Size(1360, 800), ShowInTaskbar = false,
            _view = view, _day = day
        };
        var rows = new List<VmInfo>();
        var now = day.AddMinutes(744);
        foreach (var (name, first, gb, keep, duration) in new[] {
            ("SQL-01",270,86,14,46), ("APP-01",710,114,7,53), ("DC-01",360,32,6,23),
            ("FILES-01",60,240,10,86), ("WEB-01",480,28,14,20), ("TEST-01",540,42,3,32) })
        {
            rows.Add(new VmInfo { Name = name, State = "Running", MemoryStartupBytes = 8L << 30, ProcessorCount = 4, DiskSizeBytes = (long)gb << 30 });
            var rule = settings.CreateRule(name);
            rule.Hour = first / 60;
            rule.Minute = first % 60;
            rule.SecondRunMinutes = first + 720;
            rule.KeepCopies = keep;
            settings.SetPerVm(name, rule);
            settings.SetAutoBackup(name, name != "TEST-01");
            bool fail = name == "SQL-01", live = name == "APP-01";
            var last = day.AddMinutes(first).AddHours(live ? -12 : name == "TEST-01" ? -48 : 0);
            var err = fail ? "Сервер FTPS не ответил. Копия сохранена на диске и NAS." : "";
            form._history.Runs.Add(new(name, last, duration, "schedule", fail ? "fail" : "ok", (long)gb << 30, err));
            form._storage[name] = new([
                new("disk",name != "DC-01",name == "DC-01" ? 0 : keep,name == "DC-01" ? null : last,now,"",false,@"D:\Backups\" + name),
                new("nas",name is not ("WEB-01" or "TEST-01"),keep,last,now,"",false,@"\\NAS-02\Hyper-V\" + name),
                new("ftp",name is "SQL-01" or "WEB-01",fail ? keep-1 : keep,fail ? last.AddHours(-12) : last,now,err,fail,"vault-03/daily/" + name)
            ], false, $"D: свободно 560 ГБ, нужно ≈ {gb} ГБ");
        }
        form._machines = rows;
        form._history.Track(settings, form._day);
        form._scheduler.Recalculate(now);
        form._busy = true;
        form._active = new("APP-01", "schedule");
        form._started = now.AddMinutes(-34);
        form._progress = new { phase = "Копирование", percent = 64, speed = "36,6 МБ/с", eta = "00:19:00", volume = "73 ГБ из 114 ГБ" };
        int code = 1;
        form.Shown += async (_, _) =>
        {
            try
            {
                _ = form.OpenWorkspaceAsync();
                for (var i = 0; !form._ready && form._error == "" && i < 250; i++) await Task.Delay(100);
                if (!form._ready || form._web == null) throw new InvalidOperationException("WebView2: " + form._error);
                if (form._web.Bounds != form.ClientRectangle || form._lvVms.Visible)
                    throw new InvalidOperationException($"Лишние панели классического окна. Рабочая область {form._web.Bounds}, окно {form.ClientRectangle}.");
                await Task.Delay(600);
                var text = await form._web.CoreWebView2.ExecuteScriptAsync("document.body.innerText.includes('SQL-01')");
                if (text != "true") throw new InvalidOperationException("Данные ВМ не отобразились.");
                if (view == 0)
                {
                    // Проверяем обычные кнопки загруженного документа. В режиме предпросмотра
                    // команды записи заблокированы, профиль и реальные задания не меняются.
                    const string smoke = """
                        (() => {
                          const click = (a,v) => document.querySelector('[data-a="'+a+'"][data-value="'+v+'"]').click();
                          const navigation = () => {
                            const header = document.querySelector('header.nav');
                            const tabs = [...document.querySelectorAll('header.nav [data-a="view"]')];
                            if (!header || tabs.length !== 3) return null;
                            const bounds = header.getBoundingClientRect();
                            const buttons = tabs.map(button => button.getBoundingClientRect());
                            if (bounds.top !== 0 || buttons.some((r,i) => r.top !== buttons[0].top ||
                                r.width === 0 || (i > 0 && r.left < buttons[i - 1].right))) return null;
                            return JSON.stringify(buttons.map(r => [r.left,r.top,r.width,r.height]));
                          };
                          click('select','FILES-01');
                          if (!document.querySelector('.cmd [data-a="rule"][data-value="FILES-01"]')) return false;
                          const initial = navigation();
                          if (!initial) return false;
                          for (const v of [1,2,0]) {
                            click('view',v);
                            if (navigation() !== initial ||
                                !document.querySelector('[data-a="view"][data-value="'+v+'"][aria-pressed="true"]') ||
                                !document.querySelector('[data-a="select"][data-value="FILES-01"][aria-pressed="true"]')) return false;
                          }
                          click('select','SQL-01');
                          return true;
                        })()
                        """;
                    var ok = await form._web.CoreWebView2.ExecuteScriptAsync(smoke);
                    if (ok != "true") throw new InvalidOperationException("При переключении сместились вкладки или изменился выбор ВМ.");
                    await Task.Delay(350);
                }
                await using var file = File.Create(path);
                await form._web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, file);
                code = 0;
            }
            catch (Exception ex) { AppLog.Out("Предпросмотр: " + ex.Message); }
            finally { form._busy = false; form._reallyExit = true; form.Close(); }
        };
        Application.Run(form);
        return code;
    }
}
