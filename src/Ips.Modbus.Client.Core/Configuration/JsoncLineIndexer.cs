using System.Globalization;
using System.Text.Json;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Shared JSONC line-number indexing, relative path resolution, and strict property validation helpers
/// reused across <see cref="SessionManifestLoader"/> and <c>BatchScriptLoader</c>.
/// </summary>
internal static class JsoncLineIndexer
{
    public static string ResolveRelativePath(string baseDir, string rawPath)
    {
        var normalized = OperatingSystem.IsWindows()
            ? rawPath.Replace('/', Path.DirectorySeparatorChar)
            : rawPath.Replace('\\', Path.DirectorySeparatorChar);

        return Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(Path.Combine(baseDir, normalized));
    }

    public static Dictionary<string, int> IndexPropertyLines(ReadOnlySpan<byte> utf8Bytes)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var reader = new Utf8JsonReader(utf8Bytes, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        var stack = new Stack<ContainerFrame>();
        string? pendingProperty = null;

        while (reader.Read())
        {
            var tokenLine = CountLineNumber(utf8Bytes, (int)reader.TokenStartIndex);
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    var objPath = PushPath(stack, ref pendingProperty);
                    map.TryAdd(objPath, tokenLine);
                    stack.Push(new ContainerFrame(objPath, IsArray: false, NextIndex: 0));
                    break;
                case JsonTokenType.EndObject:
                    if (stack.Count > 0)
                    {
                        stack.Pop();
                    }

                    break;
                case JsonTokenType.StartArray:
                    var arrPath = PushPath(stack, ref pendingProperty);
                    map.TryAdd(arrPath, tokenLine);
                    stack.Push(new ContainerFrame(arrPath, IsArray: true, NextIndex: 0));
                    break;
                case JsonTokenType.EndArray:
                    if (stack.Count > 0)
                    {
                        stack.Pop();
                    }

                    break;
                case JsonTokenType.PropertyName:
                    var name = reader.GetString() ?? string.Empty;
                    pendingProperty = name;
                    if (stack.Count > 0)
                    {
                        var propPath = $"{stack.Peek().Path}.{name}";
                        map.TryAdd(propPath, tokenLine);
                    }

                    break;
                default:
                    if (stack.Count > 0 && stack.Peek().IsArray)
                    {
                        var top = stack.Pop();
                        map.TryAdd($"{top.Path}[{top.NextIndex}]", tokenLine);
                        stack.Push(top with { NextIndex = top.NextIndex + 1 });
                    }

                    pendingProperty = null;
                    break;
            }
        }

