using System.Collections.Concurrent;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Bench;

/// <summary>
/// Executes read-only Modbus TCP latency and throughput benchmarks across <c>N</c> independent
/// 1-in-flight <see cref="ModbusTcpTransport"/> connections with optional warmup exclusion,
/// paced auto-reconnect, and exact-then-histogram latency recording (spec §7.6).
/// </summary>
public static class BenchRunner
{
    public static async Task<BenchResult> ExecuteAsync(
        BenchRequest request,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        Action? onReconnect = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        var validationError = request.Validate();
        if (validationError is not null)
        {
            throw new ArgumentException(validationError, nameof(request));
        }

        var latencyRecorder = new BenchLatencyRecorder();
        var metrics = new BenchMetricsAccumulator(latencyRecorder);
        var workers = new BenchWorker[request.Concurrency];

        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = new BenchWorker(request, connector, timeProvider, diagnosticsSink, () =>
            {
                metrics.RecordReconnect();
                onReconnect?.Invoke();
            });
        }

        try
        {
            if (request.Warmup.Kind != BenchWarmupKind.None)
            {
                await RunWarmupAsync(request, workers, timeProvider, cancellationToken).ConfigureAwait(false);
            }

            foreach (var worker in workers)
            {
                worker.EnterMeasuredPhase();
            }

            var measuredStart = timeProvider.GetTimestamp();
            await RunMeasuredAsync(request, workers, metrics, timeProvider, cancellationToken).ConfigureAwait(false);

            var elapsed = timeProvider.GetElapsedTime(measuredStart);
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            var completedAt = timeProvider.GetUtcNow();
            return metrics.BuildResult(request, completedAt, elapsed);
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task RunWarmupAsync(
        BenchRequest request,
        BenchWorker[] workers,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request.Warmup.Kind == BenchWarmupKind.Count)
        {
            long claimed = 0;
            var warmupTasks = workers.Select(worker => Task.Run(async () =>
            {
                while (Interlocked.Increment(ref claimed) <= request.Warmup.Count)
                {
                    await worker.WaitReconnectDelayIfNeededAsync(request.ReconnectDelay, timeProvider, cancellationToken).ConfigureAwait(false);
                    var outcome = await worker.ExecuteReadAsync(request, cancellationToken).ConfigureAwait(false);
                    worker.UpdateReconnectState(outcome.Kind);
                }
            }, cancellationToken)).ToArray();

            await Task.WhenAll(warmupTasks).ConfigureAwait(false);
            return;
        }

        using var warmupCts = new CancellationTokenSource(request.Warmup.Duration, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, warmupCts.Token);

        var durationTasks = workers.Select(worker => Task.Run(async () =>
        {
            while (!linkedCts.IsCancellationRequested)
            {
                try
                {
                    await worker.WaitReconnectDelayIfNeededAsync(request.ReconnectDelay, timeProvider, linkedCts.Token).ConfigureAwait(false);
                    var outcome = await worker.ExecuteReadAsync(request, linkedCts.Token).ConfigureAwait(false);
                    worker.UpdateReconnectState(outcome.Kind);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && warmupCts.IsCancellationRequested)
                {
                    // Warmup duration expired mid-transaction or mid-delay; reset worker state so
                    // starting fresh in the measured phase is not counted as a measured reconnect.
                    worker.ResetAfterWarmupCancellation();
                    break;
                }
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(durationTasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task RunMeasuredAsync(
        BenchRequest request,
        BenchWorker[] workers,
        BenchMetricsAccumulator metrics,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (request.Count is { } totalCount)
        {
            long claimed = 0;
            var countTasks = workers.Select(worker => Task.Run(async () =>
            {
                while (Interlocked.Increment(ref claimed) <= totalCount)
                {
                    await worker.WaitReconnectDelayIfNeededAsync(request.ReconnectDelay, timeProvider, cancellationToken).ConfigureAwait(false);
                    var outcome = await worker.ExecuteReadAsync(request, cancellationToken).ConfigureAwait(false);
                    worker.UpdateReconnectState(outcome.Kind);
                    metrics.RecordOutcome(outcome);
                }
            }, cancellationToken)).ToArray();

            await Task.WhenAll(countTasks).ConfigureAwait(false);
            return;
        }

        var duration = request.Duration!.Value;
        using var durationCts = new CancellationTokenSource(duration, timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, durationCts.Token);

        var durationTasks = workers.Select(worker => Task.Run(async () =>
        {
            while (!linkedCts.IsCancellationRequested)
            {
                try
                {
                    await worker.WaitReconnectDelayIfNeededAsync(request.ReconnectDelay, timeProvider, linkedCts.Token).ConfigureAwait(false);
                    var outcome = await worker.ExecuteReadAsync(request, linkedCts.Token).ConfigureAwait(false);
                    worker.UpdateReconnectState(outcome.Kind);
                    metrics.RecordOutcome(outcome);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && durationCts.IsCancellationRequested)
                {
                    break;
                }
            }
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(durationTasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private readonly record struct TransactionSummary(
        ModbusOutcomeKind Kind,
        double RttMs,
        ModbusExceptionCode? ExceptionCode);

    private sealed class BenchWorker : IAsyncDisposable
    {
        private readonly WorkerCountingConnector _connector;
        private readonly ModbusTcpTransport _transport;
        private readonly ModbusClient _client;
        private bool _needsReconnectDelay;

        public BenchWorker(
            BenchRequest request,
            ITcpStreamConnector innerConnector,
            TimeProvider timeProvider,
            IModbusDiagnosticsSink diagnosticsSink,
            Action onMeasuredReconnect)
        {
            _connector = new WorkerCountingConnector(innerConnector, onMeasuredReconnect);
            _transport = new ModbusTcpTransport(_connector, request.ConnectionOptions, timeProvider, diagnosticsSink);
            _client = new ModbusClient(_transport, new ModbusClientOptions(ReadOnly: true), timeProvider);
        }

        public void EnterMeasuredPhase() => _connector.EnterMeasuredPhase();

        public void ResetAfterWarmupCancellation()
        {
            _needsReconnectDelay = false;
            _connector.ResetConnectionTracking();
        }

        public async Task WaitReconnectDelayIfNeededAsync(
            TimeSpan reconnectDelay,
            TimeProvider timeProvider,
            CancellationToken cancellationToken)
        {
            if (!_needsReconnectDelay)
            {
                return;
            }

            _needsReconnectDelay = false;
            if (reconnectDelay > TimeSpan.Zero)
            {
                await Task.Delay(reconnectDelay, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        public void UpdateReconnectState(ModbusOutcomeKind kind)
        {
            // Valid Modbus exceptions keep the TCP socket open (ModbusTcpTransport policy),
            // so only timeouts, transport errors, and protocol errors trigger reconnect pacing.
            if (kind is ModbusOutcomeKind.Timeout or ModbusOutcomeKind.TransportError or ModbusOutcomeKind.ProtocolError)
            {
                _needsReconnectDelay = true;
            }
        }

        public async Task<TransactionSummary> ExecuteReadAsync(BenchRequest request, CancellationToken cancellationToken)
        {
            switch (request.FunctionCode)
            {
                case ModbusFunctionCode.ReadCoils:
                {
                    var outcome = await _client.ReadCoilsAsync(
                        request.UnitId,
                        request.StartAddress,
                        request.BlockSize,
                        request.Timeout,
                        cancellationToken).ConfigureAwait(false);
                    return new TransactionSummary(outcome.Kind, outcome.Diagnostics.Rtt.TotalMilliseconds, outcome.ExceptionCode);
                }

                case ModbusFunctionCode.ReadDiscreteInputs:
                {
                    var outcome = await _client.ReadDiscreteInputsAsync(
                        request.UnitId,
                        request.StartAddress,
                        request.BlockSize,
                        request.Timeout,
                        cancellationToken).ConfigureAwait(false);
                    return new TransactionSummary(outcome.Kind, outcome.Diagnostics.Rtt.TotalMilliseconds, outcome.ExceptionCode);
                }

                case ModbusFunctionCode.ReadHoldingRegisters:
                {
                    var outcome = await _client.ReadHoldingRegistersAsync(
                        request.UnitId,
                        request.StartAddress,
                        request.BlockSize,
                        request.Timeout,
                        cancellationToken).ConfigureAwait(false);
                    return new TransactionSummary(outcome.Kind, outcome.Diagnostics.Rtt.TotalMilliseconds, outcome.ExceptionCode);
                }

                case ModbusFunctionCode.ReadInputRegisters:
                {
                    var outcome = await _client.ReadInputRegistersAsync(
                        request.UnitId,
                        request.StartAddress,
                        request.BlockSize,
                        request.Timeout,
                        cancellationToken).ConfigureAwait(false);
                    return new TransactionSummary(outcome.Kind, outcome.Diagnostics.Rtt.TotalMilliseconds, outcome.ExceptionCode);
                }

                default:
                    throw new InvalidOperationException($"Unsupported read function code 0x{(byte)request.FunctionCode:X2}.");
            }
        }

        public ValueTask DisposeAsync() => _client.DisposeAsync();
    }

    private sealed class WorkerCountingConnector(
        ITcpStreamConnector inner,
        Action onMeasuredReconnect) : ITcpStreamConnector
    {
        private int _hasConnected;
        private int _inMeasuredPhase;

        public void EnterMeasuredPhase() => Volatile.Write(ref _inMeasuredPhase, 1);

        public void ResetConnectionTracking() => Volatile.Write(ref _hasConnected, 0);

        public async Task<ITcpConnection> ConnectAsync(TcpConnectionOptions options, CancellationToken cancellationToken = default)
        {
            var hadConnected = Volatile.Read(ref _hasConnected) != 0;
            var connection = await inner.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
            if (hadConnected && Volatile.Read(ref _inMeasuredPhase) != 0)
            {
                onMeasuredReconnect();
            }

            Volatile.Write(ref _hasConnected, 1);
            return connection;
        }
    }

    private sealed class BenchMetricsAccumulator(BenchLatencyRecorder latencyRecorder)
    {
        private readonly ConcurrentDictionary<ModbusExceptionCode, long> _exceptionsByCode = new();
        private long _attempted;
        private long _succeeded;
        private long _timeouts;
        private long _modbusExceptions;
        private long _transportErrors;
        private long _protocolErrors;
        private long _tcpReconnects;

        public void RecordReconnect() => Interlocked.Increment(ref _tcpReconnects);

        public void RecordOutcome(TransactionSummary outcome)
        {
            Interlocked.Increment(ref _attempted);

            switch (outcome.Kind)
            {
                case ModbusOutcomeKind.Success:
                    Interlocked.Increment(ref _succeeded);
                    latencyRecorder.Record(outcome.RttMs);
                    break;
                case ModbusOutcomeKind.Timeout:
                    Interlocked.Increment(ref _timeouts);
                    break;
                case ModbusOutcomeKind.ModbusException:
                    Interlocked.Increment(ref _modbusExceptions);
                    if (outcome.ExceptionCode is { } code)
                    {
                        _exceptionsByCode.AddOrUpdate(code, 1, static (_, current) => current + 1);
                    }

                    break;
                case ModbusOutcomeKind.TransportError:
                    Interlocked.Increment(ref _transportErrors);
                    break;
                case ModbusOutcomeKind.ProtocolError:
                    Interlocked.Increment(ref _protocolErrors);
                    break;
            }
        }

        public BenchResult BuildResult(BenchRequest request, DateTimeOffset timestamp, TimeSpan elapsed)
        {
            var attempted = Interlocked.Read(ref _attempted);
            var succeeded = Interlocked.Read(ref _succeeded);
            var failed = attempted - succeeded;
            var timeouts = Interlocked.Read(ref _timeouts);
            var modbusExceptions = Interlocked.Read(ref _modbusExceptions);
            var transportErrors = Interlocked.Read(ref _transportErrors);
            var protocolErrors = Interlocked.Read(ref _protocolErrors);
            var tcpReconnects = Interlocked.Read(ref _tcpReconnects);

            var tps = elapsed > TimeSpan.Zero ? succeeded / elapsed.TotalSeconds : 0.0;
            var timeoutRate = attempted > 0 ? (double)timeouts / attempted : 0.0;
            var exceptionRate = attempted > 0 ? (double)modbusExceptions / attempted : 0.0;

            var sortedExceptions = _exceptionsByCode
                .OrderBy(static kvp => (byte)kvp.Key)
                .ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value);

            return new BenchResult(
                timestamp,
                request.ConnectionOptions.TargetDisplay,
                request.UnitId,
                request,
                elapsed,
                attempted,
                succeeded,
                failed,
                tps,
                latencyRecorder.CreateSnapshot(),
                timeouts,
                timeoutRate,
                modbusExceptions,
                exceptionRate,
                sortedExceptions,
                transportErrors,
                protocolErrors,
                tcpReconnects);
        }
    }
}
