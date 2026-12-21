using Ips.Modbus.Protocol;
using Ips.Modbus.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ips.Modbus.Protocol.Tests;

public sealed class ModbusClientWriteTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
    private static readonly bool[] SingleTrueCoil = [true];
    private static readonly bool[] ThreeTestCoils = [true, false, true];
    private static readonly ushort[] SingleOneRegister = [1];

    [Fact]
    public async Task AllFiveWriteFunctionCodesRoundTripAgainstInMemoryServer()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[4] = 0x0012;

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        await using var client = new ModbusClient(transport);

        var r05 = await client.WriteSingleCoilAsync(1, 5, true, TimeSpan.FromSeconds(2));
        Assert.True(r05.IsSuccess);
        Assert.Equal(ModbusFunctionCode.WriteSingleCoil, r05.Value!.FunctionCode);
        Assert.True(server.Coils[5]);

        var r06 = await client.WriteSingleRegisterAsync(1, 10, 0x1234, TimeSpan.FromSeconds(2));
        Assert.True(r06.IsSuccess);
        Assert.Equal(ModbusFunctionCode.WriteSingleRegister, r06.Value!.FunctionCode);
        Assert.Equal((ushort)0x1234, server.HoldingRegisters[10]);

        var r0F = await client.WriteMultipleCoilsAsync(1, 20, ThreeTestCoils, TimeSpan.FromSeconds(2));
        Assert.True(r0F.IsSuccess);
        Assert.Equal(ModbusFunctionCode.WriteMultipleCoils, r0F.Value!.FunctionCode);
        Assert.Equal((ushort)3, r0F.Value.Quantity);
        Assert.True(server.Coils[20]);
        Assert.False(server.Coils[21]);
        Assert.True(server.Coils[22]);

        var r10 = await client.WriteMultipleRegistersAsync(1, 30, new ushort[] { 0xAAAA, 0xBBBB }, TimeSpan.FromSeconds(2));
        Assert.True(r10.IsSuccess);
        Assert.Equal(ModbusFunctionCode.WriteMultipleRegisters, r10.Value!.FunctionCode);
        Assert.Equal((ushort)2, r10.Value.Quantity);
        Assert.Equal((ushort)0xAAAA, server.HoldingRegisters[30]);
        Assert.Equal((ushort)0xBBBB, server.HoldingRegisters[31]);

        // Spec FC 0x16 worked example: (0x0012 & 0x00F2) | (0x0025 & ~0x00F2) = 0x0012 | 0x0005 = 0x0017
        var r16 = await client.MaskWriteRegisterAsync(1, 4, 0x00F2, 0x0025, TimeSpan.FromSeconds(2));
        Assert.True(r16.IsSuccess);
        Assert.Equal(ModbusFunctionCode.MaskWriteRegister, r16.Value!.FunctionCode);
        Assert.Equal((ushort)0x0017, server.HoldingRegisters[4]);
    }

    [Fact]
    public async Task WriteEchoMismatchReturnsProtocolErrorAndFaultsTcpConnection()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        // Echo wrong register value (0x9999 instead of 0x1234)
        server.EnqueueResponse(ScriptedServerResponse.Raw([0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x06, 0x00, 0x0A, 0x99, 0x99]));

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        await using var client = new ModbusClient(transport);

        var outcome = await client.WriteSingleRegisterAsync(1, 10, 0x1234, TimeSpan.FromSeconds(2));

        Assert.Equal(ModbusOutcomeKind.ProtocolError, outcome.Kind);
        Assert.Equal(1, server.FaultedConnectionCount);
    }

    [Fact]
    public async Task ForceMultipleWritesAppliesOnlyToLogicalWritesAndNotExplicitFcOrMaskWrite()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);
        server.HoldingRegisters[10] = 0x0000;

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        await using var client = new ModbusClient(transport, new ModbusClientOptions(ForceMultipleWrites: true), time);

        Assert.True(client.ForceMultipleWrites);

        var logicalCoil = await client.WriteCoilAsync(1, 1, true, TimeSpan.FromSeconds(2));
        var logicalReg = await client.WriteRegisterAsync(1, 2, 0x0042, TimeSpan.FromSeconds(2));
        var explicitCoil = await client.WriteSingleCoilAsync(1, 3, true, TimeSpan.FromSeconds(2));
        var explicitReg = await client.WriteSingleRegisterAsync(1, 4, 0x0043, TimeSpan.FromSeconds(2));
        var maskWrite = await client.MaskWriteRegisterAsync(1, 10, 0xFFFE, 0x0001, TimeSpan.FromSeconds(2));

        Assert.True(logicalCoil.IsSuccess);
        Assert.True(logicalReg.IsSuccess);
        Assert.True(explicitCoil.IsSuccess);
        Assert.True(explicitReg.IsSuccess);
        Assert.True(maskWrite.IsSuccess);

        Assert.Equal(
            [0x0F, 0x10, 0x05, 0x06, 0x16],
            server.RecordedRequests.Select(static r => r.FunctionCode).ToArray());
    }

    [Fact]
    public async Task ReadOnlyGuardBlocksAllWriteMethodsLocallyBeforeTouchingTransport()
    {
        var time = new FakeTimeProvider(FixedNow);
        await using var server = new InMemoryModbusTcpServer(time);

        await using var transport = new ModbusTcpTransport(server, new TcpConnectionOptions("10.0.1.20", 502), time);
        await using var client = new ModbusClient(transport, new ModbusClientOptions(ReadOnly: true), time);

        Assert.True(client.IsReadOnly);

        var results = new[]
        {
            await client.WriteSingleCoilAsync(1, 0, true, TimeSpan.FromSeconds(2)),
            await client.WriteSingleRegisterAsync(1, 0, 1, TimeSpan.FromSeconds(2)),
            await client.WriteMultipleCoilsAsync(1, 0, SingleTrueCoil, TimeSpan.FromSeconds(2)),
            await client.WriteMultipleRegistersAsync(1, 0, SingleOneRegister, TimeSpan.FromSeconds(2)),
            await client.MaskWriteRegisterAsync(1, 0, 0xFFFE, 0x0001, TimeSpan.FromSeconds(2)),
            await client.WriteCoilAsync(1, 0, true, TimeSpan.FromSeconds(2)),
            await client.WriteRegisterAsync(1, 0, 1, TimeSpan.FromSeconds(2)),
        };

        Assert.All(results, static r =>
        {
            Assert.Equal(ModbusOutcomeKind.PolicyError, r.Kind);
            Assert.Contains("read-only", r.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(0, server.ConnectionCount);
        Assert.Empty(server.RecordedRequests);
    }
}
