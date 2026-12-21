using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Bench;

/// <summary>
/// Kind of warmup phase executed before benchmark measurements begin (spec §7.6).
/// </summary>
public enum BenchWarmupKind
{
    None,
    Count,
    Duration,
}

/// <summary>
/// Parses human-friendly durations using <c>ms</c>, <c>s</c>, or <c>m</c> suffixes (spec §7.6).
/// </summary>
public static class BenchDurationParser
{
    public static bool HasDurationSuffix(string text) =>
        text.EndsWith("ms", StringComparison.OrdinalIgnoreCase)
        || text.EndsWith('s') || text.EndsWith('S')
        || text.EndsWith('m') || text.EndsWith('M');

    public static bool TryParseDuration(string? text, out TimeSpan duration, out string? error) =>
        TryParseDurationCore(text, allowZero: false, out duration, out error);

    internal static bool TryParseDurationCore(string? text, bool allowZero, out TimeSpan duration, out string? error)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Duration cannot be empty. Use a value with ms, s, or m suffix (e.g., 500ms, 10s, 2m).";
            return false;
        }

        var trimmed = text.Trim();
        string numberPart;
        Func<double, TimeSpan> factory;

        if (trimmed.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            numberPart = trimmed[..^2];
            factory = TimeSpan.FromMilliseconds;
        }
        else if (trimmed.EndsWith('s') || trimmed.EndsWith('S'))
        {
            numberPart = trimmed[..^1];
            factory = TimeSpan.FromSeconds;
        }
        else if (trimmed.EndsWith('m') || trimmed.EndsWith('M'))
        {
            numberPart = trimmed[..^1];
            factory = TimeSpan.FromMinutes;
        }
        else
        {
            error = $"Invalid duration '{text}'. Specify a unit suffix: ms, s, or m (e.g., 500ms, 10s, 2m).";
            return false;
        }

        if (!double.TryParse(
            numberPart,
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out var value) || !double.IsFinite(value))
        {
            error = $"Invalid duration '{text}'. Expected a finite number followed by ms, s, or m.";
            return false;
        }

        if (value < 0.0 || (!allowZero && value == 0.0))
        {
            error = allowZero
                ? $"Invalid duration '{text}'. Value must be >= 0."
                : $"Invalid duration '{text}'. Value must be > 0.";
            return false;
        }

        try
        {
            duration = factory(value);
        }
        catch (OverflowException)
        {
            error = $"Duration '{text}' is out of range.";
            return false;
        }

        if (!allowZero && duration <= TimeSpan.Zero)
        {
            error = $"Duration '{text}' is too small and must be > 0.";
            return false;
        }

        error = null;
        return true;
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration == TimeSpan.Zero)
        {
            return "0";
        }

        if (duration.TotalMinutes >= 1.0 && Math.Abs(duration.TotalMinutes - Math.Round(duration.TotalMinutes)) < 1e-9)
        {
            return $"{duration.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)}m";
        }

        if (duration.TotalSeconds >= 1.0 && Math.Abs(duration.TotalSeconds - Math.Round(duration.TotalSeconds)) < 1e-9)
        {
            return $"{duration.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}s";
        }

        return $"{duration.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)}ms";
    }
}

/// <summary>
/// Optional benchmark warmup specification (request count or duration) excluded from reported stats.
/// </summary>
public sealed record BenchWarmup(
    BenchWarmupKind Kind,
    long Count,
    TimeSpan Duration,
    string DisplayText)
{
    public static BenchWarmup None { get; } = new(BenchWarmupKind.None, 0, TimeSpan.Zero, "0");

    public static BenchWarmup FromCount(long count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Warmup count must be >= 0.");
        }

        return count == 0
            ? None
            : new BenchWarmup(BenchWarmupKind.Count, count, TimeSpan.Zero, count.ToString(CultureInfo.InvariantCulture));
    }

    public static BenchWarmup FromDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Warmup duration must be >= 0.");
        }

        return duration == TimeSpan.Zero
            ? None
            : new BenchWarmup(BenchWarmupKind.Duration, 0, duration, BenchDurationParser.FormatDuration(duration));
    }

    public static bool TryParse(string? text, out BenchWarmup warmup, out string? error)
    {
        warmup = None;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Warmup cannot be empty. Specify 0, a request count (e.g., 50), or a duration (e.g., 500ms, 2s).";
            return false;
        }

        var trimmed = text.Trim();
        if (BenchDurationParser.HasDurationSuffix(trimmed))
        {
            if (!BenchDurationParser.TryParseDurationCore(trimmed, allowZero: true, out var duration, out error))
            {
                return false;
            }

            warmup = FromDuration(duration);
            return true;
        }

        if (!long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var count))
        {
            error = $"Invalid --warmup '{text}'. Specify a non-negative integer count or a duration (ms, s, m).";
            return false;
        }

        if (count < 0)
        {
            error = $"Invalid --warmup '{text}'. Warmup count must be >= 0.";
            return false;
        }

        warmup = FromCount(count);
        error = null;
        return true;
    }
}

