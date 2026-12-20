using System.Globalization;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;

namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Composite <see cref="IModbusDiagnosticsSink"/> fanning out completed Modbus transactions to
/// (a) <see cref="IpsTelemetry"/> <c>Meter</c>, (b) <c>Activity</c> (<c>modbus.transaction</c>),
/// (c) <see cref="ILogger"/> <c>Debug</c> summary, and (d) the <c>--hex-dump</c> writer
/// (<c>stderr</c> + optional rolling file mirror), strictly short-circuiting hex formatting when
/// <see cref="HexDumpSwitch"/> is disabled (spec §10.2, §10.4).
/// </summary>
public sealed class ObservabilityDiagnosticsSink : IModbusDiagnosticsSink
{
    private readonly IpsTelemetry _telemetry;
    private readonly ILogger _logger;
    private readonly HexDumpSwitch _hexDumpSwitch;
    private readonly Action<DateTimeOffset, string>? _hexDumpWriter;
    private readonly SecretRedactor _redactor;
    private readonly string? _sessionId;
    private readonly string? _tagName;

    public ObservabilityDiagnosticsSink(
        IpsTelemetry telemetry,
        ILogger logger,
        HexDumpSwitch hexDumpSwitch,
        Action<DateTimeOffset, string>? hexDumpWriter = null,
        SecretRedactor? redactor = null,
        string? sessionId = null,
        string? tagName = null)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(hexDumpSwitch);

        _telemetry = telemetry;
        _logger = logger;
        _hexDumpSwitch = hexDumpSwitch;
        _hexDumpWriter = hexDumpWriter;
        _redactor = redactor ?? SecretRedactor.Default;
        _sessionId = sessionId;
        _tagName = tagName;
    }

    public void OnTransactionCompleted(ModbusTransactionDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);

        using var activity = _telemetry.StartModbusTransactionActivity(diagnostics, _sessionId, _tagName);
        _telemetry.RecordTransaction(diagnostics);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var tid = diagnostics.TransactionId == 0
                ? "<none>"
                : $"0x{diagnostics.TransactionId.ToString("X4", CultureInfo.InvariantCulture)}";
            var fc = $"0x{((byte)diagnostics.FunctionCode).ToString("X2", CultureInfo.InvariantCulture)}";
            var outcome = diagnostics.Outcome.ToString();

            if (diagnostics.Outcome == ModbusOutcomeKind.Success)
            {
                var detail = $"tx={diagnostics.TxAdu.Length}B rx={diagnostics.RxAdu.Length}B";
                IpsLogMessages.ModbusTransactionCompleted(
                    _logger,
                    diagnostics.Target,
                    tid,
                    diagnostics.UnitId,
                    fc,
                    outcome,
                    diagnostics.Rtt.TotalMilliseconds,
                    detail);
            }
            else
            {
                var rawDetail = diagnostics.Outcome == ModbusOutcomeKind.ModbusException && diagnostics.ExceptionCode is { } code
                    ? $"exception={ModbusExceptionCodes.Format(code)}"
                    : diagnostics.ErrorMessage ?? outcome;
                var detail = _redactor.Redact(rawDetail);

                IpsLogMessages.ModbusTransactionFailed(
                    _logger,
                    diagnostics.Target,
                    tid,
                    diagnostics.UnitId,
                    fc,
                    outcome,
                    diagnostics.Rtt.TotalMilliseconds,
                    detail);
            }
        }

        if (_hexDumpSwitch.IsEnabled
            && _hexDumpWriter is not null
            && HexDumpFormatter.TryFormatPair(diagnostics, out var txLine, out var rxLine))
        {
            _hexDumpWriter(diagnostics.TxTimestamp, txLine);
            _hexDumpWriter(diagnostics.RxTimestamp, rxLine);
        }
    }
}
