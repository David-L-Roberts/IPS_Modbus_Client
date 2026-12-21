using System.Buffers.Binary;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Pure, stateless Modbus V1.1b3 PDU encoder, validator, and decoder for all 9 supported function codes
/// (<c>0x01</c>–<c>0x06</c>, <c>0x0F</c>, <c>0x10</c>, <c>0x16</c>) and exception responses (<c>FC | 0x80</c>).
/// </summary>
public static class ModbusPduCodec
{
    public const int MinBitQuantity = 1;
    public const int MaxBitQuantity = 2000;
    public const int MinRegisterQuantity = 1;
    public const int MaxRegisterQuantity = 125;
    public const int MinWriteBitQuantity = 1;
    public const int MaxWriteBitQuantity = 1968;
    public const int MinWriteRegisterQuantity = 1;
    public const int MaxWriteRegisterQuantity = 123;
    public const ushort CoilOnWireValue = 0xFF00;
    public const ushort CoilOffWireValue = 0x0000;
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
    /// Encodes a Write Single Coil (<c>0x05</c>) request PDU using strictly <c>0xFF00</c> (ON) or <c>0x0000</c> (OFF).
    /// </summary>
    public static byte[] EncodeWriteSingleCoilRequest(ushort address, bool value)
    {
        var pdu = new byte[5];
        pdu[0] = (byte)ModbusFunctionCode.WriteSingleCoil;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), value ? CoilOnWireValue : CoilOffWireValue);
        return pdu;
    }

    /// <summary>
    /// Encodes a Write Single Register (<c>0x06</c>) request PDU.
    /// </summary>
    public static byte[] EncodeWriteSingleRegisterRequest(ushort address, ushort value)
    {
        var pdu = new byte[5];
        pdu[0] = (byte)ModbusFunctionCode.WriteSingleRegister;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), address);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), value);
        return pdu;
    }

    /// <summary>
    /// Encodes a Write Multiple Coils (<c>0x0F</c>) request PDU (quantity <c>1..1968</c>, LSB-first packing).
    /// </summary>
    public static byte[] EncodeWriteMultipleCoilsRequest(ushort startAddress, ReadOnlySpan<bool> values)
    {
        ValidateWriteBounds(ModbusFunctionCode.WriteMultipleCoils, startAddress, values.Length, MinWriteBitQuantity, MaxWriteBitQuantity);

        var byteCount = (values.Length + 7) / 8;
        var pdu = new byte[6 + byteCount];
        pdu[0] = (byte)ModbusFunctionCode.WriteMultipleCoils;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), (ushort)values.Length);
        pdu[5] = (byte)byteCount;
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i])
            {
                pdu[6 + (i / 8)] |= (byte)(1 << (i % 8));
            }
        }

        return pdu;
    }

    /// <summary>
    /// Encodes a Write Multiple Registers (<c>0x10</c>) request PDU (quantity <c>1..123</c>, big-endian words).
    /// </summary>
    public static byte[] EncodeWriteMultipleRegistersRequest(ushort startAddress, ReadOnlySpan<ushort> values)
    {
        ValidateWriteBounds(ModbusFunctionCode.WriteMultipleRegisters, startAddress, values.Length, MinWriteRegisterQuantity, MaxWriteRegisterQuantity);

        var byteCount = values.Length * 2;
        var pdu = new byte[6 + byteCount];
        pdu[0] = (byte)ModbusFunctionCode.WriteMultipleRegisters;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), startAddress);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), (ushort)values.Length);
        pdu[5] = (byte)byteCount;
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + (i * 2), 2), values[i]);
        }

        return pdu;
    }

    /// <summary>
    /// Encodes a Mask Write Register (<c>0x16</c>) request PDU.
    /// </summary>
    public static byte[] EncodeMaskWriteRegisterRequest(ushort referenceAddress, ushort andMask, ushort orMask)
    {
        var pdu = new byte[7];
        pdu[0] = (byte)ModbusFunctionCode.MaskWriteRegister;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), referenceAddress);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), andMask);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(5, 2), orMask);
        return pdu;
    }

    /// <summary>
    /// Validates a response PDU against its originating request PDU (checking exception flag, FC match,
    /// exact byte count for reads, and strict address/quantity/value/mask echo for writes).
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
        switch (requestFc)
        {
            case ModbusFunctionCode.ReadCoils:
            case ModbusFunctionCode.ReadDiscreteInputs:
                if (requestPdu.Length != 5)
                {
                    return PduValidationResult.ProtocolError($"Invalid read request PDU length {requestPdu.Length}.");
                }

                return CheckHeaderAndByteCount(requestFc, responsePdu, (BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2)) + 7) / 8);

            case ModbusFunctionCode.ReadHoldingRegisters:
            case ModbusFunctionCode.ReadInputRegisters:
                if (requestPdu.Length != 5)
                {
                    return PduValidationResult.ProtocolError($"Invalid read request PDU length {requestPdu.Length}.");
                }

                return CheckHeaderAndByteCount(requestFc, responsePdu, BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2)) * 2);

            case ModbusFunctionCode.WriteSingleCoil:
                if (requestPdu.Length != 5)
                {
                    return PduValidationResult.ProtocolError($"Invalid FC 0x05 request PDU length {requestPdu.Length}.");
                }

                var wireValue = BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2));
                if (wireValue is not (CoilOnWireValue or CoilOffWireValue))
                {
                    return PduValidationResult.ProtocolError($"Invalid FC 0x05 coil wire value 0x{wireValue:X4}; expected 0xFF00 or 0x0000.");
                }

                return ValidateWriteSingleCoilResponse(
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(1, 2)),
                    wireValue == CoilOnWireValue,
                    responsePdu);

            case ModbusFunctionCode.WriteSingleRegister:
                if (requestPdu.Length != 5)
                {
                    return PduValidationResult.ProtocolError($"Invalid FC 0x06 request PDU length {requestPdu.Length}.");
                }

                return ValidateWriteSingleRegisterResponse(
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(1, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2)),
                    responsePdu);

            case ModbusFunctionCode.WriteMultipleCoils:
                if (requestPdu.Length < 7)
                {
                    return PduValidationResult.ProtocolError($"Invalid FC 0x0F request PDU length {requestPdu.Length}.");
                }

                return ValidateWriteMultipleCoilsResponse(
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(1, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2)),
                    responsePdu);

            case ModbusFunctionCode.WriteMultipleRegisters:
                if (requestPdu.Length < 8)
                {
                    return PduValidationResult.ProtocolError($"Invalid FC 0x10 request PDU length {requestPdu.Length}.");
                }

                return ValidateWriteMultipleRegistersResponse(
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(1, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2)),
                    responsePdu);

            case ModbusFunctionCode.MaskWriteRegister:
                if (requestPdu.Length != 7)
                {
                    return PduValidationResult.ProtocolError($"Invalid FC 0x16 request PDU length {requestPdu.Length}.");
                }

                return ValidateMaskWriteRegisterResponse(
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(1, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(3, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(requestPdu.Slice(5, 2)),
                    responsePdu);

            default:
                return PduValidationResult.ProtocolError($"Unsupported function code 0x{(byte)requestFc:X2}.");
        }
    }

    public static PduValidationResult ValidateWriteSingleCoilResponse(ushort expectedAddress, bool expectedValue, ReadOnlySpan<byte> responsePdu) =>
        ValidateEchoPairResponse(
            ModbusFunctionCode.WriteSingleCoil,
            expectedAddress,
            expectedValue ? CoilOnWireValue : CoilOffWireValue,
            "coil value",
            responsePdu);

    public static PduValidationResult ValidateWriteSingleRegisterResponse(ushort expectedAddress, ushort expectedValue, ReadOnlySpan<byte> responsePdu) =>
        ValidateEchoPairResponse(
            ModbusFunctionCode.WriteSingleRegister,
            expectedAddress,
            expectedValue,
            "register value",
            responsePdu);

    public static PduValidationResult ValidateWriteMultipleCoilsResponse(ushort expectedStartAddress, ushort expectedQuantity, ReadOnlySpan<byte> responsePdu) =>
        ValidateEchoPairResponse(
            ModbusFunctionCode.WriteMultipleCoils,
            expectedStartAddress,
            expectedQuantity,
            "quantity",
            responsePdu);

    public static PduValidationResult ValidateWriteMultipleRegistersResponse(ushort expectedStartAddress, ushort expectedQuantity, ReadOnlySpan<byte> responsePdu) =>
        ValidateEchoPairResponse(
            ModbusFunctionCode.WriteMultipleRegisters,
            expectedStartAddress,
            expectedQuantity,
            "quantity",
            responsePdu);

    public static PduValidationResult ValidateMaskWriteRegisterResponse(
        ushort expectedAddress,
        ushort expectedAndMask,
        ushort expectedOrMask,
        ReadOnlySpan<byte> responsePdu)
    {
        var headerCheck = CheckHeaderAndException(ModbusFunctionCode.MaskWriteRegister, responsePdu);
        if (headerCheck is not null)
        {
            return headerCheck.Value;
        }

        if (responsePdu.Length != 7)
        {
            return PduValidationResult.ProtocolError($"Invalid response PDU length {responsePdu.Length} for FC 0x16; expected 7.");
        }

        var actualAddress = BinaryPrimitives.ReadUInt16BigEndian(responsePdu.Slice(1, 2));
        if (actualAddress != expectedAddress)
        {
            return PduValidationResult.ProtocolError($"FC 0x16 address echo mismatch: expected {expectedAddress}, received {actualAddress}.");
        }

        var actualAndMask = BinaryPrimitives.ReadUInt16BigEndian(responsePdu.Slice(3, 2));
        if (actualAndMask != expectedAndMask)
        {
            return PduValidationResult.ProtocolError($"FC 0x16 And_Mask echo mismatch: expected 0x{expectedAndMask:X4}, received 0x{actualAndMask:X4}.");
        }

        var actualOrMask = BinaryPrimitives.ReadUInt16BigEndian(responsePdu.Slice(5, 2));
        if (actualOrMask != expectedOrMask)
        {
            return PduValidationResult.ProtocolError($"FC 0x16 Or_Mask echo mismatch: expected 0x{expectedOrMask:X4}, received 0x{actualOrMask:X4}.");
        }

        return PduValidationResult.Success();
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

    private static PduValidationResult ValidateEchoPairResponse(
        ModbusFunctionCode expectedFunctionCode,
        ushort expectedAddress,
        ushort expectedSecondWord,
        string secondWordLabel,
        ReadOnlySpan<byte> responsePdu)
    {
        var headerCheck = CheckHeaderAndException(expectedFunctionCode, responsePdu);
        if (headerCheck is not null)
        {
            return headerCheck.Value;
        }

        if (responsePdu.Length != 5)
        {
            return PduValidationResult.ProtocolError($"Invalid response PDU length {responsePdu.Length} for FC 0x{(byte)expectedFunctionCode:X2}; expected 5.");
        }

        var actualAddress = BinaryPrimitives.ReadUInt16BigEndian(responsePdu.Slice(1, 2));
        if (actualAddress != expectedAddress)
        {
            return PduValidationResult.ProtocolError($"FC 0x{(byte)expectedFunctionCode:X2} address echo mismatch: expected {expectedAddress}, received {actualAddress}.");
        }

        var actualSecondWord = BinaryPrimitives.ReadUInt16BigEndian(responsePdu.Slice(3, 2));
        if (actualSecondWord != expectedSecondWord)
        {
            return PduValidationResult.ProtocolError($"FC 0x{(byte)expectedFunctionCode:X2} {secondWordLabel} echo mismatch: expected 0x{expectedSecondWord:X4}, received 0x{actualSecondWord:X4}.");
        }

        return PduValidationResult.Success();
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

    private static void ValidateWriteBounds(ModbusFunctionCode functionCode, ushort startAddress, int quantity, int min, int max)
    {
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

    private static PduValidationResult? CheckHeaderAndException(
        ModbusFunctionCode expectedFunctionCode,
        ReadOnlySpan<byte> responsePdu)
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

        return null;
    }

    private static PduValidationResult CheckHeaderAndByteCount(
        ModbusFunctionCode expectedFunctionCode,
        ReadOnlySpan<byte> responsePdu,
        int expectedByteCount)
    {
        var headerError = CheckHeaderAndException(expectedFunctionCode, responsePdu);
        if (headerError is not null)
        {
            return headerError.Value;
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
