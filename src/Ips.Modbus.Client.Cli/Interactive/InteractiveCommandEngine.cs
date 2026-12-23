using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Client.Core.Interactive;
using Ips.Modbus.Client.Core.Observability;
using Ips.Modbus.Protocol;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Shared interactive command engine powering both standalone <c>repl</c> and modal
/// <c>run --interactive</c> (<c>-i</c>) (spec §8.1–§8.4).
/// </summary>
public sealed class InteractiveCommandEngine(
    IInteractiveHost host,
    ObservabilityRuntime observability,
    OutputFormat format,
    bool stripAnsi,
    TextWriter outputWriter,
    TextWriter errorWriter,
    CliRuntimeContext runtime,
    int initialExitCode = ExitCodes.Success,
    string commandName = "repl")
{
    private static readonly JsonSerializerOptions TagsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        WriteIndented = false,
    };

    private readonly IInteractiveHost _host = host ?? throw new ArgumentNullException(nameof(host));
    private readonly ObservabilityRuntime _obs = observability ?? throw new ArgumentNullException(nameof(observability));
    private readonly OutputFormat _format = format;
    private readonly bool _stripAnsi = stripAnsi;
    private readonly TextWriter _outputWriter = outputWriter ?? throw new ArgumentNullException(nameof(outputWriter));
    private readonly TextWriter _errorWriter = errorWriter ?? throw new ArgumentNullException(nameof(errorWriter));
    private readonly CliRuntimeContext _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    private readonly LogLevel _verboseOffConsoleLevel = observability.ConsoleLevelSwitch.StartupLevel == LogLevel.Debug
        ? LogLevelResolver.GetCommandDefault(commandName)
        : observability.ConsoleLevelSwitch.StartupLevel;
    private readonly LogLevel _verboseOffFileLevel = observability.FileLevelSwitch.StartupLevel == LogLevel.Debug
        ? LogLevel.Information
        : observability.FileLevelSwitch.StartupLevel;

    private int _lastNonZeroExitCode = initialExitCode != ExitCodes.Success ? initialExitCode : ExitCodes.Success;
    private CancellationTokenSource? _activeWatchCts;
    private int _atPrompt;

    public async Task<int> RunAsync(IReplLineReader lineReader, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lineReader);

        if (lineReader.IsInteractive)
        {
            _runtime.SetInteractiveCancelHandler?.Invoke(() =>
            {
                var watchCts = Volatile.Read(ref _activeWatchCts);
                if (watchCts is not null)
                {
                    try
                    {
                        watchCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    return true;
                }

                // Only swallow Ctrl+C at the prompt (PrettyPrompt clears the line); let in-flight commands cancel.
                return Volatile.Read(ref _atPrompt) != 0;
            });
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                _host.FlushPendingNotices(_errorWriter);

                ReplReadResult readResult;
                Volatile.Write(ref _atPrompt, 1);
                try
                {
                    readResult = await lineReader.ReadLineAsync(_host.BuildPrompt(), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                finally
                {
                    Volatile.Write(ref _atPrompt, 0);
                }

                if (readResult.Outcome == ReplReadOutcome.Eof)
                {
                    break;
                }

                if (readResult.Outcome == ReplReadOutcome.Cleared)
                {
                    continue;
                }

                var rawLine = readResult.Text ?? string.Empty;
                if (!ReplCommandTokenizer.TryTokenize(rawLine, out var tokens, out var tokenizeError))
                {
                    WriteError(tokenizeError!);
                    RecordExitCode(ExitCodes.ValidationError);
                    continue;
                }

                if (tokens.Count == 0)
                {
                    continue;
                }

                var command = tokens[0].ToLowerInvariant();
                if (command is "exit" or "quit")
                {
                    break;
                }

                var cmdExitCode = await DispatchAsync(command, tokens, lineReader, cancellationToken).ConfigureAwait(false);
                RecordExitCode(cmdExitCode);
            }
        }
        finally
        {
            _runtime.SetInteractiveCancelHandler?.Invoke(null);
            _host.FlushPendingNotices(_errorWriter);
            _outputWriter.Flush();
            _errorWriter.Flush();
        }

        return lineReader.IsInteractive ? ExitCodes.Success : _lastNonZeroExitCode;
    }

    private void RecordExitCode(int code)
    {
        if (code != ExitCodes.Success)
        {
            _lastNonZeroExitCode = code;
        }
    }

    private async Task<int> DispatchAsync(
        string command,
        IReadOnlyList<string> tokens,
        IReplLineReader lineReader,
        CancellationToken cancellationToken)
    {
        switch (command)
        {
            case "help":
                return ExecuteHelp(tokens);
            case "status":
                return ExecuteStatus();
            case "target":
                return ExecuteTarget(tokens);
            case "connect":
                return await ExecuteConnectAsync(tokens, cancellationToken).ConfigureAwait(false);
            case "disconnect":
                return await ExecuteDisconnectAsync().ConfigureAwait(false);
            case "load-tags":
                return ExecuteLoadTags(tokens);
            case "tags":
                return ExecuteTags(tokens);
            case "read":
                return await ExecuteReadAsync(tokens, cancellationToken).ConfigureAwait(false);
            case "write":
                return await ExecuteWriteAsync(tokens, lineReader, cancellationToken).ConfigureAwait(false);
            case "watch":
                return await ExecuteWatchAsync(tokens, lineReader, cancellationToken).ConfigureAwait(false);
            case "hex":
                return ExecuteHexToggle(tokens);
            case "verbose":
                return ExecuteVerboseToggle(tokens);
            default:
                WriteError($"Unknown command '{tokens[0]}'. Type 'help' to list available commands.");
                return ExitCodes.ValidationError;
        }
    }

    private async Task<int> ExecuteConnectAsync(IReadOnlyList<string> tokens, CancellationToken cancellationToken)
    {
        if (!_host.AllowConnectionMutation)
        {
            WriteError("Command 'connect' is not available in this mode because Connections are immutable.");
            return ExitCodes.ValidationError;
        }

        string? host = null;
        int port = 502;
        bool portSet = false;
        int unitId = 1;
        int timeoutMs = 2000;
        int connectTimeoutMs = 3000;
        string? clientIp = null;
        int? clientPort = null;
        int interFrameDelayMs = 0;
        bool readOnly = false;
        string? tagsPath = null;

        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-'))
            {
                if (host is null)
                {
                    host = token;
                }
                else if (!portSet)
                {
                    if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out port))
                    {
                        WriteError($"Invalid port '{token}'. Expected integer 1..65535.");
                        return ExitCodes.ValidationError;
                    }

                    portSet = true;
                }
                else
                {
                    WriteError($"Unexpected argument '{token}' for 'connect'.");
                    return ExitCodes.ValidationError;
                }

                continue;
            }

            switch (token.ToLowerInvariant())
            {
                case "--port":
                    if (portSet)
                    {
                        WriteError("Specify either positional [port] OR --port, not both.");
                        return ExitCodes.ValidationError;
                    }

                    if (!TryConsumeInt(tokens, ref i, "--port", out port, out var portErr))
                    {
                        WriteError(portErr!);
                        return ExitCodes.ValidationError;
                    }

                    portSet = true;
                    break;
                case "--unit-id":
                    if (!TryConsumeInt(tokens, ref i, "--unit-id", out unitId, out var uidErr))
                    {
                        WriteError(uidErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--timeout-ms":
                    if (!TryConsumeInt(tokens, ref i, "--timeout-ms", out timeoutMs, out var toErr))
                    {
                        WriteError(toErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--connect-timeout-ms":
                    if (!TryConsumeInt(tokens, ref i, "--connect-timeout-ms", out connectTimeoutMs, out var ctoErr))
                    {
                        WriteError(ctoErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--client-ip":
                    if (!TryConsumeString(tokens, ref i, "--client-ip", out clientIp, out var cipErr))
                    {
                        WriteError(cipErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--client-port":
                    if (!TryConsumeInt(tokens, ref i, "--client-port", out var parsedClientPort, out var cpErr))
                    {
                        WriteError(cpErr!);
                        return ExitCodes.ValidationError;
                    }

                    clientPort = parsedClientPort;
                    break;
                case "--inter-frame-delay-ms":
                    if (!TryConsumeInt(tokens, ref i, "--inter-frame-delay-ms", out interFrameDelayMs, out var ifdErr))
                    {
                        WriteError(ifdErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--read-only":
                    readOnly = true;
                    break;
                case "--tags":
                    if (!TryConsumeString(tokens, ref i, "--tags", out tagsPath, out var tagsErr))
                    {
                        WriteError(tagsErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                default:
                    WriteError($"Unknown option '{token}' for 'connect'.");
                    return ExitCodes.ValidationError;
            }
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            WriteError("Usage: connect <host> [port] [--unit-id <id>] [--timeout-ms <ms>] [--client-ip <ip>] [--client-port <port>] [--inter-frame-delay-ms <ms>] [--read-only] [--tags <csv>]");
            return ExitCodes.ValidationError;
        }

        if (!CliParsingHelpers.TryBuildConnectionOptions(
            host,
            port,
            unitId,
            timeoutMs,
            connectTimeoutMs,
            interFrameDelayMs,
            clientIp,
            clientPort,
            out var connOptions,
            out var resolvedUid,
            out var resolvedTimeout,
            out var connError))
        {
            WriteError(connError!);
            return ExitCodes.ValidationError;
        }

        IReadOnlyList<TagDefinition>? tags = null;
        if (!string.IsNullOrWhiteSpace(tagsPath))
        {
            var csvResult = TagMappingCsvParser.LoadFromFile(tagsPath.Trim(), ProtocolKind.ModbusTcp);
            if (!csvResult.IsValid)
            {
                WriteError(CliParsingHelpers.FormatValidationErrors(csvResult.Errors));
                return ExitCodes.ValidationError;
            }

            tags = csvResult.Tags;
        }

        var (succeeded, connectError) = await _host.ConnectAsync(
            new InteractiveConnectRequest(connOptions!, resolvedUid, resolvedTimeout, readOnly, tags),
            cancellationToken).ConfigureAwait(false);

        if (!succeeded)
        {
            WriteError($"Connection failed (target Offline): {connectError}");
            return ExitCodes.TransportError;
        }

        var roSuffix = (_host.IsGlobalReadOnly || readOnly) ? " [RO]" : string.Empty;
        _errorWriter.WriteLine($"Connected to {connOptions!.TargetDisplay} (uid={resolvedUid.ToString(CultureInfo.InvariantCulture)}){roSuffix}");
        _errorWriter.Flush();
        return ExitCodes.Success;
    }

    private async Task<int> ExecuteDisconnectAsync()
    {
        if (!_host.AllowConnectionMutation)
        {
            WriteError("Command 'disconnect' is not available in this mode because Connections are immutable.");
            return ExitCodes.ValidationError;
        }

        await _host.DisconnectAsync().ConfigureAwait(false);
        _errorWriter.WriteLine("Disconnected.");
        _errorWriter.Flush();
        return ExitCodes.Success;
    }

    private int ExecuteLoadTags(IReadOnlyList<string> tokens)
    {
        if (!_host.AllowConnectionMutation)
        {
            WriteError("Command 'load-tags' is not available in this mode because the Session Manifest is immutable.");
            return ExitCodes.ValidationError;
        }

        if (tokens.Count != 2)
        {
            WriteError("Usage: load-tags <csv-path>");
            return ExitCodes.ValidationError;
        }

        var path = tokens[1].Trim();
        var csvResult = TagMappingCsvParser.LoadFromFile(path, ProtocolKind.ModbusTcp);
        if (!csvResult.IsValid)
        {
            WriteError(CliParsingHelpers.FormatValidationErrors(csvResult.Errors));
            return ExitCodes.ValidationError;
        }

        var (succeeded, count, error) = _host.LoadTags(csvResult.Tags);
        if (!succeeded)
        {
            WriteError(error ?? "Failed to load Tags.");
            return ExitCodes.ValidationError;
        }

        _errorWriter.WriteLine($"Loaded {count.ToString(CultureInfo.InvariantCulture)} ModbusTCP tag(s) from {csvResult.SourceFile}.");
        _errorWriter.Flush();
        return ExitCodes.Success;
    }

    private int ExecuteTags(IReadOnlyList<string> tokens)
    {
        if (tokens.Count > 2)
        {
            WriteError("Usage: tags [filter]");
            return ExitCodes.ValidationError;
        }

        var filter = tokens.Count == 2 ? tokens[1].Trim() : null;
        var allTags = _host.GetAllTags();
        var filtered = string.IsNullOrEmpty(filter)
            ? allTags
            : allTags.Where(t => MatchesTagFilter(t, filter)).ToList();

        var hasLiveSamples = filtered.Any(static t => t.LatestSample is not null);
        switch (_format)
        {
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
                foreach (var t in filtered)
                {
                    var dto = new TagListDto(
                        t.TagName,
                        t.TargetName,
                        t.Definition.Address.ToString(),
                        t.Definition.Access.ToString().ToUpperInvariant(),
                        RawReadService.ToCanonicalDataTypeToken(t.Definition.DataType),
                        t.Definition.Units,
                        t.LatestSample?.Value?.ToInvariantString(),
                        t.LatestSample?.Quality.ToString());
                    _outputWriter.WriteLine(JsonSerializer.Serialize(dto, TagsJsonOptions));
                }

                break;

            case OutputFormat.Csv:
                _outputWriter.WriteLine(hasLiveSamples
                    ? "tag,target,address,access,data_type,units,value,quality"
                    : "tag,target,address,access,data_type,units");
                foreach (var t in filtered)
                {
                    List<string> fields =
                    [
                        t.TagName,
                        t.TargetName,
                        t.Definition.Address.ToString(),
                        t.Definition.Access.ToString().ToUpperInvariant(),
                        RawReadService.ToCanonicalDataTypeToken(t.Definition.DataType),
                        t.Definition.Units ?? string.Empty,
                    ];
                    if (hasLiveSamples)
                    {
                        fields.Add(t.LatestSample?.Value?.ToInvariantString() ?? string.Empty);
                        fields.Add(t.LatestSample?.Quality.ToString() ?? string.Empty);
                    }

                    _outputWriter.WriteLine(string.Join(',', fields.Select(CliParsingHelpers.EscapeCsvField)));
                }

                break;

            default:
                if (filtered.Count == 0)
                {
                    _outputWriter.WriteLine("No matching tags.");
                    break;
                }

                var console = CreateTableConsole();
                var table = new Table
                {
                    Border = _stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
                };
                table.AddColumn("Tag");
                table.AddColumn("Target");
                table.AddColumn("Address");
                table.AddColumn("Access");
                table.AddColumn("Type");
                table.AddColumn("Units");
                if (hasLiveSamples)
                {
                    table.AddColumn("Value");
                    table.AddColumn("Quality");
                }

                foreach (var t in filtered)
                {
                    if (hasLiveSamples)
                    {
                        table.AddRow(
                            Markup.Escape(t.TagName),
                            Markup.Escape(t.TargetName),
                            Markup.Escape(t.Definition.Address.ToString()),
                            Markup.Escape(t.Definition.Access.ToString().ToUpperInvariant()),
                            Markup.Escape(RawReadService.ToCanonicalDataTypeToken(t.Definition.DataType)),
                            Markup.Escape(t.Definition.Units ?? string.Empty),
                            Markup.Escape(t.LatestSample?.Value?.ToInvariantString() ?? string.Empty),
                            Markup.Escape(t.LatestSample?.Quality.ToString() ?? string.Empty));
                    }
                    else
                    {
                        table.AddRow(
                            Markup.Escape(t.TagName),
                            Markup.Escape(t.TargetName),
                            Markup.Escape(t.Definition.Address.ToString()),
                            Markup.Escape(t.Definition.Access.ToString().ToUpperInvariant()),
                            Markup.Escape(RawReadService.ToCanonicalDataTypeToken(t.Definition.DataType)),
                            Markup.Escape(t.Definition.Units ?? string.Empty));
                    }
                }

                console.Write(table);
                break;
        }

        _outputWriter.Flush();
        return ExitCodes.Success;
    }

    private async Task<int> ExecuteReadAsync(IReadOnlyList<string> tokens, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
        {
            WriteError("Usage: read <TagName> | read <Address> [--target <name>] [--type ...] [--endian ...] [--count ...] [--scale-mult ...] [--scale-offset ...]");
            return ExitCodes.ValidationError;
        }

        string? positional = null;
        string? targetOverride = null;
        int? fc = null;
        int? addr = null;
        string? typeText = null;
        string? endianText = null;
        int? count = null;
        string? scaleMultText = null;
        string? scaleOffsetText = null;

        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-'))
            {
                if (positional is null)
                {
                    positional = token;
                    continue;
                }

                WriteError($"Unexpected argument '{token}' for 'read'.");
                return ExitCodes.ValidationError;
            }

            switch (token.ToLowerInvariant())
            {
                case "--target":
                    if (!TryConsumeString(tokens, ref i, "--target", out targetOverride, out var tErr))
                    {
                        WriteError(tErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--fc":
                    if (!TryConsumeInt(tokens, ref i, "--fc", out var parsedFc, out var fcErr))
                    {
                        WriteError(fcErr!);
                        return ExitCodes.ValidationError;
                    }

                    fc = parsedFc;
                    break;
                case "--addr":
                    if (!TryConsumeInt(tokens, ref i, "--addr", out var parsedAddr, out var addrErr))
                    {
                        WriteError(addrErr!);
                        return ExitCodes.ValidationError;
                    }

                    addr = parsedAddr;
                    break;
                case "--type":
                    if (!TryConsumeString(tokens, ref i, "--type", out typeText, out var typeErr))
                    {
                        WriteError(typeErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--endian":
                    if (!TryConsumeString(tokens, ref i, "--endian", out endianText, out var endErr))
                    {
                        WriteError(endErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--count":
                    if (!TryConsumeInt(tokens, ref i, "--count", out var parsedCount, out var cntErr))
                    {
                        WriteError(cntErr!);
                        return ExitCodes.ValidationError;
                    }

                    count = parsedCount;
                    break;
                case "--scale-mult":
                    if (!TryConsumeString(tokens, ref i, "--scale-mult", out scaleMultText, out var smErr))
                    {
                        WriteError(smErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--scale-offset":
                    if (!TryConsumeString(tokens, ref i, "--scale-offset", out scaleOffsetText, out var soErr))
                    {
                        WriteError(soErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                default:
                    WriteError($"Unknown option '{token}' for 'read'.");
                    return ExitCodes.ValidationError;
            }
        }

        var hasRawFlags = fc is not null || addr is not null || typeText is not null || endianText is not null
            || count is not null || scaleMultText is not null || scaleOffsetText is not null;

        RawReadRequest request;
        string targetName;

        // Try mapped Tag lookup first when positional is present and no raw addressing flags were passed.
        if (positional is not null && !hasRawFlags && _host.TryFindTag(positional, out var tagEntry) && tagEntry is not null)
        {
            if (targetOverride is not null && !string.Equals(targetOverride.Trim(), tagEntry.TargetName, StringComparison.OrdinalIgnoreCase))
            {
                WriteError($"Tag '{tagEntry.TagName}' belongs to Target Server '{tagEntry.TargetName}', not '{targetOverride}'.");
                return ExitCodes.ValidationError;
            }

            if (tagEntry.Definition.Access == TagAccess.Wo)
            {
                WriteError($"Tag '{tagEntry.TagName}' has Access=WO (write-only) and cannot be read.");
                return ExitCodes.ValidationError;
            }

            var isBit = tagEntry.Definition.Address.Area is ModbusArea.Coil or ModbusArea.DiscreteInput
                || tagEntry.Definition.Address.BitIndex is not null;
            var quantity = isBit ? (ushort)1 : RegisterWireCodec.GetRegisterWidth(tagEntry.Definition.DataType);

            targetName = tagEntry.TargetName;
            request = new RawReadRequest(
                tagEntry.ConnectionOptions,
                tagEntry.UnitId,
                tagEntry.Definition.Address,
                quantity,
                tagEntry.Definition.DataType,
                tagEntry.Definition.Endianness,
                tagEntry.Definition.Scale,
                tagEntry.Timeout,
                tagEntry.TagName,
                tagEntry.Definition.Units);
        }
        else
        {
            // Raw addressing mode (requires a connected/configured target).
            InteractiveTargetInfo? target;
            if (targetOverride is not null)
            {
                if (!_host.TryFindTarget(targetOverride, out target) || target is null)
                {
                    WriteError($"Target Server '{targetOverride}' not found.");
                    return ExitCodes.ValidationError;
                }
            }
            else
            {
                target = _host.ActiveTarget;
            }

            if (target is null)
            {
                WriteError("Not connected. Use 'connect <host> [port]' first.");
                return ExitCodes.ValidationError;
            }

            if (!CliParsingHelpers.TryParseRawReadAddressing(
                positional,
                fc,
                addr,
                typeText,
                endianText ?? "ABCD",
                scaleMultText ?? "1.0",
                scaleOffsetText ?? "0.0",
                count,
                out var spec,
                out var addrError))
            {
                WriteError(addrError!);
                return ExitCodes.ValidationError;
            }

            targetName = target.Name;
            request = new RawReadRequest(
                target.ConnectionOptions,
                target.UnitId,
                spec!.StartAddress,
                spec.Quantity,
                spec.DataType,
                spec.Endianness,
                spec.Scale,
                target.Timeout);
        }

        var result = await _host.ExecuteReadAsync(request, targetName, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            WriteError(result.ErrorMessage ?? result.OutcomeKind.ToString());
            return CliParsingHelpers.MapFailureExitCode(result.OutcomeKind);
        }

        WriteReadOutput(result);
        return ExitCodes.Success;
    }

    private async Task<int> ExecuteWriteAsync(
        IReadOnlyList<string> tokens,
        IReplLineReader lineReader,
        CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
        {
            WriteError("Usage: write <TagName> <value> [options] | write <Address> <v1> [v2 ...] [options] | write --fc 22 --addr <N> --and-mask <m> --or-mask <m> [options]");
            return ExitCodes.ValidationError;
        }

        // Pre-flight step 1: Global --read-only blocks before any validation or confirmation prompt.
        if (_host.IsGlobalReadOnly)
        {
            const string reason = "Write blocked by global --read-only policy.";
            IpsLogMessages.WriteBlocked(_obs.CommandLogger, _host.ActiveTarget?.EndpointDisplay ?? "<unset>", tokens[1], "<auto>", reason);
            WriteError(reason);
            return ExitCodes.ValidationError;
        }

        List<string> positionals = [];
        string? targetOverride = null;
        int? fc = null;
        int? addr = null;
        string? typeText = null;
        string? endianText = null;
        string? scaleMultText = null;
        string? scaleOffsetText = null;
        string? andMaskText = null;
        string? orMaskText = null;
        bool rawBypass = false;
        bool forceMultipleWrites = false;
        bool verify = false;
        int verifyDelayMs = 0;
        int verifyRetries = 0;
        bool skipConfirm = false;

        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-'))
            {
                positionals.Add(token);
                continue;
            }

            switch (token.ToLowerInvariant())
            {
                case "--target":
                    if (!TryConsumeString(tokens, ref i, "--target", out targetOverride, out var tErr))
                    {
                        WriteError(tErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--fc":
                    if (!TryConsumeInt(tokens, ref i, "--fc", out var parsedFc, out var fcErr))
                    {
                        WriteError(fcErr!);
                        return ExitCodes.ValidationError;
                    }

                    fc = parsedFc;
                    break;
                case "--addr":
                    if (!TryConsumeInt(tokens, ref i, "--addr", out var parsedAddr, out var addrErr))
                    {
                        WriteError(addrErr!);
                        return ExitCodes.ValidationError;
                    }

                    addr = parsedAddr;
                    break;
                case "--type":
                    if (!TryConsumeString(tokens, ref i, "--type", out typeText, out var typeErr))
                    {
                        WriteError(typeErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--endian":
                    if (!TryConsumeString(tokens, ref i, "--endian", out endianText, out var endErr))
                    {
                        WriteError(endErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--scale-mult":
                    if (!TryConsumeString(tokens, ref i, "--scale-mult", out scaleMultText, out var smErr))
                    {
                        WriteError(smErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--scale-offset":
                    if (!TryConsumeString(tokens, ref i, "--scale-offset", out scaleOffsetText, out var soErr))
                    {
                        WriteError(soErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--and-mask":
                    if (!TryConsumeString(tokens, ref i, "--and-mask", out andMaskText, out var amErr))
                    {
                        WriteError(amErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--or-mask":
                    if (!TryConsumeString(tokens, ref i, "--or-mask", out orMaskText, out var omErr))
                    {
                        WriteError(omErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--raw":
                    rawBypass = true;
                    break;
                case "--force-multiple-writes":
                    forceMultipleWrites = true;
                    break;
                case "--verify":
                    verify = true;
                    break;
                case "--verify-delay-ms":
                    if (!TryConsumeInt(tokens, ref i, "--verify-delay-ms", out verifyDelayMs, out var vdErr))
                    {
                        WriteError(vdErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--verify-retries":
                    if (!TryConsumeInt(tokens, ref i, "--verify-retries", out verifyRetries, out var vrErr))
                    {
                        WriteError(vrErr!);
                        return ExitCodes.ValidationError;
                    }

                    break;
                case "--yes":
                case "-y":
                case "--force":
                    skipConfirm = true;
                    break;
                default:
                    // Allow negative numeric values such as -5.5 as positional values instead of flags.
                    if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    {
                        positionals.Add(token);
                        break;
                    }

                    WriteError($"Unknown option '{token}' for 'write'.");
                    return ExitCodes.ValidationError;
            }
        }

        var hasRawFlags = fc is not null || addr is not null || typeText is not null || endianText is not null
            || scaleMultText is not null || scaleOffsetText is not null || andMaskText is not null || orMaskText is not null;

        RawWriteRequest? request;
        InteractiveTargetInfo targetInfo;
        string? buildError;
        bool isPolicyBlock = false;

        if (positionals.Count >= 1 && !hasRawFlags && _host.TryFindTag(positionals[0], out var tagEntry) && tagEntry is not null)
        {
            if (targetOverride is not null && !string.Equals(targetOverride.Trim(), tagEntry.TargetName, StringComparison.OrdinalIgnoreCase))
            {
                WriteError($"Tag '{tagEntry.TagName}' belongs to Target Server '{tagEntry.TargetName}', not '{targetOverride}'.");
                return ExitCodes.ValidationError;
            }

            if (!_host.TryFindTarget(tagEntry.TargetName, out var foundTarget) || foundTarget is null)
            {
                WriteError($"Target Server '{tagEntry.TargetName}' is not available.");
                return ExitCodes.ValidationError;
            }

            targetInfo = foundTarget;
            var resolved = new ResolvedTagTarget(
                tagEntry.ConnectionOptions,
                tagEntry.UnitId,
                tagEntry.Timeout,
                tagEntry.TagName,
                tagEntry.Definition,
                targetInfo.IsReadOnly,
                tagEntry.TargetForceMultipleWrites);

            if (!WriteRequestHelpers.TryBuildTagWriteRequest(
                resolved,
                positionals.Skip(1).ToList(),
                rawBypass,
                forceMultipleWrites,
                verify,
                verifyDelayMs,
                verifyRetries,
                out request,
                out isPolicyBlock,
                out buildError))
            {
                var safeErr = _obs.Redactor.Redact(buildError);
                if (isPolicyBlock)
                {
                    IpsLogMessages.WriteBlocked(_obs.CommandLogger, targetInfo.EndpointDisplay, tagEntry.Definition.Address.ToString(), "<auto>", safeErr);
                }
                else
                {
                    IpsLogMessages.CliValidationFailed(_obs.CommandLogger, safeErr);
                }

                WriteError(safeErr);
                return ExitCodes.ValidationError;
            }
        }
        else
        {
            if (!_host.AllowRawWrites)
            {
                const string reason = "Only mapped Tag writes are allowed in this mode (raw addresses are rejected).";
                IpsLogMessages.WriteBlocked(_obs.CommandLogger, _host.ActiveTarget?.EndpointDisplay ?? "<unset>", positionals.FirstOrDefault() ?? "<unset>", "<auto>", reason);
                WriteError(reason);
                return ExitCodes.ValidationError;
            }

            InteractiveTargetInfo? rawTarget;
            if (targetOverride is not null)
            {
                if (!_host.TryFindTarget(targetOverride, out rawTarget) || rawTarget is null)
                {
                    WriteError($"Target Server '{targetOverride}' not found.");
                    return ExitCodes.ValidationError;
                }
            }
            else
            {
                rawTarget = _host.ActiveTarget;
            }

            if (rawTarget is null)
            {
                WriteError("Not connected. Use 'connect <host> [port]' first.");
                return ExitCodes.ValidationError;
            }

            targetInfo = rawTarget;

            // Pre-flight step 2: Target Server read_only: true / connect --read-only.
            if (targetInfo.IsReadOnly)
            {
                var reason = $"Write blocked: Target Server '{targetInfo.Name}' is read-only.";
                IpsLogMessages.WriteBlocked(_obs.CommandLogger, targetInfo.EndpointDisplay, positionals.FirstOrDefault() ?? "<unset>", "<auto>", reason);
                WriteError(reason);
                return ExitCodes.ValidationError;
            }

            string? addressText = null;
            IReadOnlyList<string> valueArgs;
            if (fc is not null || addr is not null)
            {
                valueArgs = positionals;
            }
            else
            {
                if (positionals.Count == 0)
                {
                    WriteError("Missing target Tag or address.");
                    return ExitCodes.ValidationError;
                }

                addressText = positionals[0];
                valueArgs = positionals.Skip(1).ToList();
            }

            if (!WriteRequestHelpers.TryResolveWriteTarget(
                addressText,
                fc,
                addr,
                out var address,
                out var explicitFc,
                out isPolicyBlock,
                out buildError))
            {
                var safeErr = _obs.Redactor.Redact(buildError);
                if (isPolicyBlock)
                {
                    IpsLogMessages.WriteBlocked(_obs.CommandLogger, targetInfo.EndpointDisplay, addressText ?? addr?.ToString(CultureInfo.InvariantCulture) ?? "<unset>", "<auto>", safeErr);
                }
                else
                {
                    IpsLogMessages.CliValidationFailed(_obs.CommandLogger, safeErr);
                }

                WriteError(safeErr);
                return ExitCodes.ValidationError;
            }

            if (!WriteRequestHelpers.TryBuildRawWriteRequest(
                targetInfo.ConnectionOptions,
                targetInfo.UnitId,
                targetInfo.Timeout,
                address,
                explicitFc,
                valueArgs,
                andMaskText,
                orMaskText,
                typeText,
                endianText ?? "ABCD",
                scaleMultText ?? "1.0",
                scaleOffsetText ?? "0.0",
                rawBypass,
                forceMultipleWrites,
                verify,
                verifyDelayMs,
                verifyRetries,
                out request,
                out buildError))
            {
                var safeErr = _obs.Redactor.Redact(buildError);
                IpsLogMessages.CliValidationFailed(_obs.CommandLogger, safeErr);
                WriteError(safeErr);
                return ExitCodes.ValidationError;
            }
        }

        var req = request!;
        var effectiveAddressText = req.Address.ToString();
        var effectiveFcText = $"0x{((byte)req.EffectiveFunctionCode).ToString("X2", CultureInfo.InvariantCulture)}";

        // Pre-flight step 4 (Offline check before [y/N] prompt; spec §8.4).
        if (!targetInfo.IsOnline)
        {
            var reason = $"Target '{targetInfo.Name}' ({targetInfo.EndpointDisplay}) is Offline.";
            IpsLogMessages.WriteFailed(_obs.CommandLogger, targetInfo.EndpointDisplay, req.UnitId, effectiveAddressText, effectiveFcText, "Offline", reason);
            WriteError(reason);
            return ExitCodes.TransportError;
        }

        // Pre-flight step 5: Universal per-write [y/N] confirmation on stderr (no sticky confirm off toggle).
        if (!skipConfirm)
        {
            if (!lineReader.IsInteractive)
            {
                const string reason = "Interactive confirmation required, but stdin is redirected. Re-run with --yes (-y / --force) to confirm this write.";
                IpsLogMessages.WriteBlocked(_obs.CommandLogger, req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText, reason);
                WriteError(reason);
                return ExitCodes.ValidationError;
            }

            WriteRequestHelpers.WriteConfirmationPreview(_errorWriter, req);
            var answer = (await lineReader.ReadConfirmationLineAsync(cancellationToken).ConfigureAwait(false))?.Trim();
            if (!WriteRequestHelpers.IsConfirmed(answer))
            {
                IpsLogMessages.WriteConfirmationDeclined(_obs.CommandLogger, req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText);
                _errorWriter.WriteLine("Write cancelled.");
                _errorWriter.Flush();
                return ExitCodes.ValidationError;
            }

            IpsLogMessages.WriteConfirmationOutcome(_obs.CommandLogger, "accepted", req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText);
        }
        else
        {
            IpsLogMessages.WriteConfirmationOutcome(_obs.CommandLogger, "bypassed", req.ConnectionOptions.TargetDisplay, effectiveAddressText, effectiveFcText);
        }

        var result = await _host.ExecuteWriteAsync(req, targetInfo.Name, cancellationToken).ConfigureAwait(false);
        if (result.OutcomeKind != RawWriteOutcomeKind.PolicyBlocked)
        {
            var outputResult = result.ErrorMessage is null
                ? result
                : result with { ErrorMessage = _obs.Redactor.Redact(result.ErrorMessage) };
            WriteRequestHelpers.WriteOutput(_outputWriter, outputResult, _format, _stripAnsi);
        }

        if (!result.Succeeded)
        {
            WriteError(result.ErrorMessage ?? result.OutcomeKind.ToString());
            return CliParsingHelpers.MapWriteFailureExitCode(result.OutcomeKind);
        }

        return ExitCodes.Success;
    }

    private async Task<int> ExecuteWatchAsync(
        IReadOnlyList<string> tokens,
        IReplLineReader lineReader,
        CancellationToken cancellationToken)
    {
        List<string> filters = [];
        bool onChangeOnly = false;
        int? intervalMs = null;

        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-'))
            {
                filters.Add(token);
                continue;
            }

            switch (token.ToLowerInvariant())
            {
                case "--on-change":
                    onChangeOnly = true;
                    break;
                case "--interval-ms":
                    if (!_host.AllowWatchIntervalOverride)
                    {
                        WriteError("Option '--interval-ms' is not allowed in this mode because watch taps the running background poller.");
                        return ExitCodes.ValidationError;
                    }

                    if (!TryConsumeInt(tokens, ref i, "--interval-ms", out var parsedInterval, out var intervalErr))
                    {
                        WriteError(intervalErr!);
                        return ExitCodes.ValidationError;
                    }

                    if (parsedInterval < 1)
                    {
                        WriteError($"--interval-ms {parsedInterval} must be >= 1.");
                        return ExitCodes.ValidationError;
                    }

                    intervalMs = parsedInterval;
                    break;
                default:
                    WriteError($"Unknown option '{token}' for 'watch'.");
                    return ExitCodes.ValidationError;
            }
        }

        if (!TryResolveWatchTargets(filters, out var watchedTargets, out var isTagMode, out var resolveError))
        {
            WriteError(resolveError!);
            return ExitCodes.ValidationError;
        }

        var includeTarget = watchedTargets.Count > 1;
        ScrollingTablePollOutputWriter? tableWriter = _format == OutputFormat.Table
            ? new ScrollingTablePollOutputWriter(_outputWriter, isTagMode, _stripAnsi, includeTarget)
            : null;
        if (_format == OutputFormat.Csv)
        {
            CsvReadOutputWriter.WriteHeader(_outputWriter, flush: true);
        }

        var outputSync = new object();
        Task OnCycleAsync(Core.Polling.PollCycleEvent cycle)
        {
            if (cycle.Samples.Count == 0)
            {
                return Task.CompletedTask;
            }

            lock (outputSync)
            {
                switch (_format)
                {
                    case OutputFormat.Json:
                    case OutputFormat.Ndjson:
                        JsonReadOutputWriter.WriteSamplesNdjson(_outputWriter, cycle.Samples, flush: true);
                        break;
                    case OutputFormat.Csv:
                        CsvReadOutputWriter.WriteSamples(_outputWriter, cycle.Samples, includeHeader: false, flush: true);
                        break;
                    default:
                        tableWriter!.WriteSamples(cycle.Samples);
                        break;
                }
            }

            return Task.CompletedTask;
        }

        if (lineReader.IsInteractive)
        {
            _errorWriter.WriteLine("Watching live values... press Enter or Ctrl+C to stop.");
            _errorWriter.Flush();
        }

        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref _activeWatchCts, watchCts);
        var intervalOverride = intervalMs is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;

        // Strictly modal: ReadLineAsync is never active concurrently with streaming watch output (spec §8.2).
        var stopTask = Task.Run(async () =>
        {
            try
            {
                await lineReader.WaitForModalStopAsync(watchCts.Token).ConfigureAwait(false);
                if (!watchCts.IsCancellationRequested)
                {
                    await watchCts.CancelAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);

        try
        {
            await _host.RunWatchAsync(watchedTargets, intervalOverride, onChangeOnly, OnCycleAsync, watchCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (watchCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            Volatile.Write(ref _activeWatchCts, null);
            if (!watchCts.IsCancellationRequested)
            {
                await watchCts.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await stopTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _outputWriter.Flush();
        return ExitCodes.Success;
    }

    private bool TryResolveWatchTargets(
        List<string> filters,
        out List<(InteractiveTargetInfo Target, IReadOnlyList<Core.Polling.PollTagSpec> Tags)> result,
        out bool isTagMode,
        out string? error)
    {
        result = [];
        isTagMode = true;
        error = null;

        var grouped = new Dictionary<string, (InteractiveTargetInfo Target, List<Core.Polling.PollTagSpec> Tags)>(StringComparer.OrdinalIgnoreCase);

        void AddSpec(InteractiveTargetInfo target, Core.Polling.PollTagSpec spec)
        {
            if (!grouped.TryGetValue(target.Name, out var bucket))
            {
                bucket = (target, []);
                grouped[target.Name] = bucket;
            }

            if (!bucket.Tags.Any(existing =>
                string.Equals(existing.TagName, spec.TagName, StringComparison.OrdinalIgnoreCase)
                && existing.Address == spec.Address))
            {
                bucket.Tags.Add(spec);
            }
        }

        var allTags = _host.GetAllTags();
        if (filters.Count == 0)
        {
            var readable = allTags.Where(static t => t.Definition.Access != TagAccess.Wo).ToList();
            if (readable.Count == 0)
            {
                error = "No readable Tags loaded. Load a Tag Mapping CSV with 'load-tags <csv>' or pass a Modbus address such as 'watch HR:0'.";
                return false;
            }

            foreach (var entry in readable)
            {
                if (_host.TryFindTarget(entry.TargetName, out var target) && target is not null)
                {
                    AddSpec(target, Core.Polling.PollTagSpec.FromTagDefinition(entry.Definition, entry.TagName));
                }
            }
        }
        else
        {
            var sawRawAddress = false;
            var sawTag = false;

            foreach (var filter in filters)
            {
                var matches = allTags.Where(t => MatchesTagFilter(t, filter)).ToList();
                if (matches.Count > 0)
                {
                    var exactWo = matches.FirstOrDefault(t =>
                        string.Equals(t.TagName, filter, StringComparison.OrdinalIgnoreCase)
                        && t.Definition.Access == TagAccess.Wo);
                    if (exactWo is not null)
                    {
                        error = $"Tag '{exactWo.TagName}' has Access=WO (write-only) and cannot be watched.";
                        return false;
                    }

                    var readableMatches = matches.Where(static t => t.Definition.Access != TagAccess.Wo).ToList();
                    if (readableMatches.Count == 0)
                    {
                        error = $"All Tags matching '{filter}' have Access=WO (write-only) and cannot be watched.";
                        return false;
                    }

                    sawTag = true;
                    foreach (var entry in readableMatches)
                    {
                        if (_host.TryFindTarget(entry.TargetName, out var target) && target is not null)
                        {
                            AddSpec(target, Core.Polling.PollTagSpec.FromTagDefinition(entry.Definition, entry.TagName));
                        }
                    }

                    continue;
                }

                if (ModbusAddress.TryParse(filter, out var rawAddress, out _))
                {
                    if (!_host.AllowWatchIntervalOverride)
                    {
                        error = $"No polled Tag matched filter '{filter}'. In run -i mode, watch taps already-polled Tags only.";
                        return false;
                    }

                    var active = _host.ActiveTarget;
                    if (active is null)
                    {
                        error = "Not connected. Use 'connect <host> [port]' first.";
                        return false;
                    }

                    sawRawAddress = true;
                    var isBool = rawAddress.Area is ModbusArea.Coil or ModbusArea.DiscreteInput || rawAddress.BitIndex is not null;
                    AddSpec(
                        active,
                        new Core.Polling.PollTagSpec(
                            TagName: null,
                            rawAddress,
                            TagAccess.Ro,
                            isBool ? TagDataType.Bool : TagDataType.UInt16,
                            RegisterEndianness.Abcd,
                            LinearScale.Identity,
                            Units: null,
                            PollMultiplier: 1));
                    continue;
                }

                error = $"No Tag or valid Modbus address matched filter '{filter}'.";
                return false;
            }

            isTagMode = sawTag || !sawRawAddress;
        }

        if (grouped.Count == 0)
        {
            error = "No watchable targets found.";
            return false;
        }

        foreach (var bucket in grouped.Values)
        {
            result.Add((bucket.Target, bucket.Tags));
        }

        return true;
    }

    private int ExecuteHexToggle(IReadOnlyList<string> tokens)
    {
        if (!TryResolveToggle(tokens, _obs.HexDumpSwitch.IsEnabled, "hex", out var enabled, out var error))
        {
            WriteError(error!);
            return ExitCodes.ValidationError;
        }

        _obs.HexDumpSwitch.SetEnabled(enabled);
        _errorWriter.WriteLine($"Hex dump: {(enabled ? "on" : "off")}");
        _errorWriter.Flush();
        return ExitCodes.Success;
    }

    private int ExecuteVerboseToggle(IReadOnlyList<string> tokens)
    {
        var currentlyVerbose = _obs.ConsoleLevelSwitch.MinimumLevel == LogLevel.Debug;
        if (!TryResolveToggle(tokens, currentlyVerbose, "verbose", out var enabled, out var error))
        {
            WriteError(error!);
            return ExitCodes.ValidationError;
        }

        _obs.ConsoleLevelSwitch.SetLevel(enabled ? LogLevel.Debug : _verboseOffConsoleLevel);
        _obs.FileLevelSwitch.SetLevel(enabled ? LogLevel.Debug : _verboseOffFileLevel);
        _errorWriter.WriteLine($"Verbose: {(enabled ? "on" : "off")}");
        _errorWriter.Flush();
        return ExitCodes.Success;
    }

    private void WriteReadOutput(RawReadResult result)
    {
        switch (_format)
        {
            case OutputFormat.Table:
                TableReadOutputWriter.Write(_outputWriter, result, _stripAnsi);
                break;
            case OutputFormat.Json:
                JsonReadOutputWriter.WriteEnvelope(_outputWriter, result);
                break;
            case OutputFormat.Ndjson:
                JsonReadOutputWriter.WriteNdjson(_outputWriter, result);
                break;
            case OutputFormat.Csv:
                CsvReadOutputWriter.Write(_outputWriter, result);
                break;
            default:
                throw new InvalidOperationException($"Unsupported output format '{_format}'.");
        }
    }

    private static bool TryResolveToggle(
        IReadOnlyList<string> tokens,
        bool current,
        string name,
        out bool next,
        out string? error)
    {
        if (tokens.Count == 1)
        {
            next = !current;
            error = null;
            return true;
        }

        if (tokens.Count == 2)
        {
            switch (tokens[1].ToLowerInvariant())
            {
                case "on":
                    next = true;
                    error = null;
                    return true;
                case "off":
                    next = false;
                    error = null;
                    return true;
            }
        }

        next = current;
        error = $"Usage: {name} [on|off]";
        return false;
    }

    private static bool TryConsumeString(
        IReadOnlyList<string> tokens,
        ref int index,
        string optionName,
        out string? value,
        out string? error)
    {
        if (index + 1 >= tokens.Count)
        {
            value = null;
            error = $"Option '{optionName}' requires a value.";
            return false;
        }

        value = tokens[++index];
        error = null;
        return true;
    }

    private static bool TryConsumeInt(
        IReadOnlyList<string> tokens,
        ref int index,
        string optionName,
        out int value,
        out string? error)
    {
        if (!TryConsumeString(tokens, ref index, optionName, out var raw, out error))
        {
            value = 0;
            return false;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            error = $"Invalid integer '{raw}' for '{optionName}'.";
            return false;
        }

        error = null;
        return true;
    }

    internal static bool MatchesTagFilter(InteractiveTagEntry entry, string filter)
    {
        if (filter.Contains('*') || filter.Contains('?'))
        {
            return MatchesWildcard(entry.TagName, filter)
                || MatchesWildcard(entry.Definition.BaseTagName, filter)
                || MatchesWildcard(entry.Definition.Address.ToString(), filter)
                || MatchesWildcard(entry.TargetName, filter);
        }

        return entry.TagName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || entry.Definition.BaseTagName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || entry.Definition.Address.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)
            || entry.TargetName.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesWildcard(string text, string pattern)
    {
        var t = 0;
        var p = 0;
        var star = -1;
        var match = 0;

        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                t++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                match = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++match;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    private sealed record TagListDto(
        string Tag,
        string Target,
        string Address,
        string Access,
        string DataType,
        string? Units,
        string? Value,
        string? Quality);

    private int ExecuteHelp(IReadOnlyList<string> tokens)
    {
        if (tokens.Count > 1)
        {
            var topic = tokens[1].ToLowerInvariant();
            var detail = topic switch
            {
                "read" => "read <TagName> | read <Address> [--target <name>] [--type ...] [--endian ...] [--count ...] [--scale-mult ...] [--scale-offset ...]",
                "write" when _host.AllowRawWrites => "write <TagName> <value> [--raw] [--verify] [--verify-delay-ms <ms>] [--verify-retries <N>] [--yes|-y|--force]\nwrite <Address> <v1> [v2 ...] [--fc ...] [--type ...] [--endian ...] [--and-mask ...] [--or-mask ...] [--force-multiple-writes] ...",
                "write" => "write <TagName> <value> [--raw] [--verify] [--verify-delay-ms <ms>] [--verify-retries <N>] [--yes|-y|--force]   (mapped Tags only)",
                "watch" when _host.AllowWatchIntervalOverride => "watch [filter...] [--on-change] [--interval-ms <ms>]   (Enter or Ctrl+C stops)",
                "watch" => "watch [filter...] [--on-change]   (taps running background poller; Enter or Ctrl+C stops)",
                "tags" => "tags [filter]   (list loaded Tags)",
                "status" => "status   (show Connections, Unit ID, Online/Offline, read_only, last RTT/error)",
                "target" => "target [name]   (display or select active Target Server)",
                "hex" => "hex [on|off]   (toggle --hex-dump wire tracing to stderr/log)",
                "verbose" => "verbose [on|off]   (toggle Debug logging vs startup level)",
                "connect" when _host.AllowConnectionMutation => "connect <host> [port] [--unit-id <id>] [--timeout-ms <ms>] [--connect-timeout-ms <ms>] [--client-ip <ip>] [--client-port <port>] [--inter-frame-delay-ms <ms>] [--read-only] [--tags <csv>]",
                "disconnect" when _host.AllowConnectionMutation => "disconnect   (close all active Connections)",
                "load-tags" when _host.AllowConnectionMutation => "load-tags <csv-path>   (load a Tag Mapping CSV)",
                "help" => "help [command]",
                "exit" or "quit" => "exit | quit   (gracefully exit the shell)",
                _ => null,
            };

            if (detail is null)
            {
                WriteError($"No help available for '{tokens[1]}'.");
                return ExitCodes.ValidationError;
            }

            _outputWriter.WriteLine(detail);
            _outputWriter.Flush();
            return ExitCodes.Success;
        }

        _outputWriter.WriteLine("Shared commands:");
        _outputWriter.WriteLine("  read        Read a mapped Tag or raw Modbus address");
        _outputWriter.WriteLine(_host.AllowRawWrites
            ? "  write       Write a mapped Tag or raw address (requires [y/N] or --yes)"
            : "  write       Write a mapped Tag (requires [y/N] or --yes)");
        _outputWriter.WriteLine("  watch       Modally stream live values until Enter or Ctrl+C");
        _outputWriter.WriteLine("  tags        List loaded Tags matching an optional filter");
        _outputWriter.WriteLine("  status      Show Connections, endpoints, Unit IDs, and safety state");
        _outputWriter.WriteLine("  target      Display or select the active Target Server");
        _outputWriter.WriteLine("  hex         Toggle wire hex dump tracing [on|off]");
        _outputWriter.WriteLine("  verbose     Toggle Debug logging [on|off]");
        _outputWriter.WriteLine("  help        Show help for all commands or a single command");
        _outputWriter.WriteLine("  exit|quit   Exit the interactive shell");

        if (_host.AllowConnectionMutation)
        {
            _outputWriter.WriteLine("Standalone repl commands:");
            _outputWriter.WriteLine("  connect     Connect to a Modbus TCP server");
            _outputWriter.WriteLine("  disconnect  Disconnect from all active servers");
            _outputWriter.WriteLine("  load-tags   Load a Tag Mapping CSV");
        }

        _outputWriter.WriteLine("Diagnostics (--hex-dump, --verbose) always write to stderr.");
        _outputWriter.Flush();
        return ExitCodes.Success;
    }

    private int ExecuteStatus()
    {
        var targets = _host.GetTargets();
        var activeName = _host.ActiveTarget?.Name;
        var extraStatus = _host.GetExtraStatus();

        if (targets.Count == 0 && extraStatus.Count == 0)
        {
            _outputWriter.WriteLine($"No active connections. global_read_only={(_host.IsGlobalReadOnly ? "true" : "false")}");
            _outputWriter.Flush();
            return ExitCodes.Success;
        }

        foreach (var (key, value) in extraStatus)
        {
            _outputWriter.WriteLine($"{key}: {value}");
        }

        if (targets.Count > 0)
        {
            var console = CreateTableConsole();
            var table = new Table
            {
                Border = _stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
            };
            table.AddColumn("Target");
            table.AddColumn("Endpoint");
            table.AddColumn("UID");
            table.AddColumn("State");
            table.AddColumn("ReadOnly");
            table.AddColumn("Last RTT");
            table.AddColumn("Last Error");

            foreach (var t in targets)
            {
                var label = string.Equals(t.Name, activeName, StringComparison.OrdinalIgnoreCase)
                    ? $"* {t.Name}"
                    : t.Name;
                var stateText = t.IsOnline ? "Connected" : "Offline";
                var roText = (_host.IsGlobalReadOnly || t.IsReadOnly) ? "true" : "false";
                var rttText = t.LastRtt is { } rtt
                    ? $"{rtt.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}ms"
                    : "-";
                var errText = t.LastError ?? "-";

                table.AddRow(
                    Markup.Escape(label),
                    Markup.Escape(t.EndpointDisplay),
                    Markup.Escape(t.UnitId.ToString(CultureInfo.InvariantCulture)),
                    Markup.Escape(stateText),
                    Markup.Escape(roText),
                    Markup.Escape(rttText),
                    Markup.Escape(errText));
            }

            console.Write(table);
        }

        _outputWriter.Flush();
        return ExitCodes.Success;
    }

    private int ExecuteTarget(IReadOnlyList<string> tokens)
    {
        var targets = _host.GetTargets();
        if (tokens.Count == 1)
        {
            if (targets.Count == 0)
            {
                _outputWriter.WriteLine("No targets configured.");
                _outputWriter.Flush();
                return ExitCodes.Success;
            }

            var activeName = _host.ActiveTarget?.Name;
            foreach (var t in targets)
            {
                var marker = string.Equals(t.Name, activeName, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
                var ro = (_host.IsGlobalReadOnly || t.IsReadOnly) ? " [RO]" : string.Empty;
                var state = t.IsOnline ? "Connected" : "Offline";
                _outputWriter.WriteLine($"{marker} {t.Name} ({t.EndpointDisplay} uid={t.UnitId.ToString(CultureInfo.InvariantCulture)}, {state}){ro}");
            }

            _outputWriter.Flush();
            return ExitCodes.Success;
        }

        if (tokens.Count > 2)
        {
            WriteError("Usage: target [name]");
            return ExitCodes.ValidationError;
        }

        if (!_host.TrySelectTarget(tokens[1], out var selected, out var error) || selected is null)
        {
            WriteError(error ?? $"Target Server '{tokens[1]}' not found.");
            return ExitCodes.ValidationError;
        }

        var roSuffix = (_host.IsGlobalReadOnly || selected.IsReadOnly) ? " [RO]" : string.Empty;
        _outputWriter.WriteLine($"Active target: {selected.Name} ({selected.EndpointDisplay} uid={selected.UnitId.ToString(CultureInfo.InvariantCulture)}){roSuffix}");
        _outputWriter.Flush();
        return ExitCodes.Success;
    }

    private IAnsiConsole CreateTableConsole()
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(_outputWriter),
            Ansi = _stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = _stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = InteractionSupport.No,
        });
        if (_stripAnsi && console.Profile.Width < 120)
        {
            console.Profile.Width = 120;
        }

        return console;
    }

    private void WriteError(string message)
    {
        _errorWriter.WriteLine($"Error: {_obs.Redactor.Redact(message)}");
        _errorWriter.Flush();
    }
}
