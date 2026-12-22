using System.Buffers.Binary;
using System.Net.Sockets;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Modbus TCP MBAP transport over <see cref="ITcpStreamConnector"/> with 1-in-flight serialization,
/// monotonic Transaction IDs (<c>1..65535</c>), <c>inter_frame_delay_ms</c> quiet periods,
/// partial RX retention, and immediate socket faulting on timeout or desynchronization.
/// </summary>
public sealed class ModbusTcpTransport : IModbusTransport
{
    public const int MbapHeaderLength = 7;
    public const int MinMbapLength = 2;
    public const int MaxMbapLength = 254;
    public const int MaxAduLength = 260;

    private readonly ITcpStreamConnector _connector;
    private readonly TcpConnectionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IModbusDiagnosticsSink _diagnosticsSink;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ITcpConnection? _connection;
    private long? _lastTransactionEndTimestamp;
    private ushort _nextTransactionId;
    private bool _disposed;

    public ModbusTcpTransport(
        ITcpStreamConnector connector,
        TcpConnectionOptions options,
        TimeProvider? timeProvider = null,
        IModbusDiagnosticsSink? diagnosticsSink = null,
        ushort initialTransactionId = 1)
    {
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(options);
        if (initialTransactionId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTransactionId), "Transaction ID must be between 1 and 65535.");
        }

        _connector = connector;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _diagnosticsSink = diagnosticsSink ?? NullModbusDiagnosticsSink.Instance;
        _nextTransactionId = initialTransactionId;
    }

    public async Task<ModbusConnectResult> ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            return ModbusConnectResult.Ok();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            return new ModbusConnectResult(false, ModbusOutcomeKind.Timeout, ex.Message, SocketErrorCode: null);
        }
        catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException)
        {
            return new ModbusConnectResult(false, ModbusOutcomeKind.TransportError, ex.Message, ExtractSocketErrorCode(ex));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ModbusTransportOutcome> TransactAsync(
        byte unitId,
        ReadOnlyMemory<byte> requestPdu,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (requestPdu.IsEmpty)
        {
            throw new ArgumentException("Request PDU cannot be empty.", nameof(requestPdu));
        }

        if (requestPdu.Length > MaxMbapLength - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(requestPdu), requestPdu.Length, $"Request PDU exceeds maximum length of {MaxMbapLength - 1} bytes.");
        }

        var functionCode = (ModbusFunctionCode)requestPdu.Span[0];
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            ITcpConnection connection;
            var connectStartTimestamp = _timeProvider.GetTimestamp();
            var connectTxTimestamp = _timeProvider.GetUtcNow();
            try
            {
                connection = await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException ex)
            {
                return Finish(
                    ModbusOutcomeKind.Timeout,
                    transactionId: 0,
                    unitId,
                    functionCode,
                    [],
                    ReadOnlyMemory<byte>.Empty,
                    connectStartTimestamp,
                    connectTxTimestamp,
                    errorMessage: ex.Message);
            }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException)
            {
                return Finish(
                    ModbusOutcomeKind.TransportError,
                    transactionId: 0,
                    unitId,
                    functionCode,
                    [],
                    ReadOnlyMemory<byte>.Empty,
                    connectStartTimestamp,
                    connectTxTimestamp,
                    errorMessage: ex.Message,
                    socketErrorCode: ExtractSocketErrorCode(ex));
            }

            await EnforceInterFrameDelayAsync(cancellationToken).ConfigureAwait(false);

            var transactionId = AllocateTransactionId();
            var txAdu = BuildMbapFrame(transactionId, unitId, requestPdu.Span);

            var txTimestamp = _timeProvider.GetUtcNow();
            var startTimestamp = _timeProvider.GetTimestamp();
            var rxBuffer = new RxBuffer(MaxAduLength);

            using var timeoutCts = new CancellationTokenSource(timeout, _timeProvider);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            var ct = linkedCts.Token;

            try
            {
                await connection.Stream.WriteAsync(txAdu, ct).ConfigureAwait(false);
                await connection.Stream.FlushAsync(ct).ConfigureAwait(false);

                // Read 7-byte MBAP header, retaining partial bytes even if a subsequent read throws.
                var headerEof = await rxBuffer.ReadExactOrEofAsync(connection.Stream, MbapHeaderLength, ct).ConfigureAwait(false);
                if (headerEof)
                {
                    FaultConnection();
                    return Finish(
                        ModbusOutcomeKind.TransportError,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxBuffer.WrittenMemory,
                        startTimestamp,
                        txTimestamp,
                        errorMessage: $"Connection closed by remote peer after {rxBuffer.Count} bytes.");
                }

                var (rxTransactionId, rxProtocolId, rxLength, rxUnitId) = ParseMbapHeader(rxBuffer.WrittenMemory.Span);

                if (rxProtocolId != 0)
                {
                    FaultConnection();
                    return Finish(
                        ModbusOutcomeKind.ProtocolError,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxBuffer.WrittenMemory,
                        startTimestamp,
                        txTimestamp,
                        errorMessage: $"Invalid MBAP protocol ID 0x{rxProtocolId:X4}; expected 0x0000.");
                }

                if (rxLength is < MinMbapLength or > MaxMbapLength)
                {
                    FaultConnection();
                    return Finish(
                        ModbusOutcomeKind.ProtocolError,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxBuffer.WrittenMemory,
                        startTimestamp,
                        txTimestamp,
                        errorMessage: $"Invalid MBAP length {rxLength}; expected {MinMbapLength}..{MaxMbapLength}.");
                }

                var pduLength = rxLength - 1;
                var bodyEof = await rxBuffer.ReadExactOrEofAsync(connection.Stream, pduLength, ct).ConfigureAwait(false);
                if (bodyEof)
                {
                    FaultConnection();
                    return Finish(
                        ModbusOutcomeKind.TransportError,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxBuffer.WrittenMemory,
                        startTimestamp,
                        txTimestamp,
                        errorMessage: $"Connection closed mid-frame after {rxBuffer.Count} bytes.");
                }

                var rxAdu = rxBuffer.WrittenMemory;

                if (rxTransactionId != transactionId)
                {
                    FaultConnection();
                    return Finish(
                        ModbusOutcomeKind.ProtocolError,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxAdu,
                        startTimestamp,
                        txTimestamp,
                        errorMessage: $"MBAP transaction ID mismatch: expected 0x{transactionId:X4}, received 0x{rxTransactionId:X4}.");
                }

                if (rxUnitId != unitId)
                {
                    FaultConnection();
                    return Finish(
                        ModbusOutcomeKind.ProtocolError,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxAdu,
                        startTimestamp,
                        txTimestamp,
                        errorMessage: $"MBAP unit ID mismatch: expected {unitId}, received {rxUnitId}.");
                }

                var responsePdu = rxAdu.Slice(MbapHeaderLength, pduLength);
                var validation = ModbusPduCodec.ValidateResponsePdu(requestPdu.Span, responsePdu.Span);

                if (validation.Kind == ModbusOutcomeKind.ModbusException)
                {
                    // Valid Modbus exceptions keep the TCP socket open.
                    return Finish(
                        ModbusOutcomeKind.ModbusException,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxAdu,
                        startTimestamp,
                        txTimestamp,
                        exceptionCode: validation.ExceptionCode,
                        errorMessage: validation.ErrorMessage);
                }

                if (!validation.IsSuccess)
                {
                    FaultConnection();
                    return Finish(
                        ModbusOutcomeKind.ProtocolError,
                        transactionId,
                        unitId,
                        functionCode,
                        txAdu,
                        rxAdu,
                        startTimestamp,
                        txTimestamp,
                        errorMessage: validation.ErrorMessage);
                }

                return Finish(
                    ModbusOutcomeKind.Success,
                    transactionId,
                    unitId,
                    functionCode,
                    txAdu,
                    rxAdu,
                    startTimestamp,
                    txTimestamp,
                    responsePdu: responsePdu);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                FaultConnection();
                return Finish(
                    ModbusOutcomeKind.Timeout,
                    transactionId,
                    unitId,
                    functionCode,
                    txAdu,
                    rxBuffer.WrittenMemory,
                    startTimestamp,
                    txTimestamp,
                    errorMessage: $"Transaction timed out after {timeout.TotalMilliseconds:F0} ms.");
            }
            catch (OperationCanceledException)
            {
                FaultConnection();
                throw;
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                FaultConnection();
                return Finish(
                    ModbusOutcomeKind.TransportError,
                    transactionId,
                    unitId,
                    functionCode,
                    txAdu,
                    rxBuffer.WrittenMemory,
                    startTimestamp,
                    txTimestamp,
                    errorMessage: ex.Message,
                    socketErrorCode: ExtractSocketErrorCode(ex));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisconnectAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseConnectionGracefullyAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseConnectionGracefullyAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private async Task<ITcpConnection> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_connection is not null)
        {
            return _connection;
        }

        var connected = await _connector.ConnectAsync(_options, cancellationToken).ConfigureAwait(false);
        _connection = connected;
        // Reset inter-frame delay tracking on every fresh TCP connection.
        _lastTransactionEndTimestamp = null;
        return connected;
    }

    private async Task EnforceInterFrameDelayAsync(CancellationToken cancellationToken)
    {
        var delay = _options.EffectiveInterFrameDelay;
        if (delay <= TimeSpan.Zero || _lastTransactionEndTimestamp is not { } lastEnd)
        {
            return;
        }

        var elapsed = _timeProvider.GetElapsedTime(lastEnd);
        var remaining = delay - elapsed;
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    private ushort AllocateTransactionId()
    {
        var id = _nextTransactionId;
        _nextTransactionId = id == ushort.MaxValue ? (ushort)1 : (ushort)(id + 1);
        return id;
    }

    private ModbusTransportOutcome Finish(
        ModbusOutcomeKind kind,
        ushort transactionId,
        byte unitId,
        ModbusFunctionCode functionCode,
        byte[] txAdu,
        ReadOnlyMemory<byte> rxAdu,
        long startTimestamp,
        DateTimeOffset txTimestamp,
        ReadOnlyMemory<byte> responsePdu = default,
        ModbusExceptionCode? exceptionCode = null,
        string? errorMessage = null,
        SocketError? socketErrorCode = null)
    {
        var endTimestamp = _timeProvider.GetTimestamp();
        var rtt = _timeProvider.GetElapsedTime(startTimestamp, endTimestamp);
        var rxTimestamp = _timeProvider.GetUtcNow();

        if (_connection is not null)
        {
            _lastTransactionEndTimestamp = endTimestamp;
        }

        var diagnostics = new ModbusTransactionDiagnostics(
            _options.TargetDisplay,
            transactionId,
            unitId,
            functionCode,
            txAdu,
            rxAdu.ToArray(),
            rtt,
            txTimestamp,
            rxTimestamp,
            kind,
            exceptionCode,
            errorMessage,
            socketErrorCode);

        _diagnosticsSink.OnTransactionCompleted(diagnostics);

        return kind switch
        {
            ModbusOutcomeKind.Success => ModbusTransportOutcome.Success(responsePdu.ToArray(), diagnostics),
            ModbusOutcomeKind.ModbusException => ModbusTransportOutcome.ModbusException(exceptionCode!.Value, diagnostics, errorMessage),
            ModbusOutcomeKind.Timeout => ModbusTransportOutcome.Timeout(diagnostics, errorMessage!),
            ModbusOutcomeKind.TransportError => ModbusTransportOutcome.TransportError(diagnostics, errorMessage!),
            ModbusOutcomeKind.ProtocolError => ModbusTransportOutcome.ProtocolError(diagnostics, errorMessage!),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unexpected outcome kind."),
        };
    }

    private void FaultConnection()
    {
        var connection = _connection;
        _connection = null;
        _lastTransactionEndTimestamp = null;
        connection?.Fault();
    }

    private async ValueTask CloseConnectionGracefullyAsync()
    {
        var connection = _connection;
        _connection = null;
        _lastTransactionEndTimestamp = null;
        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static SocketError? ExtractSocketErrorCode(Exception ex) =>
        ex is SocketException se
            ? se.SocketErrorCode
            : (ex.InnerException as SocketException)?.SocketErrorCode;

    private static (ushort TransactionId, ushort ProtocolId, ushort Length, byte UnitId) ParseMbapHeader(ReadOnlySpan<byte> header) =>
        (
            BinaryPrimitives.ReadUInt16BigEndian(header[..2]),
            BinaryPrimitives.ReadUInt16BigEndian(header.Slice(2, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(header.Slice(4, 2)),
            header[6]);

    private static byte[] BuildMbapFrame(ushort transactionId, byte unitId, ReadOnlySpan<byte> requestPdu)
    {
        var frame = new byte[MbapHeaderLength + requestPdu.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), transactionId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0x0000);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(1 + requestPdu.Length));
        frame[6] = unitId;
        requestPdu.CopyTo(frame.AsSpan(MbapHeaderLength));
        return frame;
    }

    private sealed class RxBuffer(int capacity)
    {
        private readonly byte[] _data = new byte[capacity];

        public int Count { get; private set; }

        public ReadOnlyMemory<byte> WrittenMemory => _data.AsMemory(0, Count);

        public async Task<bool> ReadExactOrEofAsync(Stream stream, int bytesToRead, CancellationToken cancellationToken)
        {
            var targetCount = Count + bytesToRead;
            while (Count < targetCount)
            {
                var read = await stream.ReadAsync(_data.AsMemory(Count, targetCount - Count), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return true;
                }

                Count += read;
            }

            return false;
        }
    }
}