        return map;
    }

    public static void ValidateAllowedAndDuplicateProperties(
        JsonElement obj,
        string objectPath,
        HashSet<string> allowedProperties,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors,
        HashSet<string>? rejectProperties = null,
        string? rejectMessageFormat = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            var propPath = $"{objectPath}.{prop.Name}";
            if (!seen.Add(prop.Name))
            {
                errors.Add(ErrorAt(fullPath, propPath, prop.Name, prop.Name, propertyLines, $"Duplicate JSON property '{prop.Name}'."));
                continue;
            }

            if (rejectProperties is not null && rejectProperties.Contains(prop.Name))
            {
                var msg = rejectMessageFormat is not null
                    ? string.Format(CultureInfo.InvariantCulture, rejectMessageFormat, prop.Name, objectPath)
                    : $"Property '{prop.Name}' is not allowed inside '{objectPath}'.";
                errors.Add(ErrorAt(fullPath, propPath, prop.Name, prop.Value.GetRawText(), propertyLines, msg));
                continue;
            }

            if (!allowedProperties.Contains(prop.Name))
            {
                errors.Add(ErrorAt(fullPath, propPath, prop.Name, prop.Name, propertyLines, $"Unknown property '{prop.Name}'."));
            }
        }
    }

    public static string? ReadRequiredString(
        JsonElement obj,
        string objectPath,
        string propertyName,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors,
        out bool valid)
    {
        if (!obj.TryGetProperty(propertyName, out var el))
        {
            errors.Add(ErrorAt(fullPath, objectPath, propertyName, null, propertyLines, $"Missing required property '{propertyName}'."));
            valid = false;
            return null;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            errors.Add(ErrorAt(fullPath, $"{objectPath}.{propertyName}", propertyName, el.GetRawText(), propertyLines, $"Property '{propertyName}' must be a string."));
            valid = false;
            return null;
        }

        valid = true;
        return el.GetString();
    }

    public static string? ReadOptionalString(
        JsonElement obj,
        string objectPath,
        string propertyName,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors,
        bool allowNull = true)
    {
        if (!obj.TryGetProperty(propertyName, out var el))
        {
            return null;
        }

        if (allowNull && el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            errors.Add(ErrorAt(fullPath, $"{objectPath}.{propertyName}", propertyName, el.GetRawText(), propertyLines, $"Property '{propertyName}' must be a string."));
            return null;
        }

        return el.GetString();
    }

    public static bool ReadOptionalBool(
        JsonElement obj,
        string objectPath,
        string propertyName,
        bool defaultValue,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors) =>
        ReadNullableBool(obj, objectPath, propertyName, propertyLines, fullPath, errors) ?? defaultValue;

    public static bool? ReadNullableBool(
        JsonElement obj,
        string objectPath,
        string propertyName,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        if (!obj.TryGetProperty(propertyName, out var el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (el.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        errors.Add(ErrorAt(fullPath, $"{objectPath}.{propertyName}", propertyName, el.GetRawText(), propertyLines, $"Property '{propertyName}' must be a boolean."));
        return null;
    }

    public static int ReadOptionalIntInRange(
        JsonElement obj,
        string objectPath,
        string propertyName,
        int defaultValue,
        int min,
        int max,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors) =>
        ReadNullableIntInRange(obj, objectPath, propertyName, min, max, propertyLines, fullPath, errors) ?? defaultValue;

    public static int ReadRequiredIntInRange(
        JsonElement obj,
        string objectPath,
        string propertyName,
        int min,
        int max,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors,
        out bool valid)
    {
        if (!obj.TryGetProperty(propertyName, out _))
        {
            errors.Add(ErrorAt(fullPath, objectPath, propertyName, null, propertyLines, $"Missing required property '{propertyName}'."));
            valid = false;
            return min;
        }

        var value = ReadNullableIntInRange(obj, objectPath, propertyName, min, max, propertyLines, fullPath, errors);
        valid = value is not null;
        return value ?? min;
    }

    public static int? ReadNullableIntInRange(
        JsonElement obj,
        string objectPath,
        string propertyName,
        int min,
        int max,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        if (!obj.TryGetProperty(propertyName, out var el))
        {
            return null;
        }

        if (!TryReadInt32(el, out var value))
        {
            errors.Add(ErrorAt(fullPath, $"{objectPath}.{propertyName}", propertyName, el.GetRawText(), propertyLines, $"Property '{propertyName}' must be an integer."));
            return null;
        }

        if (value < min || value > max)
        {
            var rangeText = max == int.MaxValue ? $">= {min}" : $"between {min} and {max}";
            errors.Add(ErrorAt(fullPath, $"{objectPath}.{propertyName}", propertyName, value.ToString(CultureInfo.InvariantCulture), propertyLines, $"Property '{propertyName}' value {value} must be {rangeText}."));
            return null;
        }

        return value;
    }

    public static bool TryReadInt32(JsonElement el, out int value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    public static int? GetLine(Dictionary<string, int> propertyLines, string path) =>
        propertyLines.TryGetValue(path, out var line) ? line : null;

    public static ValidationError ErrorAt(
        string fullPath,
        string jsonPath,
        string column,
        string? value,
        Dictionary<string, int> propertyLines,
        string message) =>
        new(fullPath, GetLine(propertyLines, jsonPath), column, value, message);

    private static string PushPath(Stack<ContainerFrame> stack, ref string? pendingProperty)
    {
        if (stack.Count == 0)
        {
            pendingProperty = null;
            return "$";
        }

        var parent = stack.Peek();
        if (parent.IsArray)
        {
            stack.Pop();
            var path = $"{parent.Path}[{parent.NextIndex}]";
            stack.Push(parent with { NextIndex = parent.NextIndex + 1 });
            pendingProperty = null;
            return path;
        }

        var prop = pendingProperty ?? string.Empty;
        pendingProperty = null;
        return $"{parent.Path}.{prop}";
    }

    private static int CountLineNumber(ReadOnlySpan<byte> utf8Bytes, int byteIndex)
    {
        var line = 1;
        var limit = Math.Min(byteIndex, utf8Bytes.Length);
        for (var i = 0; i < limit; i++)
        {
            if (utf8Bytes[i] == (byte)'\n')
            {
                line++;
            }
        }

        return line;
    }

    private readonly record struct ContainerFrame(string Path, bool IsArray, int NextIndex);
}
