using System;
using System.Collections.Concurrent;
using System.IO;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.VirtualFileSystem;
using FModel.Settings;

namespace FModel.ViewModels;

/// <summary>Sorting for the asset explorer that works any time (browsing, category view, search), not just while searching.
/// The chosen mode lives in <see cref="UserSettings.ExplorerSortMode"/> so it survives restarts.</summary>
public static class ExplorerSort
{
    /// <summary>Bumped whenever the sort mode changes, so cached views know to re-sort.</summary>
    public static int Version { get; private set; }
    public static event Action? Changed;

    public static void NotifyChanged()
    {
        Version++;
        Changed?.Invoke();
    }

    public static bool IsActive => UserSettings.Default.ExplorerSortMode != EExplorerSortMode.Default;

    // Archives don't store a per-file date, so "newest" means "comes from the most recently modified container
    // (.pak / .utoc) on disk" — which is exactly what you want after a game update: patch files float to the top.
    private static readonly ConcurrentDictionary<string, DateTime> ContainerDates = new(StringComparer.OrdinalIgnoreCase);

    public static DateTime ContainerDate(GameFile file)
    {
        if (file is not VfsEntry entry) return DateTime.MinValue;

        return ContainerDates.GetOrAdd(entry.Vfs.Path, static path =>
        {
            try { return File.GetLastWriteTimeUtc(path); }
            catch { return DateTime.MinValue; }
        });
    }

    public static int Compare(GameFile a, GameFile b)
    {
        if (UserSettings.Default.ExplorerSortMode == EExplorerSortMode.NewestFirst)
        {
            var byDate = ContainerDate(b).CompareTo(ContainerDate(a));
            if (byDate != 0) return byDate;
            return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        }

        return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    }

    public static int Compare(GameFileViewModel a, GameFileViewModel b) => Compare(a.Asset, b.Asset);
}
