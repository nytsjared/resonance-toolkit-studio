namespace WuwaExtract;

/// <summary>Reads a long list of packages with several threads and hands the results over in the list's order, a batch at a time, so
/// only one batch of results is held.</summary>
static class ReadAhead
{
    const int Batch = 96;
    static readonly int Threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    public static IEnumerable<(T item, R result)> Run<T, R>(IReadOnlyList<T> items, Func<T, R> read)
    {
        for (int start = 0; start < items.Count; start += Batch)
        {
            var results = new R[Math.Min(Batch, items.Count - start)];
            Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = Threads }, i => results[i] = read(items[start + i]));
            for (int i = 0; i < results.Length; i++) yield return (items[start + i], results[i]);
            // each package read leaves large buffers that only a full collection frees; without a memory limit the runtime runs one
            // rarely, so a long list would grow by gigabytes: ask for a background one after every batch
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false);
        }
    }
}
