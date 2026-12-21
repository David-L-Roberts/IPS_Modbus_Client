using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Executes a one-shot raw Modbus read request using <see cref="IModbusClient"/> and decodes all elements.
/// </summary>
public static class RawReadService
{
    public static async Task<RawReadResult> ExecuteAsync(
        RawReadRequest request,
        ITcpStreamConnector connector,
        TimeProvider timeProvider,
        IModbusDiagnosticsSink diagnosticsSink,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(diagnosticsSink);

        await using var transport = new ModbusTcpTransport(connector, request.ConnectionOptions, timeProvider, diagnosticsSink);
        await using var client = new ModbusClient(transport);

        var fc = request.StartAddress.ReadFunctionCode;
        if (fc is ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs)
        {
            var bitsOutcome = fc == ModbusFunctionCode.ReadCoils
                ? await client.ReadCoilsAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false)
                : await client.ReadDiscreteInputsAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false);

            if (!bitsOutcome.IsSuccess)
            {
                return new RawReadResult(bitsOutcome.Kind, bitsOutcome.Diagnostics, [], bitsOutcome.ErrorMessage);
            }

            var bits = bitsOutcome.Value!;
            var items = new ReadSampleItem[bits.Length];
            for (var i = 0; i < bits.Length; i++)
            {
                var itemAddress = new ModbusAddress(request.StartAddress.Area, (ushort)(request.StartAddress.Offset + i));
                items[i] = new ReadSampleItem(
                    bitsOutcome.Diagnostics.RxTimestamp,
                    SessionId: null,
                    request.ConnectionOptions.TargetDisplay,
                    request.UnitId,
                    request.Tag,
                    itemAddress.ToString(),
                    ToCanonicalDataTypeToken(request.DataType),
                    RegisterWireCodec.FormatCoilRawHex(bits[i]),
                    ModbusValueDecoder.DecodeBit(bits[i]),
                    request.Units,
                    SampleQuality.Good,
                    QualityDetail: null);
            }

            return new RawReadResult(ModbusOutcomeKind.Success, bitsOutcome.Diagnostics, items, ErrorMessage: null);
        }

        var regsOutcome = fc == ModbusFunctionCode.ReadHoldingRegisters
            ? await client.ReadHoldingRegistersAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false)
            : await client.ReadInputRegistersAsync(request.UnitId, request.StartAddress.Offset, request.Quantity, request.Timeout, cancellationToken).ConfigureAwait(false);

        if (!regsOutcome.IsSuccess)
        {
            return new RawReadResult(regsOutcome.Kind, regsOutcome.Diagnostics, [], regsOutcome.ErrorMessage);
        }

        var regItems = DecodeRegisterItems(request, regsOutcome.Value!, regsOutcome.Diagnostics.RxTimestamp);
        return new RawReadResult(ModbusOutcomeKind.Success, regsOutcome.Diagnostics, regItems, ErrorMessage: null);
    }

    private static ReadSampleItem[] DecodeRegisterItems(RawReadRequest request, ushort[] registers, DateTimeOffset timestamp)
    {
        var width = RegisterWireCodec.GetRegisterWidth(request.DataType);
        var elementCount = registers.Length / width;
        var regItems = new ReadSampleItem[elementCount];

        for (var i = 0; i < elementCount; i++)
        {
            var slice = registers.AsSpan(i * width, width);
            var itemAddress = new ModbusAddress(
                request.StartAddress.Area,
                (ushort)(request.StartAddress.Offset + (i * width)),
                request.StartAddress.BitIndex);
            var decoded = ModbusValueDecoder.DecodeRegisters(
                slice,
                request.DataType,
                request.Endianness,
                request.Scale,
                request.StartAddress.BitIndex);

            regItems[i] = new ReadSampleItem(
                timestamp,
                SessionId: null,
                request.ConnectionOptions.TargetDisplay,
                request.UnitId,
                request.Tag,
                itemAddress.ToString(),
                ToCanonicalDataTypeToken(request.DataType),
                RegisterWireCodec.FormatRawHex(slice),
                decoded,
                request.Units,
                SampleQuality.Good,
                QualityDetail: null);
        }

        return regItems;
    }

    public static string ToCanonicalDataTypeToken(TagDataType dataType) => dataType switch
    {
        TagDataType.Bool => "BOOL",
        TagDataType.Int16 => "INT16",
        TagDataType.UInt16 => "UINT16",
        TagDataType.Int32 => "INT32",
        TagDataType.UInt32 => "UINT32",
        TagDataType.Int64 => "INT64",
        TagDataType.UInt64 => "UINT64",
        TagDataType.Float32 => "FLOAT32",
        TagDataType.Float64 => "FLOAT64",
        TagDataType.Hex16 => "HEX16",
        TagDataType.Hex32 => "HEX32",
        _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Unsupported data type."),
    };
}
