using System.Buffers.Binary;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Pure, stateless Modbus V1.1b3 PDU encoder, validator, and decoder for read function codes (<c>0x01</c>–<c>0x04</c>)
/// and exception responses (<c>FC | 0x80</c>).
/// </summary>
public static class ModbusPduCodec
{
    public const int MinBitQuantity = 1;
    public const int MaxBitQuantity = 2000;
    public const int MinRegisterQuantity = 1;
    public const int MaxRegisterQuantity = 125;
    public const int AddressSpaceSize = 65536;
    public const byte ExceptionFlag = 0x80;

    /// <summary>
    /// Encodes a Modbus read request PDU (<c>0x01</c>–<c>0x04</c>).
    /// </summary>
    public static byte[] EncodeReadRequest(ModbusFunctionCode functionCode, ushort startAddress, ushort quantity)
    {
        ValidateReadBounds(functionCode, startAddress, quantity);

        var pdu = new byte[5];
        pdu[0] = (byte)functionCode;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), quantity);
        return pdu;
    }

    /// <summary>
    /// Validates a response PDU against its originating request PDU (checking exception flag, FC match, and exact byte count).
    /// </summary>
    public static PduValidationResult ValidateResponsePdu(ReadOnlySpan<byte> requestPdu, ReadOnlySpan<byte> responsePdu)
    {
        if (requestPdu.IsEmpty)
        {
            return PduValidationResult.ProtocolError("Request PDU is empty.");
        }

        if (responsePdu.IsEmpty)
        {
            return PduValidationResult.ProtocolError("Response PDU is empty.");
        }

        var requestFc = (ModbusFunctionCode)requestPdu[0];
        if (requestFc is ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs)
        {
            if (requestPdu.Length != 5)
            {
                return PduValidationResult.ProtocolError($"Invalid read request PDU length {requestPdu.Length}.");
            }

            var quantity = BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2));
            return CheckHeaderAndByteCount(requestFc, responsePdu, (quantity + 7) / 8);
        }

        if (requestFc is ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters)
        {
            if (requestPdu.Length != 5)
            {
                return PduValidationResult.ProtocolError($"Invalid read request PDU length {requestPdu.Length}.");
            }

            var quantity = BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2));
            return CheckHeaderAndByteCount(requestFc, responsePdu, quantity * 2);
        }

        return PduValidationResult.ProtocolError($"Unsupported function code 0x{(byte)requestFc:X2}.");
    }

    /// <summary>
    /// Decodes a Read Coils (<c>0x01</c>) or Read Discrete Inputs (<c>0x02</c>) response PDU.
    /// </summary>
    public static PduDecodeResult<bool[]> DecodeReadBitsResponse(
        ModbusFunctionCode expectedFunctionCode,
        ushort quantity,
        ReadOnlySpan<byte> responsePdu)
    {
        if (expectedFunctionCode is not (ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs))
        {
            throw new ArgumentOutOfRangeException(nameof(expectedFunctionCode), expectedFunctionCode, "Expected FC 0x01 or 0x02.");
        }

        if (quantity is < MinBitQuantity or > MaxBitQuantity)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), quantity, $"Bit quantity must be in {MinBitQuantity}..{MaxBitQuantity}.");
        }

        var headerCheck = CheckHeaderAndByteCount(expectedFunctionCode, responsePdu, (quantity + 7) / 8);
        if (!headerCheck.IsSuccess)
        {
            return headerCheck.Kind == ModbusOutcomeKind.ModbusException
                ? PduDecodeResult.Exception<bool[]>(headerCheck.ExceptionCode!.Value)
                : PduDecodeResult.ProtocolError<bool[]>(headerCheck.ErrorMessage!);
        }

        var values = new bool[quantity];
        var payload = responsePdu[2..];
        for (var i = 0; i < quantity; i++)
        {
            values[i] = ((payload[i / 8] >> (i % 8)) & 1) != 0;
        }

        return PduDecodeResult.Success(values);
    }

    /// <summary>
    /// Decodes a Read Holding Registers (<c>0x03</c>) or Read Input Registers (<c>0x04</c>) response PDU.
    /// </summary>
    public static PduDecodeResult<ushort[]> DecodeReadRegistersResponse(
        ModbusFunctionCode expectedFunctionCode,
        ushort quantity,
        ReadOnlySpan<byte> responsePdu)
    {
        if (expectedFunctionCode is not (ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters))
        {
            throw new ArgumentOutOfRangeException(nameof(expectedFunctionCode), expectedFunctionCode, "Expected FC 0x03 or 0x04.");
        }

        if (quantity is < MinRegisterQuantity or > MaxRegisterQuantity)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), quantity, $"Register quantity must be in {MinRegisterQuantity}..{MaxRegisterQuantity}.");
        }

        var headerCheck = CheckHeaderAndByteCount(expectedFunctionCode, responsePdu, quantity * 2);
        if (!headerCheck.IsSuccess)
        {
            return headerCheck.Kind == ModbusOutcomeKind.ModbusException
                ? PduDecodeResult.Exception<ushort[]>(headerCheck.ExceptionCode!.Value)
                : PduDecodeResult.ProtocolError<ushort[]>(headerCheck.ErrorMessage!);
        }

        var registers = new ushort[quantity];
        var payload = responsePdu[2..];
        for (var i = 0; i < quantity; i++)
        {
            registers[i] = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(i * 2, 2));
        }

        return PduDecodeResult.Success(registers);
    }

    private static void ValidateReadBounds(ModbusFunctionCode functionCode, ushort startAddress, ushort quantity)
    {
        var (min, max) = functionCode switch
        {
            ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs => (MinBitQuantity, MaxBitQuantity),
            ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters => (MinRegisterQuantity, MaxRegisterQuantity),
            _ => throw new ArgumentOutOfRangeException(nameof(functionCode), functionCode, "Only read function codes 0x01–0x04 are supported."),
        };

        if (quantity < min || quantity > max)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), quantity, $"Quantity for FC 0x{(byte)functionCode:X2} must be between {min} and {max}.");
        }

        if (startAddress + quantity > AddressSpaceSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(quantity),
                quantity,
                $"Address range [{startAddress}, {startAddress + quantity - 1}] exceeds Modbus address space (0..65535).");
        }
    }

    private static PduValidationResult CheckHeaderAndByteCount(
        ModbusFunctionCode expectedFunctionCode,
        ReadOnlySpan<byte> responsePdu,
        int expectedByteCount)
    {
        if (responsePdu.IsEmpty)
        {
            return PduValidationResult.ProtocolError("Response PDU is empty.");
        }

        var responseFcByte = responsePdu[0];
        if (responseFcByte == ((byte)expectedFunctionCode | ExceptionFlag))
        {
            return responsePdu.Length == 2
                ? PduValidationResult.Exception((ModbusExceptionCode)responsePdu[1])
                : PduValidationResult.ProtocolError(
                    $"Invalid exception PDU length {responsePdu.Length} for FC 0x{(byte)expectedFunctionCode:X2}; expected 2 bytes.");
        }

        if (responseFcByte != (byte)expectedFunctionCode)
        {
            return PduValidationResult.ProtocolError(
                $"Response function code 0x{responseFcByte:X2} does not match expected FC 0x{(byte)expectedFunctionCode:X2}.");
        }

        return ValidateByteCountResponse(expectedFunctionCode, responsePdu, expectedByteCount);
    }

    private static PduValidationResult ValidateByteCountResponse(
        ModbusFunctionCode functionCode,
        ReadOnlySpan<byte> responsePdu,
        int expectedByteCount)
    {
        if (responsePdu.Length < 2)
        {
            return PduValidationResult.ProtocolError(
                $"Truncated response PDU for FC 0x{(byte)functionCode:X2}: length {responsePdu.Length}.");
        }

        var actualByteCount = responsePdu[1];
        if (actualByteCount != expectedByteCount)
        {
            return PduValidationResult.ProtocolError(
                $"Invalid byte count {actualByteCount} for FC 0x{(byte)functionCode:X2}; expected {expectedByteCount}.");
        }

        var expectedPduLength = 2 + expectedByteCount;
        if (responsePdu.Length != expectedPduLength)
        {
            return PduValidationResult.ProtocolError(
                $"Invalid response PDU length {responsePdu.Length} for FC 0x{(byte)functionCode:X2}; expected {expectedPduLength}.");
        }

        return PduValidationResult.Success();
    }
}