/// <summary>
/// Validated workload request for <see cref="BenchRunner.ExecuteAsync"/> (spec §7.6).
/// </summary>
public sealed record BenchRequest(
    TcpConnectionOptions ConnectionOptions,
    byte UnitId,
    ModbusFunctionCode FunctionCode,
    ushort StartAddress,
    ushort BlockSize,
    int Concurrency,
    TimeSpan? Duration,
    long? Count,
    BenchWarmup Warmup,
    TimeSpan Timeout,
    TimeSpan ReconnectDelay)
{
    public static bool IsReadFunctionCode(ModbusFunctionCode functionCode) =>
        functionCode is ModbusFunctionCode.ReadCoils
            or ModbusFunctionCode.ReadDiscreteInputs
            or ModbusFunctionCode.ReadHoldingRegisters
            or ModbusFunctionCode.ReadInputRegisters;

    public static int GetMaxBlockSize(ModbusFunctionCode functionCode) =>
        functionCode is ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs
            ? ModbusPduCodec.MaxBitQuantity
            : ModbusPduCodec.MaxRegisterQuantity;

    public string StartAddressDisplay =>
        new ModbusAddress(ModbusAddress.AreaFromReadFunctionCode(FunctionCode), StartAddress).ToString();

    public string? Validate()
    {
        if (ConnectionOptions is null)
        {
            return "Connection options are required.";
        }

        if (!IsReadFunctionCode(FunctionCode))
        {
            return $"bench is strictly read-only and rejects function code 0x{(byte)FunctionCode:X2} ({(byte)FunctionCode}). Allowed: 1, 2, 3, or 4.";
        }

        var maxBlockSize = GetMaxBlockSize(FunctionCode);
        if (BlockSize < 1 || BlockSize > maxBlockSize)
        {
            return $"--block-size {BlockSize} for FC 0x{(byte)FunctionCode:X2} must be between 1 and {maxBlockSize}.";
        }

        if (StartAddress + BlockSize > ModbusPduCodec.AddressSpaceSize)
        {
            return $"Address range [{StartAddress}, {StartAddress + BlockSize - 1}] exceeds Modbus address space (0..65535).";
        }

        if (Concurrency < 1)
        {
            return $"--concurrency {Concurrency} must be >= 1.";
        }

        if (Concurrency > 1 && ConnectionOptions.ClientPort is not null)
        {
            return $"--concurrency {Concurrency} cannot be combined with pinned --client-port {ConnectionOptions.ClientPort}.";
        }

        if (Duration is not null && Count is not null)
        {
            return "Specify either --duration OR --count, not both.";
        }

        if (Duration is null && Count is null)
        {
            return "Specify either --duration or --count.";
        }

        if (Duration is { } duration && duration <= TimeSpan.Zero)
        {
            return $"--duration must be > 0 (got {duration}).";
        }

        if (Count is { } count && count < 1)
        {
            return $"--count {count} must be >= 1.";
        }

        if (Warmup is null)
        {
            return "Warmup configuration is required.";
        }

        if (Timeout <= TimeSpan.Zero)
        {
            return $"--timeout-ms must be >= 1.";
        }

        if (ReconnectDelay < TimeSpan.Zero)
        {
            return $"--reconnect-delay-ms must be >= 0.";
        }

        return null;
    }
}

/// <summary>
/// Summary latency statistics computed strictly over succeeded Modbus responses (spec §7.6).
/// </summary>
public sealed record BenchLatencyStats(
    double MinMs,
    double AvgMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    long SampleCount,
    bool IsExact);

/// <summary>
/// Aggregated benchmark summary emitted across <c>table</c>, <c>json</c>, <c>ndjson</c>, and <c>csv</c> (spec §7.4, §7.6).
/// </summary>
public sealed record BenchResult(
    DateTimeOffset Timestamp,
    string Target,
    byte UnitId,
    BenchRequest Request,
    TimeSpan Elapsed,
    long Attempted,
    long Succeeded,
    long Failed,
    double Tps,
    BenchLatencyStats? Latency,
    long Timeouts,
    double TimeoutRate,
    long ModbusExceptions,
    double ModbusExceptionRate,
    IReadOnlyDictionary<ModbusExceptionCode, long> ModbusExceptionsByCode,
    long TransportErrors,
    long ProtocolErrors,
    long TcpReconnects);
