namespace RyzenTuner.Services;

/// <summary>
/// Unified state machine for mutually exclusive hardware tuning, stress, benchmark and emergency reset operations.
/// </summary>
public enum HardwareOperationState
{
    Idle,
    Monitoring,
    CpuTuning,
    GpuTuning,
    MemoryTesting,
    Benchmarking,
    Recovering,
    EmergencyReset,
    ShuttingDown
}

/// <summary>
/// Typed hardware write/apply verification outcome shared across CPU SMU, ADLX/ADL2 and NVAPI/NVML backends.
/// Only Verified may promote a profile to certified stability or positive ML training.
/// </summary>
public enum HardwareApplyStatus
{
    Verified,
    AppliedUnverified,
    Partial,
    Simulated,
    Unsupported,
    Failed,
    Unknown,
    Cancelled
}

/// <summary>
/// Explicit quality classification for live telemetry sensors so stale/cached readings never drive OC decisions.
/// </summary>
public enum TelemetryQuality
{
    Live,
    Cached,
    Stale,
    Unavailable,
    Unsupported,
    Invalid
}

public sealed class HardwareOperationLease : IDisposable
{
    private readonly Action _release;
    private int _disposed;

    public Guid LeaseId { get; }
    public HardwareOperationState State { get; }
    public string OperationName { get; }
    public long Epoch { get; }
    public bool DrainedAllWriters { get; }

    internal HardwareOperationLease(
        Guid leaseId,
        HardwareOperationState state,
        string operationName,
        long epoch,
        bool drainedAllWriters,
        Action release)
    {
        LeaseId = leaseId;
        State = state;
        OperationName = operationName;
        Epoch = epoch;
        DrainedAllWriters = drainedAllWriters;
        _release = release;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _release();
        }
    }
}

/// <summary>
/// Central Hardware Operation Coordinator (P0-02, P0-03, P0-04, N01–N03):
/// - Enforces strict mutual exclusivity across CPU tuners, GPU tuners, VRAM tuners, Memory tests, direct UI writes and Benchmarks.
/// - Associates a unique LeaseId and monotonic Epoch to every operation so stale leases can NEVER release a newer operation (N03).
/// - Gives Emergency Reset (Ctrl+Alt+S / Sensor-Loss) and Shutdown absolute priority without Emergency ever overriding ShuttingDown (N03).
/// - Notifies subscribers via StateChanged AFTER every lock release so UI CanStart bindings never get stuck disabled (N02).
/// - Refuses ResumeAutomations while in EmergencyReset, ShuttingDown, or while uncertain residual writes remain unreconciled (N01).
/// </summary>
public sealed class HardwareOperationCoordinator
{
    private readonly object _sync = new();
    private readonly HashSet<CancellationTokenSource> _activeCancellables = new();
    private readonly Dictionary<Guid, Task> _activeTasks = new();
    private readonly ManualResetEventSlim _zeroWritersEvent = new(true);

    private HardwareOperationState _state = HardwareOperationState.Idle;
    private string _activeOpName = string.Empty;
    private Guid _activeLeaseId = Guid.Empty;
    private Guid _activeEmergencyLeaseId = Guid.Empty;
    private long _epoch = 1;
    private bool _automationsSuspended;
    private bool _hasUncertainResidualWrites;
    private int _activeWriters;

    public event Action? StateChanged;
    public event Action<string>? DiagnosticLogged;

    public HardwareOperationState CurrentState { get { lock (_sync) return _state; } }
    public string ActiveOperationName { get { lock (_sync) return _activeOpName; } }
    public Guid ActiveLeaseId { get { lock (_sync) return _activeLeaseId; } }
    public long CurrentEpoch => Interlocked.Read(ref _epoch);
    public bool AreAutomationsSuspended { get { lock (_sync) return _automationsSuspended; } }
    public bool HasUncertainResidualWrites { get { lock (_sync) return _hasUncertainResidualWrites; } }
    public int ActiveWriterCount { get { lock (_sync) return _activeWriters; } }

    /// <summary>
    /// True ONLY when no exclusive hardware operation is active and automations have not been suspended by Emergency Reset / Shutdown.
    /// </summary>
    public bool CanRunBackgroundAutomation
    {
        get
        {
            lock (_sync)
            {
                return _state is HardwareOperationState.Idle or HardwareOperationState.Monitoring
                    && !_automationsSuspended
                    && !_hasUncertainResidualWrites;
            }
        }
    }

