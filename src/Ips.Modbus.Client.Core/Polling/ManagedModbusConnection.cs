using System.Net.Sockets;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Core.Polling;

/// <summary>
/// Scheduling priority ahead of a <see cref="ManagedModbusConnection"/>'s 1-in-flight transport (spec §5.5).
/// </summary>
public enum ModbusRequestPriority
{
    Normal = 0,
    High = 1,
}

/// <summary>
/// Connection lifecycle state shared across all Target Servers bound to a <see cref="ManagedModbusConnection"/>.
/// </summary>
public enum ModbusConnectionState
{
    Initial = 0,
    Online = 1,
    Offline = 2,
}

/// <summary>
/// Snapshot describing a connection's current <c>Offline</c> transition epoch.
/// </summary>
public sealed record ModbusConnectionOfflineEvent(
    long Epoch,
    DateTimeOffset Timestamp,
    SampleQuality Quality,
    string Reason);

/// <summary>
/// Outcome of a coordinated reconnect attempt on a <see cref="ManagedModbusConnection"/>.
/// </summary>
public sealed record ModbusReconnectResult(
    bool IsOnline,
    ModbusConnectionOfflineEvent? OfflineEvent);

/// <summary>
/// Raised when a <see cref="ModbusRequestPriority.High"/> operation targets an <c>Offline</c> connection (spec §5.5).
/// </summary>
public sealed class ModbusConnectionOfflineException(
    string targetDisplay,
    SampleQuality quality,
    string reason)
    : InvalidOperationException($"Connection '{targetDisplay}' is Offline ({quality}): {reason}")
{
    public string TargetDisplay { get; } = targetDisplay;

    public SampleQuality Quality { get; } = quality;

    public string Reason { get; } = reason;
}

/// <summary>
/// Owns one <see cref="ModbusTcpTransport"/>, a two-priority (<c>High</c> / <c>Normal</c>) 1-in-flight
/// scheduling gate, and a coordinated <c>Online</c>/<c>Offline</c>/reconnect state machine for dedicated
/// or <c>share_connection: true</c> Target Servers (spec §5.4–§5.5).
/// </summary>
public sealed class ManagedModbusConnection : IAsyncDisposable
{
    private readonly ModbusTcpTransport _transport;
    private readonly ILogger _logger;
    private readonly object _gateSync = new();
    private readonly object _stateSync = new();
    private readonly Queue<PriorityWaiter> _highWaiters = new();
    private readonly Queue<PriorityWaiter> _normalWaiters = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private bool _gateBusy;
    private bool _disposed;

    private int _state = (int)ModbusConnectionState.Initial;
    private bool _hasEverBeenOnline;
    private long _offlineEpoch;
    private long _offlineSinceTimestamp;
    private ModbusConnectionOfflineEvent? _offlineEvent;
    private CancellationTokenSource? _onlineCts = new();
    private Task<ModbusConnectionOfflineEvent?>? _initialConnectTask;
    private Task<ModbusReconnectResult>? _reconnectTask;

    public ManagedModbusConnection(
        TcpConnectionOptions connectionOptions,
        TimeSpan reconnectDelay,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(connectionOptions);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        if (reconnectDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(reconnectDelay), reconnectDelay, "reconnect_delay_ms must be >= 0.");
        }

        ConnectionOptions = connectionOptions;
        ReconnectDelay = reconnectDelay;
        TimeProvider = timeProvider;
        _logger = logger ?? NullLogger.Instance;

