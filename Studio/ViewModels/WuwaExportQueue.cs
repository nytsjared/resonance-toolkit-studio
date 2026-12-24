// ==== WuWa: one export queue for the Studio's three modes (our own code) ====
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

namespace ResonanceStudio.ViewModels;

public enum WuwaJobState { Waiting, Exporting, Done, Failed, Cancelled }

/// <summary>One export started from a Studio mode: it waits for its turn, runs, and stays in the list when it ends.</summary>
public sealed class WuwaExportJob : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public string Mode { get; init; }
    public string Name { get; init; }
    /// <summary>Stops the export while it runs (the mode's own cancel).</summary>
    public Action CancelRunning { get; init; }
    /// <summary>What exactly it exports, so the same export is not lined up twice; null when that does not matter.</summary>
    public string Key { get; init; }
    internal readonly TaskCompletionSource<bool> Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Completes when the job's turn comes (it is then Exporting) or it was taken out of the queue (Cancelled).</summary>
    public Task WaitTurnAsync() => Turn.Task;

    private WuwaJobState _state;
    public WuwaJobState State { get => _state; internal set { _state = value; Changed(nameof(State)); Changed(nameof(StateText)); Changed(nameof(CanCancel)); } }
    private double _progress;
    public double Progress { get => _progress; private set { _progress = value; Changed(nameof(Progress)); Changed(nameof(StateText)); } }
    private string _result;
    public string Result { get => _result; private set { _result = value; Changed(nameof(Result)); } }
    public string Folder { get; internal set; }
    /// <summary>It ran to its end, but some files could not be written.</summary>
    public bool Problems { get; private set; }
    /// <summary>The file to highlight when the folder is opened (one exported model), or null.</summary>
    public string SelectFile { get; internal set; }

    public bool Active => State is WuwaJobState.Waiting or WuwaJobState.Exporting;
    public bool CanCancel => Active;
    public string StateText => State switch
    {
        WuwaJobState.Waiting => "waiting",
        WuwaJobState.Exporting => $"{Progress * 100:0} %",
        WuwaJobState.Done => Problems ? "problems" : "done",
        WuwaJobState.Failed => "failed",
        _ => "cancelled"
    };

    /// <summary>Progress of the running export, 0 to 1 (call on the UI thread).</summary>
    public void Report(double f)
    {
        f = Math.Clamp(f, 0, 1);
        if (Math.Abs(f - _progress) < 0.005 && f < 1) return;
        Progress = f;
        WuwaExportQueue.RaiseChanged();
    }

    internal void End(WuwaJobState state, string result, string folder, string selectFile, bool problems)
    {
        Problems = problems;
        State = state; Result = result; Folder = folder; SelectFile = selectFile;
        if (state == WuwaJobState.Done) Progress = 1;
    }
}

/// <summary>Exports from every Studio mode run here one after another: two at once would compete for memory and the same game files.
/// All members are called on the UI thread.</summary>
public static class WuwaExportQueue
{
    public static ObservableCollection<WuwaExportJob> Jobs { get; } = new();
    public static event Action Changed;
    internal static void RaiseChanged() => Changed?.Invoke();

    public static WuwaExportJob Running => Jobs.FirstOrDefault(j => j.State == WuwaJobState.Exporting);
    public static int Waiting => Jobs.Count(j => j.State == WuwaJobState.Waiting);
    public static bool Busy => Jobs.Any(j => j.Active);

    /// <summary>Adds a job and returns it at once, so the caller holds it (and can cancel it) while it waits; await
    /// job.WaitTurnAsync() before running. The caller must Finish it whatever happens.</summary>
    public static WuwaExportJob Add(string mode, string name, Action cancelRunning, string key = null)
    {
        var job = new WuwaExportJob { Mode = mode, Name = name, CancelRunning = cancelRunning, Key = key };
        job.State = WuwaJobState.Waiting;
        Jobs.Insert(0, job);
        while (Jobs.Count > 30 && Jobs.LastOrDefault(j => !j.Active) is { } old) Jobs.Remove(old);
        StartNext();
        RaiseChanged();
        return job;
    }

    /// <summary>Adds a job and waits for its turn. The job comes back Exporting, or Cancelled when it was taken out of the queue while waiting.</summary>
    public static async Task<WuwaExportJob> EnqueueAsync(string mode, string name, Action cancelRunning)
    {
        var job = Add(mode, name, cancelRunning);
        await job.WaitTurnAsync();
        return job;
    }

    /// <summary>Ends a job (done, failed or cancelled) and starts the next one waiting.</summary>
    /// <param name="folder">Where the export went: the exported model's own folder (or the folder all exported models share), not the Exports root.</param>
    /// <param name="selectFile">For one exported model: its file, highlighted when the folder is opened.</param>
    public static void Finish(WuwaExportJob job, WuwaJobState state, string result = null, string folder = null, string selectFile = null, bool problems = false)
    {
        if (job == null || !job.Active) return;
        bool wasWaiting = job.State == WuwaJobState.Waiting;
        job.End(state, result, folder, selectFile, problems);
        if (wasWaiting) job.Turn.TrySetResult(false);
        StartNext();
        RaiseChanged();
    }

    /// <summary>Takes a waiting job out of the queue, or stops a running one.</summary>
    public static void Cancel(WuwaExportJob job)
    {
        if (job == null) return;
        if (job.State == WuwaJobState.Waiting) Finish(job, WuwaJobState.Cancelled, "Taken out of the queue before it started.");
        else if (job.State == WuwaJobState.Exporting) job.CancelRunning?.Invoke();
    }

    /// <summary>True when the same export (WuwaExportJob.Key) already runs or waits.</summary>
    public static bool Has(string mode, string key) => key != null && Jobs.Any(j => j.Active && j.Mode == mode && j.Key == key);

    /// <summary>A mode's waiting jobs in one line, the next one first ("Next: A, B and 3 more"), or null when none waits.</summary>
    public static string WaitingText(string mode)
    {
        var names = Jobs.Where(j => j.State == WuwaJobState.Waiting && j.Mode == mode).Select(j => j.Name).Reverse().ToList();
        return names.Count == 0 ? null : "Next: " + string.Join(", ", names.Take(4)) + (names.Count > 4 ? $" and {names.Count - 4} more" : "");
    }

    public static void CancelAll()
    {
        foreach (var j in Jobs.Where(j => j.State == WuwaJobState.Waiting).ToList()) Cancel(j);
        Cancel(Running);
    }

    public static void ClearFinished()
    {
        foreach (var j in Jobs.Where(j => !j.Active).ToList()) Jobs.Remove(j);
        RaiseChanged();
    }

    private static bool _paused;

    /// <summary>Holds new exports back while exported files are deleted; false when one runs or waits already.</summary>
    public static bool Pause()
    {
        if (Busy || _paused) return false;
        return _paused = true;
    }

    public static void Resume()
    {
        _paused = false;
        StartNext();
        RaiseChanged();
    }

    private static void StartNext()
    {
        if (_paused || Running != null) return;
        var next = Jobs.LastOrDefault(j => j.State == WuwaJobState.Waiting);   // oldest first (new jobs are inserted at the top)
        if (next == null) return;
        next.State = WuwaJobState.Exporting;
        next.Turn.TrySetResult(true);
    }
}
