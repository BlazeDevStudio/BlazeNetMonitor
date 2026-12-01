using System.Diagnostics;
using BlazeNetMonitor.Core;

namespace BlazeNetMonitor;

/// <summary>
/// Optional historical Windows SRUM reader. Windows does not publish a simple,
/// unprivileged per-process "bytes since reboot" .NET API. We never substitute
/// TCP connection counts, disk I/O, or network-adapter totals as per-app bytes.
///
/// NetworkUsageView is NOT bundled or auto-downloaded (independent licensing).
/// An explicitly selected local reader or a copy beside the EXE supplies
/// automatic exports. A linked SRUM CSV is a fallback. No elevation requested by this app.
/// </summary>
internal sealed class TopAppsUsageService : IDisposable
{
    private readonly NativeUsageCollector _native = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;
    private readonly CancellationTokenSource _stop = new();
    public IReadOnlyList<AppUsageEntry> Leaders { get; private set; } = [];
    public string Status { get; private set; } = "Waiting for Windows usage records";
    private static string CsvPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BlazeSystems", "BlazeNetMonitor", "network-usage.csv");
    public static string SourcePath => CsvPath;
    private static string ReaderSetting => Path.Combine(Path.GetDirectoryName(CsvPath)!, "reader-path.txt");
    private static string CsvSetting => Path.Combine(Path.GetDirectoryName(CsvPath)!, "csv-source.txt");

    private static string? ReadSelection(string setting)
    {
        try
        {
            if (!File.Exists(setting) || new FileInfo(setting).Length > 8192) return null;
            var path = File.ReadAllText(setting).Trim();
            return Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
                ? path : null;
        }
        catch (Exception) { return null; }
    }

    private static void SaveSelection(string setting, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Choose a local file.");
        Directory.CreateDirectory(Path.GetDirectoryName(setting)!);
        var temp = setting + ".tmp";
        File.WriteAllText(temp, path);
        File.Move(temp, setting, overwrite: true);
    }

