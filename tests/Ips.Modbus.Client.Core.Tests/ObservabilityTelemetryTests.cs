using System.Diagnostics;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class ObservabilityTelemetryTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ResourceInfoUsesIpsConventionsAndDeterministicUuidV7InstanceId()
    {
        var time = new FakeTimeProvider(FixedNow);
        var resource = IpsResourceInfo.Create(time);

        Assert.Equal("ips", resource.Namespace);
        Assert.Equal("ipsModbusClient", resource.Name);
        Assert.StartsWith("0.1.0+", resource.Version, StringComparison.Ordinal);
        Assert.True(Guid.TryParse(resource.InstanceId, out var instanceGuid));
        Assert.Equal(FixedNow, UuidV7.GetTimestamp(instanceGuid));
        Assert.Equal('7', resource.InstanceId[14]);

        var dict = resource.ToAttributes();
        Assert.Equal("ips", dict["service.namespace"]);
        Assert.Equal("ipsModbusClient", dict["service.name"]);
        Assert.Equal(resource.Version, dict["service.version"]);
        Assert.Equal(resource.InstanceId, dict["service.instance.id"]);

        var withSession = IpsResourceInfo.Create(time, sessionId: "session-abc");
        Assert.Equal("session-abc", withSession.InstanceId);
    }

    [Fact]
    public void TelemetryExposesExactScopeAll7SpansAndAll14Metrics()
    {
        var time = new FakeTimeProvider(FixedNow);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource, SecretRedactor.Default);

        Assert.Equal("IPS.Modbus.Client", telemetry.ActivitySource.Name);
        Assert.Equal(resource.Version, telemetry.ActivitySource.Version);
        Assert.Equal("IPS.Modbus.Client", telemetry.Meter.Name);
        Assert.Equal(resource.Version, telemetry.Meter.Version);

        Assert.Equal(
            [
                "modbus.poll_cycle",
                "modbus.transaction",
                "modbus.write",
                "db.flush_batch",
                "db.replay_segment",
                "batch.run",
                "batch.step",
            ],
            IpsActivityNames.All);

        Assert.Equal(
            [
                "ips.modbus.client.transactions",
                "ips.modbus.client.transaction.duration",
                "ips.modbus.client.retries",
                "ips.modbus.client.reconnects",
                "ips.modbus.client.poll.overruns",
                "ips.modbus.client.connections.online",
                "ips.db.samples.written",
                "ips.db.samples.buffered",
                "ips.db.spool.bytes",
                "ips.db.samples.dropped",
                "ips.db.outage.active",
                "ips.db.reconnect.attempts",
                "ips.db.replay.active",
                "ips.db.writes.audited",
            ],
            IpsMetricNames.All);
    }

    [Theory]
    [InlineData("session_id")]
    [InlineData("transaction_id")]
    [InlineData("tag_name")]
    public void MetricTagGuardRejectsHighCardinalityKeys(string forbiddenKey)
    {
        Assert.Throws<ArgumentException>(() => MetricTagGuard.EnsureAllowedKey(forbiddenKey));

        var ex = Assert.Throws<ArgumentException>(() =>
            MetricTagGuard.Validate(new KeyValuePair<string, object?>(forbiddenKey, "value")));
        Assert.Contains(forbiddenKey, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("target_server")]
    [InlineData("unit_id")]
    [InlineData("function_code")]
    [InlineData("outcome")]
    [InlineData("exception_code")]
    [InlineData("db_state")]
    [InlineData("reason")]
    public void MetricTagGuardAllowsBoundedKeys(string allowedKey)
    {
        MetricTagGuard.EnsureAllowedKey(allowedKey);
    }

    [Fact]
    public void RecordTransactionEmitsBoundedMetricsAndActivitySpanWithRedaction()
    {
        var time = new FakeTimeProvider(FixedNow);
        var resource = IpsResourceInfo.Create(time);
        var redactor = new SecretRedactor(["top-secret-pw"]);
        using var telemetry = new IpsTelemetry(resource, redactor);
        using var activities = new TestActivityCollector(
            filter: a => Equals(a.Source, telemetry.ActivitySource));
        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);

        var diag = new ModbusTransactionDiagnostics(
            "10.0.1.20:502",
            TransactionId: 42,
            UnitId: 1,
            ModbusFunctionCode.ReadHoldingRegisters,
            TxAdu: new byte[] { 0x00, 0x2A, 0x00, 0x00, 0x00, 0x06, 0x01, 0x03, 0x00, 0x64, 0x00, 0x02 },
            RxAdu: ReadOnlyMemory<byte>.Empty,
            Rtt: TimeSpan.FromMilliseconds(12.5),
            TxTimestamp: FixedNow,
            RxTimestamp: FixedNow.AddMilliseconds(12.5),
            ModbusOutcomeKind.TransportError,
            ErrorMessage: "Error with top-secret-pw and Password=connPw");

        using (var activity = telemetry.StartModbusTransactionActivity(diag, sessionId: "sess-1", tagName: "Volts_L1"))
        {
            Assert.NotNull(activity);
            Assert.Equal("modbus.transaction", activity.OperationName);
            Assert.Equal(ActivityKind.Client, activity.Kind);
        }

        telemetry.RecordTransaction(diag);

        var stopped = Assert.Single(activities.Activities);
        Assert.Equal("10.0.1.20:502", stopped.GetTagItem(IpsTelemetryAttributes.TargetServer));
        Assert.Equal("10.0.1.20", stopped.GetTagItem(IpsTelemetryAttributes.ServerAddress));
        Assert.Equal(502, stopped.GetTagItem(IpsTelemetryAttributes.ServerPort));
        Assert.Equal((byte)1, stopped.GetTagItem(IpsTelemetryAttributes.UnitId));
        Assert.Equal("0x03", stopped.GetTagItem(IpsTelemetryAttributes.FunctionCode));
        Assert.Equal((ushort)42, stopped.GetTagItem(IpsTelemetryAttributes.TransactionId));
        Assert.Equal("sess-1", stopped.GetTagItem(IpsTelemetryAttributes.SessionId));
        Assert.Equal("Volts_L1", stopped.GetTagItem(IpsTelemetryAttributes.TagName));
        Assert.Equal("TransportError", stopped.GetTagItem(IpsTelemetryAttributes.Outcome));
        Assert.Equal(ActivityStatusCode.Error, stopped.Status);
        Assert.DoesNotContain("top-secret-pw", stopped.StatusDescription ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("connPw", stopped.StatusDescription ?? string.Empty, StringComparison.Ordinal);

        var txCounter = Assert.Single(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.ModbusTransactions);
        Assert.Equal("{transaction}", txCounter.Unit);
        Assert.Equal(1, txCounter.Value);
        Assert.Equal("10.0.1.20:502", txCounter.Tags[IpsTelemetryAttributes.TargetServer]);
        Assert.Equal((byte)1, txCounter.Tags[IpsTelemetryAttributes.UnitId]);
        Assert.Equal("0x03", txCounter.Tags[IpsTelemetryAttributes.FunctionCode]);
        Assert.Equal("TransportError", txCounter.Tags[IpsTelemetryAttributes.Outcome]);
        Assert.DoesNotContain(IpsTelemetryAttributes.SessionId, txCounter.Tags.Keys);
        Assert.DoesNotContain(IpsTelemetryAttributes.TransactionId, txCounter.Tags.Keys);
        Assert.DoesNotContain(IpsTelemetryAttributes.TagName, txCounter.Tags.Keys);

        var txHist = Assert.Single(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.ModbusTransactionDuration);
        Assert.Equal("ms", txHist.Unit);
        Assert.Equal(12.5, txHist.Value, precision: 3);
        Assert.DoesNotContain(IpsTelemetryAttributes.SessionId, txHist.Tags.Keys);
        Assert.DoesNotContain(IpsTelemetryAttributes.TransactionId, txHist.Tags.Keys);
        Assert.DoesNotContain(IpsTelemetryAttributes.TagName, txHist.Tags.Keys);
    }

    [Fact]
    public void ObservableGaugesReportCallbackValuesAndBuilderRecordsExtensions()
    {
        var time = new FakeTimeProvider(FixedNow);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource, SecretRedactor.Default);
        telemetry.SetConnectionsOnlineObserver(() => 3);
        telemetry.SetDbSamplesBufferedObserver(() => 120);
        telemetry.SetDbSpoolBytesObserver(() => 4096);
        telemetry.SetDbOutageActiveObserver(() => 1);
        telemetry.SetDbReplayActiveObserver(() => 0);

        using var metrics = new TestMetricCollector(meterFilter: telemetry.Meter);
        metrics.RecordObservableInstruments();

        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.ModbusConnectionsOnline && m.Value == 3);
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbSamplesBuffered && m.Value == 120);
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbSpoolBytes && m.Value == 4096);
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbOutageActive && m.Value == 1);
        Assert.Contains(metrics.Measurements, m => m.InstrumentName == IpsMetricNames.DbReplayActive && m.Value == 0);

        var loggingConfigured = false;
        using var loggerFactory = LoggerFactory.Create(b =>
        {
            var builder = new ObservabilityBuilder(resource, telemetry.ActivitySource.Name, telemetry.Meter.Name, b);
            builder.AddActivitySource("Extra.Source")
                .AddMeter("Extra.Meter")
                .ConfigureLogging(_ => loggingConfigured = true);
            Assert.Contains("IPS.Modbus.Client", builder.ActivitySources);
            Assert.Contains("Extra.Source", builder.ActivitySources);
            Assert.Contains("IPS.Modbus.Client", builder.Meters);
            Assert.Contains("Extra.Meter", builder.Meters);
            Assert.Same(resource, builder.Resource);
        });

        Assert.True(loggingConfigured);
    }
}
