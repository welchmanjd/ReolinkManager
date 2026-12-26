// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ReolinkManager;

/// <summary>A month in which the days with recordings are green. Every day up to today can be chosen, because it is not
/// always known which days have recordings. The main window decides what to ask the cameras.</summary>
public partial class DayPicker : UserControl
{
    private static readonly CultureInfo Words = CultureInfo.GetCultureInfo("en-US");
    private static readonly Brush Green = Frozen(0xDD, 0xF1, 0xED), Pale = Frozen(0x8A, 0x9B, 0xA3);
    private readonly Button[] _days = new Button[42];
    internal DateOnly Month { get; private set; } // The first day of the month shown.
    internal event Action<DateOnly?>? Picked; // Null is the last 24 hours.
    internal event Action? MonthChanged;
    internal event Action? BatteryAsked;

    public DayPicker()
    {
        InitializeComponent();
        foreach (var name in Ui.T("日,月,火,水,木,金,土").Split(','))
            WeekDays.Children.Add(new TextBlock { Text = name, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)FindResource("Muted") });
        for (int i = 0; i < _days.Length; ++i)
        {
            var day = _days[i] = new Button { Height = 28, Margin = new Thickness(2), Padding = new Thickness(0) };
            day.Click += (_, _) => Picked?.Invoke((DateOnly)day.Tag);
            Days.Children.Add(day);
        }
    }

    /// <summary>A date as the buttons show it, with its year only if that is not the current one.</summary>
    internal static string DayText(DateOnly day, DateOnly today) => Ui.English
        ? day.ToString(day.Year == today.Year ? "ddd, MMM d" : "ddd, MMM d, yyyy", Words)
        : day.ToString(day.Year == today.Year ? "M/d" : "yyyy/M/d", CultureInfo.InvariantCulture)
            + $"（{Ui.T("日,月,火,水,木,金,土").Split(',')[(int)day.DayOfWeek]}）";

    internal void ShowMonthOf(DateOnly day) => Month = new DateOnly(day.Year, day.Month, 1);

    /// <summary>recorded is null while no camera has told the days of this month.</summary>
    internal void Display(DateOnly today, DateOnly? chosen, IReadOnlySet<DateOnly>? recorded, string note, string batteryNote, string batteryButton)
    {
        Recent.IsEnabled = chosen != null;
        Next.IsEnabled = Month.AddMonths(1) <= today;
        MonthName.Text = Ui.English ? Month.ToString("MMMM yyyy", Words) : $"{Month.Year}年{Month.Month}月";
        int first = (int)Month.DayOfWeek, last = first + DateTime.DaysInMonth(Month.Year, Month.Month);
        for (int i = 0; i < _days.Length; ++i)
        {
            var button = _days[i];
            button.Visibility = i < first ? Visibility.Hidden : i < last ? Visibility.Visible : Visibility.Collapsed;
            if (i < first || i >= last) continue;
            var day = Month.AddDays(i - first);
            bool has = recorded?.Contains(day) == true;
            button.Tag = day;
            button.Content = day.Day;
            button.IsEnabled = day <= today;
            button.FontWeight = has ? FontWeights.Bold : FontWeights.Normal;
            button.Background = day == chosen ? (Brush)FindResource("Accent") : has ? Green : Brushes.Transparent;
            button.Foreground = day == chosen ? Brushes.White : has ? (Brush)FindResource("Accent") : recorded == null ? (Brush)FindResource("Ink") : Pale;
            string name = DayText(day, today);
            AutomationProperties.SetName(button, has ? Ui.F($"{name} 録画あり") : name);
        }
        Note.Text = note;
        Note.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BatteryNote.Text = batteryNote;
        AskBattery.Content = batteryButton;
        BatteryRow.Visibility = batteryButton.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PickRecent(object sender, RoutedEventArgs e) => Picked?.Invoke(null);

    private void ShowPrevious(object sender, RoutedEventArgs e) => Turn(-1);

    private void ShowNext(object sender, RoutedEventArgs e) => Turn(1);

    private void FindBatteryDays(object sender, RoutedEventArgs e) => BatteryAsked?.Invoke();

    private void Turn(int months)
    {
        Month = Month.AddMonths(months);
        MonthChanged?.Invoke();
    }

    private static Brush Frozen(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
