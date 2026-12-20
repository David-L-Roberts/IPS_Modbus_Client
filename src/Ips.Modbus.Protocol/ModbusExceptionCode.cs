namespace Ips.Modbus.Protocol;

/// <summary>
/// Standard Modbus exception codes (V1.1b3). Unknown vendor raw bytes are preserved cleanly.
/// </summary>
public enum ModbusExceptionCode : byte
{
    IllegalFunction = 0x01,
    IllegalDataAddress = 0x02,
    IllegalDataValue = 0x03,
    ServerDeviceFailure = 0x04,
    Acknowledge = 0x05,
    ServerDeviceBusy = 0x06,
    MemoryParityError = 0x08,
    GatewayPathUnavailable = 0x0A,
    GatewayTargetDeviceFailedToRespond = 0x0B,
}

/// <summary>
/// Helpers for inspecting and formatting <see cref="ModbusExceptionCode"/> values, including unknown vendor bytes.
/// </summary>
public static class ModbusExceptionCodes
{
    public static bool IsKnown(ModbusExceptionCode code) => code switch
    {
        ModbusExceptionCode.IllegalFunction
            or ModbusExceptionCode.IllegalDataAddress
            or ModbusExceptionCode.IllegalDataValue
            or ModbusExceptionCode.ServerDeviceFailure
            or ModbusExceptionCode.Acknowledge
            or ModbusExceptionCode.ServerDeviceBusy
            or ModbusExceptionCode.MemoryParityError
            or ModbusExceptionCode.GatewayPathUnavailable
            or ModbusExceptionCode.GatewayTargetDeviceFailedToRespond => true,
        _ => false,
    };

    public static string GetName(ModbusExceptionCode code) =>
        IsKnown(code) ? code.ToString() : "Unknown";

    public static string Format(ModbusExceptionCode code) =>
        $"0x{(byte)code:X2} ({GetName(code)})";
}
