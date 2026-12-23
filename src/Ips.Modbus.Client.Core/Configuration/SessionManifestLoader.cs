using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Strict JSONC Session Manifest loader with 3-tier inheritance, collect-all validation,
/// manifest-relative CSV resolution, cross-server checks, and canonical SHA-256 digesting
/// (spec §2.1, §4.2, §5.1, §5.5, §6.1).
/// </summary>
public static class SessionManifestLoader
{
    private const string SupportedSchemaVersion = "1.0";

    private static readonly HashSet<string> RootProperties = new(StringComparer.Ordinal)
    {
        "schema_version",
        "session_name",
        "file_logging",
        "file_logging_max_file_size_mb",
        "file_logging_max_files",
        "defaults",
        "target_servers",
    };

    private static readonly HashSet<string> SessionOnlyProperties = new(StringComparer.Ordinal)
    {
        "file_logging",
        "file_logging_max_file_size_mb",
        "file_logging_max_files",
    };

    private static readonly HashSet<string> DefaultsProperties = new(StringComparer.Ordinal)
    {
        "client_ip",
        "client_port",
        "server_port",
        "poll_period_ms",
        "poll_timeout_ms",
        "poll_retries",
        "connect_timeout_ms",
        "reconnect_delay_ms",
        "inter_frame_delay_ms",
        "coalesce_max_gap",
        "max_registers_per_read",
        "max_coils_per_read",
        "read_only",
        "force_multiple_writes",
        "enable_tag_history",
        "share_connection",
    };

    private static readonly HashSet<string> ServerProperties = new(
        [
            "enabled",
            "name",
            "protocol",
            "server_ip",
            "server_protocol_address_id",
            "tag_prefix",
            "tag_mapping_csv",
            .. DefaultsProperties,
        ],
        StringComparer.Ordinal);

    public static SessionManifestLoadResult LoadFromFile(string manifestPath)
    {
        if (!ConfigurationParsingHelpers.TryReadStrictUtf8File(manifestPath, "Session Manifest", out var fullPath, out var content, out var error))
        {
            return new SessionManifestLoadResult(
                fullPath,
                Manifest: null,
                EnabledTargetServerCount: 0,
                TagsLoadedCount: 0,
                [error!]);
        }

        return LoadFromJsonc(content!, fullPath);
    }

