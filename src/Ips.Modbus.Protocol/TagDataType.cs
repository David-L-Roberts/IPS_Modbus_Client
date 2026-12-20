using System.Diagnostics.CodeAnalysis;

namespace Ips.Modbus.Protocol;

/// <summary>
/// Supported Tag and raw decoding data types.
/// </summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Domain enum members match Modbus specification data type names.")]
public enum TagDataType
{
    Bool,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float32,
    Float64,
    Hex16,
    Hex32,
}
