using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Protocol.Tests;

public sealed class ModbusPduCodecTests
{
    [Theory]
    [InlineData(ModbusFunctionCode.ReadCoils, 0x0000, 1, new byte[] { 0x01, 0x00, 0x00, 0x00, 0x01 })]
    [InlineData(ModbusFunctionCode.ReadCoils, 0x0013, 2000, new byte[] { 0x01, 0x00, 0x13, 0x07, 0xD0 })]
    [InlineData(ModbusFunctionCode.ReadDiscreteInputs, 0x00C4, 22, new byte[] { 0x02, 0x00, 0xC4, 0x00, 0x16 })]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 0x006B, 3, new byte[] { 0x03, 0x00, 0x6B, 0x00, 0x03 })]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 0x0000, 125, new byte[] { 0x03, 0x00, 0x00, 0x00, 0x7D })]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 0x0008, 1, new byte[] { 0x04, 0x00, 0x08, 0x00, 0x01 })]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 0xFF83, 125, new byte[] { 0x04, 0xFF, 0x83, 0x00, 0x7D })]
    public void EncodeReadRequestProducesValidBigEndianPdu(
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity,
        byte[] expected)
    {
        var pdu = ModbusPduCodec.EncodeReadRequest(functionCode, startAddress, quantity);

        Assert.Equal(expected, pdu);
    }

    [Theory]
    [InlineData(ModbusFunctionCode.ReadCoils, 0, 0)]
    [InlineData(ModbusFunctionCode.ReadCoils, 0, 2001)]
    [InlineData(ModbusFunctionCode.ReadDiscreteInputs, 0, 0)]
    [InlineData(ModbusFunctionCode.ReadDiscreteInputs, 0, 2001)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 0, 0)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 0, 126)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 0, 0)]
    [InlineData(ModbusFunctionCode.ReadInputRegisters, 0, 126)]
    [InlineData(ModbusFunctionCode.ReadHoldingRegisters, 65535, 2)]
    [InlineData(ModbusFunctionCode.ReadCoils, 65530, 10)]
    [InlineData(ModbusFunctionCode.WriteSingleRegister, 0, 1)]
    public void EncodeReadRequestRejectsInvalidBoundsOrFunctionCode(
        ModbusFunctionCode functionCode,
        ushort startAddress,
        ushort quantity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ModbusPduCodec.EncodeReadRequest(functionCode, startAddress, quantity));
    }

    [Fact]
    public void DecodeReadBitsResponseUnpacksLsbFirstAcrossMultipleBytesAndIgnoresPadBits()
    {
        // 10 coils: byte0 = 0b1100_1101 (0xCD), byte1 = 0b1111_1101 (0xFD, pad bits 10..15 set)
        byte[] response = [0x01, 0x02, 0xCD, 0xFD];

        var result = ModbusPduCodec.DecodeReadBitsResponse(ModbusFunctionCode.ReadCoils, 10, response);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            [true, false, true, true, false, false, true, true, true, false],
            result.Value!);
    }

    [Theory]
    [InlineData(new byte[] { 0x01 }, 1)] // truncated
    [InlineData(new byte[] { 0x01, 0x02, 0x01, 0x00 }, 1)] // wrong byte count (2 != 1)
    [InlineData(new byte[] { 0x01, 0x01, 0x01, 0x00 }, 1)] // extra trailing byte
    [InlineData(new byte[] { 0x02, 0x01, 0x01 }, 1)] // mismatched FC
    public void DecodeReadBitsResponseRejectsMalformedPayloads(byte[] response, ushort quantity)
    {
        var result = ModbusPduCodec.DecodeReadBitsResponse(ModbusFunctionCode.ReadCoils, quantity, response);

        Assert.Equal(ModbusOutcomeKind.ProtocolError, result.Kind);
    }

    [Fact]
    public void DecodeReadRegistersResponseUnpacksBigEndianWords()
    {
        byte[] response = [0x03, 0x06, 0x02, 0x2B, 0x00, 0x00, 0xFF, 0xFE];

        var result = ModbusPduCodec.DecodeReadRegistersResponse(ModbusFunctionCode.ReadHoldingRegisters, 3, response);

        Assert.True(result.IsSuccess);
        Assert.Equal(new ushort[] { 0x022B, 0x0000, 0xFFFE }, result.Value!);
    }

    [Theory]
    [InlineData(new byte[] { 0x03 }, 1)] // truncated
    [InlineData(new byte[] { 0x03, 0x04, 0x00, 0x01, 0x00, 0x02 }, 1)] // wrong byte count
    [InlineData(new byte[] { 0x03, 0x02, 0x00, 0x01, 0xFF }, 1)] // extra trailing byte
    [InlineData(new byte[] { 0x04, 0x02, 0x00, 0x01 }, 1)] // wrong FC
    public void DecodeReadRegistersResponseRejectsMalformedPayloads(byte[] response, ushort quantity)
    {
        var result = ModbusPduCodec.DecodeReadRegistersResponse(ModbusFunctionCode.ReadHoldingRegisters, quantity, response);

        Assert.Equal(ModbusOutcomeKind.ProtocolError, result.Kind);
    }

    [Theory]
    [InlineData(0x01, "IllegalFunction")]
    [InlineData(0x02, "IllegalDataAddress")]
    [InlineData(0x03, "IllegalDataValue")]
    [InlineData(0x04, "ServerDeviceFailure")]
    [InlineData(0x05, "Acknowledge")]
    [InlineData(0x06, "ServerDeviceBusy")]
    [InlineData(0x08, "MemoryParityError")]
    [InlineData(0x0A, "GatewayPathUnavailable")]
    [InlineData(0x0B, "GatewayTargetDeviceFailedToRespond")]
    [InlineData(0x42, "Unknown")]
    public void DecodeExceptionResponseCoversStandardAndUnknownVendorCodes(byte rawCode, string expectedName)
    {
        byte[] request = [0x03, 0x00, 0x00, 0x00, 0x02];
        byte[] response = [0x83, rawCode];

        var result = ModbusPduCodec.ValidateResponsePdu(request, response);

        Assert.Equal(ModbusOutcomeKind.ModbusException, result.Kind);
        Assert.Equal((ModbusExceptionCode)rawCode, result.ExceptionCode);
        Assert.Equal(expectedName, ModbusExceptionCodes.GetName(result.ExceptionCode!.Value));
        Assert.Equal($"0x{rawCode:X2} ({expectedName})", ModbusExceptionCodes.Format(result.ExceptionCode.Value));
    }

    [Theory]
    [InlineData(new byte[] { 0x83 })] // missing exception code byte
    [InlineData(new byte[] { 0x83, 0x02, 0x00 })] // extra trailing byte
    public void ValidateResponsePduRejectsMalformedExceptionPdu(byte[] response)
    {
        byte[] request = [0x03, 0x00, 0x00, 0x00, 0x02];

        var result = ModbusPduCodec.ValidateResponsePdu(request, response);

        Assert.Equal(ModbusOutcomeKind.ProtocolError, result.Kind);
    }

    [Theory]
    [InlineData("HR:100", ModbusArea.HoldingRegister, 100, null)]
    [InlineData("ir:10.15", ModbusArea.InputRegister, 10, (byte)15)]
    [InlineData("COIL:5", ModbusArea.Coil, 5, null)]
    [InlineData("di:0", ModbusArea.DiscreteInput, 0, null)]
    public void ModbusAddressParsesValidCanonicalForms(string input, ModbusArea expectedArea, ushort expectedOffset, byte? expectedBit)
    {
        Assert.True(ModbusAddress.TryParse(input, out var address, out var error), error);
        Assert.Equal(expectedArea, address.Area);
        Assert.Equal(expectedOffset, address.Offset);
        Assert.Equal(expectedBit, address.BitIndex);
    }

    [Theory]
    [InlineData("COIL:5.0")]
    [InlineData("DI:1.2")]
    [InlineData("HR:10.16")]
    [InlineData("HR:65536")]
    [InlineData("FOO:1")]
    [InlineData("HR:")]
    public void ModbusAddressRejectsInvalidInputs(string input)
    {
        Assert.False(ModbusAddress.TryParse(input, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(0x00AC, true, new byte[] { 0x05, 0x00, 0xAC, 0xFF, 0x00 })]
    [InlineData(0x00AC, false, new byte[] { 0x05, 0x00, 0xAC, 0x00, 0x00 })]
    [InlineData(0xFFFF, true, new byte[] { 0x05, 0xFF, 0xFF, 0xFF, 0x00 })]
    public void EncodeWriteSingleCoilRequestUsesStrictFf00And0000(ushort address, bool value, byte[] expected)
    {
        var pdu = ModbusPduCodec.EncodeWriteSingleCoilRequest(address, value);

        Assert.Equal(expected, pdu);
    }

    [Theory]
    [InlineData(0x0001, 0x0003, new byte[] { 0x06, 0x00, 0x01, 0x00, 0x03 })]
    [InlineData(0xFFFF, 0xABCD, new byte[] { 0x06, 0xFF, 0xFF, 0xAB, 0xCD })]
    public void EncodeWriteSingleRegisterRequestProducesBigEndianPdu(ushort address, ushort value, byte[] expected)
    {
        var pdu = ModbusPduCodec.EncodeWriteSingleRegisterRequest(address, value);

        Assert.Equal(expected, pdu);
    }

    [Fact]
    public void EncodeWriteMultipleCoilsRequestPacksLsbFirstAcrossBytes()
    {
        // 10 coils: true, false, true, true, false, false, true, true, true, false
        // byte0 = 0b1100_1101 = 0xCD, byte1 = 0b0000_0001 = 0x01
        bool[] values = [true, false, true, true, false, false, true, true, true, false];

        var pdu = ModbusPduCodec.EncodeWriteMultipleCoilsRequest(0x0013, values);

        Assert.Equal(
            new byte[] { 0x0F, 0x00, 0x13, 0x00, 0x0A, 0x02, 0xCD, 0x01 },
            pdu);
    }

    [Fact]
    public void EncodeWriteMultipleCoilsRequestRejectsOutOfBoundsQuantityAndAddressWrap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ModbusPduCodec.EncodeWriteMultipleCoilsRequest(0, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModbusPduCodec.EncodeWriteMultipleCoilsRequest(0, new bool[1969]));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModbusPduCodec.EncodeWriteMultipleCoilsRequest(65535, [true, false]));
    }

    [Fact]
    public void EncodeWriteMultipleRegistersRequestEncodesBigEndianWords()
    {
        ushort[] values = [0x000A, 0x0102];

        var pdu = ModbusPduCodec.EncodeWriteMultipleRegistersRequest(0x0001, values);

        Assert.Equal(
            new byte[] { 0x10, 0x00, 0x01, 0x00, 0x02, 0x04, 0x00, 0x0A, 0x01, 0x02 },
            pdu);
    }

    [Fact]
    public void EncodeWriteMultipleRegistersRequestRejectsOutOfBoundsQuantityAndAddressWrap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ModbusPduCodec.EncodeWriteMultipleRegistersRequest(0, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModbusPduCodec.EncodeWriteMultipleRegistersRequest(0, new ushort[124]));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModbusPduCodec.EncodeWriteMultipleRegistersRequest(65535, [1, 2]));
    }

    [Fact]
    public void EncodeMaskWriteRegisterRequestEncodesAddressAndMasks()
    {
        var pdu = ModbusPduCodec.EncodeMaskWriteRegisterRequest(0x0004, 0x00F2, 0x0025);

        Assert.Equal(
            new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF2, 0x00, 0x25 },
            pdu);
    }

    [Fact]
    public void ValidateResponsePduAcceptsExactEchoForAllFiveWriteFunctionCodes()
    {
        var fc05Req = ModbusPduCodec.EncodeWriteSingleCoilRequest(0x00AC, true);
        Assert.True(ModbusPduCodec.ValidateResponsePdu(fc05Req, fc05Req).IsSuccess);

        var fc06Req = ModbusPduCodec.EncodeWriteSingleRegisterRequest(0x0001, 0x0003);
        Assert.True(ModbusPduCodec.ValidateResponsePdu(fc06Req, fc06Req).IsSuccess);

        var fc0FReq = ModbusPduCodec.EncodeWriteMultipleCoilsRequest(0x0013, new bool[10]);
        byte[] fc0FResp = [0x0F, 0x00, 0x13, 0x00, 0x0A];
        Assert.True(ModbusPduCodec.ValidateResponsePdu(fc0FReq, fc0FResp).IsSuccess);

        var fc10Req = ModbusPduCodec.EncodeWriteMultipleRegistersRequest(0x0001, [0x000A, 0x0102]);
        byte[] fc10Resp = [0x10, 0x00, 0x01, 0x00, 0x02];
        Assert.True(ModbusPduCodec.ValidateResponsePdu(fc10Req, fc10Resp).IsSuccess);

        var fc16Req = ModbusPduCodec.EncodeMaskWriteRegisterRequest(0x0004, 0x00F2, 0x0025);
        Assert.True(ModbusPduCodec.ValidateResponsePdu(fc16Req, fc16Req).IsSuccess);
    }

    [Theory]
    // FC 0x05 mismatches: wrong addr, non-strict value 0x0100, wrong value 0x0000, wrong length, wrong FC
    [InlineData(new byte[] { 0x05, 0x00, 0xAC, 0xFF, 0x00 }, new byte[] { 0x05, 0x00, 0xAD, 0xFF, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x00, 0xAC, 0xFF, 0x00 }, new byte[] { 0x05, 0x00, 0xAC, 0x01, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x00, 0xAC, 0xFF, 0x00 }, new byte[] { 0x05, 0x00, 0xAC, 0x00, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x00, 0xAC, 0xFF, 0x00 }, new byte[] { 0x05, 0x00, 0xAC, 0xFF })]
    // FC 0x06 mismatches: wrong addr, wrong value, wrong length
    [InlineData(new byte[] { 0x06, 0x00, 0x01, 0x00, 0x03 }, new byte[] { 0x06, 0x00, 0x02, 0x00, 0x03 })]
    [InlineData(new byte[] { 0x06, 0x00, 0x01, 0x00, 0x03 }, new byte[] { 0x06, 0x00, 0x01, 0x00, 0x04 })]
    [InlineData(new byte[] { 0x06, 0x00, 0x01, 0x00, 0x03 }, new byte[] { 0x06, 0x00, 0x01, 0x00, 0x03, 0x00 })]
    // FC 0x0F mismatches: wrong start addr, wrong qty
    [InlineData(new byte[] { 0x0F, 0x00, 0x13, 0x00, 0x0A, 0x02, 0xCD, 0x01 }, new byte[] { 0x0F, 0x00, 0x14, 0x00, 0x0A })]
    [InlineData(new byte[] { 0x0F, 0x00, 0x13, 0x00, 0x0A, 0x02, 0xCD, 0x01 }, new byte[] { 0x0F, 0x00, 0x13, 0x00, 0x09 })]
    // FC 0x10 mismatches: wrong start addr, wrong qty, wrong FC
    [InlineData(new byte[] { 0x10, 0x00, 0x01, 0x00, 0x02, 0x04, 0x00, 0x0A, 0x01, 0x02 }, new byte[] { 0x10, 0x00, 0x02, 0x00, 0x02 })]
    [InlineData(new byte[] { 0x10, 0x00, 0x01, 0x00, 0x02, 0x04, 0x00, 0x0A, 0x01, 0x02 }, new byte[] { 0x10, 0x00, 0x01, 0x00, 0x01 })]
    [InlineData(new byte[] { 0x10, 0x00, 0x01, 0x00, 0x02, 0x04, 0x00, 0x0A, 0x01, 0x02 }, new byte[] { 0x06, 0x00, 0x01, 0x00, 0x02 })]
    // FC 0x16 mismatches: wrong addr, wrong And_Mask, wrong Or_Mask, wrong length
    [InlineData(new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF2, 0x00, 0x25 }, new byte[] { 0x16, 0x00, 0x05, 0x00, 0xF2, 0x00, 0x25 })]
    [InlineData(new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF2, 0x00, 0x25 }, new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF3, 0x00, 0x25 })]
    [InlineData(new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF2, 0x00, 0x25 }, new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF2, 0x00, 0x26 })]
    [InlineData(new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF2, 0x00, 0x25 }, new byte[] { 0x16, 0x00, 0x04, 0x00, 0xF2 })]
    public void ValidateResponsePduRejectsWriteEchoMismatches(byte[] request, byte[] response)
    {
        var result = ModbusPduCodec.ValidateResponsePdu(request, response);

        Assert.Equal(ModbusOutcomeKind.ProtocolError, result.Kind);
    }

    [Fact]
    public void RegisterWireCodecComputesBitMasksVerifiesMaskWriteAndReordersFromBigEndian()
    {
        var (andTrue, orTrue) = RegisterWireCodec.ComputeBitWriteMasks(3, true);
        Assert.Equal((ushort)0xFFF7, andTrue);
        Assert.Equal((ushort)0x0008, orTrue);

        var (andFalse, orFalse) = RegisterWireCodec.ComputeBitWriteMasks(3, false);
        Assert.Equal((ushort)0xFFF7, andFalse);
        Assert.Equal((ushort)0x0000, orFalse);

        // Spec formula: (readBack & ~And_Mask) == (Or_Mask & ~And_Mask)
        Assert.True(RegisterWireCodec.VerifyMaskWriteReadBack(0x0017, 0x00F2, 0x0025));
        Assert.False(RegisterWireCodec.VerifyMaskWriteReadBack(0x0016, 0x00F2, 0x0025));

        byte[] canonical = [0x01, 0x02, 0x03, 0x04];
        Span<ushort> words = stackalloc ushort[2];
        RegisterWireCodec.ReorderFromBigEndian(canonical, RegisterEndianness.Abcd, words);
        Assert.Equal(new ushort[] { 0x0102, 0x0304 }, words.ToArray());

        RegisterWireCodec.ReorderFromBigEndian(canonical, RegisterEndianness.Cdab, words);
        Assert.Equal(new ushort[] { 0x0304, 0x0102 }, words.ToArray());

        RegisterWireCodec.ReorderFromBigEndian(canonical, RegisterEndianness.Badc, words);
        Assert.Equal(new ushort[] { 0x0201, 0x0403 }, words.ToArray());

        RegisterWireCodec.ReorderFromBigEndian(canonical, RegisterEndianness.Dcba, words);
        Assert.Equal(new ushort[] { 0x0403, 0x0201 }, words.ToArray());

        Assert.Equal("0xFF00", RegisterWireCodec.FormatWriteSingleCoilRawHex(true));
        Assert.Equal("0x0000", RegisterWireCodec.FormatWriteSingleCoilRawHex(false));
        Assert.Equal("0xCD 0x01", RegisterWireCodec.FormatWriteMultipleCoilsRawHex([true, false, true, true, false, false, true, true, true, false]));
        Assert.Equal("AND=0x00F2 OR=0x0025", RegisterWireCodec.FormatMaskWriteRawHex(0x00F2, 0x0025));
    }
}
