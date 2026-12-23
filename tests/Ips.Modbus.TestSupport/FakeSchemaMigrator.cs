using Ips.Modbus.Client.Core.Persistence;

namespace Ips.Modbus.TestSupport;

/// <summary>
/// Deterministic in-memory <see cref="ISchemaMigrator"/> test double.
/// </summary>
public sealed class FakeSchemaMigrator : ISchemaMigrator
{
    private readonly List<DatabaseOptions> _receivedOptions = [];

    public int CallCount { get; private set; }

    public IReadOnlyList<DatabaseOptions> ReceivedOptions => _receivedOptions;

    public SchemaMigrationResult ResultToReturn { get; set; } =
        new(Succeeded: true, ExecutedScripts: ["001_initial_schema.sql"], ErrorMessage: null);

    public Exception? ExceptionToThrow { get; set; }

    public Func<DatabaseOptions, CancellationToken, Task<SchemaMigrationResult>>? OnMigrateAsync { get; set; }

    public Task<SchemaMigrationResult> MigrateAsync(DatabaseOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        CallCount++;
        _receivedOptions.Add(options);

        if (OnMigrateAsync is not null)
        {
            return OnMigrateAsync(options, cancellationToken);
        }

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        return Task.FromResult(ResultToReturn);
    }
}
