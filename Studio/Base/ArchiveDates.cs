// Resonance Toolkit: Studio - when the archive a file comes from was last written (a file in an archive has no date of its own).
using System;
using System.Collections.Concurrent;
using System.IO;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.VirtualFileSystem;

namespace ResonanceStudio.Base;

public static class ArchiveDates
{
    private static readonly ConcurrentDictionary<string, DateTime> Dates = new(StringComparer.OrdinalIgnoreCase);

    public static DateTime Of(GameFile file) => file is not VfsEntry entry ? DateTime.MinValue : Dates.GetOrAdd(entry.Vfs.Path, static path =>
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    });
}
