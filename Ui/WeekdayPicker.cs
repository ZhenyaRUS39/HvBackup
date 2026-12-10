namespace HvBackup.Ui;

internal sealed class WeekdayPicker : FlowLayoutPanel
{
    public event EventHandler? SelectionChanged;

    public WeekdayPicker()
    {
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        WrapContents = false;
        Margin = Padding.Empty;
        ForeColor = Theme.Text;
        AccessibleName = "Дни недели";
        foreach (var day in new[] { 1, 2, 3, 4, 5, 6, 0 })
        {
            var box = new CheckBox
            {
                Tag = day,
                Text = ScheduleText.DayShort(day),
                AccessibleName = ScheduleText.DayFull(day),
                AutoSize = true,
                Margin = new Padding(0, 3, 7, 0)
            };
            box.CheckedChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
            Controls.Add(box);
        }
    }

    public IReadOnlyList<int> SelectedDays
    {
        get => Controls.OfType<CheckBox>().Where(box => box.Checked).Select(box => (int)box.Tag!).ToArray();
        set
        {
            foreach (var box in Controls.OfType<CheckBox>())
                box.Checked = value.Contains((int)box.Tag!);
        }
    }
}
