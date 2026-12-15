using HvBackup.Ui;

namespace HvBackup;

internal static class RecoverySources
{
    internal sealed record RemoteCopy(string VmName, string Stamp, string RemotePath, bool Pinned);

    internal static async Task<List<RemoteCopy>> ListFtpAsync(AppSettings settings, IEnumerable<string> filter,
        CancellationToken ct, Action<string> warning)
    {
        using var ftp = FtpClient.FromSettings(settings);
        await ftp.ConnectAsync();
        var names = filter.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
        {
            foreach (var entry in await ftp.ListAsync(settings.FtpRemoteDir))
                if (entry.IsDirectory && ValidComponent(entry.Name)) names.Add(entry.Name);
            names.UnionWith(settings.PerVm.Keys.Where(n => settings.ForVm(n).FtpEnabled));
        }

        var found = new List<RemoteCopy>();
        foreach (var name in names.Where(ValidComponent))
        {
            ct.ThrowIfCancellationRequested();
            var root = BackupEngine.FtpVmPath(settings.ForVm(name), name);
            try
            {
                var copies = await BackupEngine.FtpCopiesAsync(ftp, root, name, ct);
                foreach (var item in copies)
                    found.Add(new(name, item.Name, root + "/" + item.Name, item.Pinned));
            }
            catch (FtpException ex) { warning(root + " — " + ex.Message); }
        }
        return found.OrderByDescending(x => x.Stamp, StringComparer.Ordinal).ToList();
    }

    private static bool ValidComponent(string s) => !string.IsNullOrWhiteSpace(s) && s is not ("." or "..")
        && !s.Contains('/') && !s.Contains('\\') && !s.Any(char.IsControl);

    internal static async Task<BackupCopyInfo> DownloadAsync(AppSettings settings, RemoteCopy remote,
        string target, CancellationToken ct)
    {
        using var lease = DestinationStore.Acquire(remote.VmName);
        using var ftp = FtpClient.FromSettings(settings.ForVm(remote.VmName));
        await ftp.ConnectAsync();
        await ftp.DownloadCopyAsync(remote.RemotePath, target, ct);
        var copy = RestoreEngine.Describe(target);
        if (copy == null || !string.Equals(copy.VmName, remote.VmName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Загруженная копия не распознана. Проверьте " + target);
        return copy;
    }

    // Прокрутка сохраняет весь список даже для сотен копий.
    private static Form ListDialog(string title, string text, string action, bool destructive, out ListView list)
    {
        var dialog = new Form
        {
            Text = title, BackColor = Theme.Window, ForeColor = Theme.Text, Font = Theme.Body,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MinimizeBox = false,
            ClientSize = new Size(782, 385), MinimumSize = new Size(644, 336), Padding = new Padding(16)
        };
        list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false,
            HideSelection = false, BackColor = Theme.Card, ForeColor = Theme.Text,
            HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.None
        };
        var accept = new RoundedButton
        {
            Text = action, DialogResult = DialogResult.OK, Width = 190, Height = 36,
            Appearance = destructive ? RoundedButton.ButtonKind.Danger : RoundedButton.ButtonKind.Accent
        };
        var cancel = new RoundedButton { Text = "Отмена", DialogResult = DialogResult.Cancel, Height = 36 };
        var controls = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 52, FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 8, 0, 0)
        };
        controls.Controls.AddRange([cancel, accept]);
        dialog.Controls.Add(list);
        dialog.Controls.Add(new Label
        {
            Dock = DockStyle.Top, Text = text, Height = 55, Font = Theme.BodyBold, UseMnemonic = false,
            AutoEllipsis = true
        });
        dialog.Controls.Add(controls);
        dialog.CancelButton = cancel;
        if (destructive) dialog.AcceptButton = cancel;
        return dialog;
    }

    internal static RemoteCopy? PickRemote(IWin32Window owner, List<RemoteCopy> copies, string server)
    {
        using var dialog = ListDialog("Версии на " + server, "Выберите копию для скачивания в локальную папку.\n" +
            "Восстановление и проверки будут доступны после загрузки.", "Скачать в папку…", false, out var list);
        list.Columns.Add("Машина", 155);
        list.Columns.Add("Дата копии", 154);
        list.Columns.Add("Защита", 77);
        list.Columns.Add("Папка на сервере", 346);
        foreach (var c in copies)
            list.Items.Add(new ListViewItem(new[] { c.VmName, c.Stamp, c.Pinned ? "Есть" : "Нет", c.RemotePath }) { Tag = c });
        list.Items[0].Selected = true;
        return dialog.ShowDialog(owner) == DialogResult.OK && list.SelectedItems.Count == 1
            ? (RemoteCopy?)list.SelectedItems[0].Tag : null;
    }

    internal static bool ConfirmDelete(IWin32Window owner, BackupCopyInfo[] copies)
    {
        if (copies is [var copy])
            return MessageBox.Show(owner,
                $"Безвозвратно удалить копию «{copy.VmName}» от {copy.CreatedText} ({copy.SizeText})?\n\n{copy.Folder}",
                "Удалить копию", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        var count = copies.Select(c => c.VmName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var bytes = copies.Sum(c => c.SizeBytes);
        using var dialog = ListDialog("Подтверждение очистки",
            $"ВМ — {count}     Версий — {copies.Length}     Объём — {ThrottledCopier.FormatBytes(bytes)} ({bytes:N0} байт)\n" +
            "Все перечисленные папки будут удалены безвозвратно. Проверьте список перед удалением.",
            "Удалить безвозвратно", true, out var list);
        list.Columns.Add("Машина", 150);
        list.Columns.Add("Дата копии", 134);
        list.Columns.Add("Объём", 95);
        list.Columns.Add("Удаляемая папка", 340);
        foreach (var c in copies.OrderBy(c => c.VmName))
            list.Items.Add(new ListViewItem(new[] { c.VmName, c.CreatedText, c.SizeText, c.Folder }));
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}
