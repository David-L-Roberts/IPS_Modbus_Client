using System.Diagnostics;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class RawWriteServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task WriteServiceDefenseInDepthReadOnlyGuardBlocksBeforeTransportAndLogs3001()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource, SecretRedactor.Default);
        using var activities = new TestActivityCollector(filter: a => Equals(a.Source, telemetry.ActivitySource));
        using var logWriter = new StringWriter();
        using var loggerFactory = CreateLoggerFactory(logWriter, time);
        var logger = loggerFactory.CreateLogger("Test");

        var request = new RawWriteRequest(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            new ModbusAddress(ModbusArea.HoldingRegister, 10),
            RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            EffectiveFunctionCode: ModbusFunctionCode.WriteSingleRegister,
            TagDataType.UInt16,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: false,
            ReadOnly: true,
            TimeSpan.FromSeconds(2),
            Verify: false,
            VerifyDelay: TimeSpan.Zero,
            VerifyRetries: 0,
            Coils: null,
            Registers: [42],
            AndMask: null,
            OrMask: null,
            RequestedValues: [DecodedModbusValue.FromUnsignedInt(42)],
            RequestedMaskText: null,
            RawHex: "0x002A");

        var result = await RawWriteService.ExecuteAsync(
            request,
            server,
            time,
            NullModbusDiagnosticsSink.Instance,
            telemetry,
            logger,
            SecretRedactor.Default);

        Assert.False(result.Succeeded);
        Assert.Equal(RawWriteOutcomeKind.PolicyBlocked, result.OutcomeKind);
        Assert.Equal(0, server.ConnectionCount);
        Assert.Empty(server.RecordedRequests);

        var span = Assert.Single(activities.Activities, a => a.OperationName == IpsActivityNames.ModbusWrite);
        Assert.Equal(ActivityKind.Internal, span.Kind);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Contains("read-only", logWriter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WriteServiceEmitsModbusWriteInternalSpanWithChildClientSpansAndVerifyBitOnly()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 0b0000_0000_0000_0100; // bit 2 already set
        var (andMask, orMask) = RegisterWireCodec.ComputeBitWriteMasks(1, true);

        var resource = IpsResourceInfo.Create(time);
        using var telemetry = new IpsTelemetry(resource, SecretRedactor.Default);
        using var activities = new TestActivityCollector(filter: a => Equals(a.Source, telemetry.ActivitySource));
        using var logWriter = new StringWriter();
        using var loggerFactory = CreateLoggerFactory(logWriter, time);
        var logger = loggerFactory.CreateLogger("Test");
        var sink = new ObservabilityDiagnosticsSink(telemetry, logger, new HexDumpSwitch(false));

        // Verify returns a different unrelated bit (bit 7 set) while bit 1 matches true -> MUST pass!
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x01, 0x00, 0x00, 0x00, 0x08, 0x01, 0x16, 0x00, 0x0A, 0xFF, 0xFD, 0x00, 0x02]));
        server.EnqueueResponse(ScriptedServerResponse.ReadHoldingRegisters(0x0082));

        var request = new RawWriteRequest(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            new ModbusAddress(ModbusArea.HoldingRegister, 10, 1),
            RawWriteOperationKind.RegisterBit,
            ExplicitFunctionCode: ModbusFunctionCode.MaskWriteRegister,
            EffectiveFunctionCode: ModbusFunctionCode.MaskWriteRegister,
            TagDataType.Bool,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: true, // must NOT override FC 0x16
            ReadOnly: false,
            TimeSpan.FromSeconds(2),
            Verify: true,
            VerifyDelay: TimeSpan.Zero,
            VerifyRetries: 0,
            Coils: null,
            Registers: null,
            AndMask: andMask,
            OrMask: orMask,
            RequestedValues: [DecodedModbusValue.FromBool(true)],
            RequestedMaskText: null,
            RawHex: RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask));

        var result = await RawWriteService.ExecuteAsync(
            request,
            server,
            time,
            sink,
            telemetry,
            logger,
            SecretRedactor.Default);

        Assert.True(result.Succeeded);
        Assert.Equal(true, result.Verified);
        Assert.Equal(ModbusFunctionCode.MaskWriteRegister, result.FunctionCode);
        Assert.Equal("0x0082", result.ReadBackRawHex);
        Assert.True(result.ReadBackValues![0].AsBool());
        Assert.Equal([0x16, 0x03], server.RecordedRequests.Select(static r => r.FunctionCode).ToArray());

        var writeSpan = Assert.Single(activities.Activities, a => a.OperationName == IpsActivityNames.ModbusWrite);
        Assert.Equal(ActivityKind.Internal, writeSpan.Kind);
        Assert.Equal(ActivityStatusCode.Ok, writeSpan.Status);
        var childSpans = activities.Activities.Where(a => a.OperationName == IpsActivityNames.ModbusTransaction).ToArray();
        Assert.Equal(2, childSpans.Length);
        Assert.All(childSpans, child => Assert.Equal(writeSpan.SpanId, child.ParentSpanId));
    }

    [Fact]
    public async Task WriteServiceVerifyRetriesWithFakeTimeProviderDelayAndMatchesMaskWriteFormula()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[4] = 0x0012;

        // First read-back mismatches (bit 0 still 0: 0x0016 instead of 0x0017), second matches (0x0017).
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x01, 0x00, 0x00, 0x00, 0x08, 0x01, 0x16, 0x00, 0x04, 0x00, 0xF2, 0x00, 0x25]));
        server.EnqueueResponse(ScriptedServerResponse.ReadHoldingRegisters(0x0016));
        server.EnqueueResponse(ScriptedServerResponse.ReadHoldingRegisters(0x0017));

        var request = new RawWriteRequest(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            new ModbusAddress(ModbusArea.HoldingRegister, 4),
            RawWriteOperationKind.MaskRegister,
            ExplicitFunctionCode: ModbusFunctionCode.MaskWriteRegister,
            EffectiveFunctionCode: ModbusFunctionCode.MaskWriteRegister,
            TagDataType.Hex16,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: false,
            ReadOnly: false,
            TimeSpan.FromSeconds(2),
            Verify: true,
            VerifyDelay: TimeSpan.FromMilliseconds(50),
            VerifyRetries: 1,
            Coils: null,
            Registers: null,
            AndMask: 0x00F2,
            OrMask: 0x0025,
            RequestedValues: null,
            RequestedMaskText: RegisterWireCodec.FormatMaskWriteRawHex(0x00F2, 0x0025),
            RawHex: RegisterWireCodec.FormatMaskWriteRawHex(0x00F2, 0x0025));

        var task = RawWriteService.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance);

        await Task.Delay(25);
        Assert.False(task.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(50));

        await Task.Delay(25);
        Assert.False(task.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(50));

        var result = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Succeeded);
        Assert.Equal(true, result.Verified);
        Assert.Equal(2, result.VerifyAttempts);
        Assert.Equal([0x16, 0x03, 0x03], server.RecordedRequests.Select(static r => r.FunctionCode).ToArray());
    }

    [Fact]
    public async Task WriteServiceVerifyChecksExactFloat32WordsWithZeroTolerance()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        // Requested 123.45f = 0x42F6 0xE666; server returns 0x42F6 0xE667 (1 ULP off) -> MUST fail verify!
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x10, 0x00, 0x64, 0x00, 0x02]));
        server.EnqueueResponse(ScriptedServerResponse.ReadHoldingRegisters(0x42F6, 0xE667));

        var request = new RawWriteRequest(
            new TcpConnectionOptions("10.0.1.20", 502),
            UnitId: 1,
            new ModbusAddress(ModbusArea.HoldingRegister, 100),
            RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            EffectiveFunctionCode: ModbusFunctionCode.WriteMultipleRegisters,
            TagDataType.Float32,
            RegisterEndianness.Abcd,
            LinearScale.Identity,
            RawBypass: false,
            ForceMultipleWrites: false,
            ReadOnly: false,
            TimeSpan.FromSeconds(2),
            Verify: true,
            VerifyDelay: TimeSpan.Zero,
            VerifyRetries: 0,
            Coils: null,
            Registers: [0x42F6, 0xE666],
            AndMask: null,
            OrMask: null,
            RequestedValues: [DecodedModbusValue.FromFloat32(123.45f)],
            RequestedMaskText: null,
            RawHex: "0x42F6 0xE666");

        var result = await RawWriteService.ExecuteAsync(request, server, time, NullModbusDiagnosticsSink.Instance);

        Assert.False(result.Succeeded);
        Assert.Equal(false, result.Verified);
        Assert.Equal(RawWriteOutcomeKind.VerifyMismatch, result.OutcomeKind);
        Assert.Equal("0x42F6 0xE667", result.ReadBackRawHex);
        Assert.Contains("0x42F6 0xE666", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("0x42F6 0xE667", result.ErrorMessage, StringComparison.Ordinal);
    }

    private static ILoggerFactory CreateLoggerFactory(StringWriter writer, TimeProvider time) =>
        LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new StderrTextWriterLoggerProvider(
                writer,
                new LogLevelSwitch(LogLevel.Trace),
                time,
                SecretRedactor.Default,
                useColor: false));
        });
}
