using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.IntegrationTests.Infrastructure;

/// <summary>
/// In-process Modbus TCP server bound to <c>127.0.0.1:0</c> for live loopback socket
/// integration tests with zero external simulator binaries (spec §11.2).
/// </summary>
public sealed class LoopbackModbusTcpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _acceptLoopTask;
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly ConcurrentBag<Task> _clientTasks = [];
    private readonly ConcurrentQueue<IPEndPoint> _observedClientEndPoints = new();
    private readonly object _mapLock = new();

    private int _acceptedConnectionCount;
    private int _requestCount;
    private int _rstObservedCount;
    private int _disposed;

    public LoopbackModbusTcpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token));
    }

    public int Port { get; }

    public int AcceptedConnectionCount => Volatile.Read(ref _acceptedConnectionCount);

    public int RequestCount => Volatile.Read(ref _requestCount);

    public int RstObservedCount => Volatile.Read(ref _rstObservedCount);

    public IReadOnlyList<IPEndPoint> ObservedClientEndPoints => [.. _observedClientEndPoints];

    public Dictionary<ushort, bool> Coils { get; } = [];

    public Dictionary<ushort, bool> DiscreteInputs { get; } = [];

    public Dictionary<ushort, ushort> HoldingRegisters { get; } = [];

    public Dictionary<ushort, ushort> InputRegisters { get; } = [];

    /// <summary>
    /// Optional hook invoked per request frame. Return <c>true</c> if the hook handled the
    /// request (e.g., hung to force a client timeout); return <c>false</c> to use default handling.
    /// </summary>
    public Func<byte[], NetworkStream, CancellationToken, Task<bool>>? CustomHandler { get; set; }

    public void SetHoldingRegister(ushort address, ushort value)
    {
        lock (_mapLock)
        {
            HoldingRegisters[address] = value;
        }
    }

    public ushort GetHoldingRegister(ushort address)
    {
        lock (_mapLock)
        {
            return HoldingRegisters.GetValueOrDefault(address);
        }
    }

    public void SetInputRegister(ushort address, ushort value)
    {
        lock (_mapLock)
        {
            InputRegisters[address] = value;
        }
    }

    public void SetCoil(ushort address, bool value)
    {
        lock (_mapLock)
        {
            Coils[address] = value;
        }
    }

    public void SetDiscreteInput(ushort address, bool value)
    {
        lock (_mapLock)
        {
            DiscreteInputs[address] = value;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();

        foreach (var client in _clients)
        {
            try
            {
                client.Dispose();
            }
            catch
            {
                // Ignore socket teardown races.
            }
        }

        try
        {
            await _acceptLoopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        await Task.WhenAll(_clientTasks).ConfigureAwait(false);
        _shutdownCts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            client.NoDelay = true;
            if (client.Client.RemoteEndPoint is IPEndPoint remoteEp)
            {
                _observedClientEndPoints.Enqueue(remoteEp);
            }

            Interlocked.Increment(ref _acceptedConnectionCount);
            _clients.Add(client);
            _clientTasks.Add(Task.Run(() => ServeClientAsync(client, ct), CancellationToken.None));
        }
    }

    private async Task ServeClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            await using var stream = client.GetStream();
            var header = new byte[7];

            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactOrEofAsync(stream, header, ct).ConfigureAwait(false))
                {
                    break;
                }

                var lengthField = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
                var pduLength = Math.Max(0, lengthField - 1);
                var frame = new byte[7 + pduLength];
                header.CopyTo(frame, 0);

                if (pduLength > 0 && !await ReadExactOrEofAsync(stream, frame.AsMemory(7, pduLength), ct).ConfigureAwait(false))
                {
                    break;
                }

                Interlocked.Increment(ref _requestCount);

                var customHandler = CustomHandler;
                if (customHandler is not null && await customHandler(frame, stream, ct).ConfigureAwait(false))
                {
                    continue;
                }

                var response = BuildResponse(frame);
                await stream.WriteAsync(response, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            Interlocked.Increment(ref _rstObservedCount);
        }
        catch (IOException)
        {
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            Interlocked.Increment(ref _rstObservedCount);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            client.Dispose();
        }
    }

    private byte[] BuildResponse(byte[] requestFrame)
    {
        var tid = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(0, 2));
        var uid = requestFrame[6];
        var fc = (ModbusFunctionCode)requestFrame[7];
        var startAddress = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(8, 2));

        byte[] pdu;
        lock (_mapLock)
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
                {
                    var coilWireValue = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    if (coilWireValue is not (ModbusPduCodec.CoilOnWireValue or ModbusPduCodec.CoilOffWireValue))
                    {
                        pdu = [(byte)((byte)fc | 0x80), (byte)ModbusExceptionCode.IllegalDataValue];
                        break;
                    }

                    Coils[startAddress] = coilWireValue == ModbusPduCodec.CoilOnWireValue;
                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                }
                case ModbusFunctionCode.WriteSingleRegister:
                    HoldingRegisters[startAddress] = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                case ModbusFunctionCode.WriteMultipleCoils:
                {
                    var coilQty = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    for (var i = 0; i < coilQty; i++)
                    {
                        Coils[(ushort)(startAddress + i)] = ((requestFrame[13 + (i / 8)] >> (i % 8)) & 1) != 0;
                    }

                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                }
                case ModbusFunctionCode.WriteMultipleRegisters:
                {
                    var regQty = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    for (var i = 0; i < regQty; i++)
                    {
                        HoldingRegisters[(ushort)(startAddress + i)] = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(13 + (i * 2), 2));
                    }

                    pdu = requestFrame.AsSpan(7, 5).ToArray();
                    break;
                }
                case ModbusFunctionCode.MaskWriteRegister:
                {
                    var andMask = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(10, 2));
                    var orMask = BinaryPrimitives.ReadUInt16BigEndian(requestFrame.AsSpan(12, 2));
                    var current = HoldingRegisters.GetValueOrDefault(startAddress);
                    HoldingRegisters[startAddress] = (ushort)((current & andMask) | (orMask & (ushort)~andMask));
                    pdu = requestFrame.AsSpan(7, 7).ToArray();
                    break;
                }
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
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(2 + (i * 2), 2), map.GetValueOrDefault((ushort)(startAddress + i)));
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
}
