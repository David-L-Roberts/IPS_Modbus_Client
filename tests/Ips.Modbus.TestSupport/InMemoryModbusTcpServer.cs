using System.Buffers.Binary;
using System.Collections.Concurrent;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Scripted response behavior for <see cref="InMemoryModbusTcpServer"/>.
/// </summary>
public sealed class ScriptedServerResponse
{
    public required Func<byte[], Stream, CancellationToken, Task> ExecuteAsync { get; init; }

    public static ScriptedServerResponse Normal() => new()
    {
        ExecuteAsync = static (_, _, _) => Task.CompletedTask,
    };

    public static ScriptedServerResponse Raw(byte[] rawFrame, int chunkSize = 0, bool closeAfter = false) => new()
    {
        ExecuteAsync = async (_, stream, ct) =>
        {
            await InMemoryModbusTcpServer.WriteChunkedAsync(stream, rawFrame, chunkSize, ct).ConfigureAwait(false);
            if (closeAfter && stream is DuplexPipeStream duplex)
            {
                duplex.CompleteWriter();
            }
        },
    };

    public static ScriptedServerResponse ModbusException(byte rawExceptionCode) => new()
    {
        ExecuteAsync = async (requestFrame, stream, ct) =>
        {
            var tid = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(0, 2));
            var uid = requestFrame[6];
            var fc = requestFrame[7];
            var frame = new byte[9];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), tid);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), 3);
            frame[6] = uid;
            frame[7] = (byte)(fc | 0x80);
            frame[8] = rawExceptionCode;
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        },
    };

    public static ScriptedServerResponse MalformedException(byte[] exceptionPdu) => new()
    {
        ExecuteAsync = async (requestFrame, stream, ct) =>
        {
            var tid = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(0, 2));
            var uid = requestFrame[6];
            var frame = new byte[7 + exceptionPdu.Length];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), tid);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(1 + exceptionPdu.Length));
            frame[6] = uid;
            exceptionPdu.CopyTo(frame, 7);
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        },
    };

    public static ScriptedServerResponse Hang(byte[]? partialBytes = null, Action? onBytesSent = null) => new()
    {
        ExecuteAsync = async (_, stream, ct) =>
        {
            if (partialBytes is { Length: > 0 })
            {
                await stream.WriteAsync(partialBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                onBytesSent?.Invoke();
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when client faults or disposes the connection.
            }
        },
    };

    public static ScriptedServerResponse PartialThenEof(byte[] partialBytes) => new()
    {
        ExecuteAsync = async (_, stream, ct) =>
        {
            if (partialBytes.Length > 0)
            {
                await stream.WriteAsync(partialBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }

            if (stream is DuplexPipeStream duplex)
            {
                duplex.CompleteWriter();
            }
        },
    };

    public static ScriptedServerResponse ReadHoldingRegisters(params ushort[] words) => new()
    {
        ExecuteAsync = async (requestFrame, stream, ct) =>
        {
            var tid = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(0, 2));
            var uid = requestFrame[6];
            var byteCount = words.Length * 2;
            var frame = new byte[9 + byteCount];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), tid);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(3 + byteCount));
            frame[6] = uid;
            frame[7] = (byte)ModbusFunctionCode.ReadHoldingRegisters;
            frame[8] = (byte)byteCount;
            for (var i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(9 + (i * 2), 2), words[i]);
            }

            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        },
    };

    public static ScriptedServerResponse ReadCoils(params bool[] coils) => new()
    {
        ExecuteAsync = async (requestFrame, stream, ct) =>
        {
            var tid = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(0, 2));
            var uid = requestFrame[6];
            var byteCount = (coils.Length + 7) / 8;
            var frame = new byte[9 + byteCount];
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(0, 2), tid);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), (ushort)(3 + byteCount));
            frame[6] = uid;
            frame[7] = (byte)ModbusFunctionCode.ReadCoils;
            frame[8] = (byte)byteCount;
            for (var i = 0; i < coils.Length; i++)
            {
                if (coils[i])
                {
                    frame[9 + (i / 8)] |= (byte)(1 << (i % 8));
                }
            }

            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        },
    };
}

/// <summary>
/// Recorded request frame observed by <see cref="InMemoryModbusTcpServer"/>.
/// </summary>
public sealed record RecordedServerRequest(
    byte[] Frame,
    ushort TransactionId,
    byte UnitId,
    byte FunctionCode,
    long ReceivedTimestamp);

