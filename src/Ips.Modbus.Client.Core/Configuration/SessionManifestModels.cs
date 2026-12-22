using System.Net;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Built-in default values for Session Manifest and Target Server properties (spec §5.1).
/// </summary>
public static class TargetServerDefaults
{
    public const int ServerPort = 502;
    public const int PollPeriodMs = 1000;
    public const int PollTimeoutMs = 500;
    public const int PollRetries = 3;
    public const int ConnectTimeoutMs = 3000;
    public const int ReconnectDelayMs = 5000;
    public const int InterFrameDelayMs = 0;
    public const int CoalesceMaxGap = 10;
    public const int MaxRegistersPerRead = 125;
    public const int MaxCoilsPerRead = 2000;
    public const bool ReadOnly = false;
    public const bool ForceMultipleWrites = false;
    public const bool EnableTagHistory = true;
    public const bool ShareConnection = false;
    public const bool FileLogging = false;
    public const int FileLoggingMaxFileSizeMb = 10;
    public const int FileLoggingMaxFiles = 10;
}

/// <summary>
/// Normalized TCP endpoint identity used for <c>share_connection</c> grouping and pinned-port conflict detection.
/// </summary>
public readonly record struct ConnectionEndpointKey(
    string ClientIp,
    int? ClientPort,
    string NormalizedServerHost,
    int ServerPort);

/// <summary>
/// Effective Target Server configuration after 3-tier inheritance
/// (<c>target_servers[]</c> → <c>defaults</c> → built-in defaults) and CSV loading.
/// </summary>
public sealed record TargetServerConfig(
    bool Enabled,
    string Name,
    ProtocolKind Protocol,
    string ServerIp,
    int ServerPort,
    byte UnitId,
    IPAddress? ClientIp,
    int? ClientPort,
    int PollPeriodMs,
    int PollTimeoutMs,
    int PollRetries,
    int ConnectTimeoutMs,
    int ReconnectDelayMs,
    int InterFrameDelayMs,
    int CoalesceMaxGap,
    int MaxRegistersPerRead,
    int MaxCoilsPerRead,
    bool ReadOnly,
    bool ForceMultipleWrites,
    bool EnableTagHistory,
    bool ShareConnection,
    string? TagPrefix,
    string RawTagMappingCsvPath,
    string ResolvedTagMappingCsvPath,
    IReadOnlyList<ResolvedTag> Tags)
{
    public TcpConnectionOptions ToTcpConnectionOptions() => new(
        ServerIp,
        ServerPort,
        ClientIp,
        ClientPort,
        TimeSpan.FromMilliseconds(ConnectTimeoutMs),
        TimeSpan.FromMilliseconds(InterFrameDelayMs));

    public ConnectionEndpointKey GetConnectionEndpointKey()
    {
        var trimmed = ServerIp.Trim();
        var normalizedHost = (trimmed.Contains('.') || trimmed.Contains(':')) && IPAddress.TryParse(trimmed, out var ip)
            ? ip.ToString()
            : trimmed.ToLowerInvariant();
        return new ConnectionEndpointKey(
            ClientIp?.ToString() ?? string.Empty,
            ClientPort,
            normalizedHost,
            ServerPort);
    }
}

/// <summary>
/// Tag bound to its owning <see cref="TargetServerConfig"/> with its Session-unique effective <see cref="TagName"/>.
/// </summary>
public sealed record ResolvedTag(
    string TagName,
    TagDefinition Definition,
    TargetServerConfig TargetServer);

/// <summary>
/// Validated Session Manifest including canonical comment-stripped JSON and SHA-256 hex digest (spec §5.1, §6.1).
/// </summary>
public sealed class SessionManifest
{
    private readonly Dictionary<string, ResolvedTag> _tagsByName;

    public SessionManifest(
        string schemaVersion,
        string sessionName,
        bool fileLogging,
        int fileLoggingMaxFileSizeMb,
        int fileLoggingMaxFiles,
        IReadOnlyList<TargetServerConfig> targetServers,
        IReadOnlyList<TargetServerConfig> enabledTargetServers,
        IReadOnlyList<ResolvedTag> enabledTags,
        string manifestPath,
        string canonicalJson,
        string manifestSha256)
    {
        SchemaVersion = schemaVersion;
        SessionName = sessionName;
        FileLogging = fileLogging;
        FileLoggingMaxFileSizeMb = fileLoggingMaxFileSizeMb;
        FileLoggingMaxFiles = fileLoggingMaxFiles;
        TargetServers = targetServers;
        EnabledTargetServers = enabledTargetServers;
        EnabledTags = enabledTags;
        ManifestPath = manifestPath;
        CanonicalJson = canonicalJson;
        ManifestSha256 = manifestSha256;

        _tagsByName = new Dictionary<string, ResolvedTag>(enabledTags.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var tag in enabledTags)
        {
            _tagsByName[tag.TagName] = tag;
        }
    }

    public string SchemaVersion { get; }
    public string SessionName { get; }
    public bool FileLogging { get; }
    public int FileLoggingMaxFileSizeMb { get; }
    public int FileLoggingMaxFiles { get; }
    public IReadOnlyList<TargetServerConfig> TargetServers { get; }
    public IReadOnlyList<TargetServerConfig> EnabledTargetServers { get; }
    public IReadOnlyList<ResolvedTag> EnabledTags { get; }
    public string ManifestPath { get; }
    public string CanonicalJson { get; }
    public string ManifestSha256 { get; }

    public bool HasActiveTagHistory =>
        EnabledTargetServers.Any(static s =>
            s.EnableTagHistory && s.Tags.Any(static t => t.Definition.HistoryMode != HistoryMode.None));

    public bool TryFindTag(string tagName, out ResolvedTag? tag)
    {
        ArgumentNullException.ThrowIfNull(tagName);
        return _tagsByName.TryGetValue(tagName.Trim(), out tag);
    }
}

/// <summary>
/// Collect-all result of loading and validating a Session Manifest and its enabled Tag Mapping CSVs.
/// </summary>
public sealed record SessionManifestLoadResult(
    string ManifestPath,
    SessionManifest? Manifest,
    int EnabledTargetServerCount,
    int TagsLoadedCount,
    IReadOnlyList<ValidationError> Errors)
{
    public bool IsValid => Errors.Count == 0 && Manifest is not null;
}
