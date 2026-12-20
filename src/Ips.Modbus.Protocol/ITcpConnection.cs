namespace Ips.Modbus.Protocol;

/// <summary>
/// Represents an open byte-stream TCP <c>Connection</c> with explicit fault vs graceful close semantics.
/// </summary>
public interface ITcpConnection : IAsyncDisposable
{
    Stream Stream { get; }

    /// <summary>
    /// Faults and immediately closes the underlying connection (sending TCP RST when pinned-port hygiene applies).
    /// </summary>
    void Fault();
}