/// <summary>
/// Programmable in-memory duplex-stream Modbus TCP server implementing <see cref="ITcpStreamConnector"/>.
/// Zero real sockets or external binaries.
/// </summary>
public sealed class InMemoryModbusTcpServer : ITcpStreamConnector, IAsyncDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentQueue<ScriptedServerResponse> _scriptedResponses = new();
    private readonly ConcurrentQueue<Exception> _connectFailures = new();
    private readonly List<RecordedServerRequest> _recordedRequests = [];
    private readonly List<Task> _serverTasks = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _gate = new();

    private int _connectionCount;
    private int _faultedConnectionCount;
    private int _gracefulClosedConnectionCount;
    private int _responseChunkSize;
    private bool _disposed;

    public InMemoryModbusTcpServer(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Dictionary<ushort, bool> Coils { get; } = [];
    public Dictionary<ushort, bool> DiscreteInputs { get; } = [];
    public Dictionary<ushort, ushort> HoldingRegisters { get; } = [];
    public Dictionary<ushort, ushort> InputRegisters { get; } = [];

    public int ConnectionCount => Volatile.Read(ref _connectionCount);
    public int FaultedConnectionCount => Volatile.Read(ref _faultedConnectionCount);
    public int GracefulClosedConnectionCount => Volatile.Read(ref _gracefulClosedConnectionCount);

    public int ResponseChunkSize
    {
        get => Volatile.Read(ref _responseChunkSize);
        set => Volatile.Write(ref _responseChunkSize, value);
    }

    public Action<RecordedServerRequest>? OnRequestReceived { get; set; }

    public Func<RecordedServerRequest, ScriptedServerResponse?>? ResponseSelector { get; set; }

    public IReadOnlyList<RecordedServerRequest> RecordedRequests
    {
        get
        {
            lock (_gate)
            {
                return [.. _recordedRequests];
            }
        }
    }

    public void EnqueueResponse(ScriptedServerResponse response) => _scriptedResponses.Enqueue(response);

    public void EnqueueConnectFailure(Exception exception) => _connectFailures.Enqueue(exception);

    public Task<ITcpConnection> ConnectAsync(TcpConnectionOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_connectFailures.TryDequeue(out var failure))
        {
            return Task.FromException<ITcpConnection>(failure);
        }

        Interlocked.Increment(ref _connectionCount);
        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        InMemoryTcpConnection connection;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var serverCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            var serverToken = serverCts.Token;
            connection = new InMemoryTcpConnection(this, clientStream, serverCts);

            var serverTask = Task.Run(() => ServeConnectionAsync(serverStream, serverToken), CancellationToken.None);
            _serverTasks.Add(serverTask);
        }

        return Task.FromResult<ITcpConnection>(connection);
    }

    public async ValueTask DisposeAsync()
    {
        Task[] tasks;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            tasks = [.. _serverTasks];
        }

        try
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }

    internal static async Task WriteChunkedAsync(Stream stream, byte[] bytes, int chunkSize, CancellationToken ct)
    {
        if (chunkSize <= 0 || chunkSize >= bytes.Length)
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, bytes.Length - offset);
            await stream.WriteAsync(bytes.AsMemory(offset, count), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            await Task.Yield();
        }
    }

    private async Task ServeConnectionAsync(DuplexPipeStream serverStream, CancellationToken ct)
    {
        try
        {
            var header = new byte[7];
            while (!ct.IsCancellationRequested)
            {
                var headerRead = await ReadExactOrEofAsync(serverStream, header, ct).ConfigureAwait(false);
                if (!headerRead)
                {
                    break;
                }

                var tid = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
                var lengthField = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
                var uid = header[6];
                var pduLength = Math.Max(0, lengthField - 1);

                var frame = new byte[7 + pduLength];
                header.CopyTo(frame, 0);
                if (pduLength > 0)
                {
                    var pduRead = await ReadExactOrEofAsync(serverStream, frame.AsMemory(7, pduLength), ct).ConfigureAwait(false);
                    if (!pduRead)
                    {
                        break;
                    }
                }

                var fc = pduLength > 0 ? frame[7] : (byte)0;
                var recorded = new RecordedServerRequest(frame, tid, uid, fc, _timeProvider.GetTimestamp());
                lock (_gate)
                {
                    _recordedRequests.Add(recorded);
                }

                OnRequestReceived?.Invoke(recorded);

                var selected = ResponseSelector?.Invoke(recorded);
                if (selected is not null)
                {
                    await selected.ExecuteAsync(frame, serverStream, ct).ConfigureAwait(false);
                    continue;
                }

                if (_scriptedResponses.TryDequeue(out var scripted))
                {
                    await scripted.ExecuteAsync(frame, serverStream, ct).ConfigureAwait(false);
                    continue;
                }

                var response = BuildDefaultResponse(frame);
                await WriteChunkedAsync(serverStream, response, ResponseChunkSize, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            await serverStream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private byte[] BuildDefaultResponse(byte[] requestFrame)
    {
        var tid = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(0, 2));
        var uid = requestFrame[6];
        var fc = (ModbusFunctionCode)requestFrame[7];
        var startAddress = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(8, 2));

        byte[] pdu;
        lock (_gate)
        {
            switch (fc)
            {
                case ModbusFunctionCode.ReadCoils:
                    pdu = BuildBitReadPdu(fc, Coils, startAddress, BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2)));
                    break;
                case ModbusFunctionCode.ReadDiscreteInputs:
                    pdu = BuildBitReadPdu(fc, DiscreteInputs, startAddress, BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2)));
                    break;
                case ModbusFunctionCode.ReadHoldingRegisters:
                    pdu = BuildRegisterReadPdu(fc, HoldingRegisters, startAddress, BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2)));
                    break;
                case ModbusFunctionCode.ReadInputRegisters:
                    pdu = BuildRegisterReadPdu(fc, InputRegisters, startAddress, BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2)));
                    break;
                case ModbusFunctionCode.WriteSingleCoil:
                    var coilWireValue = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    if (coilWireValue is not (ModbusPduCodec.CoilOnWireValue or ModbusPduCodec.CoilOffWireValue))
                    {
                        pdu = [(byte)((byte)fc | 0x80), (byte)ModbusExceptionCode.IllegalDataValue];
                        break;
                    }

                    Coils[startAddress] = coilWireValue == ModbusPduCodec.CoilOnWireValue;
                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                case ModbusFunctionCode.WriteSingleRegister:
                    HoldingRegisters[startAddress] = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                case ModbusFunctionCode.WriteMultipleCoils:
                    var coilQty = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    for (var i = 0; i < coilQty; i++)
                    {
                        Coils[(ushort)(startAddress + i)] = ((requestFrame[13 + (i / 8)] >> (i % 8)) & 1) != 0;
                    }

                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                case ModbusFunctionCode.WriteMultipleRegisters:
                    var regQty = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    for (var i = 0; i < regQty; i++)
                    {
                        HoldingRegisters[(ushort)(startAddress + i)] = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(13 + (i * 2), 2));
                    }

                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                case ModbusFunctionCode.MaskWriteRegister:
                    var andMask = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    var orMask = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(12, 2));
                    var current = HoldingRegisters.GetValueOrDefault(startAddress);
                    HoldingRegisters[startAddress] = (ushort)((current & andMask) | (orMask & (ushort)~andMask));
                    pdu = requestFrame.AsSpan(7, 7).ToArray();
                    break;
                default:
                    pdu = [(byte)((byte)fc | 0x80), (byte)ModbusExceptionCode.IllegalFunction];
                    break;
            }
        }

        var response = new byte[7 + pdu.Length];
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), tid);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4, 2), (ushort)(1 + pdu.Length));
        response[6] = uid;
        pdu.CopyTo(response, 7);
        return response;
    }

    private static byte[] BuildBitReadPdu(ModbusFunctionCode fc, Dictionary<ushort, bool> map, ushort startAddress, ushort quantity)
    {
        var byteCount = (quantity + 7) / 8;
        var pdu = new byte[2 + byteCount];
        pdu[0] = (byte)fc;
        pdu[1] = (byte)byteCount;
        for (var i = 0; i < quantity; i++)
        {
            if (map.TryGetValue((ushort)(startAddress + i), out var bit) && bit)
            {
                pdu[2 + (i / 8)] |= (byte)(1 << (i % 8));
            }
        }

        return pdu;
    }

    private static byte[] BuildRegisterReadPdu(ModbusFunctionCode fc, Dictionary<ushort, ushort> map, ushort startAddress, ushort quantity)
    {
        var byteCount = quantity * 2;
        var pdu = new byte[2 + byteCount];
        pdu[0] = (byte)fc;
        pdu[1] = (byte)byteCount;
        for (var i = 0; i < quantity; i++)
        {
            var value = map.GetValueOrDefault((ushort)(startAddress + i));
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(2 + (i * 2), 2), value);
        }

        return pdu;
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = await stream.ReadAsync(destination[total..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }

    private sealed class InMemoryTcpConnection(
        InMemoryModbusTcpServer owner,
        DuplexPipeStream clientStream,
        CancellationTokenSource serverCts) : ITcpConnection
    {
        private int _closed;

        public Stream Stream => clientStream;

        public void Fault()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            Interlocked.Increment(ref owner._faultedConnectionCount);
            serverCts.Cancel();
            clientStream.Abort(new IOException("Connection faulted."));
            serverCts.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            Interlocked.Increment(ref owner._gracefulClosedConnectionCount);
            await serverCts.CancelAsync().ConfigureAwait(false);
            await clientStream.DisposeAsync().ConfigureAwait(false);
            serverCts.Dispose();
        }
    }
}
