using System.Globalization;
using System.Reflection;
using DbUp;
using DbUp.Engine.Output;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Client.Core.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// Embedded DbUp (<c>dbup-postgresql</c>) schema migrator using <c>.WithTransactionPerScript()</c>
/// as the sole schema source of truth, compatible with <c>PublishSingleFile=true</c> and
/// <c>PublishTrimmed=false</c> (spec §6.3, ADR 0001).
/// </summary>
public sealed class DbUpSchemaMigrator : ISchemaMigrator
{
    private const string MigrationResourceMarker = ".Migrations.";
    private readonly ILogger _logger;
    private readonly SecretRedactor _redactor;

    public DbUpSchemaMigrator(ILogger? logger = null, SecretRedactor? redactor = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _redactor = redactor ?? SecretRedactor.Default;
    }

    public static IReadOnlyList<string> GetEmbeddedScriptNames()
    {
        var assembly = typeof(DbUpSchemaMigrator).Assembly;
        return assembly.GetManifestResourceNames()
            .Where(static name => name.Contains(MigrationResourceMarker, StringComparison.Ordinal)
                && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    public static string ReadEmbeddedScript(string resourceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);

        var assembly = typeof(DbUpSchemaMigrator).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration resource '{resourceName}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public Task<SchemaMigrationResult> MigrateAsync(DatabaseOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(() =>
        {
            IpsLogMessages.DbMigrationStarted(_logger);

            try
            {
                var upgrader = DeployChanges.To
                    .PostgresqlDatabase(options.ConnectionString)
                    .WithScriptsEmbeddedInAssembly(
                        typeof(DbUpSchemaMigrator).Assembly,
                        static name => name.Contains(MigrationResourceMarker, StringComparison.Ordinal)
                            && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                    .WithTransactionPerScript()
                    .LogTo(new LoggerUpgradeLog(_logger, _redactor))
                    .Build();

                var result = upgrader.PerformUpgrade();
                var executed = result.Scripts.Select(static s => s.Name).ToArray();

                if (!result.Successful)
                {
                    var message = _redactor.Redact(result.Error?.Message ?? "Unknown database migration failure.");
                    IpsLogMessages.DbMigrationFailed(_logger, message);
                    return new SchemaMigrationResult(Succeeded: false, executed, message, result.Error);
                }

                IpsLogMessages.DbMigrationCompleted(_logger, executed.Length);
                return new SchemaMigrationResult(Succeeded: true, executed, ErrorMessage: null);
            }
            catch (Exception ex)
            {
                var message = _redactor.Redact(ex.Message);
                IpsLogMessages.DbMigrationFailed(_logger, message);
                return new SchemaMigrationResult(Succeeded: false, [], message, ex);
            }
        }, cancellationToken);
    }

    private sealed class LoggerUpgradeLog(ILogger logger, SecretRedactor redactor) : IUpgradeLog
    {
        public void LogTrace(string format, params object[] args) => Emit(format, args);
        public void LogDebug(string format, params object[] args) => Emit(format, args);
        public void LogInformation(string format, params object[] args) => Emit(format, args);
        public void LogWarning(string format, params object[] args) => Emit(format, args);
        public void LogError(string format, params object[] args) => Emit(format, args);

        public void LogError(Exception ex, string format, params object[] args)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var msg = redactor.Redact($"{Format(format, args)}: {ex.Message}");
                IpsLogMessages.DbMigrationLog(logger, msg);
            }
        }

        private void Emit(string format, object[] args)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                var msg = redactor.Redact(Format(format, args));
                IpsLogMessages.DbMigrationLog(logger, msg);
            }
        }

        private static string Format(string format, object[] args)
        {
            if (args is null || args.Length == 0)
            {
                return format;
            }

            try
            {
                return string.Format(CultureInfo.InvariantCulture, format, args);
            }
            catch (FormatException)
            {
                return format;
            }
        }
    }
}
