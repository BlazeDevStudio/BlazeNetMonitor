namespace BlazeNetMonitor.Core;

// Bounded, thread-safe accumulation of observed network events. No synthetic
// allocation of adapter bytes; unknown identities are deliberately omitted.
public sealed class ObservedAppUsage
{
    public const int MaxApps = 4096;
    private readonly object _sync = new();
    private readonly Dictionary<string, AppUsageEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset FirstObserved { get; private set; }

    public ObservedAppUsage(DateTimeOffset firstObserved) => FirstObserved = firstObserved;

    public void Add(string? image, long sent, long received)
    {
        if (string.IsNullOrWhiteSpace(image) || sent < 0 || received < 0 ||
            (sent == 0 && received == 0)) return;
        // ETW image names may be NT paths; group by executable basename.
        string name = image.Replace('\\', '/').Split('/').Last().Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length is < 1 or > 160) return;
        lock (_sync)
        {
            if (!_entries.TryGetValue(name, out var old) && _entries.Count >= MaxApps) return;
            _entries[name] = new AppUsageEntry(name, "",
                Sum(old.BytesSent, sent), Sum(old.BytesReceived, received));
        }
    }

    private static long Sum(long a, long b) => b > long.MaxValue - a ? long.MaxValue : a + b;

    public AppUsageEntry[] Snapshot()
    {
        lock (_sync) return _entries.Values.ToArray();
    }

    public AppUsageEntry[] TopFive() => Snapshot().OrderByDescending(x => x.TotalBytes)
        .ThenBy(x => x.AppName, StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
}
