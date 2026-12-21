using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Shared native <c>System.Text.Json</c> JSONC options used across human-authored configuration
/// files: Session Manifest, Batch Script, and <c>--db-config</c> (spec §5.1).
/// </summary>
public static class IpsJsoncOptions
{
    public static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static JsonSerializerOptions CreateSerializerOptions() => new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
}
