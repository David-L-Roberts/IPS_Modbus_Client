using System.Globalization;

namespace Ips.Modbus.Protocol;

/// <summary>
/// 0-based Modbus address with optional LSB-first bit index (<c>0..15</c>) on holding or input registers.
/// </summary>
public readonly record struct ModbusAddress
{
    public ModbusArea Area { get; }
    public ushort Offset { get; }
    public byte? BitIndex { get; }

    public ModbusAddress(ModbusArea area, ushort offset, byte? bitIndex = null)
    {
        if (bitIndex is not null)
        {
            if (area is not (ModbusArea.HoldingRegister or ModbusArea.InputRegister))
            {
                throw new ArgumentException($"Bit indexing is only supported on HR and IR areas, not {area}.", nameof(bitIndex));
            }

            if (bitIndex.Value > 15)
            {
                throw new ArgumentOutOfRangeException(nameof(bitIndex), bitIndex.Value, "Bit index must be between 0 and 15.");
            }
        }

        Area = area;
        Offset = offset;
        BitIndex = bitIndex;
    }

    public ModbusFunctionCode ReadFunctionCode => Area switch
    {
        ModbusArea.Coil => ModbusFunctionCode.ReadCoils,
        ModbusArea.DiscreteInput => ModbusFunctionCode.ReadDiscreteInputs,
        ModbusArea.HoldingRegister => ModbusFunctionCode.ReadHoldingRegisters,
        ModbusArea.InputRegister => ModbusFunctionCode.ReadInputRegisters,
        _ => throw new ArgumentOutOfRangeException(nameof(Area), Area, "Unsupported Modbus area."),
    };

    public string AreaToken => Area switch
    {
        ModbusArea.Coil => "COIL",
        ModbusArea.DiscreteInput => "DI",
        ModbusArea.HoldingRegister => "HR",
        ModbusArea.InputRegister => "IR",
        _ => throw new ArgumentOutOfRangeException(nameof(Area), Area, "Unsupported Modbus area."),
    };

    public static ModbusArea AreaFromReadFunctionCode(ModbusFunctionCode functionCode) => functionCode switch
    {
        ModbusFunctionCode.ReadCoils => ModbusArea.Coil,
        ModbusFunctionCode.ReadDiscreteInputs => ModbusArea.DiscreteInput,
        ModbusFunctionCode.ReadHoldingRegisters => ModbusArea.HoldingRegister,
        ModbusFunctionCode.ReadInputRegisters => ModbusArea.InputRegister,
        _ => throw new ArgumentOutOfRangeException(nameof(functionCode), functionCode, "Not a read function code."),
    };

    public static ModbusAddress Parse(string text)
    {
        if (!TryParse(text, out var address, out var error))
        {
            throw new FormatException(error);
        }

        return address;
    }

    public static bool TryParse(string? text, out ModbusAddress address, out string? error)
    {
        address = default;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Address cannot be empty.";
            return false;
        }

        var trimmed = text.Trim();
        var colonIndex = trimmed.IndexOf(':', StringComparison.Ordinal);
        if (colonIndex <= 0 || colonIndex == trimmed.Length - 1)
        {
            error = $"Invalid address '{text}'. Expected <HR|IR|COIL|DI>:<offset>[.<bit>].";
            return false;
        }

        var areaSpan = trimmed.AsSpan(0, colonIndex);
        ModbusArea area;
        if (areaSpan.Equals("HR", StringComparison.OrdinalIgnoreCase))
        {
            area = ModbusArea.HoldingRegister;
        }
        else if (areaSpan.Equals("IR", StringComparison.OrdinalIgnoreCase))
        {
            area = ModbusArea.InputRegister;
        }
        else if (areaSpan.Equals("COIL", StringComparison.OrdinalIgnoreCase))
        {
            area = ModbusArea.Coil;
        }
        else if (areaSpan.Equals("DI", StringComparison.OrdinalIgnoreCase))
        {
            area = ModbusArea.DiscreteInput;
        }
        else
        {
            error = $"Unknown Modbus area '{areaSpan.ToString()}' in address '{text}'. Expected HR, IR, COIL, or DI.";
            return false;
        }

        var rest = trimmed.AsSpan(colonIndex + 1);
        var dotIndex = rest.IndexOf('.');
        byte? bitIndex = null;
        ReadOnlySpan<char> offsetSpan;

        if (dotIndex >= 0)
        {
            offsetSpan = rest[..dotIndex];
            var bitSpan = rest[(dotIndex + 1)..];
            if (bitSpan.IsEmpty || bitSpan.IndexOf('.') >= 0)
            {
                error = $"Invalid bit specifier in address '{text}'. Expected <area>:<offset>.<0..15>.";
                return false;
            }

            if (area is not (ModbusArea.HoldingRegister or ModbusArea.InputRegister))
            {
                error = $"Bit indexing is not allowed on {areaSpan.ToString().ToUpperInvariant()} address '{text}'.";
                return false;
            }

            if (!byte.TryParse(bitSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedBit) || parsedBit > 15)
            {
                error = $"Bit index '{bitSpan.ToString()}' in address '{text}' must be an integer between 0 and 15.";
                return false;
            }

            bitIndex = parsedBit;
        }
        else
        {
            offsetSpan = rest;
        }

        if (!ushort.TryParse(offsetSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
        {
            error = $"Address offset '{offsetSpan.ToString()}' in address '{text}' must be an integer between 0 and 65535.";
            return false;
        }

        address = new ModbusAddress(area, offset, bitIndex);
        error = null;
        return true;
    }

    public override string ToString() => BitIndex is null
        ? $"{AreaToken}:{Offset.ToString(CultureInfo.InvariantCulture)}"
        : $"{AreaToken}:{Offset.ToString(CultureInfo.InvariantCulture)}.{BitIndex.Value.ToString(CultureInfo.InvariantCulture)}";
}