    public static bool ConfigureReader(IWin32Window owner)
    {
        using var picker = new OpenFileDialog
        {
            Title = "Select your trusted NetworkUsageView.exe (one-time setup)",
            Filter = "NetworkUsageView|NetworkUsageView.exe", CheckFileExists = true
        };
        if (picker.ShowDialog(owner) != DialogResult.OK) return false;
        try
        {
            if (!string.Equals(Path.GetFileName(picker.FileName), "NetworkUsageView.exe",
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose NetworkUsageView.exe.");
            SaveSelection(ReaderSetting, picker.FileName);
            return true;
        }
        catch (Exception e)
        {
            MessageBox.Show(owner, e.Message, "Network usage", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private static async Task<string?> ReadCsvAsync(string path, CancellationToken token)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 12_000_000) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            var result = new System.Text.StringBuilder();
            var buffer = new char[8192];
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
                if (result.Length + n > 12_000_000) return null;
                result.Append(buffer, 0, n);
            }
            var csv = result.ToString();
            return AppUsageRanking.HasSupportedSchema(csv) ? csv : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (_stop.IsCancellationRequested) return;
        if (_native.IsElevated)
        {
            // Do not launch a user-selected external executable with elevation.
            // Native session counts and historical SRUM must never be added together.
            Leaders = _native.Leaders;
            Status = _native.Status;
            return;
        }
        if (!force && DateTimeOffset.UtcNow - _lastRefresh < TimeSpan.FromMinutes(4))
            return;
        if (_stop.IsCancellationRequested) return;
        if (force) await _gate.WaitAsync();
        else if (!await _gate.WaitAsync(0)) return;
        try
        {
            _lastRefresh = DateTimeOffset.UtcNow;
            if (_stop.IsCancellationRequested) return;
            var toolPath = new[]
            {
                ReadSelection(ReaderSetting),
                Path.Combine(AppContext.BaseDirectory, "NetworkUsageView.exe"),
                Path.Combine(Path.GetDirectoryName(CsvPath)!, "NetworkUsageView.exe")
            }.FirstOrDefault(p => p is not null &&
                string.Equals(Path.GetFileName(p), "NetworkUsageView.exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(p));

            string? csv = null;
            string source = "Automatic Windows SRUM";
            if (toolPath is not null)
            {
                try { csv = await ExportFromInstalledReader(toolPath, _stop.Token); }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { }
                catch (Exception) when (!_stop.IsCancellationRequested) { }
                if (csv is not null && !AppUsageRanking.HasSupportedSchema(csv)) csv = null;
            }
            if (csv is null)
            {
                var linked = ReadSelection(CsvSetting);
                if (linked is not null)
                    csv = await ReadCsvAsync(linked, _stop.Token);
                source = "Linked CSV snapshot";
                if (csv is null)
                {
                    csv = await ReadCsvAsync(CsvPath, _stop.Token);
                    source = "Previously imported snapshot";
                }
            }
            if (csv is null)
            {
                Status = toolPath is null
                    ? "Native: admin access; or set up reader"
                    : "Windows usage unavailable (reader or permissions)";
                Leaders = [];
                return;
            }
            var now = DateTimeOffset.UtcNow;
            var boot = AppUsageRanking.BootTimeUtc(now,
                TimeSpan.FromMilliseconds(Environment.TickCount64));
            Leaders = AppUsageRanking.TopFive(csv, boot, now);
            Status = Leaders.Count > 0
                ? $"{source} · complete hours since restart"
                : $"{source} · no completed usage records since restart";
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            Leaders = [];
            Status = "App usage history unavailable";
        }
        finally { _gate.Release(); }
    }

    private static async Task<string?> ExportFromInstalledReader(string executable,
        CancellationToken cancelled)
    {
        if (!Path.IsPathFullyQualified(executable) ||
            executable.StartsWith(@"\\", StringComparison.Ordinal) ||
            !File.Exists(executable)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancelled);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        process.StartInfo.ArgumentList.Add("/LoadFrom");
        process.StartInfo.ArgumentList.Add("1");
        process.StartInfo.ArgumentList.Add("/AddExportHeaderLine");
        process.StartInfo.ArgumentList.Add("1");
        process.StartInfo.ArgumentList.Add("/scomma");
        process.StartInfo.ArgumentList.Add("");
        process.StartInfo.ArgumentList.Add("/Columns");
        process.StartInfo.ArgumentList.Add("Timestamp,App Name,Bytes Sent,Bytes Received");
        process.Start();
        try
        {
            var buffer = new char[8192];
            var output = new System.Text.StringBuilder();
            while (true)
            {
                int n = await process.StandardOutput.ReadAsync(
                    buffer.AsMemory(), timeout.Token);
                if (n == 0) break;
                if (output.Length + n > 12_000_000) return null;
                output.Append(buffer, 0, n);
            }
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? output.ToString() : null;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        }
    }

    public static bool ImportCsv(IWin32Window owner)
    {
        using var picker = new OpenFileDialog
        {
            Title = "Link Windows network usage CSV (automatically reread)",
            Filter = "Delimited files|*.csv;*.tsv;*.txt|All files|*.*", CheckFileExists = true
        };
        if (picker.ShowDialog(owner) != DialogResult.OK) return false;
        try
        {
            if (new FileInfo(picker.FileName).Length > 12_000_000)
                throw new InvalidDataException("CSV exceeds 12 MB.");
            if (!AppUsageRanking.HasSupportedSchema(File.ReadAllText(picker.FileName)))
                throw new InvalidDataException("Select hourly app network records with timestamp, app, sent bytes and received bytes.");
            SaveSelection(CsvSetting, picker.FileName);
            return true;
        }
        catch (Exception e)
        {
            MessageBox.Show(owner, e.Message, "Network usage",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    public void Dispose()
    {
        // An in-flight refresh may still release the semaphore after closing.
        // Do not dispose synchronization objects while asynchronous work owns them.
        _stop.Cancel();
        _native.Dispose();
    }
}
