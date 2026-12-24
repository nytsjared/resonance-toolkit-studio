// Resonance Toolkit: Studio - the log page: this session's lines, read from StudioLog twice a second while the page is shown.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ResonanceStudio.Base;
using Serilog.Events;

namespace ResonanceStudio.Views;

public partial class WuwaLogPage
{
    private const int Shown = 20000;

    public sealed class Row
    {
        public Row(LogLine l) { Clock = l.Time.ToString("HH:mm:ss"); Text = l.Text; Kind = l.Level >= LogEventLevel.Error ? 2 : l.Level == LogEventLevel.Warning ? 1 : 0; }
        public string Clock { get; }
        public string Text { get; }
        public int Kind { get; }
    }

    /// <summary>Adds many rows with one notice, so a full page fills at once.</summary>
    private sealed class RowList : ObservableCollection<Row>
    {
        public void Add(List<Row> rows)
        {
            if (rows.Count <= 50) { foreach (var r in rows) Add(r); return; }
            foreach (var r in rows) Items.Add(r);
            Notice();
        }

        public void Cut(int count) { for (int i = 0; i < count; i++) Items.RemoveAt(0); Notice(); }

        private void Notice()
        {
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private readonly RowList _rows = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private long _last;

    public WuwaLogPage()
    {
        InitializeComponent();
        LineList.ItemsSource = _rows;
        _timer.Tick += (_, _) => Read();
        IsVisibleChanged += (_, _) => { if (IsVisible) { Read(); _timer.Start(); } else _timer.Stop(); };
        Unloaded += (_, _) => _timer.Stop();
        Read();
    }

    private bool Wanted(LogLine l) => (ProblemsButton.IsChecked != true || l.Level >= LogEventLevel.Warning)
                                      && (SearchBox.Text.Length == 0 || l.Text.Contains(SearchBox.Text, StringComparison.OrdinalIgnoreCase));

    /// <summary>The lines since the last look; the list follows while it is at its end.</summary>
    private void Read()
    {
        var lines = StudioLog.After(_last);
        if (lines.Count == 0) return;
        bool first = _last == 0, follow = first || AtEnd();
        _last = lines[^1].Number;
        var rows = lines.Where(Wanted).Select(l => new Row(l)).ToList();
        if (rows.Count > 0)
        {
            _rows.Add(rows);
            if (_rows.Count > Shown + 1000) _rows.Cut(_rows.Count - Shown);
            if (follow) LineList.ScrollIntoView(_rows[^1]);
        }
        Count();
    }

    private bool AtEnd() => Scroller(LineList) is not { } s || s.VerticalOffset >= s.ScrollableHeight - 40;

    private static ScrollViewer Scroller(DependencyObject o)
    {
        if (o is ScrollViewer s) return s;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) if (Scroller(VisualTreeHelper.GetChild(o, i)) is { } found) return found;
        return null;
    }

    private void Count()
    {
        int problems = _rows.Count(r => r.Kind > 0);
        CountText.Text = $"{_rows.Count:N0} lines" + (problems > 0 ? $" · {problems:N0} problems" : "");
    }

    private void Again()
    {
        if (LineList == null) return;   // still being built
        _rows.Clear();
        _last = 0;
        Read();
        Count();
    }

    private void OnFilter(object sender, RoutedEventArgs e) => Again();
    private void OnSearch(object sender, TextChangedEventArgs e) => Again();

    private void OnListKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { OnCopy(sender, e); e.Handled = true; }
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        var chosen = new HashSet<Row>(LineList.SelectedItems.Cast<Row>());
        var text = new StringBuilder();
        foreach (var r in _rows) if (chosen.Count == 0 || chosen.Contains(r)) text.Append(r.Clock).Append("  ").AppendLine(r.Text);
        CountText.Text = ClipboardText.Set(text.ToString()) ? "Copied" : "The clipboard is in use by another program; try again";
    }

    private void OnFolder(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{StudioData.Logs}\"") { UseShellExecute = true });
}
