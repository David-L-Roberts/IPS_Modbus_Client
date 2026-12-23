using System.Globalization;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Shared write request construction, confirmation preview, and output rendering helpers
/// consumed by both CLI <c>write</c> and the interactive <c>repl</c>/<c>run -i</c> command engine
/// (spec §4.3–§4.5, §7.2, §7.4, §8.3–§8.4).
/// </summary>
internal static class WriteRequestHelpers
{
    public static bool IsConfirmed(string? answer) =>
        string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)
        || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);

    public static void WriteConfirmationPreview(TextWriter errorWriter, RawWriteRequest request)
    {
        var fcText = $"0x{((byte)request.EffectiveFunctionCode).ToString("X2", CultureInfo.InvariantCulture)}";
        var isScaled = !request.RawBypass
            && request.OperationKind == RawWriteOperationKind.Register
            && !request.Scale.IsIdentity;

        errorWriter.WriteLine($"Target:    {request.ConnectionOptions.TargetDisplay} (Unit ID {request.UnitId.ToString(CultureInfo.InvariantCulture)})");
        if (request.Tag is not null)
        {
            errorWriter.WriteLine($"Tag:       {request.Tag}");
        }

        errorWriter.WriteLine($"Address:   {request.Address} (FC {fcText})");
        if (request.RequestedMaskText is not null)
        {
            errorWriter.WriteLine($"Mask:      {request.RequestedMaskText}");
        }
        else if (request.RequestedValues is { Count: > 0 })
        {
            var valueLabel = isScaled ? "Value (eng)" : "Value";
            var unitSuffix = !request.RawBypass && !string.IsNullOrEmpty(request.Units) ? $" {request.Units}" : string.Empty;
            errorWriter.WriteLine($"{valueLabel,-10} {CliOutputFormatting.FormatValueList(request.RequestedValues)}{unitSuffix}");
        }

        errorWriter.WriteLine($"Raw Hex:   {request.RawHex}");
        errorWriter.Write("Proceed with write? [y/N]: ");
        errorWriter.Flush();
    }

    public static void WriteOutput(TextWriter outputWriter, RawWriteResult result, OutputFormat format, bool stripAnsi)
    {
        switch (format)
        {
            case OutputFormat.Table:
                TableWriteOutputWriter.Write(outputWriter, result, stripAnsi);
                break;
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
                JsonWriteOutputWriter.Write(outputWriter, result);
                break;
            case OutputFormat.Csv:
                CsvWriteOutputWriter.Write(outputWriter, result);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
    }

    public static bool TryResolveWriteTarget(
        string? addressText,
        int? fc,
        int? addr,
        out ModbusAddress address,
        out ModbusFunctionCode? explicitFc,
        out bool isPolicyBlock,
        out string? error) =>
        RawWriteRequestBuilder.TryResolveWriteTarget(addressText, fc, addr, out address, out explicitFc, out isPolicyBlock, out error);

    public static bool TryBuildRawWriteRequest(
        TcpConnectionOptions connectionOptions,
        byte unitId,
        TimeSpan timeout,
        ModbusAddress address,
        ModbusFunctionCode? explicitFc,
        IReadOnlyList<string> values,
        string? andMaskText,
        string? orMaskText,
        string? typeText,
        string? endianText,
        string? scaleMultText,
        string? scaleOffsetText,
        bool rawBypass,
        bool forceMultipleWrites,
        bool verify,
        int verifyDelayMs,
        int verifyRetries,
        out RawWriteRequest? request,
        out string? error) =>
        RawWriteRequestBuilder.TryBuildRawWriteRequest(
            connectionOptions,
            unitId,
            timeout,
            address,
            explicitFc,
            values,
            andMaskText,
            orMaskText,
            typeText,
            endianText,
            scaleMultText,
            scaleOffsetText,
            rawBypass,
            forceMultipleWrites,
            verify,
            verifyDelayMs,
            verifyRetries,
            out request,
            out error);

    public static bool TryBuildTagWriteRequest(
        ResolvedTagTarget target,
        IReadOnlyList<string> values,
        bool rawBypass,
        bool forceMultipleWritesFlag,
        bool verify,
        int verifyDelayMs,
        int verifyRetries,
        out RawWriteRequest? request,
        out bool isPolicyBlock,
        out string? error) =>
        RawWriteRequestBuilder.TryBuildTagWriteRequest(
            target.ConnectionOptions,
            target.UnitId,
            target.Timeout,
            target.TagName,
            target.Tag,
            target.ServerReadOnly,
            target.ServerForceMultipleWrites,
            values,
            rawBypass,
            forceMultipleWritesFlag,
            verify,
            verifyDelayMs,
            verifyRetries,
            out request,
            out isPolicyBlock,
            out error);
}
