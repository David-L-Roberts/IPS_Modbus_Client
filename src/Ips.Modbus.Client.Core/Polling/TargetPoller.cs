using System.Net.Sockets;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Core.Polling;

/// <summary>
/// Single-target polling engine combining area-based coalescing, adaptive <c>0x02</c> single-span
/// fallback, fixed-rate <see cref="TimeProvider"/> scheduling, retry/<c>Offline</c>/reconnect state
/// machine, pinned-port <c>TIME_WAIT</c> diagnostics, and BCL OTel instrumentation (spec §5.2–§5.4, §10.2).
/// </summary>
public sealed class TargetPoller : IAsyncDisposable
{
    private readonly TargetPollerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IpsTelemetry? _telemetry;
    private readonly ILogger _logger;
    private readonly PollReadPlan _plan;
    private readonly PollSampleFilter _filter;
    private readonly ReconnectTrackingConnector _connector;
    private readonly ModbusTcpTransport _transport;
    private readonly ModbusClient _client;
    private readonly string _targetDisplay;

    private int _isOnline;
    private bool _hasEverBeenOnline;
    private bool _disposed;

    public TargetPoller(
        IEnumerable<PollTagSpec> tags,
        TargetPollerOptions options,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        IpsTelemetry? telemetry = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        ValidateOptions(options);

        _options = options;
        _timeProvider = timeProvider;
        _telemetry = telemetry;
        _logger = logger ?? NullLogger.Instance;
        _targetDisplay = options.ConnectionOptions.TargetDisplay;

        _plan = new PollReadPlan(tags, options.Coalescing);
        _filter = new PollSampleFilter(options.OnChangeOnly);
        _connector = new ReconnectTrackingConnector(connector, () => _telemetry?.RecordReconnect(_targetDisplay));
        _transport = new ModbusTcpTransport(_connector, options.ConnectionOptions, timeProvider, diagnosticsSink);
        _client = new ModbusClient(_transport, new ModbusClientOptions(ReadOnly: true), timeProvider);

        IpsLogMessages.ModbusCoalescingPlanBuilt(
            _logger,
            _targetDisplay,
            _plan.AllMonitoredTags.Count,
            _plan.Blocks.Count);
    }

    public PollReadPlan Plan => _plan;

    public bool IsOnline => Volatile.Read(ref _isOnline) != 0;