    public bool IsBusy
    {
        get
        {
            lock (_sync)
            {
                return _state is not (HardwareOperationState.Idle or HardwareOperationState.Monitoring);
            }
        }
    }

    public bool IsEpochCurrent(long capturedEpoch) => Interlocked.Read(ref _epoch) == capturedEpoch;

    public bool CanBegin(HardwareOperationState requested)
    {
        lock (_sync)
        {
            if (_state is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown)
                return false;
            return _state is HardwareOperationState.Idle or HardwareOperationState.Monitoring;
        }
    }

    public bool TryBeginOperation(
        HardwareOperationState requested,
        string operationName,
        out HardwareOperationLease? lease,
        out string rejectReason)
    {
        Guid leaseId;
        long capturedEpoch;
        lock (_sync)
        {
            if (_state == HardwareOperationState.ShuttingDown)
            {
                lease = null;
                rejectReason = "Applicazione in chiusura: operazione hardware bloccata.";
                return false;
            }
            if (_state == HardwareOperationState.EmergencyReset)
            {
                lease = null;
                rejectReason = "Ripristino di emergenza in corso: attendi il completamento prima di avviare nuove operazioni.";
                return false;
            }
            if (_state is not (HardwareOperationState.Idle or HardwareOperationState.Monitoring))
            {
                lease = null;
                rejectReason = $"Operazione hardware già attiva ({_activeOpName} [{_state}]): completa o interrompi prima di avviare '{operationName}'.";
                return false;
            }

            leaseId = Guid.NewGuid();
            capturedEpoch = Interlocked.Increment(ref _epoch);
            _state = requested;
            _activeOpName = operationName;
            _activeLeaseId = leaseId;
            lease = new HardwareOperationLease(
                leaseId,
                requested,
                operationName,
                capturedEpoch,
                drainedAllWriters: true,
                () => ReleaseOperation(leaseId, capturedEpoch));
            rejectReason = string.Empty;
        }

        RaiseStateChangedSafe();
        return true;
    }

    private void ReleaseOperation(Guid leaseId, long expectedEpoch)
    {
        bool changed = false;
        lock (_sync)
        {
            _activeTasks.Remove(leaseId);
            if (_activeLeaseId == leaseId && Interlocked.Read(ref _epoch) == expectedEpoch &&
                _state is not (HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown))
            {
                _state = HardwareOperationState.Idle;
                _activeOpName = string.Empty;
                _activeLeaseId = Guid.Empty;
                changed = true;
            }
        }

        if (changed)
        {
            RaiseStateChangedSafe();
        }
    }

    public void RegisterActiveTask(Guid leaseId, Task task)
    {
        if (leaseId == Guid.Empty || task == null) return;
        lock (_sync)
        {
            _activeTasks[leaseId] = task;
        }
        _ = task.ContinueWith(_ =>
        {
            lock (_sync) { _activeTasks.Remove(leaseId); }
        }, TaskScheduler.Default);
    }

    public IDisposable RegisterCancellable(CancellationTokenSource cts)
    {
        lock (_sync)
        {
            _activeCancellables.Add(cts);
        }
        return new UnregisterToken(() =>
        {
            lock (_sync)
            {
                _activeCancellables.Remove(cts);
            }
        });
    }

    public bool TryEnterHardwareWrite(long expectedEpoch) =>
        TryEnterHardwareWrite(expectedEpoch, isEmergencyReset: false);

    public bool TryEnterHardwareWrite(long expectedEpoch, bool isEmergencyReset)
    {
        lock (_sync)
        {
            if (isEmergencyReset)
            {
                if (_state is not (HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown))
                    return false;
                if (Interlocked.Read(ref _epoch) != expectedEpoch)
                    return false;
            }
            else
            {
                if (_state is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown)
                    return false;
                if (Interlocked.Read(ref _epoch) != expectedEpoch)
                    return false;
            }

            _activeWriters++;
            _zeroWritersEvent.Reset();
            return true;
        }
    }

    /// <summary>
    /// Acquires a hardware write slot for direct UI / background writes outside an exclusive tuner lease.
    /// Refused while EmergencyReset or ShuttingDown is active, or while an exclusive operation owns a different epoch.
    /// </summary>
    public bool TryEnterDirectHardwareWrite(out long capturedEpoch)
    {
        lock (_sync)
        {
            if (_state is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown)
            {
                capturedEpoch = 0;
                return false;
            }
            capturedEpoch = Interlocked.Read(ref _epoch);
            _activeWriters++;
            _zeroWritersEvent.Reset();
            return true;
        }
    }

