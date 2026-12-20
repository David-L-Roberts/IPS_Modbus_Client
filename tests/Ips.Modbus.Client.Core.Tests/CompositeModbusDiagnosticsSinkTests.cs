using System.Diagnostics;
using System.Text.Json;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class CompositeModbusDiagnosticsSinkTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FansOutToMeterActivityCorrelatedDebugLogAndMirroredHexDump()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ips-modbus-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var time = new FakeTimeProvider(FixedNow);
            var resource = IpsResourceInfo.Create(time);
            var redactor = new SecretRedactor(["tx-secret"]);
            using var telemetry = new IpsTelemetry(resource, redactor);
            using var activities = new TestActivityCollector(filter: a => Equals(a.Source, telemetry.ActivitySource));
            using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

            var levelSwitch = new LogLevelSwitch(LogLevel.Debug);
            var logPath = Path.Combine(tempDir, "diag.log");
            using var stderr = new StringWriter();
            var fileProvider = new RollingFileLoggerProvider(
                new RollingFileLoggerOptions(logPath, LogFileFormat.Json, MaxFileSizeMb: 10, MaxFiles: 5),
                resource,
                levelSwitch,
                time,
                redactor);

            using var loggerFactory = LoggerFactory.Create(builder =>
            {
                builder.SetMinimumLevel(LogLevel.Trace);
                builder.AddProvider(new StderrTextWriterLoggerProvider(stderr, levelSwitch, time, redactor, useColor: false));
                builder.AddProvider(fileProvider);
            });

            var logger = loggerFactory.CreateLogger("Ips.Modbus.Transport");
            var hexSwitch = new HexDumpSwitch(initialEnabled: true);
            var hexCalls = 0;

            var sink = new ObservabilityDiagnosticsSink(
                telemetry,
                logger,
                hexSwitch,
                (ts, line) =>
                {
                    hexCalls++;
                    stderr.WriteLine(line);
                    fileProvider.EnqueueHexDump(ts, line);
                },
                redactor,
                sessionId: "sess-42",
                tagName: "Feeder_Voltage");

            var diag = new ModbusTransactionDiagnostics(
                "10.0.1.20:502",
                TransactionId: 1,
                UnitId: 1,
                ModbusFunctionCode.ReadHoldingRegisters,
                TxAdu: new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x03, 0x00, 0x64, 0x00, 0x02 },
                RxAdu: new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x07, 0x01, 0x03, 0x04, 0x42, 0xF6, 0xE6, 0x66 },
                Rtt: TimeSpan.FromMilliseconds(2.14),
                TxTimestamp: FixedNow,
                RxTimestamp: FixedNow.AddMilliseconds(2.14),
                ModbusOutcomeKind.Success);

            sink.OnTransactionCompleted(diag);
            await fileProvider.DisposeAsync();

            // Activity emitted
            var activity = Assert.Single(activities.Activities);
            Assert.Equal("modbus.transaction", activity.OperationName);
            Assert.Equal(ActivityKind.Client, activity.Kind);
            Assert.Equal("sess-42", activity.GetTagItem(IpsTelemetryAttributes.SessionId));
            Assert.Equal("Feeder_Voltage", activity.GetTagItem(IpsTelemetryAttributes.TagName));

            // Metrics emitted with bounded tags only
            var txCounter = Assert.Single(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.ModbusTransactions);
            Assert.DoesNotContain(IpsTelemetryAttributes.SessionId, txCounter.Tags.Keys);
            Assert.DoesNotContain(IpsTelemetryAttributes.TagName, txCounter.Tags.Keys);
            Assert.DoesNotContain(IpsTelemetryAttributes.TransactionId, txCounter.Tags.Keys);
            Assert.Single(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.ModbusTransactionDuration);

            // Debug log correlated with Activity trace_id and span_id
            var jsonLines = await File.ReadAllLinesAsync(logPath);
            var debugLogLine = jsonLines
                .Select(l => JsonDocument.Parse(l))
                .Single(d => d.RootElement.GetProperty("event_id").GetInt32() == IpsEventIds.ModbusTransactionCompleted.Id);
            try
            {
                Assert.Equal(activity.TraceId.ToString(), debugLogLine.RootElement.GetProperty("trace_id").GetString());
                Assert.Equal(activity.SpanId.ToString(), debugLogLine.RootElement.GetProperty("span_id").GetString());
            }
            finally
            {
                debugLogLine.Dispose();
            }

            // Hex dump written to stderr AND mirrored to log
            Assert.Equal(2, hexCalls);
            var errText = stderr.ToString();
            Assert.Contains("TX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=12:", errText, StringComparison.Ordinal);
            Assert.Contains("RX target=10.0.1.20:502 tid=0x0001 uid=1 fc=0x03 len=13 rtt=2.14ms:", errText, StringComparison.Ordinal);
            Assert.Equal(2, jsonLines.Count(l => l.Contains("5010", StringComparison.Ordinal)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ShortCircuitsHexDumpWhenDisabledAndHandlesPreTxFailure()
    {
        var time = new FakeTimeProvider(FixedNow);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource, SecretRedactor.Default);
        using var activities = new TestActivityCollector(filter: a => Equals(a.Source, telemetry.ActivitySource));
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        var levelSwitch = new LogLevelSwitch(LogLevel.Debug);
        using var stderr = new StringWriter();
        using var loggerFactory = LoggerFactory.Create(b =>
        {
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(new StderrTextWriterLoggerProvider(stderr, levelSwitch, time, SecretRedactor.Default, useColor: false));
        });

        var hexSwitch = new HexDumpSwitch(initialEnabled: false);
        var hexCalls = 0;

        var sink = new ObservabilityDiagnosticsSink(
            telemetry,
            loggerFactory.CreateLogger("Ips.Modbus.Transport"),
            hexSwitch,
            (_, _) => hexCalls++);

        var okDiag = new ModbusTransactionDiagnostics(
            "10.0.1.20:502",
            TransactionId: 2,
            UnitId: 1,
            ModbusFunctionCode.ReadHoldingRegisters,
            TxAdu: new byte[] { 0x00, 0x02, 0x00, 0x00, 0x00, 0x06, 0x01, 0x03, 0x00, 0x00, 0x00, 0x01 },
            RxAdu: new byte[] { 0x00, 0x02, 0x00, 0x00, 0x00, 0x05, 0x01, 0x03, 0x02, 0x00, 0x0A },
            Rtt: TimeSpan.FromMilliseconds(1.0),
            TxTimestamp: FixedNow,
            RxTimestamp: FixedNow.AddMilliseconds(1.0),
            ModbusOutcomeKind.Success);

        sink.OnTransactionCompleted(okDiag);
        Assert.Equal(0, hexCalls);

        // Pre-TX connect failure with hex dump enabled: skips hex output, records metric + span + Debug log with tid=<none>
        hexSwitch.SetEnabled(true);
        var failDiag = new ModbusTransactionDiagnostics(
            "10.0.1.20:502",
            TransactionId: 0,
            UnitId: 1,
            ModbusFunctionCode.ReadHoldingRegisters,
            TxAdu: ReadOnlyMemory<byte>.Empty,
            RxAdu: ReadOnlyMemory<byte>.Empty,
            Rtt: TimeSpan.FromMilliseconds(5.0),
            TxTimestamp: FixedNow,
            RxTimestamp: FixedNow.AddMilliseconds(5.0),
            ModbusOutcomeKind.TransportError,
            ErrorMessage: "Connection refused");

        sink.OnTransactionCompleted(failDiag);

        Assert.Equal(0, hexCalls);
        Assert.Equal(2, activities.Activities.Count);
        Assert.Contains("tid=<none>", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, metrics.Measurements.Count(m => m.InstrumentName == IpsMetricNames.ModbusTransactions));
    }
}