    public async Task<PollRunSummary> RunAsync(
        Func<PollCycleEvent, Task> onCycle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onCycle);
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancellationTokenSource? durationCts = null;
        CancellationTokenSource? linkedCts = null;
        var ct = cancellationToken;
        if (_options.Duration is { } duration)
        {
            durationCts = new CancellationTokenSource(duration, _timeProvider);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, durationCts.Token);
            ct = linkedCts.Token;
        }

        long cyclesCompleted = 0;
        long samplesEmitted = 0;
        long overrunCount = 0;
        long tickIndex = 0;
        long cadenceStartTimestamp = _timeProvider.GetTimestamp();
        long cadenceStep = 0;
        var completedByLimit = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                CycleExecutionResult cycleResult;
                try
                {
                    cycleResult = await ExecuteCycleAsync(tickIndex, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (durationCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
                {
                    completedByLimit = true;
                    break;
                }

                cyclesCompleted++;
                samplesEmitted += cycleResult.Event.Samples.Count;
                await onCycle(cycleResult.Event).ConfigureAwait(false);
                tickIndex++;

                if (_options.MaxCycles is { } maxCycles && cyclesCompleted >= maxCycles)
                {
                    completedByLimit = true;
                    break;
                }

                try
                {
                    if (cycleResult.TransitionedOffline)
                    {
                        if (_options.ReconnectDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(_options.ReconnectDelay, _timeProvider, ct).ConfigureAwait(false);
                        }

                        // Restart fixed-rate cadence immediately on recovery without flagging offline duration as overruns (spec §5.4).
                        cadenceStartTimestamp = _timeProvider.GetTimestamp();
                        cadenceStep = 0;
                        continue;
                    }

                    cadenceStep++;
                    var periodTicks = _options.PollPeriod.Ticks;
                    var elapsedSinceStart = _timeProvider.GetElapsedTime(cadenceStartTimestamp);
                    var targetTicks = cadenceStep * periodTicks;
                    var remainingTicks = targetTicks - elapsedSinceStart.Ticks;

                    if (remainingTicks > 0)
                    {
                        await Task.Delay(TimeSpan.FromTicks(remainingTicks), _timeProvider, ct).ConfigureAwait(false);
                    }
                    else if (remainingTicks < 0)
                    {
                        // Overrun: skip missed ticks and resume at the next tick boundary with no catch-up bursts (spec §5.4).
                        var nextStep = (elapsedSinceStart.Ticks / periodTicks) + 1;
                        var skippedTicks = nextStep - cadenceStep;
                        cadenceStep = nextStep;
                        overrunCount++;

                        _telemetry?.RecordPollOverrun(_targetDisplay);
                        IpsLogMessages.ModbusPollOverrun(
                            _logger,
                            _targetDisplay,
                            elapsedSinceStart.TotalMilliseconds,
                            (int)_options.PollPeriod.TotalMilliseconds,
                            skippedTicks);

                        var delayToNextBoundary = TimeSpan.FromTicks((nextStep * periodTicks) - elapsedSinceStart.Ticks);
                        if (delayToNextBoundary > TimeSpan.Zero)
                        {
                            await Task.Delay(delayToNextBoundary, _timeProvider, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) when (durationCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
                {
                    completedByLimit = true;
                    break;
                }
            }

            if (!completedByLimit && durationCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
            {
                completedByLimit = true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new PollRunSummary(cyclesCompleted, samplesEmitted, overrunCount, completedByLimit);
        }
        finally
        {
            SetOfflineSilent();
            linkedCts?.Dispose();
            durationCts?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SetOfflineSilent();
        await _client.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<CycleExecutionResult> ExecuteCycleAsync(long tickIndex, CancellationToken cancellationToken)
    {
        var dueBlocks = _plan.GetDueBlocks(tickIndex);
        using var cycleActivity = _telemetry?.StartModbusPollCycleActivity(
            _targetDisplay,
            _options.UnitId,
            tickIndex,
            dueBlocks.Count,
            _options.SessionId,
            _options.SessionName);

        var cycleSamples = new List<ReadSampleItem>();
        var transitionedOffline = false;
        var offlineQuality = SampleQuality.BadDisconnected;
        string? offlineDetail = null;
        var hadNonFatalError = false;

        foreach (var block in dueBlocks)
        {
            var outcome = await ExecuteBlockWithRetriesAsync(block, cycleSamples, cancellationToken).ConfigureAwait(false);
            if (outcome.NeedsSplit)
            {
                hadNonFatalError = true;
                var splitBlocks = _plan.SplitBlockOnIllegalDataAddress(block);
                var tagList = string.Join(", ", block.Tags.Select(static t => t.DisplayName));
                IpsLogMessages.ModbusPollFallback(_logger, _targetDisplay, block.BlockId, block.AddressRangeDisplay, tagList);

                foreach (var splitBlock in splitBlocks)
                {
                    var splitOutcome = await ExecuteBlockWithRetriesAsync(splitBlock, cycleSamples, cancellationToken).ConfigureAwait(false);
                    if (splitOutcome.TransitionedOffline)
                    {
                        transitionedOffline = true;
                        offlineQuality = splitOutcome.OfflineQuality;
                        offlineDetail = splitOutcome.ErrorDetail;
                        break;
                    }

                    if (splitOutcome.HadError)
                    {
                        hadNonFatalError = true;
                    }
                }

                if (transitionedOffline)
                {
                    break;
                }
            }
            else if (outcome.TransitionedOffline)
            {
                transitionedOffline = true;
                offlineQuality = outcome.OfflineQuality;
                offlineDetail = outcome.ErrorDetail;
                break;
            }
            else if (outcome.HadError)
            {
                hadNonFatalError = true;
            }
        }

        var timestamp = _timeProvider.GetUtcNow();
        if (transitionedOffline)
        {
            TransitionToOffline(offlineDetail ?? offlineQuality.ToString());
            var badSamples = new List<ReadSampleItem>();
            foreach (var tag in _plan.AllMonitoredTags)
            {
                var badItem = BuildBadSample(tag, timestamp, offlineQuality, offlineDetail);
                if (_filter.ShouldEmit(badItem))
                {
                    badSamples.Add(badItem);
                }
            }

            _telemetry?.CompleteModbusPollCycleActivity(cycleActivity, succeeded: false, badSamples.Count, "Offline", offlineDetail);
            return new CycleExecutionResult(new PollCycleEvent(tickIndex, timestamp, badSamples, IsOfflineTransition: true), TransitionedOffline: true);
        }

        var filtered = _filter.Filter(cycleSamples);
        _telemetry?.CompleteModbusPollCycleActivity(
            cycleActivity,
            succeeded: !hadNonFatalError,
            filtered.Count,
            hadNonFatalError ? "PartialError" : "Ok");

        return new CycleExecutionResult(new PollCycleEvent(tickIndex, timestamp, filtered, IsOfflineTransition: false), TransitionedOffline: false);
    }

    private async Task<BlockExecutionOutcome> ExecuteBlockWithRetriesAsync(
        PollReadBlock block,
        List<ReadSampleItem> targetSamples,
        CancellationToken cancellationToken)
    {
        var maxAttempts = 1 + _options.PollRetries;
        var fc = block.ReadFunctionCode;
        var fcText = $"0x{(byte)fc:X2}";

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var isBitArea = block.Area is ModbusArea.Coil or ModbusArea.DiscreteInput;
            BlockExecutionOutcome? failure;
            if (isBitArea)
            {
                var outcome = block.Area == ModbusArea.Coil
                    ? await _client.ReadCoilsAsync(_options.UnitId, block.StartOffset, block.Quantity, _options.PollTimeout, cancellationToken).ConfigureAwait(false)
                    : await _client.ReadDiscreteInputsAsync(_options.UnitId, block.StartOffset, block.Quantity, _options.PollTimeout, cancellationToken).ConfigureAwait(false);

                failure = HandleBlockOutcome(block, fc, fcText, attempt, maxAttempts, outcome, () => DecodeBitBlock(block, outcome.Value!, outcome.Diagnostics.RxTimestamp, targetSamples), targetSamples);
            }
            else
            {
                var outcome = block.Area == ModbusArea.HoldingRegister
                    ? await _client.ReadHoldingRegistersAsync(_options.UnitId, block.StartOffset, block.Quantity, _options.PollTimeout, cancellationToken).ConfigureAwait(false)
                    : await _client.ReadInputRegistersAsync(_options.UnitId, block.StartOffset, block.Quantity, _options.PollTimeout, cancellationToken).ConfigureAwait(false);

                failure = HandleBlockOutcome(block, fc, fcText, attempt, maxAttempts, outcome, () => DecodeRegisterBlock(block, outcome.Value!, outcome.Diagnostics.RxTimestamp, targetSamples), targetSamples);
            }

            if (failure is not null)
            {
                return failure.Value;
            }
        }

        throw new InvalidOperationException("Unreachable retry loop termination.");
    }

    private BlockExecutionOutcome? HandleBlockOutcome<T>(
        PollReadBlock block,
        ModbusFunctionCode fc,
        string fcText,
        int attempt,
        int maxAttempts,
        ModbusTransactionOutcome<T> outcome,
        Action decodeSuccess,
        List<ReadSampleItem> targetSamples)
    {
        if (outcome.IsSuccess)
        {
            MarkOnline();
            decodeSuccess();
            return BlockExecutionOutcome.Ok();
        }

        return HandleFailure(
            block,
            fc,
            fcText,
            attempt,
            maxAttempts,
            outcome.Kind,
            outcome.ExceptionCode,
            outcome.ErrorMessage,
            outcome.Diagnostics,
            targetSamples);
    }

    private BlockExecutionOutcome? HandleFailure(
        PollReadBlock block,
        ModbusFunctionCode fc,
        string fcText,
        int attempt,
        int maxAttempts,
        ModbusOutcomeKind kind,
        ModbusExceptionCode? exceptionCode,
        string? errorMessage,
        ModbusTransactionDiagnostics diagnostics,
        List<ReadSampleItem> targetSamples)
    {
        if (kind == ModbusOutcomeKind.ModbusException && exceptionCode is { } exCode)
        {
            // Valid Modbus exceptions keep the TCP socket open.
            MarkOnline();

            // Adaptive single-span fallback on 0x02 from a multi-Tag coalesced block (spec §5.3).
            if (exCode == ModbusExceptionCode.IllegalDataAddress && block.CanSplitOnIllegalDataAddress)
            {
                return BlockExecutionOutcome.Split();
            }

            // Retry only transient exceptions 0x06 and 0x0B in-place on the open socket (spec §5.4).
            if (IsTransientModbusException(exCode) && attempt < maxAttempts)
            {
                _telemetry?.RecordRetry(_targetDisplay, _options.UnitId, fc);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    var outcomeText = kind.ToString();
                    var detailText = ModbusExceptionCodes.Format(exCode);
                    IpsLogMessages.ModbusTransactionRetry(
                        _logger,
                        _targetDisplay,
                        _options.UnitId,
                        fcText,
                        attempt,
                        _options.PollRetries,
                        outcomeText,
                        detailText);
                }
                return null;
            }

            var detail = ModbusExceptionCodes.Format(exCode);
            foreach (var tag in block.Tags)
            {
                targetSamples.Add(BuildBadSample(tag, diagnostics.RxTimestamp, SampleQuality.BadModbusException, detail));
            }

            return BlockExecutionOutcome.NonFatalError();
        }

        // Comms error: Timeout, TransportError, or ProtocolError.
        if (_options.ConnectionOptions.ClientPort is { } pinnedPort
            && diagnostics.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable)
        {
            var reason = errorMessage ?? diagnostics.SocketErrorCode.Value.ToString();
            IpsLogMessages.ModbusPinnedPortAddressInUse(
                _logger,
                _targetDisplay,
                pinnedPort,
                (int)_options.ReconnectDelay.TotalMilliseconds,
                reason);
            // Retry on reconnect_delay_ms instead of tight-looping on TIME_WAIT (spec §5.4).
            return BlockExecutionOutcome.Offline(SampleQuality.BadDisconnected, reason);
        }

        if (attempt < maxAttempts)
        {
            _telemetry?.RecordRetry(_targetDisplay, _options.UnitId, fc);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var outcomeText = kind.ToString();
                var reasonText = errorMessage ?? outcomeText;
                IpsLogMessages.ModbusTransactionRetry(
                    _logger,
                    _targetDisplay,
                    _options.UnitId,
                    fcText,
                    attempt,
                    _options.PollRetries,
                    outcomeText,
                    reasonText);
            }
            return null;
        }

        var offlineQuality = kind == ModbusOutcomeKind.Timeout
            ? SampleQuality.BadTimeout
            : SampleQuality.BadDisconnected;
        return BlockExecutionOutcome.Offline(offlineQuality, errorMessage ?? kind.ToString());
    }

    private void DecodeBitBlock(
        PollReadBlock block,
        bool[] bits,
        DateTimeOffset timestamp,
        List<ReadSampleItem> output)
    {
        foreach (var tag in block.Tags)
        {
            var rel = tag.Address.Offset - block.StartOffset;
            var bit = bits[rel];
            output.Add(new ReadSampleItem(
                timestamp,
                _options.SessionId,
                _targetDisplay,
                _options.UnitId,
                tag.TagName,
                tag.Address.ToString(),
                RawReadService.ToCanonicalDataTypeToken(tag.DataType),
                RegisterWireCodec.FormatCoilRawHex(bit),
                ModbusValueDecoder.DecodeBit(bit),
                tag.Units,
                SampleQuality.Good,
                QualityDetail: null));
        }
    }

    private void DecodeRegisterBlock(
        PollReadBlock block,
        ushort[] registers,
        DateTimeOffset timestamp,
        List<ReadSampleItem> output)
    {
        foreach (var tag in block.Tags)
        {
            var rel = tag.Address.Offset - block.StartOffset;
            var slice = registers.AsSpan(rel, tag.ElementWidth);

            try
            {
                var decoded = ModbusValueDecoder.DecodeRegisters(
                    slice,
                    tag.DataType,
                    tag.Endianness,
                    tag.Scale,
                    tag.Address.BitIndex);

                output.Add(new ReadSampleItem(
                    timestamp,
                    _options.SessionId,
                    _targetDisplay,
                    _options.UnitId,
                    tag.TagName,
                    tag.Address.ToString(),
                    RawReadService.ToCanonicalDataTypeToken(tag.DataType),
                    RegisterWireCodec.FormatRawHex(slice),
                    decoded,
                    tag.Units,
                    SampleQuality.Good,
                    QualityDetail: null));
            }
            catch (Exception ex) when (ex is ArgumentException or OverflowException or FormatException or InvalidOperationException)
            {
                output.Add(new ReadSampleItem(
                    timestamp,
                    _options.SessionId,
                    _targetDisplay,
                    _options.UnitId,
                    tag.TagName,
                    tag.Address.ToString(),
                    RawReadService.ToCanonicalDataTypeToken(tag.DataType),
                    RawHex: null,
                    Value: null,
                    tag.Units,
                    SampleQuality.BadDecodeError,
                    ex.Message));
            }
        }
    }

    private ReadSampleItem BuildBadSample(
        PollTagSpec tag,
        DateTimeOffset timestamp,
        SampleQuality quality,
        string? detail) =>
        new(
            timestamp,
            _options.SessionId,
            _targetDisplay,
            _options.UnitId,
            tag.TagName,
            tag.Address.ToString(),
            RawReadService.ToCanonicalDataTypeToken(tag.DataType),
            RawHex: null,
            Value: null,
            tag.Units,
            quality,
            detail);

    private void MarkOnline()
    {
        if (Interlocked.Exchange(ref _isOnline, 1) == 0)
        {
            _hasEverBeenOnline = true;
            IpsLogMessages.ModbusConnectionChanged(_logger, _targetDisplay, "Online");
        }
    }

    private void TransitionToOffline(string reason)
    {
        var wasOnline = Interlocked.Exchange(ref _isOnline, 0) != 0;
        if (wasOnline || !_hasEverBeenOnline)
        {
            IpsLogMessages.ModbusConnectionChanged(_logger, _targetDisplay, "Offline");
        }

        IpsLogMessages.ModbusTargetOffline(_logger, _targetDisplay, reason, (int)_options.ReconnectDelay.TotalMilliseconds);
    }

    private void SetOfflineSilent() => Interlocked.Exchange(ref _isOnline, 0);

    private static bool IsTransientModbusException(ModbusExceptionCode code) =>
        code is ModbusExceptionCode.ServerDeviceBusy or ModbusExceptionCode.GatewayTargetDeviceFailedToRespond;

    private static void ValidateOptions(TargetPollerOptions options)
    {
        if (options.PollPeriod <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.PollPeriod, "poll_period_ms must be >= 1.");
        }

        if (options.PollTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.PollTimeout, "poll_timeout_ms must be >= 1.");
        }

        if (options.PollRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.PollRetries, "poll_retries must be >= 0.");
        }

        if (options.ReconnectDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.ReconnectDelay, "reconnect_delay_ms must be >= 0.");
        }

        if (options.MaxCycles is { } maxCycles && maxCycles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), maxCycles, "--count must be >= 1.");
        }

        if (options.Duration is { } duration && duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), duration, "--duration must be > 0.");
        }
    }

    private readonly record struct CycleExecutionResult(PollCycleEvent Event, bool TransitionedOffline);

    private readonly record struct BlockExecutionOutcome(
        bool NeedsSplit,
        bool TransitionedOffline,
        bool HadError,
        SampleQuality OfflineQuality,
        string? ErrorDetail)
    {
        public static BlockExecutionOutcome Ok() => new(false, false, false, SampleQuality.Good, null);
        public static BlockExecutionOutcome Split() => new(true, false, true, SampleQuality.Good, null);
        public static BlockExecutionOutcome NonFatalError() => new(false, false, true, SampleQuality.Good, null);
        public static BlockExecutionOutcome Offline(SampleQuality quality, string detail) => new(false, true, true, quality, detail);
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