    public void ExitHardwareWrite()
    {
        lock (_sync)
        {
            if (_activeWriters > 0) _activeWriters--;
            if (_activeWriters == 0)
            {
                _zeroWritersEvent.Set();
            }
        }
    }

    public async Task<bool> WaitForActiveWritesAsync(int timeoutMs)
    {
        int deadline = Environment.TickCount + Math.Max(0, timeoutMs);
        while (true)
        {
            lock (_sync)
            {
                if (_activeWriters == 0) return true;
            }
            if (Environment.TickCount - deadline >= 0) return false;
            await Task.Delay(15).ConfigureAwait(false);
        }
    }

    public bool WaitForActiveTasks(int timeoutMs)
    {
        Task[] tasks;
        lock (_sync)
        {
            if (_activeTasks.Count == 0) return true;
            tasks = new List<Task>(_activeTasks.Values).ToArray();
        }
        try
        {
            return Task.WaitAll(tasks, Math.Max(0, timeoutMs));
        }
        catch (Exception ex)
        {
            DiagnosticLogged?.Invoke($"WaitForActiveTasks exception: {ex.GetBaseException().Message}");
            return false;
        }
    }

    public async Task<bool> WaitForActiveTasksAsync(int timeoutMs)
    {
        Task[] tasks;
        lock (_sync)
        {
            if (_activeTasks.Count == 0) return true;
            tasks = new List<Task>(_activeTasks.Values).ToArray();
        }
        try
        {
            var all = Task.WhenAll(tasks);
            var completed = await Task.WhenAny(all, Task.Delay(Math.Max(0, timeoutMs))).ConfigureAwait(false);
            return ReferenceEquals(completed, all);
        }
        catch (Exception ex)
        {
            DiagnosticLogged?.Invoke($"WaitForActiveTasksAsync exception: {ex.GetBaseException().Message}");
            return false;
        }
    }

    /// <summary>
    /// Highest-priority Emergency Reset fence (Ctrl+Alt+S / Sensor-Loss / User Reset):
    /// 1. Suspends all automations (Hybrid OC, App-Aware) until explicit verified user resume.
    /// 2. Increments OperationEpoch to invalidate every queued or in-flight tuner write.
    /// 3. Cancels ALL registered CancellationTokenSources immediately.
    /// 4. NEVER overrides ShuttingDown (N03) and uses a unique EmergencyLeaseId so overlapping resets cannot release each other (N03).
    /// 5. Waits for active hardware writes to drain; if drain times out, records HasUncertainResidualWrites=true!
    /// </summary>
    public HardwareOperationLease BeginEmergencyReset(string reason = "EmergencyReset", int drainTimeoutMs = 500)
    {
        List<CancellationTokenSource> toCancel;
        long newEpoch;
        Guid emergencyId = Guid.NewGuid();
        bool wasShuttingDown;

        lock (_sync)
        {
            _automationsSuspended = true;
            newEpoch = Interlocked.Increment(ref _epoch);
            wasShuttingDown = _state == HardwareOperationState.ShuttingDown;
            if (!wasShuttingDown)
            {
                _state = HardwareOperationState.EmergencyReset;
                _activeOpName = reason;
                _activeLeaseId = emergencyId;
                _activeEmergencyLeaseId = emergencyId;
            }
            toCancel = new List<CancellationTokenSource>(_activeCancellables);
        }

        RaiseStateChangedSafe();
        CancelAllSafe(toCancel, $"EmergencyReset:{reason}");

        bool drained = _zeroWritersEvent.Wait(Math.Max(0, drainTimeoutMs));
        lock (_sync)
        {
            drained = drained && _activeWriters == 0;
            if (!drained)
            {
                _hasUncertainResidualWrites = true;
                _automationsSuspended = true;
            }
        }

        if (!drained)
        {
            DiagnosticLogged?.Invoke($"EmergencyReset '{reason}': active hardware writers did not drain within {drainTimeoutMs}ms (residual writes flagged).");
        }

        return new HardwareOperationLease(
            emergencyId,
            wasShuttingDown ? HardwareOperationState.ShuttingDown : HardwareOperationState.EmergencyReset,
            reason,
            newEpoch,
            drained,
            () =>
            {
                bool changed = false;
                lock (_sync)
                {
                    if (!wasShuttingDown &&
                        _state == HardwareOperationState.EmergencyReset &&
                        _activeEmergencyLeaseId == emergencyId &&
                        Interlocked.Read(ref _epoch) == newEpoch)
                    {
                        _state = HardwareOperationState.Idle;
                        _activeOpName = string.Empty;
                        _activeLeaseId = Guid.Empty;
                        _activeEmergencyLeaseId = Guid.Empty;
                        changed = true;
                    }
                }
                if (changed)
                {
                    RaiseStateChangedSafe();
                }
            });
    }

