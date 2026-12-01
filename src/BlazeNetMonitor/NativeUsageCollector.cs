using System.Security.Principal;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using BlazeNetMonitor.Core;

namespace BlazeNetMonitor;

// Only run native collection if the operator has already chosen to start
// the desktop app elevated. No UAC prompt, service installation or packet payloads.
internal sealed class NativeUsageCollector : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<int, string> _processes = new();
    private readonly ObservedAppUsage _usage = new(DateTimeOffset.Now);
    private TraceEventSession? _session;
    private bool _disposed;
    private volatile bool _active;
    private volatile string _status = "Native usage requires administrator access";
    public bool IsElevated { get; }
    public bool Active => _active;
    public string Status => _status;
    public IReadOnlyList<AppUsageEntry> Leaders => _usage.TopFive();

    public NativeUsageCollector()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            IsElevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception) { IsElevated = false; }
        if (!IsElevated) return;
        _status = "Starting native Windows collection";
        _ = Task.Run(Collect);
    }

    private void Collect()
    {
        TraceEventSession? session = null;
        try
        {
            lock (_sync)
            {
                if (_disposed) return;
                // A product-owned session name, never the shared NT Kernel Logger.
                session = new TraceEventSession("BlazeNetMonitor-NativeUsage") { StopOnDispose = true, BufferSizeMB = 32 };
                _session = session;
                session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP |
                    KernelTraceEventParser.Keywords.Process);
                var kernel = session.Source.Kernel;
                kernel.ProcessStart += d => Remember(d.ProcessID, d.ImageFileName);
                kernel.ProcessDCStart += d => Remember(d.ProcessID, d.ImageFileName);
                kernel.ProcessStop += d => _processes.Remove(d.ProcessID);
                kernel.TcpIpSend += d => Count(d.ProcessID, d.size, true);
                kernel.TcpIpRecv += d => Count(d.ProcessID, d.size, false);
                kernel.UdpIpSend += d => Count(d.ProcessID, d.size, true);
                kernel.UdpIpRecv += d => Count(d.ProcessID, d.size, false);
                kernel.TcpIpSendIPV6 += d => Count(d.ProcessID, d.size, true);
                kernel.TcpIpRecvIPV6 += d => Count(d.ProcessID, d.size, false);
                kernel.UdpIpSendIPV6 += d => Count(d.ProcessID, d.size, true);
                kernel.UdpIpRecvIPV6 += d => Count(d.ProcessID, d.size, false);
                _status = "Native ETW · observed this session";
                _active = true;
            }
            session.Source.Process();
            _status = "Native collection stopped";
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            _status = "Native collection unavailable";
        }
        finally
        {
            _active = false;
            lock (_sync)
            {
                if (ReferenceEquals(_session, session))
                {
                    _session = null;
                    try { session?.Dispose(); } catch (Exception) { }
                }
            }
        }
    }

    private void Remember(int pid, string? name)
    {
        if (pid <= 0) return;
        // Replace identities on process start, never carry old PID attribution.
        _processes.Remove(pid);
        if (!string.IsNullOrWhiteSpace(name) && _processes.Count < 16384)
            _processes[pid] = name;
    }

    private void Count(int pid, long bytes, bool outgoing)
    {
        if (bytes <= 0 || !_processes.TryGetValue(pid, out var name)) return;
        _usage.Add(name, outgoing ? bytes : 0, outgoing ? 0 : bytes);
    }

    public void Dispose()
    {
        TraceEventSession? session;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            session = _session;
            _session = null;
            _active = false;
        }
        // Stop the owned trace only; do not wait on the consumer on the UI thread.
        try { session?.Dispose(); } catch (Exception) { }
    }
}
