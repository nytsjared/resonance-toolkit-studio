// Resonance Toolkit: Studio - the panel of a newer version, see Updates.
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using ResonanceStudio.Base;

namespace ResonanceStudio.Views;

public partial class WuwaUpdate
{
    private string _shown;

    public WuwaUpdate()
    {
        InitializeComponent();
        Updates.Changed += Refresh;
        Refresh();
    }

    public void Shutdown() => Updates.Changed -= Refresh;

    /// <summary>The user is done with it for now: its button closes the panel.</summary>
    public event Action Done;

    public void Refresh()
    {
        var r = Updates.Newest;
        if (r == null) return;
        if (_shown != r.Version)
        {
            _shown = r.Version;
            TitleText.Text = "Version " + r.Version;
            SubText.Text = string.Join("  ·  ", new[]
            {
                r.Date != default ? r.Date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) : null,
                r.Size > 0 ? $"{r.Size / 1e6:N0} MB" : null, "you have " + Updates.Current,
            }.Where(x => x != null));
            NotesText.Inlines.Clear();
            NotesText.Inlines.AddRange(Notes(r.Notes));
        }
        var step = Updates.Step;
        Bar.Visibility = step == UpdateStep.Loading ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value = Updates.Progress;
        MainButton.Visibility = r.Zip != null ? Visibility.Visible : Visibility.Collapsed;
        MainButton.Content = step switch { UpdateStep.Loading => "Cancel", UpdateStep.Ready => "Restart now", _ => "Download and install" };
        SkipButton.Visibility = step == UpdateStep.Found && !Updates.Skipped ? Visibility.Visible : Visibility.Collapsed;
        StateText.Text = Updates.Problem ?? step switch
        {
            UpdateStep.Loading => Updates.Progress < 0.9 ? $"Downloading, {Updates.Progress / 0.9 * 100:0} %. You can keep working." : "Checking and unpacking it ...",
            UpdateStep.Ready => "It is downloaded and checked. It goes in when the Studio closes, or now with a restart.",
            _ => r.Why ?? "Your settings and exports stay as they are.",
        };
    }

    private void OnMain(object sender, RoutedEventArgs e)
    {
        switch (Updates.Step)
        {
            case UpdateStep.Loading: Updates.Cancel(); break;
            case UpdateStep.Ready: Done?.Invoke(); App.Restart(); break;
            case UpdateStep.Found: _ = Updates.Download(); break;
        }
    }

    private void OnPage(object sender, RoutedEventArgs e) => Open(Updates.Newest?.Page);

    private void OnSkip(object sender, RoutedEventArgs e) { Done?.Invoke(); Updates.Skip(); }

    public static void Open(string page) => Process.Start(new ProcessStartInfo { FileName = page ?? Updates.Page, UseShellExecute = true });

    /// <summary>A release's text as lines to read: headings bold, lists with dots, no links. What it says about downloading by hand is left out.</summary>
    private static System.Collections.Generic.IEnumerable<Inline> Notes(string text)
    {
        bool skip = false, first = true, gap = false;
        foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            var head = Regex.Match(line, @"^#+\s*(.+)$");
            if (head.Success) skip = head.Groups[1].Value.StartsWith("Download", StringComparison.OrdinalIgnoreCase);
            if (skip) continue;
            if (line.Length == 0) { gap = !first; continue; }
            string words = head.Success ? head.Groups[1].Value : line;
            words = Regex.Replace(words, @"!?\[([^\]]*)\]\([^)]*\)", "$1").Replace("**", "").Replace("`", "");
            words = Regex.Replace(words, @"^[-*]\s+", "•  ");
            if (!first) yield return new LineBreak();
            if (gap) yield return new LineBreak();
            yield return head.Success ? new Bold(new Run(words)) : new Run(words);
            first = gap = false;
        }
        if (first) yield return new Run("Its page says what is new.");
    }
}
