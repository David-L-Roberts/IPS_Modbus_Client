using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core.Bench;
using Ips.Modbus.Protocol;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Shared formatting helpers for <c>bench</c> summary writers.
/// </summary>
internal static class BenchOutputFormatting
{
    public static string GetLatencyMode(BenchLatencyStats? latency) => latency switch
    {
        null => "none",
        { IsExact: true } => "exact",
        _ => "histogram",
    };

    public static string FormatExceptionsByCode(
        IReadOnlyDictionary<ModbusExceptionCode, long> byCode,
        string separator) =>
        string.Join(
            separator,
            byCode.Select(
                static kvp => $"0x{(byte)kvp.Key:X2}={kvp.Value.ToString(CultureInfo.InvariantCulture)}"));

    public static double Round3(double value) => Math.Round(value, 3);

    public static double Round6(double value) => Math.Round(value, 6);
}

/// <summary>
/// Writes canonical <c>snake_case</c> JSON/NDJSON summary output for <c>bench</c> directly to a
/// plain <see cref="TextWriter"/> (spec §7.4, §7.6).
/// </summary>
public static class JsonBenchOutputWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = false,
    };

    public static void Write(TextWriter outputWriter, BenchResult result)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        var req = result.Request;
        var mode = req.Count is not null ? "count" : "duration";
        var durationText = req.Duration is { } d ? BenchDurationParser.FormatDuration(d) : null;
        var latencyMode = BenchOutputFormatting.GetLatencyMode(result.Latency);

        var latencyDto = result.Latency is { } stats
            ? new BenchLatencyDto(
                BenchOutputFormatting.Round3(stats.MinMs),
                BenchOutputFormatting.Round3(stats.AvgMs),
                BenchOutputFormatting.Round3(stats.P50Ms),
                BenchOutputFormatting.Round3(stats.P95Ms),
                BenchOutputFormatting.Round3(stats.P99Ms),
                BenchOutputFormatting.Round3(stats.MaxMs))
            : null;

        var byCode = result.ModbusExceptionsByCode.ToDictionary(
            static kvp => $"0x{(byte)kvp.Key:X2}",
            static kvp => kvp.Value);

        var dto = new BenchSummaryDto(
            CliOutputFormatting.FormatUtcTimestamp(result.Timestamp),
            result.Target,
            result.UnitId,
            new BenchWorkloadDto(
                $"0x{(byte)req.FunctionCode:X2}",
                req.StartAddressDisplay,
                req.BlockSize,
                req.Concurrency,
                mode,
                req.Count,
                durationText,
                req.Warmup.DisplayText,
                BenchOutputFormatting.Round3(req.Timeout.TotalMilliseconds),
                BenchOutputFormatting.Round3(req.ReconnectDelay.TotalMilliseconds)),
            BenchOutputFormatting.Round3(result.Elapsed.TotalMilliseconds),
            result.Attempted,
            result.Succeeded,
            result.Failed,
            BenchOutputFormatting.Round3(result.Tps),
            latencyMode,
            latencyDto,
            new BenchRateCountDto(result.Timeouts, BenchOutputFormatting.Round6(result.TimeoutRate)),
            new BenchExceptionsDto(result.ModbusExceptions, BenchOutputFormatting.Round6(result.ModbusExceptionRate), byCode),
            result.TransportErrors,
            result.ProtocolErrors,
            result.TcpReconnects);

        outputWriter.WriteLine(JsonSerializer.Serialize(dto, SerializerOptions));
        outputWriter.Flush();
    }

    private sealed record BenchSummaryDto(
        string Timestamp,
        string Target,
        byte UnitId,
        BenchWorkloadDto Workload,
        double ElapsedMs,
        long Attempted,
        long Succeeded,
        long Failed,
        double Tps,
        string LatencyMode,
        BenchLatencyDto? LatencyMs,
        BenchRateCountDto Timeouts,
        BenchExceptionsDto ModbusExceptions,
        long TransportErrors,
        long ProtocolErrors,
        long TcpReconnects);

    private sealed record BenchWorkloadDto(
        string FunctionCode,
        string Address,
        ushort BlockSize,
        int Concurrency,
        string Mode,
        long? Count,
        string? Duration,
        string Warmup,
        double TimeoutMs,
        double ReconnectDelayMs);

    private sealed record BenchLatencyDto(
        double Min,
        double Avg,
        double P50,
        double P95,
        double P99,
        double Max);

    private sealed record BenchRateCountDto(
        long Count,
        double Rate);

    private sealed record BenchExceptionsDto(
        long Count,
        double Rate,
        Dictionary<string, long> ByCode);
}

