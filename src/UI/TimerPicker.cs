using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

internal sealed partial class Dashboard
{
    Popup ShutdownPicker => C<Popup>("ShutdownPicker");

    void InitTimerPicker()
    {
        Check("ShutdownEnabled").Click += (s,e) => Safe(() => {
            if (Check("ShutdownEnabled").IsChecked == true) RepeatShutdown();
            else CancelShutdown();
        });
        Click("ShutdownTime", () => {
            var time = PickerTime();
            Box("ShutdownHour").Text = time.Hour.ToString("00");
            Box("ShutdownMinute").Text = time.Minute.ToString("00");
            CheckPickerTime();
            ShutdownPicker.IsOpen = true;
        });
        ShutdownPicker.Opened += (s,e) => Box("ShutdownHour").Focus();
        w.Deactivated += (s,e) => ShutdownPicker.IsOpen = false;
        foreach (int minutes in new[] { 30, 60, 120, 180 })
            Click("After" + minutes, () => {
                ShutdownPicker.IsOpen = false;
                ScheduleShutdown(minutes, 0, 0);
            });

        InitTimeField("Hour", 23);
        InitTimeField("Minute", 59);
        timer.Tick += (s,e) => { if (ShutdownPicker.IsOpen) CheckPickerTime(); };
        Click("ApplyShutdown", ApplyPickerTime);
        C<StackPanel>("ShutdownEditor").PreviewKeyDown += (s,e) => {
            if (e.Key == Key.Escape) {
                ShutdownPicker.IsOpen = false;
                e.Handled = true;
            } else if (e.Key == Key.Enter && e.OriginalSource is TextBox) {
                Safe(ApplyPickerTime);
                e.Handled = true;
            }
        };
    }

    void RenderTimerPicker(bool enabled, string time, string remaining)
    {
        Check("ShutdownEnabled").IsChecked = enabled;
        Text("ShutdownTimeText", time);
        Text("ShutdownRemaining", remaining);
    }

    void InitTimeField(string unit, int maximum)
    {
        var box = Box("Shutdown" + unit);
        Action<int> step = delta => {
            int.TryParse(box.Text, out int value);
            box.Text = Math.Max(0, Math.Min(maximum, value + delta)).ToString("00");
            box.SelectAll();
        };
        Click(unit + "Up", () => step(1));
        Click(unit + "Down", () => step(-1));
        box.PreviewMouseWheel += (s,e) => { step(Math.Sign(e.Delta)); e.Handled = true; };
        box.PreviewKeyDown += (s,e) => {
            if (e.Key == Key.Up || e.Key == Key.Down) {
                step(e.Key == Key.Up ? 1 : -1);
                e.Handled = true;
            }
        };
        box.PreviewTextInput += (s,e) => {
            foreach (char ch in e.Text) if (ch < '0' || ch > '9') e.Handled = true;
        };
        box.GotKeyboardFocus += (s,e) => box.SelectAll();
        box.PreviewMouseLeftButtonDown += (s,e) => {
            if (!box.IsKeyboardFocused) { box.Focus(); e.Handled = true; }
        };
        box.LostKeyboardFocus += (s,e) => {
            if (box.Text.Length == 1 && char.IsDigit(box.Text[0])) box.Text = "0" + box.Text;
        };
        box.TextChanged += (s,e) => CheckPickerTime();
    }

    bool CheckPickerTime()
    {
        bool valid = CheckTimeField("Hour", 23, out int hour);
        valid &= CheckTimeField("Minute", 59, out int minute);
        var now = DateTime.UtcNow;
        var next = valid ? new ShutdownPlan(hour * 60 + minute, now) : null;
        bool ready = valid && next.CanArm(now);
        B("ApplyShutdown").IsEnabled = ready;
        Text("ShutdownDay", !valid ? "请输入有效时间" : !ready ? "至少提前 1 分钟" :
            next.DueUtc.ToLocalTime().Date == now.ToLocalTime().Date ? "今天" : "明天");
        return ready;
    }

    bool CheckTimeField(string unit, int maximum, out int value)
    {
        bool valid = int.TryParse(Box("Shutdown" + unit).Text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out value) && value <= maximum;
        B(unit + "Up").IsEnabled = !valid || value < maximum;
        B(unit + "Down").IsEnabled = !valid || value > 0;
        return valid;
    }

    void ApplyPickerTime()
    {
        if (!CheckPickerTime()) return;
        ShutdownPicker.IsOpen = false;
        ScheduleShutdown(0, int.Parse(Box("ShutdownHour").Text), int.Parse(Box("ShutdownMinute").Text));
    }
}