        var trackingConnector = new ReconnectTrackingConnector(
            connector,
            () => telemetry?.RecordReconnect(connectionOptions.TargetDisplay));
        _transport = new ModbusTcpTransport(trackingConnector, connectionOptions, timeProvider, diagnosticsSink);
        NormalPriorityTransport = new GatedTransportView(this, ModbusRequestPriority.Normal);
        HighPriorityTransport = new GatedTransportView(this, ModbusRequestPriority.High);
    }

    public TcpConnectionOptions ConnectionOptions { get; }

    public string TargetDisplay => ConnectionOptions.TargetDisplay;

    public TimeSpan ReconnectDelay { get; }

    public TimeProvider TimeProvider { get; }

    public ModbusConnectionState State => (ModbusConnectionState)Volatile.Read(ref _state);

    public bool IsOnline => State == ModbusConnectionState.Online;

    public bool IsOffline => State == ModbusConnectionState.Offline;

    public IModbusTransport NormalPriorityTransport { get; }

    public IModbusTransport HighPriorityTransport { get; }

    public bool TryGetOfflineEvent(out ModbusConnectionOfflineEvent? offlineEvent)
    {
        offlineEvent = Volatile.Read(ref _offlineEvent);
        return State == ModbusConnectionState.Offline && offlineEvent is not null;
    }

    public CancellationToken GetOnlineToken()
    {
        lock (_stateSync)
        {
            if (State == ModbusConnectionState.Offline || _onlineCts is null)
            {
                return new CancellationToken(canceled: true);
            }

            return _onlineCts.Token;
        }
    }

    public void MarkOnline()
    {
        var transitioned = false;
        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            if (State != ModbusConnectionState.Online)
            {
                Volatile.Write(ref _state, (int)ModbusConnectionState.Online);
                _hasEverBeenOnline = true;
                Volatile.Write(ref _offlineEvent, null);
                _onlineCts = new CancellationTokenSource();
                _reconnectTask = null;
                transitioned = true;
            }
        }

        if (transitioned)
        {
            IpsLogMessages.ModbusConnectionChanged(_logger, TargetDisplay, "Online");
        }
    }

    public ModbusConnectionOfflineEvent MarkOffline(
        SampleQuality quality,
        string reason,
        SocketError? socketErrorCode = null,
        bool isStartupFailure = false)
    {
        ModbusConnectionOfflineEvent evt;
        bool wasOnline;
        bool hadNeverBeenOnline;
        CancellationTokenSource? oldOnlineCts;

        lock (_stateSync)
        {
            var current = Volatile.Read(ref _offlineEvent);
            if (State == ModbusConnectionState.Offline && current is not null)
            {
                return current;
            }

            wasOnline = State == ModbusConnectionState.Online;
            hadNeverBeenOnline = !_hasEverBeenOnline;
            Volatile.Write(ref _state, (int)ModbusConnectionState.Offline);
            _offlineEpoch++;
            _offlineSinceTimestamp = TimeProvider.GetTimestamp();
            evt = new ModbusConnectionOfflineEvent(_offlineEpoch, TimeProvider.GetUtcNow(), quality, reason);
            Volatile.Write(ref _offlineEvent, evt);
            _reconnectTask = null;
            oldOnlineCts = _onlineCts;
            _onlineCts = null;
        }

        // Do not dispose cancelled _onlineCts mid-flight; sibling pollers may still be linking against it.
        oldOnlineCts?.Cancel();

        if (!Volatile.Read(ref _disposed))
        {
            if (wasOnline || hadNeverBeenOnline)
            {
                IpsLogMessages.ModbusConnectionChanged(_logger, TargetDisplay, "Offline");
            }

            LogOfflineDetails(reason, socketErrorCode, isStartupFailure);
        }

        return evt;
    }

    public Task<ModbusConnectionOfflineEvent?> EnsureInitialConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        Task<ModbusConnectionOfflineEvent?> task;
        lock (_stateSync)
        {
            if (State == ModbusConnectionState.Online)
            {
                return Task.FromResult<ModbusConnectionOfflineEvent?>(null);
            }

            var currentOffline = Volatile.Read(ref _offlineEvent);
            if (State == ModbusConnectionState.Offline && currentOffline is not null)
            {
                return Task.FromResult<ModbusConnectionOfflineEvent?>(currentOffline);
            }

            _initialConnectTask ??= RunInitialConnectAsync();
            task = _initialConnectTask;
        }

        return task.WaitAsync(cancellationToken);
    }

    public Task<ModbusReconnectResult> WaitForReconnectAttemptAsync(long offlineEpoch, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        Task<ModbusReconnectResult> task;
        lock (_stateSync)
        {
            if (State == ModbusConnectionState.Online)
            {
                return Task.FromResult(new ModbusReconnectResult(IsOnline: true, OfflineEvent: null));
            }

            var currentOffline = Volatile.Read(ref _offlineEvent);
            if (_offlineEpoch != offlineEpoch)
            {
                return Task.FromResult(new ModbusReconnectResult(IsOnline: false, currentOffline));
            }

            _reconnectTask ??= RunReconnectAttemptAsync(offlineEpoch);
            task = _reconnectTask;
        }

        return task.WaitAsync(cancellationToken);
    }

    public async Task<ModbusConnectionOfflineEvent?> ReconnectImmediateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        await AcquireGateAsync(ModbusRequestPriority.High, failFastWhenOffline: false, cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == ModbusConnectionState.Online)
            {
                return null;
            }

            var result = await _transport.ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                MarkOnline();
                return null;
            }

            var (quality, reason) = ClassifyConnectFailure(result);
            ModbusConnectionOfflineEvent evt;
            lock (_stateSync)
            {
                if (Volatile.Read(ref _disposed))
                {
                    return Volatile.Read(ref _offlineEvent);
                }

                Volatile.Write(ref _state, (int)ModbusConnectionState.Offline);
                _offlineEpoch++;
                _offlineSinceTimestamp = TimeProvider.GetTimestamp();
                evt = new ModbusConnectionOfflineEvent(_offlineEpoch, TimeProvider.GetUtcNow(), quality, reason);
                Volatile.Write(ref _offlineEvent, evt);
                _reconnectTask = null;
            }

            LogOfflineDetails(reason, result.SocketErrorCode, isStartupFailure: false);
            return evt;
        }
        finally
        {
            ReleaseGate();
        }
    }

    public async Task<ModbusConnectionOfflineEvent> DisconnectAndMarkOfflineAsync(
        SampleQuality quality,
        string reason,
        SocketError? socketErrorCode = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        await AcquireGateAsync(ModbusRequestPriority.High, failFastWhenOffline: false, cancellationToken).ConfigureAwait(false);
        try
        {
            await _transport.DisconnectAsync().ConfigureAwait(false);
            return MarkOffline(quality, reason, socketErrorCode);
        }
        finally
        {
            ReleaseGate();
        }
    }

    public async Task<T> ExecuteNormalPriorityAsync<T>(
        Func<IModbusTransport, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await AcquireGateAsync(ModbusRequestPriority.Normal, failFastWhenOffline: false, cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(_transport, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate();
        }
    }

    public async Task<T> ExecuteHighPriorityAsync<T>(
        Func<IModbusTransport, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await AcquireGateAsync(ModbusRequestPriority.High, failFastWhenOffline: true, cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation(_transport, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        CancellationTokenSource? oldOnlineCts;
        lock (_stateSync)
        {
            Volatile.Write(ref _state, (int)ModbusConnectionState.Offline);
            oldOnlineCts = _onlineCts;
            _onlineCts = null;
        }

        oldOnlineCts?.Cancel();
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        CancelAllWaiters();

        await _transport.DisposeAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
    }

    private async Task<ModbusConnectionOfflineEvent?> RunInitialConnectAsync()
    {
        var result = await ConnectUnderGateAsync(_disposeCts.Token).ConfigureAwait(false);
        if (result.Succeeded)
        {
            MarkOnline();
            return null;
        }

        var (quality, reason) = ClassifyConnectFailure(result);
        return MarkOffline(quality, reason, result.SocketErrorCode, isStartupFailure: true);
    }

    private async Task<ModbusReconnectResult> RunReconnectAttemptAsync(long epoch)
    {
        var ct = _disposeCts.Token;
        long offlineSince;
        lock (_stateSync)
        {
            offlineSince = _offlineSinceTimestamp;
        }

        var elapsed = TimeProvider.GetElapsedTime(offlineSince);
        var remaining = ReconnectDelay - elapsed;
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, TimeProvider, ct).ConfigureAwait(false);
        }
        else
        {
            await Task.Yield();
        }

        var result = await ConnectUnderGateAsync(ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            MarkOnline();
            return new ModbusReconnectResult(IsOnline: true, OfflineEvent: null);
        }

        var (quality, reason) = ClassifyConnectFailure(result);

        ModbusConnectionOfflineEvent? nextEvent = null;
        lock (_stateSync)
        {
            if (Volatile.Read(ref _disposed))
            {
                return new ModbusReconnectResult(IsOnline: false, Volatile.Read(ref _offlineEvent));
            }

            if (_offlineEpoch == epoch)
            {
                _offlineEpoch++;
                _offlineSinceTimestamp = TimeProvider.GetTimestamp();
                nextEvent = new ModbusConnectionOfflineEvent(_offlineEpoch, TimeProvider.GetUtcNow(), quality, reason);
                Volatile.Write(ref _offlineEvent, nextEvent);
                _reconnectTask = null;
            }
            else
            {
                nextEvent = Volatile.Read(ref _offlineEvent);
            }
        }

        LogOfflineDetails(reason, result.SocketErrorCode, isStartupFailure: false);
        return new ModbusReconnectResult(IsOnline: false, nextEvent);
    }

    private async Task<ModbusConnectResult> ConnectUnderGateAsync(CancellationToken ct)
    {
        await AcquireGateAsync(ModbusRequestPriority.Normal, failFastWhenOffline: false, ct).ConfigureAwait(false);
        try
        {
            return await _transport.ConnectAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate();
        }
    }

    private static (SampleQuality Quality, string Reason) ClassifyConnectFailure(ModbusConnectResult result)
    {
        var quality = result.FailureKind == ModbusOutcomeKind.Timeout
            ? SampleQuality.BadTimeout
            : SampleQuality.BadDisconnected;
        var reason = result.ErrorMessage ?? result.FailureKind.ToString();
        return (quality, reason);
    }

    private void LogOfflineDetails(string reason, SocketError? socketErrorCode, bool isStartupFailure)
    {
        var reconnectMs = (int)ReconnectDelay.TotalMilliseconds;
        if (ConnectionOptions.ClientPort is { } pinnedPort
            && socketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable)
        {
            IpsLogMessages.ModbusPinnedPortAddressInUse(_logger, TargetDisplay, pinnedPort, reconnectMs, reason);
        }

        if (isStartupFailure)
        {
            IpsLogMessages.ModbusStartupConnectFailed(_logger, TargetDisplay, reason, reconnectMs);
        }
        else
        {
            IpsLogMessages.ModbusTargetOffline(_logger, TargetDisplay, reason, reconnectMs);
        }
    }

    private async Task AcquireGateAsync(
        ModbusRequestPriority priority,
        bool failFastWhenOffline,
        CancellationToken cancellationToken)
    {
        PriorityWaiter? waiter = null;
        lock (_gateSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            cancellationToken.ThrowIfCancellationRequested();

            if (failFastWhenOffline)
            {
                ThrowIfOffline();
            }

            if (!_gateBusy)
            {
                _gateBusy = true;
                return;
            }

            waiter = new PriorityWaiter();
            var queue = priority == ModbusRequestPriority.High ? _highWaiters : _normalWaiters;
            queue.Enqueue(waiter);
        }

        using var registration = cancellationToken.Register(static s => ((PriorityWaiter)s!).TryCancel(), waiter);
        await waiter.Task.ConfigureAwait(false);

        if (Volatile.Read(ref _disposed))
        {
            ReleaseGate();
            throw new ObjectDisposedException(nameof(ManagedModbusConnection));
        }

        if (failFastWhenOffline && TryGetOfflineEvent(out var offlineEvent))
        {
            ReleaseGate();
            throw new ModbusConnectionOfflineException(TargetDisplay, offlineEvent!.Quality, offlineEvent.Reason);
        }
    }

    private void ReleaseGate()
    {
        lock (_gateSync)
        {
            while (_highWaiters.Count > 0)
            {
                var nextHigh = _highWaiters.Dequeue();
                if (nextHigh.TryGrant())
                {
                    return;
                }
            }

            while (_normalWaiters.Count > 0)
            {
                var nextNormal = _normalWaiters.Dequeue();
                if (nextNormal.TryGrant())
                {
                    return;
                }
            }

            _gateBusy = false;
        }
    }

    private void CancelAllWaiters()
    {
        lock (_gateSync)
        {
            while (_highWaiters.Count > 0)
            {
                _highWaiters.Dequeue().TryCancel();
            }

            while (_normalWaiters.Count > 0)
            {
                _normalWaiters.Dequeue().TryCancel();
            }
        }
    }

    private void ThrowIfOffline()
    {
        if (TryGetOfflineEvent(out var offlineEvent))
        {
            throw new ModbusConnectionOfflineException(TargetDisplay, offlineEvent!.Quality, offlineEvent.Reason);
        }
    }

    private ModbusTransportOutcome CreateOfflineOutcome(byte unitId, ReadOnlyMemory<byte> requestPdu, string message)
    {
        var now = TimeProvider.GetUtcNow();
        var fc = requestPdu.IsEmpty ? ModbusFunctionCode.ReadHoldingRegisters : (ModbusFunctionCode)requestPdu.Span[0];
        var diagnostics = new ModbusTransactionDiagnostics(
            TargetDisplay,
            TransactionId: 0,
            unitId,
            fc,
            ReadOnlyMemory<byte>.Empty,
            ReadOnlyMemory<byte>.Empty,
            TimeSpan.Zero,
            now,
            now,
            ModbusOutcomeKind.TransportError,
            ErrorMessage: message);
        return ModbusTransportOutcome.TransportError(diagnostics, message);
    }

    private sealed class PriorityWaiter
    {
        private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Task => _tcs.Task;

        public bool TryGrant() => _tcs.TrySetResult(true);

        public void TryCancel() => _tcs.TrySetCanceled();
    }

    private sealed class GatedTransportView(
        ManagedModbusConnection owner,
        ModbusRequestPriority priority) : IModbusTransport
    {
        public async Task<ModbusTransportOutcome> TransactAsync(
            byte unitId,
            ReadOnlyMemory<byte> requestPdu,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (priority == ModbusRequestPriority.High)
            {
                try
                {
                    return await owner.ExecuteHighPriorityAsync(
                        (transport, ct) => transport.TransactAsync(unitId, requestPdu, timeout, ct),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (ModbusConnectionOfflineException ex)
                {
                    return owner.CreateOfflineOutcome(unitId, requestPdu, ex.Message);
                }
            }

            await owner.AcquireGateAsync(ModbusRequestPriority.Normal, failFastWhenOffline: false, cancellationToken).ConfigureAwait(false);
            try
            {
                if (owner.TryGetOfflineEvent(out var offlineEvent))
                {
                    return owner.CreateOfflineOutcome(
                        unitId,
                        requestPdu,
                        $"Connection '{owner.TargetDisplay}' is Offline ({offlineEvent!.Quality}): {offlineEvent.Reason}");
                }

                return await owner._transport.TransactAsync(unitId, requestPdu, timeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                owner.ReleaseGate();
            }
        }

        public ValueTask DisconnectAsync() => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ReconnectTrackingConnector(
        ITcpStreamConnector inner,
        Action onReconnect) : ITcpStreamConnector
    {
        private int _hasAttemptedConnect;

        public Task<ITcpConnection> ConnectAsync(TcpConnectionOptions options, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _hasAttemptedConnect, 1) != 0)
            {
                onReconnect();
            }

            return inner.ConnectAsync(options, cancellationToken);
        }
    }
}