/// <summary>
/// Writes canonical RFC 4180 CSV summary output for <c>bench</c> directly to a plain <see cref="TextWriter"/>.
/// </summary>
public static class CsvBenchOutputWriter
{
    private const string Header =
        "timestamp,target,unit_id,function_code,address,block_size,concurrency,duration,count,warmup,timeout_ms,reconnect_delay_ms,elapsed_ms,attempted,succeeded,failed,tps,latency_mode,latency_min_ms,latency_avg_ms,latency_p50_ms,latency_p95_ms,latency_p99_ms,latency_max_ms,timeouts,timeout_rate,modbus_exceptions,modbus_exception_rate,modbus_exceptions_by_code,transport_errors,protocol_errors,tcp_reconnects";

    public static void Write(TextWriter outputWriter, BenchResult result, bool includeHeader = true)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        if (includeHeader)
        {
            outputWriter.WriteLine(Header);
        }

        var req = result.Request;
        var latency = result.Latency;
        var latencyMode = BenchOutputFormatting.GetLatencyMode(latency);
        var exceptionsByCode = BenchOutputFormatting.FormatExceptionsByCode(result.ModbusExceptionsByCode, ";");

        string[] fields =
        [
            CliOutputFormatting.FormatUtcTimestamp(result.Timestamp),
            result.Target,
            result.UnitId.ToString(CultureInfo.InvariantCulture),
            $"0x{(byte)req.FunctionCode:X2}",
            req.StartAddressDisplay,
            req.BlockSize.ToString(CultureInfo.InvariantCulture),
            req.Concurrency.ToString(CultureInfo.InvariantCulture),
            req.Duration is { } d ? BenchDurationParser.FormatDuration(d) : string.Empty,
            req.Count?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            req.Warmup.DisplayText,
            FormatDouble3(req.Timeout.TotalMilliseconds),
            FormatDouble3(req.ReconnectDelay.TotalMilliseconds),
            FormatDouble3(result.Elapsed.TotalMilliseconds),
            result.Attempted.ToString(CultureInfo.InvariantCulture),
            result.Succeeded.ToString(CultureInfo.InvariantCulture),
            result.Failed.ToString(CultureInfo.InvariantCulture),
            FormatDouble3(result.Tps),
            latencyMode,
            latency is null ? string.Empty : FormatDouble3(latency.MinMs),
            latency is null ? string.Empty : FormatDouble3(latency.AvgMs),
            latency is null ? string.Empty : FormatDouble3(latency.P50Ms),
            latency is null ? string.Empty : FormatDouble3(latency.P95Ms),
            latency is null ? string.Empty : FormatDouble3(latency.P99Ms),
            latency is null ? string.Empty : FormatDouble3(latency.MaxMs),
            result.Timeouts.ToString(CultureInfo.InvariantCulture),
            FormatDouble6(result.TimeoutRate),
            result.ModbusExceptions.ToString(CultureInfo.InvariantCulture),
            FormatDouble6(result.ModbusExceptionRate),
            exceptionsByCode,
            result.TransportErrors.ToString(CultureInfo.InvariantCulture),
            result.ProtocolErrors.ToString(CultureInfo.InvariantCulture),
            result.TcpReconnects.ToString(CultureInfo.InvariantCulture),
        ];

