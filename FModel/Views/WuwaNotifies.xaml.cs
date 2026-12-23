// ---- WuWa: Rebuild Notifies (our own code, not upstream FModel; see WUWA_INTEGRATION.md). ----
// notifies.json for every .ueanim already in the Exports folder, each clip read from the
// paks into its folder's WW_Notifies.json (WuwaExtract.NotifiesStore.Rebuild, the CLI's --rebuild-notifies). Cinematic
// Sequence clips when ticked (the default: they are cheap). After a clean run it offers to delete the old root notifies.json.
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FModel.Services;
using FModel.Settings;
using FModel.ViewModels;
using WuwaExtract;

namespace FModel.Views;

public partial class WuwaNotifies
{
    // measured on a full character export: clips per second with the default threads
    private const double ClipsPerSecond = 150;
    private CancellationTokenSource _cts;
    private int _clips, _sequences;

    public WuwaNotifies()
    {
        InitializeComponent();
        Loaded += async (_, _) => await LoadCounts();
    }

    private static string ExportRoot => UserSettings.Default.PropertiesDirectory;

    private async Task LoadCounts()
    {
        TotalText.Text = "Counting the clips in the Exports folder ...";
        string root = ExportRoot;
        (_clips, _sequences) = await Task.Run(() =>
        {
            var files = new[] { "Client", "Engine" }.Select(t => Path.Combine(root, t)).Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, "*.ueanim", SearchOption.AllDirectories));
            var pkgs = NotifiesStore.PackagesOf(root, files);
            int seq = pkgs.Count(p => p.StartsWith(NotifiesStore.SequenceFolder, StringComparison.OrdinalIgnoreCase));
            return (pkgs.Count - seq, seq);
        });
        Refresh();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (TotalText == null) return;
        int n = _clips + (SequencesBox.IsChecked == true ? _sequences : 0);
        TotalText.Text = $"{n:N0} clips to read, about {Duration(n / ClipsPerSecond)}" +
                         (SequencesBox.IsChecked == true ? "" : $" ({_sequences:N0} cinematic clips left out)");
    }

    private static string Duration(double s) => s < 90 ? $"{s:F0} s" : s < 5400 ? $"{s / 60:F0} min" : $"{s / 3600:F1} h";

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        _cts = new CancellationTokenSource();
        StartButton.IsEnabled = false; CancelButton.IsEnabled = true; SequencesBox.IsEnabled = false;
        ReportBox.Text = ""; Bar.Value = 0;
        var report = new StringBuilder();
        void Log(string msg)
        {
            Serilog.Log.Information(msg);
            Dispatcher.BeginInvoke(() => { report.AppendLine(msg.StartsWith("notifies: ") ? msg.Substring(10) : msg); ReportBox.Text = report.ToString(); ReportBox.ScrollToEnd(); });
        }
        long last = 0;
        void Progress(int done, int total, string label)
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref last) < 100 && done < total && !label.StartsWith("writing")) return;
            Interlocked.Exchange(ref last, now);
            Dispatcher.BeginInvoke(() => { Bar.Value = total > 0 ? (double)done / total : 0; ProgressText.Text = $"{done:N0} / {total:N0}  {label}"; });
        }
        var opt = new NotifiesStore.Options(SequencesBox.IsChecked == true);
        NotifiesStore.Result result = null;
        try
        {
            await ApplicationService.ApplicationView.CUE4Parse.LoadVirtualPaths();
            var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
            var ct = _cts.Token;
            string root = ExportRoot, version = WuwaChainExport.GameVersionOfInstall();
            result = await Task.Run(() => NotifiesStore.Rebuild(provider, root, opt, version, WuwaChainExport.NotifiesTool, Log, Progress, ct));
        }
        catch (Exception x) { report.AppendLine($"failed: {x.GetType().Name}: {x.Message}"); ReportBox.Text = report.ToString(); }
        finally
        {
            StartButton.IsEnabled = true; CancelButton.IsEnabled = false; SequencesBox.IsEnabled = true;
            _cts?.Dispose(); _cts = null;
        }
        if (result != null)
        {
            ProgressText.Text = (result.Cancelled ? "Cancelled: " : "Done: ") + $"{result.Built:N0} clips, {result.Failed:N0} failed, " +
                                $"{result.Written.Files:N0} WW_Notifies.json files ({result.Written.Bytes / 1048576.0:F0} MB), {Duration(result.Seconds)}";
            Bar.Value = result.Cancelled ? Bar.Value : 1;
        }
    }

    private static string OldFile => Path.Combine(ExportRoot, Notifies.FileName);

    private void OnDeleteOld(object sender, RoutedEventArgs e)
    {
        try { File.Delete(OldFile); ProgressText.Text = "Deleted " + OldFile; DeleteOldButton.Visibility = Visibility.Collapsed; }
        catch (Exception x) { ProgressText.Text = $"Could not delete {OldFile}: {x.Message}"; }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        ProgressText.Text = "Cancelling, then writing the clips read so far ...";
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _cts?.Cancel();
        base.OnClosing(e);
    }
}