    public static SessionManifestLoadResult LoadFromJsonc(string jsoncContent, string manifestPath)
    {
        ArgumentNullException.ThrowIfNull(jsoncContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);

        var fullPath = Path.GetFullPath(manifestPath);
        var manifestDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        var errors = new List<ValidationError>();

        var utf8Bytes = Encoding.UTF8.GetBytes(jsoncContent);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Bytes, IpsJsoncOptions.DocumentOptions);
        }
        catch (JsonException ex)
        {
            var line = ex.LineNumber.HasValue ? (int)ex.LineNumber.Value + 1 : (int?)null;
            errors.Add(new ValidationError(fullPath, line, Column: null, Value: null, $"Invalid JSONC syntax: {ex.Message}"));
            return new SessionManifestLoadResult(fullPath, null, 0, 0, errors);
        }

        using (document)
        {
            var propertyLines = JsoncLineIndexer.IndexPropertyLines(utf8Bytes);
            var (canonicalJson, manifestSha256) = BuildCanonicalJsonAndHash(document);

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add(new ValidationError(fullPath, Line: 1, Column: null, Value: root.ValueKind.ToString(), "Session Manifest root must be a JSON object."));
                return new SessionManifestLoadResult(fullPath, null, 0, 0, errors);
            }

            JsoncLineIndexer.ValidateAllowedAndDuplicateProperties(root, "$", RootProperties, propertyLines, fullPath, errors);

            // Root properties
            var schemaVersion = JsoncLineIndexer.ReadRequiredString(root, "$", "schema_version", propertyLines, fullPath, errors, out var hasSchemaVersion);
            if (hasSchemaVersion && !string.Equals(schemaVersion, SupportedSchemaVersion, StringComparison.Ordinal))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.schema_version", "schema_version", schemaVersion, propertyLines, $"Unsupported schema_version '{schemaVersion}'. Expected '{SupportedSchemaVersion}'."));
            }

            var sessionNameRaw = JsoncLineIndexer.ReadRequiredString(root, "$", "session_name", propertyLines, fullPath, errors, out var hasSessionName);
            var sessionName = sessionNameRaw?.Trim() ?? string.Empty;
            if (hasSessionName && string.IsNullOrEmpty(sessionName))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.session_name", "session_name", sessionNameRaw, propertyLines, "session_name cannot be empty or whitespace."));
            }

            var fileLogging = JsoncLineIndexer.ReadOptionalBool(root, "$", "file_logging", TargetServerDefaults.FileLogging, propertyLines, fullPath, errors);
            var fileLoggingMaxMb = JsoncLineIndexer.ReadOptionalIntInRange(root, "$", "file_logging_max_file_size_mb", TargetServerDefaults.FileLoggingMaxFileSizeMb, 1, int.MaxValue, propertyLines, fullPath, errors);
            var fileLoggingMaxFiles = JsoncLineIndexer.ReadOptionalIntInRange(root, "$", "file_logging_max_files", TargetServerDefaults.FileLoggingMaxFiles, 1, int.MaxValue, propertyLines, fullPath, errors);

            // Defaults (tier 2)
            var defaults = new InheritableSettings();
            if (root.TryGetProperty("defaults", out var defaultsElement))
            {
                if (defaultsElement.ValueKind != JsonValueKind.Object)
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.defaults", "defaults", defaultsElement.GetRawText(), propertyLines, "defaults must be a JSON object."));
                }
                else
                {
                    JsoncLineIndexer.ValidateAllowedAndDuplicateProperties(defaultsElement, "$.defaults", DefaultsProperties, propertyLines, fullPath, errors, SessionOnlyProperties, "Property '{0}' is session-scoped only and cannot be set inside '{1}'.");
                    ReadInheritableSettings(defaultsElement, "$.defaults", defaults, propertyLines, fullPath, errors);
                }
            }

            // Target Servers
            var allServers = new List<TargetServerConfig>();
            var serverLines = new List<int>();
            var seenServerNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var enabledCount = 0;

            if (!root.TryGetProperty("target_servers", out var serversElement))
            {
                errors.Add(new ValidationError(fullPath, Line: 1, Column: "target_servers", Value: null, "Missing required property 'target_servers'."));
            }
            else if (serversElement.ValueKind != JsonValueKind.Array)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.target_servers", "target_servers", serversElement.GetRawText(), propertyLines, "target_servers must be a JSON array."));
            }
            else
            {
                var idx = 0;
                foreach (var entry in serversElement.EnumerateArray())
                {
                    var path = $"$.target_servers[{idx}]";
                    var server = ParseTargetServer(
                        entry,
                        path,
                        idx,
                        defaults,
                        manifestDir,
                        propertyLines,
                        fullPath,
                        seenServerNames,
                        errors);

                    if (server is not null)
                    {
                        allServers.Add(server);
                        serverLines.Add(JsoncLineIndexer.GetLine(propertyLines, $"{path}.name") ?? JsoncLineIndexer.GetLine(propertyLines, path) ?? 1);
                        if (server.Enabled)
                        {
                            enabledCount++;
                        }
                    }

                    idx++;
                }

                if (enabledCount == 0)
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.target_servers", "target_servers", null, propertyLines, "target_servers must contain at least one enabled (enabled: true) Target Server."));
                }
            }

            // Enabled-only CSV loading & cross-server checks
            var enabledServers = new List<TargetServerConfig>();
            var enabledServerLines = new Dictionary<TargetServerConfig, int>(ReferenceEqualityComparer.Instance);
            var enabledTags = new List<ResolvedTag>();
            var seenEffectiveTags = new Dictionary<string, (string ServerName, string File, int Line)>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < allServers.Count; i++)
            {
                var server = allServers[i];
                if (!server.Enabled)
                {
                    continue;
                }

                var serverLine = serverLines[i];

                if (server.Protocol != ProtocolKind.ModbusTcp)
                {
                    errors.Add(new ValidationError(
                        fullPath,
                        serverLine,
                        "protocol",
                        ConfigurationParsingHelpers.FormatProtocol(server.Protocol),
                        $"Target Server '{server.Name}': protocol '{ConfigurationParsingHelpers.FormatProtocol(server.Protocol)}' is not yet supported in v1 (only ModbusTCP is supported)."));
                }

                if (server.ClientIp is not null
                    && TryParseStrictIpLiteral(server.ServerIp, out var serverIpLiteral)
                    && server.ClientIp.AddressFamily != serverIpLiteral.AddressFamily)
                {
                    errors.Add(new ValidationError(
                        fullPath,
                        serverLine,
                        "client_ip",
                        server.ClientIp.ToString(),
                        $"Target Server '{server.Name}': client_ip address family ({server.ClientIp.AddressFamily}) does not match server_ip '{server.ServerIp}' ({serverIpLiteral.AddressFamily})."));
                }

                var serverTags = new List<ResolvedTag>();
                if (!string.IsNullOrEmpty(server.ResolvedTagMappingCsvPath))
                {
                    var csvResult = TagMappingCsvParser.LoadFromFile(server.ResolvedTagMappingCsvPath, server.Protocol);
                    if (csvResult.Errors.Count > 0)
                    {
                        errors.AddRange(csvResult.Errors);
                    }

                    foreach (var def in csvResult.Tags)
                    {
                        var effectiveTagName = (server.TagPrefix ?? string.Empty) + def.BaseTagName;
                        var resolvedTag = new ResolvedTag(effectiveTagName, def, server);
                        if (seenEffectiveTags.TryGetValue(effectiveTagName, out var existing))
                        {
                            errors.Add(new ValidationError(
                                def.SourceFile,
                                def.SourceLine,
                                TagMappingCsvParser.ColTagName,
                                effectiveTagName,
                                $"Effective Tag Name '{effectiveTagName}' must be unique across all enabled Target Servers (conflicts with '{existing.ServerName}' in '{existing.File}' line {existing.Line})."));
                        }
                        else
                        {
                            seenEffectiveTags[effectiveTagName] = (server.Name, def.SourceFile, def.SourceLine);
                            serverTags.Add(resolvedTag);
                            enabledTags.Add(resolvedTag);
                        }
                    }
                }

                var finalized = server with { Tags = serverTags };
                // Rebind ResolvedTag.TargetServer to the finalized instance containing its Tag list.
                for (var t = 0; t < serverTags.Count; t++)
                {
                    serverTags[t] = serverTags[t] with { TargetServer = finalized };
                }

                for (var t = enabledTags.Count - serverTags.Count; t < enabledTags.Count; t++)
                {
                    enabledTags[t] = enabledTags[t] with { TargetServer = finalized };
                }

                allServers[i] = finalized;
                enabledServers.Add(finalized);
                enabledServerLines[finalized] = serverLine;
            }

            ValidateConnectionSharingAndPinnedPorts(enabledServers, enabledServerLines, fullPath, errors);

            if (errors.Count > 0)
            {
                return new SessionManifestLoadResult(fullPath, null, enabledServers.Count, enabledTags.Count, errors);
            }

            var manifest = new SessionManifest(
                schemaVersion!,
                sessionName,
                fileLogging,
                fileLoggingMaxMb,
                fileLoggingMaxFiles,
                allServers,
                enabledServers,
                enabledTags,
                fullPath,
                canonicalJson,
                manifestSha256);

            return new SessionManifestLoadResult(fullPath, manifest, enabledServers.Count, enabledTags.Count, []);
        }
    }

    private static TargetServerConfig? ParseTargetServer(
        JsonElement entry,
        string path,
        int index,
        InheritableSettings defaults,
        string manifestDir,
        Dictionary<string, int> propertyLines,
        string fullPath,
        Dictionary<string, int> seenServerNames,
        List<ValidationError> errors)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, path, $"target_servers[{index}]", entry.GetRawText(), propertyLines, "Each target_servers entry must be a JSON object."));
            return null;
        }

        JsoncLineIndexer.ValidateAllowedAndDuplicateProperties(entry, path, ServerProperties, propertyLines, fullPath, errors, SessionOnlyProperties, "Property '{0}' is session-scoped only and cannot be set inside '{1}'.");

        var enabled = JsoncLineIndexer.ReadOptionalBool(entry, path, "enabled", true, propertyLines, fullPath, errors);

        var nameRaw = JsoncLineIndexer.ReadRequiredString(entry, path, "name", propertyLines, fullPath, errors, out var hasName);
        var name = nameRaw?.Trim() ?? string.Empty;
        if (hasName)
        {
            if (string.IsNullOrEmpty(name))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{path}.name", "name", nameRaw, propertyLines, "Target Server name cannot be empty or whitespace."));
            }
            else if (seenServerNames.TryGetValue(name, out var firstIndex))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{path}.name", "name", name, propertyLines, $"Duplicate Target Server name '{name}' (case-insensitive match with target_servers[{firstIndex}])."));
            }
            else
            {
                seenServerNames[name] = index;
            }
        }

        var protocolRaw = JsoncLineIndexer.ReadRequiredString(entry, path, "protocol", propertyLines, fullPath, errors, out var hasProtocol);
        ProtocolKind protocol = ProtocolKind.ModbusTcp;
        if (hasProtocol && !ConfigurationParsingHelpers.TryParseProtocol(protocolRaw, out protocol))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{path}.protocol", "protocol", protocolRaw, propertyLines, $"Invalid protocol '{protocolRaw}'. Expected ModbusTCP, ModbusRTU, or ModbusUDP."));
        }

        var serverIpRaw = JsoncLineIndexer.ReadRequiredString(entry, path, "server_ip", propertyLines, fullPath, errors, out var hasServerIp);
        var serverIp = serverIpRaw?.Trim() ?? string.Empty;
        if (hasServerIp)
        {
            if (string.IsNullOrEmpty(serverIp)
                || ConfigurationParsingHelpers.ContainsWhitespaceOrControl(serverIp)
                || Uri.CheckHostName(serverIp) == UriHostNameType.Unknown)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{path}.server_ip", "server_ip", serverIpRaw, propertyLines, $"Invalid server_ip '{serverIpRaw}'. Expected an IPv4/IPv6 literal or valid DNS hostname."));
            }
        }

        var unitIdInt = JsoncLineIndexer.ReadRequiredIntInRange(entry, path, "server_protocol_address_id", 0, 255, propertyLines, fullPath, errors, out _);

        string? tagPrefix = null;
        if (entry.TryGetProperty("tag_prefix", out var prefixEl))
        {
            if (prefixEl.ValueKind == JsonValueKind.Null)
            {
                tagPrefix = null;
            }
            else if (prefixEl.ValueKind != JsonValueKind.String)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{path}.tag_prefix", "tag_prefix", prefixEl.GetRawText(), propertyLines, "tag_prefix must be a string or null."));
            }
            else
            {
                var rawPrefix = prefixEl.GetString() ?? string.Empty;
                if (rawPrefix.Length > 0 && ConfigurationParsingHelpers.ContainsWhitespaceOrControl(rawPrefix))
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{path}.tag_prefix", "tag_prefix", rawPrefix, propertyLines, $"tag_prefix '{rawPrefix}' cannot contain whitespace or control characters."));
                }
                else
                {
                    tagPrefix = rawPrefix.Length == 0 ? null : rawPrefix;
                }
            }
        }

        var rawCsvPath = JsoncLineIndexer.ReadRequiredString(entry, path, "tag_mapping_csv", propertyLines, fullPath, errors, out var hasCsvPath);
        var resolvedCsvPath = string.Empty;
        if (hasCsvPath)
        {
            if (string.IsNullOrWhiteSpace(rawCsvPath))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{path}.tag_mapping_csv", "tag_mapping_csv", rawCsvPath, propertyLines, "tag_mapping_csv cannot be empty or whitespace."));
            }
            else
            {
                resolvedCsvPath = JsoncLineIndexer.ResolveRelativePath(manifestDir, rawCsvPath.Trim());
            }
        }

        var localSettings = new InheritableSettings();
        ReadInheritableSettings(entry, path, localSettings, propertyLines, fullPath, errors);

        var clientIp = localSettings.HasClientIp ? localSettings.ClientIp : defaults.ClientIp;
        var clientPort = localSettings.HasClientPort ? localSettings.ClientPort : defaults.ClientPort;
        var serverPort = localSettings.ServerPort ?? defaults.ServerPort ?? TargetServerDefaults.ServerPort;
        var pollPeriodMs = localSettings.PollPeriodMs ?? defaults.PollPeriodMs ?? TargetServerDefaults.PollPeriodMs;
        var pollTimeoutMs = localSettings.PollTimeoutMs ?? defaults.PollTimeoutMs ?? TargetServerDefaults.PollTimeoutMs;
        var pollRetries = localSettings.PollRetries ?? defaults.PollRetries ?? TargetServerDefaults.PollRetries;
        var connectTimeoutMs = localSettings.ConnectTimeoutMs ?? defaults.ConnectTimeoutMs ?? TargetServerDefaults.ConnectTimeoutMs;
        var reconnectDelayMs = localSettings.ReconnectDelayMs ?? defaults.ReconnectDelayMs ?? TargetServerDefaults.ReconnectDelayMs;
        var interFrameDelayMs = localSettings.InterFrameDelayMs ?? defaults.InterFrameDelayMs ?? TargetServerDefaults.InterFrameDelayMs;
        var coalesceMaxGap = localSettings.CoalesceMaxGap ?? defaults.CoalesceMaxGap ?? TargetServerDefaults.CoalesceMaxGap;
        var maxRegistersPerRead = localSettings.MaxRegistersPerRead ?? defaults.MaxRegistersPerRead ?? TargetServerDefaults.MaxRegistersPerRead;
        var maxCoilsPerRead = localSettings.MaxCoilsPerRead ?? defaults.MaxCoilsPerRead ?? TargetServerDefaults.MaxCoilsPerRead;
        var readOnly = localSettings.ReadOnly ?? defaults.ReadOnly ?? TargetServerDefaults.ReadOnly;
        var forceMultipleWrites = localSettings.ForceMultipleWrites ?? defaults.ForceMultipleWrites ?? TargetServerDefaults.ForceMultipleWrites;
        var enableTagHistory = localSettings.EnableTagHistory ?? defaults.EnableTagHistory ?? TargetServerDefaults.EnableTagHistory;
        var shareConnection = localSettings.ShareConnection ?? defaults.ShareConnection ?? TargetServerDefaults.ShareConnection;

        return new TargetServerConfig(
            enabled,
            name,
            protocol,
            serverIp,
            serverPort,
            (byte)Math.Clamp(unitIdInt, 0, 255),
            clientIp,
            clientPort,
            pollPeriodMs,
            pollTimeoutMs,
            pollRetries,
            connectTimeoutMs,
            reconnectDelayMs,
            interFrameDelayMs,
            coalesceMaxGap,
            maxRegistersPerRead,
            maxCoilsPerRead,
            readOnly,
            forceMultipleWrites,
            enableTagHistory,
            shareConnection,
            tagPrefix,
            rawCsvPath?.Trim() ?? string.Empty,
            resolvedCsvPath,
            []);
    }

    private static void ReadInheritableSettings(
        JsonElement obj,
        string objectPath,
        InheritableSettings target,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        if (obj.TryGetProperty("client_ip", out var clientIpEl))
        {
            target.HasClientIp = true;
            if (clientIpEl.ValueKind == JsonValueKind.Null)
            {
                target.ClientIp = null;
            }
            else if (clientIpEl.ValueKind != JsonValueKind.String)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{objectPath}.client_ip", "client_ip", clientIpEl.GetRawText(), propertyLines, "client_ip must be an IPv4/IPv6 literal string or null."));
            }
            else
            {
                var raw = clientIpEl.GetString() ?? string.Empty;
                if (!TryParseStrictIpLiteral(raw.Trim(), out var parsedIp))
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{objectPath}.client_ip", "client_ip", raw, propertyLines, $"Invalid client_ip '{raw}'. Must be an IPv4 or IPv6 literal address (not a hostname)."));
                }
                else
                {
                    target.ClientIp = parsedIp;
                }
            }
        }

        if (obj.TryGetProperty("client_port", out var clientPortEl))
        {
            target.HasClientPort = true;
            if (clientPortEl.ValueKind == JsonValueKind.Null)
            {
                target.ClientPort = null;
            }
            else if (JsoncLineIndexer.TryReadInt32(clientPortEl, out var portVal))
            {
                if (portVal is < 1 or > 65535)
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{objectPath}.client_port", "client_port", portVal.ToString(CultureInfo.InvariantCulture), propertyLines, $"client_port {portVal} must be between 1 and 65535."));
                }
                else
                {
                    target.ClientPort = portVal;
                }
            }
            else
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{objectPath}.client_port", "client_port", clientPortEl.GetRawText(), propertyLines, "client_port must be an integer (1..65535) or null."));
            }
        }

        target.ServerPort = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "server_port", 1, 65535, propertyLines, fullPath, errors);
        target.PollPeriodMs = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "poll_period_ms", 1, int.MaxValue, propertyLines, fullPath, errors);
        target.PollTimeoutMs = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "poll_timeout_ms", 1, int.MaxValue, propertyLines, fullPath, errors);
        target.PollRetries = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "poll_retries", 0, int.MaxValue, propertyLines, fullPath, errors);
        target.ConnectTimeoutMs = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "connect_timeout_ms", 1, int.MaxValue, propertyLines, fullPath, errors);
        target.ReconnectDelayMs = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "reconnect_delay_ms", 0, int.MaxValue, propertyLines, fullPath, errors);
        target.InterFrameDelayMs = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "inter_frame_delay_ms", 0, int.MaxValue, propertyLines, fullPath, errors);
        target.CoalesceMaxGap = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "coalesce_max_gap", 0, int.MaxValue, propertyLines, fullPath, errors);
        target.MaxRegistersPerRead = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "max_registers_per_read", 1, 125, propertyLines, fullPath, errors);
        target.MaxCoilsPerRead = JsoncLineIndexer.ReadNullableIntInRange(obj, objectPath, "max_coils_per_read", 1, 2000, propertyLines, fullPath, errors);
        target.ReadOnly = JsoncLineIndexer.ReadNullableBool(obj, objectPath, "read_only", propertyLines, fullPath, errors);
        target.ForceMultipleWrites = JsoncLineIndexer.ReadNullableBool(obj, objectPath, "force_multiple_writes", propertyLines, fullPath, errors);
        target.EnableTagHistory = JsoncLineIndexer.ReadNullableBool(obj, objectPath, "enable_tag_history", propertyLines, fullPath, errors);
        target.ShareConnection = JsoncLineIndexer.ReadNullableBool(obj, objectPath, "share_connection", propertyLines, fullPath, errors);
    }

    private static void ValidateConnectionSharingAndPinnedPorts(
        IReadOnlyList<TargetServerConfig> enabledServers,
        Dictionary<TargetServerConfig, int> serverLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var byEndpoint = enabledServers.GroupBy(static s => s.GetConnectionEndpointKey());

        foreach (var group in byEndpoint)
        {
            var members = group.ToList();
            if (members.Count < 2)
            {
                continue;
            }

            var endpoint = group.Key;
            var hasPinnedPort = endpoint.ClientPort is not null;
            var anyUnshared = members.Any(static m => !m.ShareConnection);

            if (hasPinnedPort && anyUnshared)
            {
                foreach (var member in members.Where(static m => !m.ShareConnection))
                {
                    errors.Add(new ValidationError(
                        fullPath,
                        serverLines.GetValueOrDefault(member, 1),
                        "client_port",
                        endpoint.ClientPort!.Value.ToString(CultureInfo.InvariantCulture),
                        $"Target Server '{member.Name}' pins the same endpoint ({endpoint.ClientIp}:{endpoint.ClientPort} -> {endpoint.NormalizedServerHost}:{endpoint.ServerPort}) as another enabled Target Server without share_connection: true."));
                }
            }

            var sharedMembers = members.Where(static m => m.ShareConnection).ToList();
            if (sharedMembers.Count < 2)
            {
                continue;
            }

            var anchor = sharedMembers[0];
            var seenUnitIds = new Dictionary<byte, string> { [anchor.UnitId] = anchor.Name };
            for (var i = 1; i < sharedMembers.Count; i++)
            {
                var current = sharedMembers[i];
                var currentLine = serverLines.GetValueOrDefault(current, 1);

                if (seenUnitIds.TryGetValue(current.UnitId, out var existingServer))
                {
                    errors.Add(new ValidationError(
                        fullPath,
                        currentLine,
                        "server_protocol_address_id",
                        current.UnitId.ToString(CultureInfo.InvariantCulture),
                        $"Shared Connection group for '{endpoint.NormalizedServerHost}:{endpoint.ServerPort}' has duplicate Unit ID {current.UnitId} ('{current.Name}' and '{existingServer}')."));
                }
                else
                {
                    seenUnitIds[current.UnitId] = current.Name;
                }

                if (current.ConnectTimeoutMs != anchor.ConnectTimeoutMs)
                {
                    errors.Add(new ValidationError(
                        fullPath,
                        currentLine,
                        "connect_timeout_ms",
                        current.ConnectTimeoutMs.ToString(CultureInfo.InvariantCulture),
                        $"Shared Connection group member '{current.Name}' has connect_timeout_ms={current.ConnectTimeoutMs}, which must match '{anchor.Name}' ({anchor.ConnectTimeoutMs})."));
                }

                if (current.ReconnectDelayMs != anchor.ReconnectDelayMs)
                {
                    errors.Add(new ValidationError(
                        fullPath,
                        currentLine,
                        "reconnect_delay_ms",
                        current.ReconnectDelayMs.ToString(CultureInfo.InvariantCulture),
                        $"Shared Connection group member '{current.Name}' has reconnect_delay_ms={current.ReconnectDelayMs}, which must match '{anchor.Name}' ({anchor.ReconnectDelayMs})."));
                }

                if (current.InterFrameDelayMs != anchor.InterFrameDelayMs)
                {
                    errors.Add(new ValidationError(
                        fullPath,
                        currentLine,
                        "inter_frame_delay_ms",
                        current.InterFrameDelayMs.ToString(CultureInfo.InvariantCulture),
                        $"Shared Connection group member '{current.Name}' has inter_frame_delay_ms={current.InterFrameDelayMs}, which must match '{anchor.Name}' ({anchor.InterFrameDelayMs})."));
                }
            }
        }
    }

    private static bool TryParseStrictIpLiteral(string text, out IPAddress ipAddress)
    {
        ipAddress = IPAddress.None;
        if (string.IsNullOrEmpty(text) || (!text.Contains('.') && !text.Contains(':')))
        {
            return false;
        }

        return IPAddress.TryParse(text, out ipAddress!);
    }

    private static (string CanonicalJson, string Sha256Hex) BuildCanonicalJsonAndHash(JsonDocument document)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            document.WriteTo(writer);
        }

        var bytes = buffer.WrittenSpan;
        var hash = SHA256.HashData(bytes);
        var shaHex = Convert.ToHexString(hash).ToLowerInvariant();
        var canonicalJson = Encoding.UTF8.GetString(bytes);
        return (canonicalJson, shaHex);
    }

    private sealed class InheritableSettings
    {
        public bool HasClientIp { get; set; }
        public IPAddress? ClientIp { get; set; }
        public bool HasClientPort { get; set; }
        public int? ClientPort { get; set; }
        public int? ServerPort { get; set; }
        public int? PollPeriodMs { get; set; }
        public int? PollTimeoutMs { get; set; }
        public int? PollRetries { get; set; }
        public int? ConnectTimeoutMs { get; set; }
        public int? ReconnectDelayMs { get; set; }
        public int? InterFrameDelayMs { get; set; }
        public int? CoalesceMaxGap { get; set; }
        public int? MaxRegistersPerRead { get; set; }
        public int? MaxCoilsPerRead { get; set; }
        public bool? ReadOnly { get; set; }
        public bool? ForceMultipleWrites { get; set; }
        public bool? EnableTagHistory { get; set; }
        public bool? ShareConnection { get; set; }
    }
}
