using System.Globalization;
using System.Text;

namespace BlazeNetMonitor.Core;

public readonly record struct AppUsageEntry(string AppName, string ExecutablePath,
    long BytesSent, long BytesReceived)
{
    public long TotalBytes => (long)Math.Min(long.MaxValue,
        (decimal)Math.Max(0, BytesSent) + Math.Max(0, BytesReceived));
}

/// <summary>
/// Ranks Windows SRUM Network Data Usage records, not live connections.
/// The caller supplies a verified, local CSV export from SRUM.
/// SRUM timestamps mark the end of approximately hourly accumulation periods.
/// Exclude the reboot-boundary partial hour to avoid crediting preboot usage.
/// </summary>
public static class AppUsageRanking
{
    public static DateTimeOffset BootTimeUtc(DateTimeOffset nowUtc, TimeSpan uptime) =>
        nowUtc.ToUniversalTime() - uptime;

    public static IReadOnlyList<AppUsageEntry> TopFive(
        string csv, DateTimeOffset bootUtc, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(csv) || csv.Length > 12_000_000) return [];
        var lines = csv.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (!TrySchema(lines, out var schema)) return [];
        var (header, separator, time, app, sent, received, id, width) = schema;
        var recordIds = new HashSet<string>(StringComparer.Ordinal);

        // All partial activity in the hour containing the reboot is excluded.
        // SRUM emits delayed hourly aggregate records; do not claim live totals.
        var safeStart = bootUtc.ToLocalTime().AddHours(1);
        var safeEnd = nowUtc.ToLocalTime();
        var totals = new Dictionary<string, (string path, long up, long down)>(
            StringComparer.OrdinalIgnoreCase);
        int maxCol = new[] { time, app, sent, received }.Max();
        foreach (var line in lines.Skip(header + 1).Take(100_000))
        {
            if (line.Length == 0 || line.Length > 4096) continue;
            var fields = ParseCsvRow(line, separator);
            if (fields.Count != width || fields.Count <= maxCol) continue;
            if (!DateTimeOffset.TryParse(fields[time], CultureInfo.CurrentCulture,
                    DateTimeStyles.AssumeLocal, out var when) &&
                !DateTimeOffset.TryParse(fields[time], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out when)) continue;
            if (when < safeStart || when > safeEnd.AddMinutes(5)) continue;
            if (!ReadPositiveLong(fields[sent], out long up) ||
                !ReadPositiveLong(fields[received], out long down)) continue;
            var value = fields[app].Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(value)) continue;
            var path = value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? value : "";
            var name = path.Length > 0
                ? Path.GetFileNameWithoutExtension(path)
                : value;
            if (string.IsNullOrWhiteSpace(name) || name.Length > 160) continue;
            // Only an explicit record ID is safe to deduplicate: two distinct
            // users/adapters may legitimately report identical byte counts.
            if (id >= 0 && !string.IsNullOrWhiteSpace(fields[id]) &&
                !recordIds.Add(fields[id].Trim())) continue;
            var key = value.ToLowerInvariant();
            totals.TryGetValue(key, out var previous);
            totals[key] = (path,
                SafeAdd(previous.up, up), SafeAdd(previous.down, down));
        }
        return totals.Select(kvp =>
            new AppUsageEntry(
                kvp.Value.path.Length > 0 ? Path.GetFileNameWithoutExtension(kvp.Value.path) : kvp.Key,
                kvp.Value.path,
                kvp.Value.up, kvp.Value.down))
            .Where(x => x.TotalBytes > 0)
            .OrderByDescending(x => x.TotalBytes)
            .ThenBy(x => x.AppName, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();
    }

    private static long SafeAdd(long x, long y) =>
        y > long.MaxValue - x ? long.MaxValue : x + y;

    private static bool ReadPositiveLong(string s, out long value)
    {
        value = 0;
        var clean = s.Trim();
        // Only accept plain integers or correctly grouped thousands. Decimal
        // separators must never silently turn a fractional value into bytes.
        char separator = clean.Contains(',') ? ',' : ' ';
        if (clean.Contains(separator))
        {
            var groups = clean.Split(separator);
            if (groups[0].Length is < 1 or > 3 ||
                groups.Skip(1).Any(g => g.Length != 3) ||
                groups.Any(g => !g.All(c => c is >= '0' and <= '9'))) return false;
            clean = string.Concat(groups);
        }
        return long.TryParse(clean, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value >= 0;
    }

    public static bool HasSupportedSchema(string csv) =>
        !string.IsNullOrWhiteSpace(csv) && csv.Length <= 12_000_000 &&
        TrySchema(csv.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'), out _);

    private static string Normalize(string value) =>
        new string(value.Trim().TrimStart('\uFEFF').Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant).ToArray());

    private static int IndexOf(IReadOnlyList<string> columns, params string[] names)
    {
        int index = -1;
        for (int i = 0; i < columns.Count; i++)
            if (names.Contains(Normalize(columns[i]), StringComparer.Ordinal))
            {
                if (index >= 0) return -2;
                index = i;
            }
        return index;
    }

    private static bool TrySchema(string[] lines,
        out (int Header, char Separator, int Time, int App, int Sent, int Received, int Id, int Width) schema)
    {
        schema = default;
        for (int h = 0; h < Math.Min(lines.Length, 16); h++)
        {
            if (lines[h].Length > 4096) continue;
            foreach (char separator in new[] { ',', ';', '\t' })
            {
                var cols = ParseCsvRow(lines[h].TrimStart('\uFEFF'), separator);
                int time = IndexOf(cols, "timestamp", "datetime", "recordtime");
                int app = IndexOf(cols, "appname", "applicationname", "applicationpath", "executablepath");
                int sent = IndexOf(cols, "bytessent", "sentbytes", "uploadbytes");
                int received = IndexOf(cols, "bytesreceived", "receivedbytes", "bytesrecvd", "downloadbytes");
                int id = IndexOf(cols, "recordid", "autoincid");
                if (time < 0 || app < 0 || sent < 0 || received < 0 || id == -2) continue;
                schema = (h, separator, time, app, sent, received, id, cols.Count);
                return true;
            }
        }
        return false;
    }

    private static List<string> ParseCsvRow(string row, char separator)
    {
        var fields = new List<string>();
        var buffer = new StringBuilder();
        bool quote = false;
        for (int i = 0; i < row.Length; i++)
        {
            char c = row[i];
            if (c == '"')
            {
                if (quote && i + 1 < row.Length && row[i + 1] == '"')
                {
                    buffer.Append('"'); i++;
                }
                else quote = !quote;
            }
            else if (c == separator && !quote)
            {
                fields.Add(buffer.ToString()); buffer.Clear();
            }
            else buffer.Append(c);
        }
        if (quote) return [];
        fields.Add(buffer.ToString());
        return fields;
    }
}
