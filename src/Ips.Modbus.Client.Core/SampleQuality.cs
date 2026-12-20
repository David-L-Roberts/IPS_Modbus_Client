namespace Ips.Modbus.Client.Core;

/// <summary>
/// Validity state of a Tag Sample (persisted in <c>tag_samples.quality</c>).
/// </summary>
public enum SampleQuality : short
{
    Good = 0,
    BadTimeout = 1,
    BadDisconnected = 2,
    BadModbusException = 3,
    BadDecodeError = 4,
}
