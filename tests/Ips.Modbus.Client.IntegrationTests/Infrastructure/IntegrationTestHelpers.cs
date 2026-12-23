using Ips.Modbus.Client.Cli;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.IntegrationTests.Infrastructure;

/// <summary>
/// Shared helper utilities for integration and harness tests.
/// </summary>
internal static class IntegrationTestHelpers
{
    public static CliRuntimeContext CreateCliRuntime(
        IntegrationTestConfig? config = null,
        string? baseDirectory = null) => new(
            new TcpSocketStreamConnector(),
            TimeProvider.System,
            IsOutputRedirected: true,
            NoColorEnv: "1",
            IsErrorRedirected: true,
            GetEnvironmentVariable: config is null
                ? static _ => null
                : key => config.EffectiveEnvironment.TryGetValue(key, out var value) ? value : null,
            BaseDirectory: baseDirectory ?? config?.RepoRoot ?? AppContext.BaseDirectory,
            IsInputRedirected: true,
            InputReader: TextReader.Null);
}

/// <summary>
/// Creates a unique temporary directory and removes it recursively on disposal.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public string Path { get; }

    public TempDirectory(string prefix = "ips-it")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
