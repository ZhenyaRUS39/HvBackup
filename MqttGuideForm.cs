using HvBackup.Ui;

namespace HvBackup;

/// <summary>Справка для внешнего MQTT-клиента. Не подключается к брокеру и не запускает задания.</summary>
internal sealed class MqttGuideForm : Form
{
    private readonly ModernTabHost _tabs = new() { Dock = DockStyle.Fill };
    private readonly Label _feedback = LabelFor("Копирование в буфер обмена не запускает бэкап.");
    private readonly string _topic;
    private readonly string? _topicError;

    internal MqttGuideForm(string topic, bool allowStart, bool publish, IReadOnlyList<string> machines, string? selected)
    {
        _topic = topic;
        _topicError = MqttSettings.TopicError(topic);
        Text = "MQTT  •  Команды и легенда";
        Font = Theme.Body;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        ClientSize = new Size(810, 568);
        MinimumSize = new Size(710, 460);
        Padding = new Padding(12, 0, 12, 6);
        _tabs.AddPage("Запуск бэкапа", Launch(allowStart, publish, machines, selected));
        _tabs.AddPage("Топики", Topics());
        _tabs.AddPage("Легенда", Legend());
        _tabs.AddPage("Ответы и ошибки", Replies());

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(10, 4, 6, 4) };
        var close = new RoundedButton { Text = "Закрыть", Dock = DockStyle.Right, Width = 108 };
        close.Click += (_, _) => Close();
        CancelButton = close;
        footer.Controls.Add(_feedback);
        footer.Controls.Add(close);
        Controls.Add(_tabs);
        Controls.Add(footer);
    }

    internal void SelectPage(int page) => _tabs.Select(page);

    private Control Launch(bool allowStart, bool publish, IReadOnlyList<string> machines, string? selected)
    {
        var page = Page();
        var note = _topicError ?? (!allowStart
            ? "Включите «Разрешить запуск бэкапов по MQTT» в настройках и нажмите «Сохранить»."
            : "Сохраните настройки MQTT и оставьте HvBackup запущенным. В клиенте подключитесь к тому же брокеру.");
        Row(page, LabelFor(note, Theme.BodyBold, Theme.Accent), 32);

        Heading(page, "1    Выберите виртуальную машину");
        var vm = new ComboBox
        {
            AccessibleName = "Виртуальная машина", DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Theme.Card, ForeColor = Theme.Text, Dock = DockStyle.Fill, Margin = new Padding(4, 7, 8, 0),
            Enabled = machines.Count > 0, FlatStyle = FlatStyle.Flat
        };
        vm.Items.AddRange(machines.ToArray());
        var next = new RoundedButton { Text = "Новый запрос", Dock = DockStyle.Fill };
        Row(page, Pair(vm, next), 38);
        var hint = LabelFor("");
        Row(page, hint, 26);
        Heading(page, "2    В MQTT-клиенте подпишитесь на ответы  ·  Subscribe");
        Row(page, Field("Ответ", _topic + "/ack"), 38);
        if (publish) Row(page, Field("События", _topic + "/events"), 38);
        else Row(page, LabelFor("Чтобы видеть итог в events, включите «Отправлять статусы и события»."), 38);

        Heading(page, "3    Опубликуйте команду  ·  Publish");
        Row(page, LabelFor("Скопируйте топик и JSON в поля клиента. Выберите QoS 1, выключите Retain и нажмите Publish."), 25);
        Row(page, Field("Topic", MqttProtocol.StartTopic(_topic)), 38);
        var payload = ValueBox("Payload", "", true);
        var copy = CopyButton(payload, "Копировать JSON", true);
        Row(page, Pair(payload, copy, "Payload"), 59);
        Heading(page, "4    Проверьте ответ");
        Row(page, LabelFor("accepted = true означает, что задание в очереди. Найдите его по jobId в событиях или журнале.\n" +
            "succeeded — копия готова, failed — ошибка. При отказе проверьте reason на вкладке «Ответы и ошибки»."), 44);

        void Generate()
        {
            payload.Text = vm.SelectedItem is string name && _topicError == null ? MqttCommand.CreatePayload(name) : "";
            copy.Enabled = payload.Text.Length != 0;
            next.Enabled = copy.Enabled;
            hint.Text = machines.Count == 0 ? "Нет доступных ВМ. Обновите список в диспетчере и откройте это окно снова."
                : _topicError != null ? "Исправьте базовый топик в настройках MQTT."
                : !copy.Enabled ? "Имя этой ВМ нельзя передать в команде MQTT."
                : "Для следующего бэкапа нажмите «Новый запрос». Повтор того же requestId защищает от двойного запуска.";
        }
        if (vm.Items.Count > 0) vm.SelectedIndex = Math.Max(0, vm.Items.IndexOf(selected ?? ""));
        Generate();
        vm.SelectedIndexChanged += (_, _) =>
        {
            Generate();
            _feedback.Text = copy.Enabled ? "Выбрана другая ВМ. Скопируйте обновлённый JSON." : hint.Text;
        };
        next.Click += (_, _) =>
        {
            Generate();
            _feedback.Text = "Создан новый requestId. Скопируйте обновлённый JSON.";
        };
        return page;
    }

    private Control Topics()
    {
        var page = Page();
        Row(page, LabelFor(_topicError ?? "Направления указаны со стороны внешнего MQTT-клиента. Для всех топиков используйте QoS 1.",
            Theme.BodyBold, Theme.Accent), 35);
        void Topic(string title, string path, string action)
        {
            Row(page, LabelFor(title, Theme.BodyBold, Theme.Text), 34);
            Row(page, Field(action, path), 43);
        }
        Topic("Старт одной ВМ  ·  JSON с именем ВМ и requestId. Выключите Retain.", MqttProtocol.StartTopic(_topic), "Publish");
        Topic("Ответ на команду  ·  Принятое задание или причина отказа. Подпишитесь до отправки.", _topic + "/ack", "Subscribe");
        Topic("События  ·  Этапы и результат копирования. Подпишитесь до отправки.", _topic + "/events", "Subscribe");
        Topic("Статус  ·  Очередь, активное задание, прогресс, ВМ и расписания. Брокер хранит последний снимок.", _topic + "/status", "Subscribe");
        Topic("Доступность  ·  online или offline. Брокер хранит последнее значение.", _topic + "/availability", "Subscribe");
        Row(page, LabelFor("Для событий, статуса и доступности включите отправку статусов и событий. Ответы работают и без неё."), 40);
        return page;
    }

    private static Control Legend()
    {
        var page = Page();
        Heading(page, "Доступность хоста  ·  availability");
        Code(page, "online / offline", "HvBackup на связи / связь потеряна. При offline сохранённый status может устареть.");
        Heading(page, "Состояние  ·  status → state");
        Code(page, "idle / loading", "Программа ждёт задания / обновляет список ВМ.");
        Code(page, "queued / running", "Есть задания в очереди / идёт копирование.");
        Code(page, "restoring / error", "Идёт восстановление / не удалось получить список ВМ.");
        Heading(page, "События  ·  events → event");
        Code(page, "queued / started", "Задание в очереди / началось копирование.");
        Code(page, "succeeded / failed", "Копия создана / произошла ошибка. Подробности есть в журнале HvBackup.");
        Code(page, "cancelled / skipped", "Копирование отменено / задание пропущено.");
        Code(page, "removed", "Задание удалено из очереди. Файлы копии не затронуты.");
        Heading(page, "Как сопоставить сообщения");
        Code(page, "vm / jobId / requestId", "Имя ВМ / номер задания в HvBackup / идентификатор запроса от отправителя.");
        Code(page, "source / time", "Источник запуска (mqtt — команда, schedule — расписание) / время в UTC.");
        Code(page, "bytes / durationSeconds", "Объём в байтах / длительность в секундах. Эти поля есть в итоговых событиях.");
        return page;
    }

    private static Control Replies()
    {
        var page = Page();
        Heading(page, "Управление · отдельное разрешение в настройках MQTT");
        Code(page, "command/stop", "Остановить текущее задание. Передайте vm, jobId из active и новый requestId.");
        Code(page, "command/dequeue", "Снять одно ожидающее задание. Передайте vm, jobId из queue и новый requestId.");
        Code(page, "command/speed", "Передайте vm, requestId и speedLimitMBps (0–100000). Ноль снимает лимит.");
        Code(page, "command/refresh", "Передайте только новый requestId. Дождитесь его в refreshId в status после опроса Hyper-V.");
        Code(page, "command/rule", "Укажите vm, requestId и rule. Включите разрешение на изменение расписаний ВМ.");
        Code(page, "rule", "Пример на пн и пт по часам сервера — {\"mode\":\"weekly\",\"days\":\"1,5\",\"time\":\"03:00\"}.");
        Code(page, "off / interval / daily / weekly", "Выключить / каждые minutes минут / ежедневно / по дням. Второе время — second.");
        Heading(page, "Подтверждение команды  ·  ack");
        Code(page, "accepted = true", "Команда принята. Для заданий проверяйте события по jobId.");
        Code(page, "duplicate = true", "Этот запрос уже принят. Для новой копии создайте JSON с новым requestId.");
        Code(page, "accepted = false", "Команда отклонена. Найдите значение поля reason в списке ниже.");
        Heading(page, "Причины отказа  ·  reason");
        Code(page, "unknown_vm", "ВМ не найдена. Обновите список машин и скопируйте команду заново.");
        Code(page, "busy", "Эта ВМ уже в очереди или копируется. Дождитесь окончания задания.");
        Code(page, "invalid_payload", "Проверьте формат JSON. Скопируйте поле Payload целиком без лишних кавычек.");
        Code(page, "request_id_conflict", "Этот requestId уже использован для другой ВМ. Нажмите «Новый запрос».");
        Code(page, "unavailable", "Список ВМ недоступен. Проверьте доступ к Hyper-V и обновите диспетчер.");
        Heading(page, "Ответа нет");
        Row(page, LabelFor("Проверьте, что HvBackup запущен, команды разрешены, настройки сохранены и статус — «Подключено».\n" +
            "В клиенте проверьте брокер, точное имя топика и права на публикацию. Подпишитесь на ack до отправки.\n" +
            "Ответы не сохраняются на брокере. Проверьте очередь до повтора команды."), 75);
        return page;
    }

    private static TableLayoutPanel Page()
    {
        var page = new TableLayoutPanel
        {
            ColumnCount = 1, AutoScroll = true, Padding = new Padding(6, 0, 6, 6), BackColor = Theme.Window
        };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return page;
    }

    private static void Row(TableLayoutPanel page, Control content, int height)
    {
        int index = page.RowStyles.Count;
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        page.Controls.Add(content, 0, index);
    }

    private static Label LabelFor(string text, Font? font = null, Color? color = null) => new()
    {
        Text = text, Font = font ?? Theme.Body, ForeColor = color ?? Theme.TextSecondary,
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
    };

    private static void Heading(TableLayoutPanel page, string text) =>
        Row(page, LabelFor(text, Theme.BodyBold, Theme.Text), 32);

    private static void Code(TableLayoutPanel page, string code, string text)
    {
        var row = new Panel { Dock = DockStyle.Fill, Margin = new Padding(2, 0, 2, 1), BackColor = Theme.Card };
        var key = LabelFor(" " + code, Theme.Mono, Theme.Accent);
        key.Dock = DockStyle.Left;
        key.Width = 192;
        row.Controls.Add(LabelFor(text, Theme.Body, Theme.Text));
        row.Controls.Add(key);
        Row(page, row, 30);
    }

    private Control Field(string label, string value)
    {
        var field = ValueBox(label, _topicError == null ? value : "");
        return Pair(field, CopyButton(field, "Копировать"), label);
    }

    private static TextBox ValueBox(string name, string text, bool multi = false) => new()
    {
        AccessibleName = name, Text = text, ReadOnly = true, Font = Theme.Mono, BackColor = Theme.Card,
        ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Multiline = multi,
        ScrollBars = multi ? ScrollBars.Vertical : ScrollBars.None, Dock = DockStyle.Fill,
        Margin = new Padding(4, multi ? 3 : 7, 8, 3)
    };

    private RoundedButton CopyButton(TextBox field, string text, bool primary = false)
    {
        var button = new RoundedButton
        {
            Text = text, Dock = DockStyle.Fill, Enabled = field.TextLength > 0,
            Appearance = primary ? RoundedButton.ButtonKind.Accent : RoundedButton.ButtonKind.Neutral,
            AccessibleName = text + " · " + field.AccessibleName
        };
        button.Click += (_, _) =>
        {
            if (field.TextLength == 0) return;
            try
            {
                Clipboard.SetText(field.Text);
                _feedback.Text = field.AccessibleName == "Payload" ? "JSON для запуска скопирован." : "Топик скопирован.";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                field.Focus();
                field.SelectAll();
                _feedback.Text = "Буфер обмена занят. Нажмите Ctrl+C для копирования.";
            }
        };
        return button;
    }

    private static Control Pair(Control value, Control action, string? label = null)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, label == null ? 0 : 94));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 152));
        if (label != null) row.Controls.Add(LabelFor(label, Theme.BodyBold, Theme.Text), 0, 0);
        row.Controls.Add(value, 1, 0);
        row.Controls.Add(action, 2, 0);
        return row;
    }
}