        outputWriter.WriteLine(string.Join(',', fields.Select(CliParsingHelpers.EscapeCsvField)));
        outputWriter.Flush();
    }

    private static string FormatDouble3(double value) =>
        BenchOutputFormatting.Round3(value).ToString(CultureInfo.InvariantCulture);

    private static string FormatDouble6(double value) =>
        BenchOutputFormatting.Round6(value).ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Renders <c>bench</c> summary metrics as a <see cref="Spectre.Console"/> table, stripping ANSI
/// sequences and Unicode box-drawing when redirected or color is disabled.
/// </summary>
public static class TableBenchOutputWriter
{
    public static void Write(TextWriter outputWriter, BenchResult result, bool stripAnsi)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(outputWriter),
            Ansi = stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = InteractionSupport.No,
        };

        var console = AnsiConsole.Create(settings);
        var table = new Table
        {
            Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
        };

        var req = result.Request;
        table.AddColumn("Metric");
        table.AddColumn("Value");

        AddRow(table, "Target", $"{result.Target} (uid={result.UnitId.ToString(CultureInfo.InvariantCulture)})");
        AddRow(table, "Workload", $"FC 0x{(byte)req.FunctionCode:X2} {req.StartAddressDisplay} x{req.BlockSize.ToString(CultureInfo.InvariantCulture)} (concurrency={req.Concurrency.ToString(CultureInfo.InvariantCulture)}, warmup={req.Warmup.DisplayText})");
        AddRow(table, "Elapsed (ms)", BenchOutputFormatting.Round3(result.Elapsed.TotalMilliseconds).ToString("F3", CultureInfo.InvariantCulture));
        AddRow(table, "Counts", $"attempted={result.Attempted.ToString(CultureInfo.InvariantCulture)} succeeded={result.Succeeded.ToString(CultureInfo.InvariantCulture)} failed={result.Failed.ToString(CultureInfo.InvariantCulture)}");
        AddRow(table, "TPS", BenchOutputFormatting.Round3(result.Tps).ToString("F3", CultureInfo.InvariantCulture));

        var latencyMode = BenchOutputFormatting.GetLatencyMode(result.Latency);
        if (result.Latency is { } latency)
        {
            AddRow(table, $"Latency ms ({latencyMode})", string.Create(
                CultureInfo.InvariantCulture,
                $"min={latency.MinMs:F3} avg={latency.AvgMs:F3} p50={latency.P50Ms:F3} p95={latency.P95Ms:F3} p99={latency.P99Ms:F3} max={latency.MaxMs:F3}"));
        }
        else
        {
            AddRow(table, $"Latency ms ({latencyMode})", "-");
        }

        AddRow(table, "Timeouts", string.Create(CultureInfo.InvariantCulture, $"{result.Timeouts} ({result.TimeoutRate:P2})"));

        var byCodeText = result.ModbusExceptionsByCode.Count == 0
            ? string.Empty
            : $" [{BenchOutputFormatting.FormatExceptionsByCode(result.ModbusExceptionsByCode, ", ")}]";
        AddRow(table, "Modbus Exceptions", string.Create(CultureInfo.InvariantCulture, $"{result.ModbusExceptions} ({result.ModbusExceptionRate:P2}){byCodeText}"));
        AddRow(table, "Transport Errors", result.TransportErrors.ToString(CultureInfo.InvariantCulture));
        AddRow(table, "Protocol Errors", result.ProtocolErrors.ToString(CultureInfo.InvariantCulture));
        AddRow(table, "TCP Reconnects", result.TcpReconnects.ToString(CultureInfo.InvariantCulture));

        console.Write(table);
        outputWriter.Flush();
    }

    private static void AddRow(Table table, string metric, string value) =>
        table.AddRow(Markup.Escape(metric), Markup.Escape(value));
}
