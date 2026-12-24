// Resonance Toolkit: Studio - the log: a file per day, and this session's lines for the log page.
using System;
using System.Collections.Generic;
using System.IO;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace ResonanceStudio.Base;

public sealed record LogLine(long Number, DateTime Time, LogEventLevel Level, string Text);

public static class StudioLog
{
    private const int Kept = 20000;
    private static readonly LinkedList<LogLine> Lines = new();
    private static long _last;

    private sealed class Memory : ILogEventSink
    {
        private static readonly MessageTemplateTextFormatter Plain = new("{Message:lj}", System.Globalization.CultureInfo.InvariantCulture);

        public void Emit(LogEvent e)
        {
            if (e.Level == LogEventLevel.Information && e.MessageTemplate.Text.StartsWith("Pak ", StringComparison.Ordinal)) return;   // one line per archive: in the log file only
            var writer = new StringWriter();
            Plain.Format(e, writer);
            string text = writer.ToString();
            if (NotGameData(text) || NotGameData(e.Exception?.Message)) return;
            if (e.Exception != null) text += Environment.NewLine + e.Exception;
            lock (Lines)
            {
                Lines.AddLast(new LogLine(++_last, e.Timestamp.LocalDateTime, e.Level, text));
                if (Lines.Count > Kept) Lines.RemoveFirst();
            }
        }
    }

    /// <summary>The game's folder also holds a web browser whose files end in .pak but are no game archives; that they cannot be
    /// read is no problem, so the log page leaves those lines out (the log file has them).</summary>
    private static bool NotGameData(string text) =>
        text != null && text.Contains("unknown format", StringComparison.Ordinal) && text.Contains("ThirdParty", StringComparison.OrdinalIgnoreCase);

    public static void Start()
    {
        Directory.CreateDirectory(StudioData.Logs);
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug()
            .WriteTo.File(Path.Combine(StudioData.Logs, "Studio-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14, shared: true,
                          outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.Sink(new Memory(), LogEventLevel.Information).CreateLogger();
    }

    /// <summary>The lines after a number (0 = all kept), oldest first.</summary>
    public static List<LogLine> After(long number)
    {
        var list = new List<LogLine>();
        lock (Lines)
            for (var n = Lines.Last; n != null && n.Value.Number > number; n = n.Previous) list.Add(n.Value);
        list.Reverse();
        return list;
    }

    /// <summary>A run's own line, its level from how it starts (error / warning / missing / atlas).</summary>
    public static void Line(string text) => Write(
        text.StartsWith("error", StringComparison.Ordinal) ? LogEventLevel.Error
        : text.StartsWith("warning", StringComparison.Ordinal) || text.StartsWith("missing", StringComparison.Ordinal) || text.StartsWith("atlas:", StringComparison.Ordinal) ? LogEventLevel.Warning
        : LogEventLevel.Information, text);

    /// <summary>A text as it is: braces in it are not placeholders.</summary>
    public static void Write(LogEventLevel level, string text) => Log.Write(level, "{Text:l}", text);
}