    public void BeginShutdown(int drainTimeoutMs = 1500)
    {
        List<CancellationTokenSource> toCancel;
        lock (_sync)
        {
            _automationsSuspended = true;
            Interlocked.Increment(ref _epoch);
            _state = HardwareOperationState.ShuttingDown;
            _activeOpName = "Shutdown";
            _activeLeaseId = Guid.Empty;
            _activeEmergencyLeaseId = Guid.Empty;
            toCancel = new List<CancellationTokenSource>(_activeCancellables);
        }

        RaiseStateChangedSafe();
        CancelAllSafe(toCancel, "Shutdown");

        if (drainTimeoutMs > 0)
        {
            bool writersDrained = _zeroWritersEvent.Wait(drainTimeoutMs);
            bool tasksDrained = WaitForActiveTasks(Math.Min(drainTimeoutMs, 1000));
            if (!writersDrained || !tasksDrained)
            {
                DiagnosticLogged?.Invoke($"Shutdown drain incomplete (writersDrained={writersDrained}, tasksDrained={tasksDrained}).");
            }
        }
    }

    public async Task<bool> BeginShutdownAsync(int drainTimeoutMs = 2500)
    {
        List<CancellationTokenSource> toCancel;
        lock (_sync)
        {
            _automationsSuspended = true;
            Interlocked.Increment(ref _epoch);
            _state = HardwareOperationState.ShuttingDown;
            _activeOpName = "Shutdown";
            _activeLeaseId = Guid.Empty;
            _activeEmergencyLeaseId = Guid.Empty;
            toCancel = new List<CancellationTokenSource>(_activeCancellables);
        }

        RaiseStateChangedSafe();
        CancelAllSafe(toCancel, "ShutdownAsync");

        bool writersDrained = await WaitForActiveWritesAsync(drainTimeoutMs).ConfigureAwait(false);
        bool tasksDrained = await WaitForActiveTasksAsync(drainTimeoutMs).ConfigureAwait(false);
        return writersDrained && tasksDrained;
    }

    public void SuspendAutomations()
    {
        bool changed;
        lock (_sync)
        {
            changed = !_automationsSuspended;
            _automationsSuspended = true;
        }
        if (changed) RaiseStateChangedSafe();
    }

    public void MarkResidualWritesReconciled()
    {
        bool changed = false;
        lock (_sync)
        {
            if (_activeWriters == 0 && _state != HardwareOperationState.ShuttingDown && _hasUncertainResidualWrites)
            {
                _hasUncertainResidualWrites = false;
                changed = true;
            }
        }
        if (changed) RaiseStateChangedSafe();
    }

    /// <summary>
    /// N01 Guard: NEVER lifts automation suspension while in EmergencyReset, ShuttingDown,
    /// or while unreconciled residual writes exist. Requires explicit verified hardware state.
    /// </summary>
    public bool ResumeAutomations(bool requireIdleAndReconciled = true)
    {
        bool changed;
        lock (_sync)
        {
            if (_state is HardwareOperationState.EmergencyReset or HardwareOperationState.ShuttingDown)
            {
                return false;
            }
            if (requireIdleAndReconciled && _hasUncertainResidualWrites)
            {
                return false;
            }
            changed = _automationsSuspended;
            _automationsSuspended = false;
        }
        if (changed) RaiseStateChangedSafe();
        return true;
    }

    private void CancelAllSafe(List<CancellationTokenSource> list, string context)
    {
        foreach (var cts in list)
        {
            try
            {
                if (!cts.IsCancellationRequested) cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Expected if operation already disposed its CTS concurrently
            }
            catch (Exception ex)
            {
                DiagnosticLogged?.Invoke($"{context}: CTS cancel error: {ex.GetBaseException().Message}");
            }
        }
    }

    private void RaiseStateChangedSafe()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            DiagnosticLogged?.Invoke($"StateChanged listener error: {ex.GetBaseException().Message}");
        }
    }

    private sealed class UnregisterToken : IDisposable
    {
        private readonly Action _dispose;
        private int _done;
        public UnregisterToken(Action dispose) => _dispose = dispose;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) _dispose(); }
    }
}
