using System.Globalization;
using System.Text;
using System.Text.Json;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Batch;

/// <summary>
/// Strict JSONC Batch Script parser, Session Manifest pairer, and collect-all upfront policy gate
/// (spec §9.1–§9.3). Performs zero network or database I/O.
/// </summary>
public static class BatchScriptLoader
{
    private const string SupportedSchemaVersion = "1.0";

    private static readonly HashSet<string> RootProperties = new(StringComparer.Ordinal)
    {
        "schema_version",
        "name",
        "description",
        "manifest",
        "on_error",
        "verify_writes",
        "poll_on_start",
        "steps",
    };

    private static readonly HashSet<string> ReadStepProperties = new(StringComparer.Ordinal)
    {
        "name", "op", "on_error",
        "tag", "tags", "all_tags", "target",
        "address", "fc", "addr", "count",
        "data_type", "endianness", "scale_multiplier", "scale_offset",
    };

    private static readonly HashSet<string> WriteStepProperties = new(StringComparer.Ordinal)
    {
        "name", "op", "on_error",
        "tag", "target",
        "address", "fc", "addr",
        "value", "values", "and_mask", "or_mask",
        "data_type", "endianness", "scale_multiplier", "scale_offset",
        "raw", "verify", "verify_delay_ms", "verify_retries", "force_multiple_writes",
    };

    private static readonly HashSet<string> AssertStepProperties = new(StringComparer.Ordinal)
    {
        "name", "op", "on_error",
        "tag", "target",
        "address", "fc", "addr", "count",
        "data_type", "endianness", "scale_multiplier", "scale_offset",
        "condition", "expected", "min", "max", "tolerance",
    };

    private static readonly HashSet<string> WaitUntilStepProperties = new(StringComparer.Ordinal)
    {
        "name", "op", "on_error",
        "tag", "target",
        "address", "fc", "addr", "count",
        "data_type", "endianness", "scale_multiplier", "scale_offset",
        "condition", "expected", "min", "max", "tolerance",
        "timeout_ms", "interval_ms",
    };

    private static readonly HashSet<string> DelayStepProperties = new(StringComparer.Ordinal)
    {
        "name", "op", "on_error",
        "duration_ms",
    };

    private static readonly HashSet<string> PollingControlStepProperties = new(StringComparer.Ordinal)
    {
        "name", "op", "on_error",
        "target", "targets",
    };

    public static BatchScriptLoadResult LoadFromFile(
        string batchPath,
        string? cliManifestPath = null,
        BatchPolicyOptions? policy = null)
    {
        if (!ConfigurationParsingHelpers.TryReadStrictUtf8File(batchPath, "Batch Script", out var fullPath, out var content, out var error))
        {
            return new BatchScriptLoadResult(
                fullPath,
                string.IsNullOrWhiteSpace(cliManifestPath) ? null : Path.GetFullPath(cliManifestPath.Trim()),
                Batch: null,
                ManifestResult: null,
                StepsValidated: 0,
                [error!]);
        }

        return LoadFromJsonc(content!, fullPath, cliManifestPath, policy);
    }

    public static BatchScriptLoadResult LoadFromJsonc(
        string jsoncContent,
        string batchPath,
        string? cliManifestPath = null,
        BatchPolicyOptions? policy = null)
    {
        ArgumentNullException.ThrowIfNull(jsoncContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchPath);

        var fullPath = Path.GetFullPath(batchPath);
        var batchDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        var effectivePolicy = policy ?? new BatchPolicyOptions();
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
            return new BatchScriptLoadResult(fullPath, ResolveCliManifestPath(cliManifestPath), null, null, 0, errors);
        }

        using (document)
        {
            var propertyLines = JsoncLineIndexer.IndexPropertyLines(utf8Bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errors.Add(new ValidationError(fullPath, Line: 1, Column: null, Value: root.ValueKind.ToString(), "Batch Script root must be a JSON object."));
                return new BatchScriptLoadResult(fullPath, ResolveCliManifestPath(cliManifestPath), null, null, 0, errors);
            }

            JsoncLineIndexer.ValidateAllowedAndDuplicateProperties(root, "$", RootProperties, propertyLines, fullPath, errors);

            var schemaVersion = JsoncLineIndexer.ReadRequiredString(root, "$", "schema_version", propertyLines, fullPath, errors, out var hasSchemaVersion);
            if (hasSchemaVersion && !string.Equals(schemaVersion, SupportedSchemaVersion, StringComparison.Ordinal))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.schema_version", "schema_version", schemaVersion, propertyLines, $"Unsupported schema_version '{schemaVersion}'. Expected '{SupportedSchemaVersion}'."));
            }

            var defaultName = Path.GetFileNameWithoutExtension(fullPath);
            var rawName = JsoncLineIndexer.ReadOptionalString(root, "$", "name", propertyLines, fullPath, errors);
            var batchName = string.IsNullOrWhiteSpace(rawName) ? defaultName : rawName.Trim();
            if (root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(rawName))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.name", "name", rawName, propertyLines, "name cannot be empty or whitespace."));
            }

            var description = JsoncLineIndexer.ReadOptionalString(root, "$", "description", propertyLines, fullPath, errors);
            var jsonManifest = JsoncLineIndexer.ReadOptionalString(root, "$", "manifest", propertyLines, fullPath, errors);

            var batchOnError = BatchErrorPolicy.Stop;
            if (root.TryGetProperty("on_error", out var onErrorEl))
            {
                if (onErrorEl.ValueKind != JsonValueKind.String || !TryParseErrorPolicy(onErrorEl.GetString(), out batchOnError))
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.on_error", "on_error", onErrorEl.GetRawText(), propertyLines, "on_error must be 'stop' or 'continue'."));
                }
            }

            var effectiveOnError = effectivePolicy.ContinueOnErrorOverride ? BatchErrorPolicy.Continue : batchOnError;
            var verifyWrites = JsoncLineIndexer.ReadOptionalBool(root, "$", "verify_writes", false, propertyLines, fullPath, errors);
            var pollOnStart = JsoncLineIndexer.ReadOptionalBool(root, "$", "poll_on_start", false, propertyLines, fullPath, errors);

            // Resolve paired Session Manifest (CLI --manifest overrides JSONC "manifest"; omitting both exits 2).
            string? resolvedManifestPath = null;
            if (!string.IsNullOrWhiteSpace(cliManifestPath))
            {
                resolvedManifestPath = Path.GetFullPath(cliManifestPath.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(jsonManifest))
            {
                resolvedManifestPath = JsoncLineIndexer.ResolveRelativePath(batchDir, jsonManifest.Trim());
            }
            else
            {
                errors.Add(JsoncLineIndexer.ErrorAt(
                    fullPath,
                    "$.manifest",
                    "manifest",
                    jsonManifest,
                    propertyLines,
                    "A Session Manifest is required. Supply \"manifest\" in the Batch Script JSONC or pass CLI --manifest <path>."));
            }

            SessionManifestLoadResult? manifestResult = null;
            SessionManifest? manifest = null;
            if (resolvedManifestPath is not null)
            {
                manifestResult = SessionManifestLoader.LoadFromFile(resolvedManifestPath);
                if (manifestResult.Errors.Count > 0)
                {
                    errors.AddRange(manifestResult.Errors);
                }

                manifest = manifestResult.Manifest;
            }

            // Parse & validate steps (collect-all).
            var steps = new List<BatchStep>();
            var stepsValidated = 0;

            if (!root.TryGetProperty("steps", out var stepsEl))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$", "steps", null, propertyLines, "Missing required property 'steps'."));
            }
            else if (stepsEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.steps", "steps", stepsEl.GetRawText(), propertyLines, "steps must be a JSON array."));
            }
            else
            {
                var idx = 0;
                foreach (var stepEl in stepsEl.EnumerateArray())
                {
                    stepsValidated++;
                    var stepIndex = idx + 1;
                    var stepPath = $"$.steps[{idx}]";
                    var parsed = ParseAndValidateStep(
                        stepEl,
                        stepIndex,
                        stepPath,
                        manifest,
                        verifyWrites,
                        effectivePolicy,
                        propertyLines,
                        fullPath,
                        errors);
                    if (parsed is not null)
                    {
                        steps.Add(parsed);
                    }

                    idx++;
                }

                if (idx == 0)
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, "$.steps", "steps", "[]", propertyLines, "steps must contain at least 1 step."));
                }
            }

            if (errors.Count > 0 || manifest is null || resolvedManifestPath is null)
            {
                return new BatchScriptLoadResult(fullPath, resolvedManifestPath, null, manifestResult, stepsValidated, errors);
            }

            var batch = new BatchScript(
                schemaVersion!,
                batchName,
                description,
                fullPath,
                resolvedManifestPath,
                manifest,
                batchOnError,
                effectiveOnError,
                verifyWrites,
                pollOnStart,
                steps);

            return new BatchScriptLoadResult(fullPath, resolvedManifestPath, batch, manifestResult, stepsValidated, []);
        }
    }

    private static BatchStep? ParseAndValidateStep(
        JsonElement stepEl,
        int stepIndex,
        string stepPath,
        SessionManifest? manifest,
        bool batchVerifyWrites,
        BatchPolicyOptions policy,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        if (stepEl.ValueKind != JsonValueKind.Object)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, $"steps[{stepIndex - 1}]", stepEl.GetRawText(), propertyLines, "Each step must be a JSON object."));
            return null;
        }

        var rawStepName = JsoncLineIndexer.ReadOptionalString(stepEl, stepPath, "name", propertyLines, fullPath, errors);
        var stepName = string.IsNullOrWhiteSpace(rawStepName) ? $"step_{stepIndex}" : rawStepName.Trim();
        if (stepEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(rawStepName))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.name", "name", rawStepName, propertyLines, $"Step {stepIndex}: name cannot be empty or whitespace."));
        }

        BatchErrorPolicy? stepOnError = null;
        if (stepEl.TryGetProperty("on_error", out var onErrorEl))
        {
            if (onErrorEl.ValueKind != JsonValueKind.String || !TryParseErrorPolicy(onErrorEl.GetString(), out var parsedPolicy))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.on_error", "on_error", onErrorEl.GetRawText(), propertyLines, $"Step {stepIndex}: on_error must be 'stop' or 'continue'."));
            }
            else
            {
                stepOnError = parsedPolicy;
            }
        }

        var opRaw = JsoncLineIndexer.ReadRequiredString(stepEl, stepPath, "op", propertyLines, fullPath, errors, out var hasOp);
        if (!hasOp)
        {
            return null;
        }

        if (!TryParseOp(opRaw, out var op))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.op", "op", opRaw, propertyLines, $"Step {stepIndex}: invalid op '{opRaw}'. Expected read, write, assert, wait_until, delay, start_polling, or stop_polling."));
            return null;
        }

        var allowed = op switch
        {
            BatchStepOp.Read => ReadStepProperties,
            BatchStepOp.Write => WriteStepProperties,
            BatchStepOp.Assert => AssertStepProperties,
            BatchStepOp.WaitUntil => WaitUntilStepProperties,
            BatchStepOp.Delay => DelayStepProperties,
            BatchStepOp.StartPolling or BatchStepOp.StopPolling => PollingControlStepProperties,
            _ => throw new InvalidOperationException($"Unexpected op {op}."),
        };
        JsoncLineIndexer.ValidateAllowedAndDuplicateProperties(stepEl, stepPath, allowed, propertyLines, fullPath, errors);

        return op switch
        {
            BatchStepOp.Read => ParseReadStep(stepEl, stepIndex, stepName, stepPath, stepOnError, manifest, propertyLines, fullPath, errors),
            BatchStepOp.Write => ParseWriteStep(stepEl, stepIndex, stepName, stepPath, stepOnError, manifest, batchVerifyWrites, policy, propertyLines, fullPath, errors),
            BatchStepOp.Assert => ParseAssertOrWaitStep(stepEl, stepIndex, stepName, stepPath, stepOnError, manifest, isWaitUntil: false, propertyLines, fullPath, errors),
            BatchStepOp.WaitUntil => ParseAssertOrWaitStep(stepEl, stepIndex, stepName, stepPath, stepOnError, manifest, isWaitUntil: true, propertyLines, fullPath, errors),
            BatchStepOp.Delay => ParseDelayStep(stepEl, stepIndex, stepName, stepPath, stepOnError, propertyLines, fullPath, errors),
            BatchStepOp.StartPolling => ParsePollingControlStep(stepEl, stepIndex, stepName, stepPath, stepOnError, manifest, isStart: true, propertyLines, fullPath, errors),
            BatchStepOp.StopPolling => ParsePollingControlStep(stepEl, stepIndex, stepName, stepPath, stepOnError, manifest, isStart: false, propertyLines, fullPath, errors),
            _ => null,
        };
    }

    private static BatchReadStep? ParseReadStep(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        BatchErrorPolicy? stepOnError,
        SessionManifest? manifest,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var hasTag = stepEl.TryGetProperty("tag", out var tagEl);
        var hasTags = stepEl.TryGetProperty("tags", out var tagsEl);
        var hasAllTags = stepEl.TryGetProperty("all_tags", out var allTagsEl);
        var hasAddress = stepEl.TryGetProperty("address", out _);
        var hasFc = stepEl.TryGetProperty("fc", out _);
        var hasAddr = stepEl.TryGetProperty("addr", out _);
        var hasRaw = hasAddress || hasFc || hasAddr;

        var modeCount = (hasTag ? 1 : 0) + (hasTags ? 1 : 0) + (hasAllTags ? 1 : 0) + (hasRaw ? 1 : 0);
        if (modeCount == 0)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", "read", propertyLines, $"Step {stepIndex} ('{stepName}'): read requires one of 'tag', 'tags', 'all_tags', or raw ('address' / 'fc'+'addr')."));
            return null;
        }

        if (modeCount > 1)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", "read", propertyLines, $"Step {stepIndex} ('{stepName}'): specify only one of 'tag', 'tags', 'all_tags', or raw address on a read step."));
            return null;
        }

        var hasRawModifiers = stepEl.TryGetProperty("count", out _)
            || stepEl.TryGetProperty("data_type", out _)
            || stepEl.TryGetProperty("endianness", out _)
            || stepEl.TryGetProperty("scale_multiplier", out _)
            || stepEl.TryGetProperty("scale_offset", out _);

        if (!hasRaw && hasRawModifiers)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", "read", propertyLines, $"Step {stepIndex} ('{stepName}'): count/data_type/endianness/scale_* are only allowed on raw-address read steps."));
        }

        if (hasTag)
        {
            if (stepEl.TryGetProperty("target", out _))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.target", "target", null, propertyLines, $"Step {stepIndex} ('{stepName}'): 'target' cannot be combined with mapped 'tag' (Tags auto-route)."));
            }

            var resolved = ResolveReadableTag(tagEl, stepIndex, stepName, stepPath, "tag", manifest, propertyLines, fullPath, errors);
            return resolved is null ? null : new BatchReadStep(stepIndex, stepName, stepOnError, BatchReadKind.SingleTag, SingleTag: resolved);
        }

        if (hasTags)
        {
            if (stepEl.TryGetProperty("target", out _))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.target", "target", null, propertyLines, $"Step {stepIndex} ('{stepName}'): 'target' cannot be combined with mapped 'tags' (Tags auto-route)."));
            }

            if (tagsEl.ValueKind != JsonValueKind.Array)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tags", "tags", tagsEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'tags' must be a non-empty array of Tag Name strings."));
                return null;
            }

            var tagList = new List<ResolvedTag>();
            var tIdx = 0;
            foreach (var itemEl in tagsEl.EnumerateArray())
            {
                var resolved = ResolveReadableTag(itemEl, stepIndex, stepName, $"{stepPath}.tags[{tIdx}]", "tags", manifest, propertyLines, fullPath, errors, isElement: true);
                if (resolved is not null)
                {
                    tagList.Add(resolved);
                }

                tIdx++;
            }

            if (tIdx == 0)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tags", "tags", "[]", propertyLines, $"Step {stepIndex} ('{stepName}'): 'tags' must contain at least 1 Tag Name."));
                return null;
            }

            return new BatchReadStep(stepIndex, stepName, stepOnError, BatchReadKind.TagList, TagList: tagList);
        }

        if (hasAllTags)
        {
            if (allTagsEl.ValueKind != JsonValueKind.True)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.all_tags", "all_tags", allTagsEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'all_tags' must be true when specified."));
                return null;
            }

            TargetServerConfig? targetFilter = null;
            if (stepEl.TryGetProperty("target", out var targetEl))
            {
                targetFilter = ResolveEnabledTargetServer(targetEl, stepIndex, stepName, $"{stepPath}.target", manifest, propertyLines, fullPath, errors);
                if (targetFilter is null && manifest is not null)
                {
                    return null;
                }
            }

            return new BatchReadStep(stepIndex, stepName, stepOnError, BatchReadKind.AllTags, TargetFilter: targetFilter);
        }

        // Raw address read
        var rawTarget = ResolveRawStepTarget(stepEl, stepIndex, stepName, stepPath, manifest, propertyLines, fullPath, errors);
        var rawReq = TryBuildRawReadRequest(stepEl, stepIndex, stepName, stepPath, rawTarget, propertyLines, fullPath, errors);
        if (rawTarget is null || rawReq is null)
        {
            return null;
        }

        return new BatchReadStep(stepIndex, stepName, stepOnError, BatchReadKind.Raw, RawTarget: rawTarget, RawRequest: rawReq);
    }

    private static BatchWriteStep? ParseWriteStep(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        BatchErrorPolicy? stepOnError,
        SessionManifest? manifest,
        bool batchVerifyWrites,
        BatchPolicyOptions policy,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var hasTag = stepEl.TryGetProperty("tag", out var tagEl);
        var hasAddress = stepEl.TryGetProperty("address", out _);
        var hasFc = stepEl.TryGetProperty("fc", out _);
        var hasAddr = stepEl.TryGetProperty("addr", out _);
        var hasRaw = hasAddress || hasFc || hasAddr;

        var rawBypass = JsoncLineIndexer.ReadOptionalBool(stepEl, stepPath, "raw", false, propertyLines, fullPath, errors);
        var stepVerify = JsoncLineIndexer.ReadNullableBool(stepEl, stepPath, "verify", propertyLines, fullPath, errors);
        var effectiveVerify = policy.ForceVerifyWrites || (stepVerify ?? batchVerifyWrites);
        var verifyDelayMs = JsoncLineIndexer.ReadOptionalIntInRange(stepEl, stepPath, "verify_delay_ms", 0, 0, int.MaxValue, propertyLines, fullPath, errors);
        var verifyRetries = JsoncLineIndexer.ReadOptionalIntInRange(stepEl, stepPath, "verify_retries", 0, 0, int.MaxValue, propertyLines, fullPath, errors);
        var forceMultipleWritesFlag = JsoncLineIndexer.ReadOptionalBool(stepEl, stepPath, "force_multiple_writes", false, propertyLines, fullPath, errors);

        if (policy.GlobalReadOnly)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", "write", propertyLines, $"Step {stepIndex} ('{stepName}'): write blocked by global --read-only policy."));
        }

        if (hasTag == hasRaw)
        {
            var msg = hasTag
                ? $"Step {stepIndex} ('{stepName}'): specify either mapped 'tag' or raw address ('address' / 'fc'+'addr'), not both."
                : $"Step {stepIndex} ('{stepName}'): write requires either mapped 'tag' or raw address ('address' / 'fc'+'addr').";
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", "write", propertyLines, msg));
            return null;
        }

        var hasValue = stepEl.TryGetProperty("value", out var valueEl);
        var hasValues = stepEl.TryGetProperty("values", out var valuesEl);
        var hasAndMask = stepEl.TryGetProperty("and_mask", out var andMaskEl);
        var hasOrMask = stepEl.TryGetProperty("or_mask", out var orMaskEl);

        if (hasTag)
        {
            if (stepEl.TryGetProperty("target", out _))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.target", "target", null, propertyLines, $"Step {stepIndex} ('{stepName}'): 'target' cannot be combined with mapped 'tag' (Tags auto-route)."));
            }

            if (hasValues || hasAndMask || hasOrMask)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", "write", propertyLines, $"Step {stepIndex} ('{stepName}'): mapped Tag write uses 'value'; 'values', 'and_mask', and 'or_mask' are for raw writes only."));
            }

            if (stepEl.TryGetProperty("data_type", out _)
                || stepEl.TryGetProperty("endianness", out _)
                || stepEl.TryGetProperty("scale_multiplier", out _)
                || stepEl.TryGetProperty("scale_offset", out _))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", "write", propertyLines, $"Step {stepIndex} ('{stepName}'): data_type/endianness/scale_* are only allowed on raw-address write steps."));
            }

            var tagName = tagEl.ValueKind == JsonValueKind.String ? tagEl.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(tagName))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tag", "tag", tagEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'tag' must be a non-empty string."));
                return null;
            }

            if (!hasValue)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "value", null, propertyLines, $"Step {stepIndex} ('{stepName}'): mapped Tag write requires 'value'."));
                return null;
            }

            if (!TryElementToScalarString(valueEl, out var valStr, out var valErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.value", "value", valueEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid 'value': {valErr}"));
                return null;
            }

            if (manifest is null)
            {
                return null;
            }

            if (!manifest.TryFindTag(tagName, out var resolvedTag) || resolvedTag is null)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tag", "tag", tagName, propertyLines, $"Step {stepIndex} ('{stepName}'): Tag '{tagName}' was not found in any enabled Target Server."));
                return null;
            }

            var server = resolvedTag.TargetServer;
            if (!RawWriteRequestBuilder.TryBuildTagWriteRequest(
                server.ToTcpConnectionOptions(),
                server.UnitId,
                TimeSpan.FromMilliseconds(server.PollTimeoutMs),
                resolvedTag.TagName,
                resolvedTag.Definition,
                server.ReadOnly,
                server.ForceMultipleWrites,
                [valStr!],
                rawBypass,
                forceMultipleWritesFlag,
                effectiveVerify,
                verifyDelayMs,
                verifyRetries,
                out var req,
                out _,
                out var reqErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "write", valStr, propertyLines, $"Step {stepIndex} ('{stepName}'): {reqErr}"));
                return null;
            }

            return new BatchWriteStep(stepIndex, stepName, stepOnError, server, resolvedTag, req!);
        }

        // Raw address write
        var rawTarget = ResolveRawStepTarget(stepEl, stepIndex, stepName, stepPath, manifest, propertyLines, fullPath, errors);
        var addressText = JsoncLineIndexer.ReadOptionalString(stepEl, stepPath, "address", propertyLines, fullPath, errors);
        var fc = JsoncLineIndexer.ReadNullableIntInRange(stepEl, stepPath, "fc", 0, 255, propertyLines, fullPath, errors);
        var addr = JsoncLineIndexer.ReadNullableIntInRange(stepEl, stepPath, "addr", 0, 65535, propertyLines, fullPath, errors);

        if (!RawWriteRequestBuilder.TryResolveWriteTarget(addressText, fc, addr, out var modbusAddress, out var explicitFc, out _, out var targetErr))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "address", addressText ?? fc?.ToString(CultureInfo.InvariantCulture), propertyLines, $"Step {stepIndex} ('{stepName}'): {targetErr}"));
            return null;
        }

        if (rawTarget is not null && rawTarget.ReadOnly)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "target", rawTarget.Name, propertyLines, $"Step {stepIndex} ('{stepName}'): write blocked because Target Server '{rawTarget.Name}' is configured with read_only: true."));
        }

        if (hasValue && hasValues)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "value", null, propertyLines, $"Step {stepIndex} ('{stepName}'): specify either 'value' or 'values', not both."));
            return null;
        }

        var writeValues = new List<string>();
        if (hasValue)
        {
            if (!TryElementToScalarString(valueEl, out var singleVal, out var valErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.value", "value", valueEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid 'value': {valErr}"));
                return null;
            }

            writeValues.Add(singleVal!);
        }
        else if (hasValues)
        {
            if (valuesEl.ValueKind != JsonValueKind.Array || valuesEl.GetArrayLength() == 0)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.values", "values", valuesEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'values' must be a non-empty array."));
                return null;
            }

            var vIdx = 0;
            foreach (var vEl in valuesEl.EnumerateArray())
            {
                if (!TryElementToScalarString(vEl, out var itemVal, out var vErr))
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.values[{vIdx}]", "values", vEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid values[{vIdx}]: {vErr}"));
                    return null;
                }

                writeValues.Add(itemVal!);
                vIdx++;
            }
        }

        string? andMaskText = null;
        string? orMaskText = null;
        if (hasAndMask && !TryElementToMaskString(andMaskEl, out andMaskText, out var andErr))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.and_mask", "and_mask", andMaskEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): {andErr}"));
            return null;
        }

        if (hasOrMask && !TryElementToMaskString(orMaskEl, out orMaskText, out var orErr))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.or_mask", "or_mask", orMaskEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): {orErr}"));
            return null;
        }

        if (rawTarget is null)
        {
            return null;
        }

        var typeText = JsoncLineIndexer.ReadOptionalString(stepEl, stepPath, "data_type", propertyLines, fullPath, errors);
        var endianText = JsoncLineIndexer.ReadOptionalString(stepEl, stepPath, "endianness", propertyLines, fullPath, errors) ?? "ABCD";
        var scaleMultText = ReadOptionalNumericOrString(stepEl, stepPath, "scale_multiplier", propertyLines, fullPath, errors);
        var scaleOffsetText = ReadOptionalNumericOrString(stepEl, stepPath, "scale_offset", propertyLines, fullPath, errors);

        var forceMultiple = rawTarget.ForceMultipleWrites || forceMultipleWritesFlag;
        if (!RawWriteRequestBuilder.TryBuildRawWriteRequest(
            rawTarget.ToTcpConnectionOptions(),
            rawTarget.UnitId,
            TimeSpan.FromMilliseconds(rawTarget.PollTimeoutMs),
            modbusAddress,
            explicitFc,
            writeValues,
            andMaskText,
            orMaskText,
            typeText,
            endianText,
            scaleMultText,
            scaleOffsetText,
            rawBypass,
            forceMultiple,
            effectiveVerify,
            verifyDelayMs,
            verifyRetries,
            out var rawReq,
            out var rawErr))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "write", null, propertyLines, $"Step {stepIndex} ('{stepName}'): {rawErr}"));
            return null;
        }

        return new BatchWriteStep(stepIndex, stepName, stepOnError, rawTarget, ResolvedTag: null, rawReq!);
    }

    private static BatchStep? ParseAssertOrWaitStep(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        BatchErrorPolicy? stepOnError,
        SessionManifest? manifest,
        bool isWaitUntil,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var hasTag = stepEl.TryGetProperty("tag", out var tagEl);
        var hasAddress = stepEl.TryGetProperty("address", out _);
        var hasFc = stepEl.TryGetProperty("fc", out _);
        var hasAddr = stepEl.TryGetProperty("addr", out _);
        var hasRaw = hasAddress || hasFc || hasAddr;

        var opLabel = isWaitUntil ? "wait_until" : "assert";
        if (hasTag == hasRaw)
        {
            var msg = hasTag
                ? $"Step {stepIndex} ('{stepName}'): specify either mapped 'tag' or raw address on {opLabel}, not both."
                : $"Step {stepIndex} ('{stepName}'): {opLabel} requires either mapped 'tag' or raw address ('address' / 'fc'+'addr').";
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", opLabel, propertyLines, msg));
            return null;
        }

        int timeoutMs = 0;
        int? intervalMs = null;
        if (isWaitUntil)
        {
            timeoutMs = JsoncLineIndexer.ReadRequiredIntInRange(stepEl, stepPath, "timeout_ms", 1, int.MaxValue, propertyLines, fullPath, errors, out _);
            intervalMs = JsoncLineIndexer.ReadNullableIntInRange(stepEl, stepPath, "interval_ms", 1, int.MaxValue, propertyLines, fullPath, errors);
        }

        TargetServerConfig? targetServer = null;
        ResolvedTag? resolvedTag = null;
        RawReadRequest? readRequest = null;
        TagDataType dataType = TagDataType.UInt16;

        if (hasTag)
        {
            if (stepEl.TryGetProperty("target", out _))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.target", "target", null, propertyLines, $"Step {stepIndex} ('{stepName}'): 'target' cannot be combined with mapped 'tag' (Tags auto-route)."));
            }

            if (stepEl.TryGetProperty("count", out _)
                || stepEl.TryGetProperty("data_type", out _)
                || stepEl.TryGetProperty("endianness", out _)
                || stepEl.TryGetProperty("scale_multiplier", out _)
                || stepEl.TryGetProperty("scale_offset", out _))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "op", opLabel, propertyLines, $"Step {stepIndex} ('{stepName}'): count/data_type/endianness/scale_* are only allowed on raw-address {opLabel} steps."));
            }

            resolvedTag = ResolveReadableTag(tagEl, stepIndex, stepName, stepPath, "tag", manifest, propertyLines, fullPath, errors);
            if (resolvedTag is not null)
            {
                targetServer = resolvedTag.TargetServer;
                var def = resolvedTag.Definition;
                dataType = def.DataType;
                var quantity = def.Address.Area is ModbusArea.Coil or ModbusArea.DiscreteInput || def.Address.BitIndex is not null
                    ? (ushort)1
                    : RegisterWireCodec.GetRegisterWidth(def.DataType);
                readRequest = new RawReadRequest(
                    targetServer.ToTcpConnectionOptions(),
                    targetServer.UnitId,
                    def.Address,
                    quantity,
                    def.DataType,
                    def.Endianness,
                    def.Scale,
                    TimeSpan.FromMilliseconds(targetServer.PollTimeoutMs),
                    Tag: resolvedTag.TagName,
                    Units: def.Units);
            }
        }
        else
        {
            targetServer = ResolveRawStepTarget(stepEl, stepIndex, stepName, stepPath, manifest, propertyLines, fullPath, errors);
            readRequest = TryBuildRawReadRequest(stepEl, stepIndex, stepName, stepPath, targetServer, propertyLines, fullPath, errors);
            if (readRequest is not null)
            {
                dataType = readRequest.DataType;
                var width = readRequest.StartAddress.Area is ModbusArea.Coil or ModbusArea.DiscreteInput
                    ? 1
                    : RegisterWireCodec.GetRegisterWidth(readRequest.DataType);
                if (readRequest.Quantity != width)
                {
                    errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.count", "count", readRequest.Quantity.ToString(CultureInfo.InvariantCulture), propertyLines, $"Step {stepIndex} ('{stepName}'): {opLabel} evaluates a single element; count must be {width} for {RawReadService.ToCanonicalDataTypeToken(readRequest.DataType)}."));
                    readRequest = null;
                }
            }
        }

        var condition = ParseCondition(stepEl, stepIndex, stepName, stepPath, dataType, propertyLines, fullPath, errors);
        if (targetServer is null || readRequest is null || condition is null)
        {
            return null;
        }

        return isWaitUntil
            ? new BatchWaitUntilStep(stepIndex, stepName, stepOnError, targetServer, resolvedTag, readRequest, condition, timeoutMs, intervalMs)
            : new BatchAssertStep(stepIndex, stepName, stepOnError, targetServer, resolvedTag, readRequest, condition);
    }

    private static BatchConditionSpec? ParseCondition(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        TagDataType dataType,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var condRaw = JsoncLineIndexer.ReadRequiredString(stepEl, stepPath, "condition", propertyLines, fullPath, errors, out var hasCond);
        if (!hasCond)
        {
            return null;
        }

        if (!TryParseConditionOperator(condRaw, out var condOp))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.condition", "condition", condRaw, propertyLines, $"Step {stepIndex} ('{stepName}'): invalid condition '{condRaw}'. Expected eq, ne, gt, gte, lt, lte, or range."));
            return null;
        }

        var hasExpected = stepEl.TryGetProperty("expected", out var expectedEl);
        var hasMin = stepEl.TryGetProperty("min", out var minEl);
        var hasMax = stepEl.TryGetProperty("max", out var maxEl);
        var hasTolerance = stepEl.TryGetProperty("tolerance", out var toleranceEl);

        if (dataType == TagDataType.Bool)
        {
            if (condOp is not (BatchConditionOperator.Eq or BatchConditionOperator.Ne))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.condition", "condition", condRaw, propertyLines, $"Step {stepIndex} ('{stepName}'): condition '{condRaw}' is not supported for BOOL (only eq and ne are allowed)."));
                return null;
            }

            if (hasTolerance)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tolerance", "tolerance", toleranceEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'tolerance' is not allowed for BOOL."));
                return null;
            }

            if (hasMin || hasMax)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "min", null, propertyLines, $"Step {stepIndex} ('{stepName}'): 'min'/'max' are only allowed with condition 'range'."));
                return null;
            }

            if (!hasExpected)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "expected", null, propertyLines, $"Step {stepIndex} ('{stepName}'): condition '{condRaw}' requires 'expected'."));
                return null;
            }

            if (!TryElementToScalarString(expectedEl, out var boolText, out var boolErr)
                || !ModbusValueEncoder.TryEncodeBool(boolText, out var expectedBool, out boolErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.expected", "expected", expectedEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): {boolErr}"));
                return null;
            }

            var display = BatchConditionEvaluator.FormatConditionText(condOp, expectedBool ? "true" : "false", null, null, null);
            return new BatchConditionSpec(condOp, dataType, display, ExpectedBool: expectedBool);
        }

        if (dataType is TagDataType.Hex16 or TagDataType.Hex32)
        {
            if (condOp is not (BatchConditionOperator.Eq or BatchConditionOperator.Ne))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.condition", "condition", condRaw, propertyLines, $"Step {stepIndex} ('{stepName}'): condition '{condRaw}' is not supported for {RawReadService.ToCanonicalDataTypeToken(dataType)} (only eq and ne are allowed)."));
                return null;
            }

            if (hasTolerance)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tolerance", "tolerance", toleranceEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'tolerance' is not allowed for {RawReadService.ToCanonicalDataTypeToken(dataType)}."));
                return null;
            }

            if (hasMin || hasMax)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "min", null, propertyLines, $"Step {stepIndex} ('{stepName}'): 'min'/'max' are only allowed with condition 'range'."));
                return null;
            }

            if (!hasExpected)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "expected", null, propertyLines, $"Step {stepIndex} ('{stepName}'): condition '{condRaw}' requires 'expected'."));
                return null;
            }

            if (!TryElementToHex(expectedEl, dataType, out var expectedHex, out var hexErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.expected", "expected", expectedEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): {hexErr}"));
                return null;
            }

            var hexText = BatchConditionEvaluator.FormatHex(dataType, expectedHex);
            var display = BatchConditionEvaluator.FormatConditionText(condOp, hexText, null, null, null);
            return new BatchConditionSpec(condOp, dataType, display, ExpectedHex: expectedHex);
        }

        // Numeric types
        if (condOp == BatchConditionOperator.Range)
        {
            if (hasExpected)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.expected", "expected", expectedEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'expected' cannot be combined with condition 'range'; use 'min' and 'max'."));
            }

            if (hasTolerance)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tolerance", "tolerance", toleranceEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'tolerance' is only allowed on numeric 'eq' or 'ne' conditions."));
            }

            if (!hasMin)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "min", null, propertyLines, $"Step {stepIndex} ('{stepName}'): condition 'range' requires 'min'."));
            }

            if (!hasMax)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "max", null, propertyLines, $"Step {stepIndex} ('{stepName}'): condition 'range' requires 'max'."));
            }

            if (!hasMin || !hasMax || hasExpected || hasTolerance)
            {
                return null;
            }

            if (!TryParseFiniteNumber(minEl, out var minDec, out var minDouble, out var minText, out var minErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.min", "min", minEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid 'min': {minErr}"));
                return null;
            }

            if (!TryParseFiniteNumber(maxEl, out var maxDec, out var maxDouble, out var maxText, out var maxErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.max", "max", maxEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid 'max': {maxErr}"));
                return null;
            }

            var outOfOrder = minDec is not null && maxDec is not null
                ? minDec.Value > maxDec.Value
                : minDouble > maxDouble;
            if (outOfOrder)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.min", "min", minText, propertyLines, $"Step {stepIndex} ('{stepName}'): 'min' ({minText}) must be <= 'max' ({maxText})."));
                return null;
            }

            var rangeDisplay = BatchConditionEvaluator.FormatConditionText(condOp, null, minText, maxText, null);
            return new BatchConditionSpec(
                condOp,
                dataType,
                rangeDisplay,
                MinDecimal: minDec,
                MinDouble: minDouble,
                MaxDecimal: maxDec,
                MaxDouble: maxDouble);
        }

        // Non-range numeric condition
        if (hasMin || hasMax)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "min", null, propertyLines, $"Step {stepIndex} ('{stepName}'): 'min'/'max' are only allowed with condition 'range'."));
        }

        if (hasTolerance && condOp is not (BatchConditionOperator.Eq or BatchConditionOperator.Ne))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tolerance", "tolerance", toleranceEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'tolerance' is only allowed on numeric 'eq' or 'ne' conditions."));
            return null;
        }

        if (!hasExpected)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "expected", null, propertyLines, $"Step {stepIndex} ('{stepName}'): condition '{condRaw}' requires 'expected'."));
            return null;
        }

        if (!TryParseFiniteNumber(expectedEl, out var expDec, out var expDouble, out var expText, out var expErr))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.expected", "expected", expectedEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid 'expected': {expErr}"));
            return null;
        }

        decimal? tolDec = null;
        double? tolDouble = null;
        string? tolText = null;
        if (hasTolerance)
        {
            if (!TryParseFiniteNumber(toleranceEl, out tolDec, out var parsedTolDouble, out tolText, out var tolErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tolerance", "tolerance", toleranceEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid 'tolerance': {tolErr}"));
                return null;
            }

            tolDouble = parsedTolDouble;
            if (parsedTolDouble < 0.0 || (tolDec is { } td && td < 0m))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.tolerance", "tolerance", tolText, propertyLines, $"Step {stepIndex} ('{stepName}'): 'tolerance' ({tolText}) must be >= 0."));
                return null;
            }
        }

        var condDisplay = BatchConditionEvaluator.FormatConditionText(condOp, expText, null, null, tolText);
        return new BatchConditionSpec(
            condOp,
            dataType,
            condDisplay,
            ExpectedDecimal: expDec,
            ExpectedDouble: expDouble,
            ToleranceDecimal: tolDec,
            ToleranceDouble: tolDouble);
    }

    private static BatchDelayStep? ParseDelayStep(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        BatchErrorPolicy? stepOnError,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var durationMs = JsoncLineIndexer.ReadRequiredIntInRange(stepEl, stepPath, "duration_ms", 0, int.MaxValue, propertyLines, fullPath, errors, out var valid);
        return valid ? new BatchDelayStep(stepIndex, stepName, stepOnError, durationMs) : null;
    }

    private static BatchStep? ParsePollingControlStep(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        BatchErrorPolicy? stepOnError,
        SessionManifest? manifest,
        bool isStart,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var hasTarget = stepEl.TryGetProperty("target", out var targetEl);
        var hasTargets = stepEl.TryGetProperty("targets", out var targetsEl);

        if (hasTarget && hasTargets)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "target", null, propertyLines, $"Step {stepIndex} ('{stepName}'): specify either 'target' or 'targets', not both."));
            return null;
        }

        var resolvedTargets = new List<TargetServerConfig>();
        if (hasTarget)
        {
            var resolved = ResolveEnabledTargetServer(targetEl, stepIndex, stepName, $"{stepPath}.target", manifest, propertyLines, fullPath, errors);
            if (resolved is null)
            {
                return null;
            }

            resolvedTargets.Add(resolved);
        }
        else if (hasTargets)
        {
            if (targetsEl.ValueKind != JsonValueKind.Array || targetsEl.GetArrayLength() == 0)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.targets", "targets", targetsEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'targets' must be a non-empty array of Target Server names."));
                return null;
            }

            var tIdx = 0;
            var allOk = true;
            foreach (var itemEl in targetsEl.EnumerateArray())
            {
                var resolved = ResolveEnabledTargetServer(itemEl, stepIndex, stepName, $"{stepPath}.targets[{tIdx}]", manifest, propertyLines, fullPath, errors);
                if (resolved is null)
                {
                    allOk = false;
                }
                else
                {
                    resolvedTargets.Add(resolved);
                }

                tIdx++;
            }

            if (!allOk)
            {
                return null;
            }
        }

        return isStart
            ? new BatchStartPollingStep(stepIndex, stepName, stepOnError, resolvedTargets)
            : new BatchStopPollingStep(stepIndex, stepName, stepOnError, resolvedTargets);
    }

    private static ResolvedTag? ResolveReadableTag(
        JsonElement tagEl,
        int stepIndex,
        string stepName,
        string jsonPath,
        string column,
        SessionManifest? manifest,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors,
        bool isElement = false)
    {
        var propPath = isElement ? jsonPath : $"{jsonPath}.{column}";
        var tagName = tagEl.ValueKind == JsonValueKind.String ? tagEl.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(tagName))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, propPath, column, tagEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): Tag Name must be a non-empty string."));
            return null;
        }

        if (manifest is null)
        {
            return null;
        }

        if (!manifest.TryFindTag(tagName, out var resolved) || resolved is null)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, propPath, column, tagName, propertyLines, $"Step {stepIndex} ('{stepName}'): Tag '{tagName}' was not found in any enabled Target Server."));
            return null;
        }

        if (resolved.Definition.Access == TagAccess.Wo)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, propPath, column, tagName, propertyLines, $"Step {stepIndex} ('{stepName}'): cannot read write-only Tag '{resolved.TagName}' (Access=WO)."));
            return null;
        }

        return resolved;
    }

    private static TargetServerConfig? ResolveEnabledTargetServer(
        JsonElement targetEl,
        int stepIndex,
        string stepName,
        string jsonPath,
        SessionManifest? manifest,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var name = targetEl.ValueKind == JsonValueKind.String ? targetEl.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(name))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, jsonPath, "target", targetEl.GetRawText(), propertyLines, $"Step {stepIndex} ('{stepName}'): 'target' must be a non-empty Target Server name string."));
            return null;
        }

        if (manifest is null)
        {
            return null;
        }

        var enabled = manifest.EnabledTargetServers.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (enabled is not null)
        {
            return enabled;
        }

        var disabled = manifest.TargetServers.FirstOrDefault(s => !s.Enabled && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        var msg = disabled is not null
            ? $"Step {stepIndex} ('{stepName}'): Target Server '{disabled.Name}' is disabled (enabled: false) in the Session Manifest."
            : $"Step {stepIndex} ('{stepName}'): unknown Target Server '{name}'.";
        errors.Add(JsoncLineIndexer.ErrorAt(fullPath, jsonPath, "target", name, propertyLines, msg));
        return null;
    }

    private static TargetServerConfig? ResolveRawStepTarget(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        SessionManifest? manifest,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        if (stepEl.TryGetProperty("target", out var targetEl))
        {
            return ResolveEnabledTargetServer(targetEl, stepIndex, stepName, $"{stepPath}.target", manifest, propertyLines, fullPath, errors);
        }

        if (manifest is null)
        {
            return null;
        }

        if (manifest.EnabledTargetServers.Count == 1)
        {
            return manifest.EnabledTargetServers[0];
        }

        errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "target", null, propertyLines, $"Step {stepIndex} ('{stepName}'): raw-address steps require 'target' when multiple Target Servers ({manifest.EnabledTargetServers.Count}) are enabled."));
        return null;
    }

    private static RawReadRequest? TryBuildRawReadRequest(
        JsonElement stepEl,
        int stepIndex,
        string stepName,
        string stepPath,
        TargetServerConfig? target,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        var addressText = JsoncLineIndexer.ReadOptionalString(stepEl, stepPath, "address", propertyLines, fullPath, errors);
        var fc = JsoncLineIndexer.ReadNullableIntInRange(stepEl, stepPath, "fc", 0, 255, propertyLines, fullPath, errors);
        var addr = JsoncLineIndexer.ReadNullableIntInRange(stepEl, stepPath, "addr", 0, 65535, propertyLines, fullPath, errors);
        var count = JsoncLineIndexer.ReadNullableIntInRange(stepEl, stepPath, "count", 1, ModbusPduCodec.MaxBitQuantity, propertyLines, fullPath, errors);

        var hasAddress = !string.IsNullOrWhiteSpace(addressText);
        var hasFcOrAddr = fc is not null || addr is not null;

        if (hasAddress && hasFcOrAddr)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "address", addressText, propertyLines, $"Step {stepIndex} ('{stepName}'): specify either 'address' or ('fc' and 'addr'), not both."));
            return null;
        }

        ModbusAddress startAddress;
        if (hasAddress)
        {
            if (!ModbusAddress.TryParse(addressText, out startAddress, out var addrErr))
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.address", "address", addressText, propertyLines, $"Step {stepIndex} ('{stepName}'): {addrErr}"));
                return null;
            }
        }
        else if (fc is not null && addr is not null)
        {
            if (fc.Value is < 1 or > 4)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.fc", "fc", fc.Value.ToString(CultureInfo.InvariantCulture), propertyLines, $"Step {stepIndex} ('{stepName}'): invalid read fc {fc.Value}. Expected 1, 2, 3, or 4."));
                return null;
            }

            startAddress = new ModbusAddress(ModbusAddress.AreaFromReadFunctionCode((ModbusFunctionCode)fc.Value), (ushort)addr.Value);
        }
        else
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "fc", null, propertyLines, $"Step {stepIndex} ('{stepName}'): both 'fc' and 'addr' must be specified together."));
            return null;
        }

        var isBitArea = startAddress.Area is ModbusArea.Coil or ModbusArea.DiscreteInput;
        var isBitIndexed = startAddress.BitIndex is not null;
        var typeText = JsoncLineIndexer.ReadOptionalString(stepEl, stepPath, "data_type", propertyLines, fullPath, errors);

        TagDataType dataType;
        if (string.IsNullOrWhiteSpace(typeText))
        {
            dataType = isBitArea || isBitIndexed ? TagDataType.Bool : TagDataType.UInt16;
        }
        else if (!ConfigurationParsingHelpers.TryParseDataType(typeText, out dataType))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.data_type", "data_type", typeText, propertyLines, $"Step {stepIndex} ('{stepName}'): invalid data_type '{typeText}'."));
            return null;
        }

        if ((isBitArea || isBitIndexed) && dataType != TagDataType.Bool)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.data_type", "data_type", typeText, propertyLines, $"Step {stepIndex} ('{stepName}'): address '{startAddress}' requires data_type BOOL, not {dataType}."));
            return null;
        }

        var endianText = JsoncLineIndexer.ReadOptionalString(stepEl, stepPath, "endianness", propertyLines, fullPath, errors) ?? "ABCD";
        if (!ConfigurationParsingHelpers.TryParseEndianness(endianText, out var endianness))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.endianness", "endianness", endianText, propertyLines, $"Step {stepIndex} ('{stepName}'): invalid endianness '{endianText}'."));
            return null;
        }

        if (isBitIndexed && endianness is RegisterEndianness.Badc or RegisterEndianness.Dcba)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.endianness", "endianness", endianText, propertyLines, $"Step {stepIndex} ('{stepName}'): bit-indexed address '{startAddress}' does not allow byte-swapped endianness {endianText}."));
            return null;
        }

        var scaleMultText = ReadOptionalNumericOrString(stepEl, stepPath, "scale_multiplier", propertyLines, fullPath, errors);
        var scaleOffsetText = ReadOptionalNumericOrString(stepEl, stepPath, "scale_offset", propertyLines, fullPath, errors);
        if (!LinearScale.TryParse(scaleMultText, scaleOffsetText, out var scale, out var scaleErr))
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "scale_multiplier", scaleMultText, propertyLines, $"Step {stepIndex} ('{stepName}'): {scaleErr}"));
            return null;
        }

        var scaleTypeErr = scale.ValidateForDataType(dataType);
        if (scaleTypeErr is not null)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "scale_multiplier", scaleMultText, propertyLines, $"Step {stepIndex} ('{stepName}'): {scaleTypeErr}"));
            return null;
        }

        var elementWidth = isBitArea ? (ushort)1 : RegisterWireCodec.GetRegisterWidth(dataType);
        int quantity;
        if (count is null)
        {
            quantity = elementWidth;
        }
        else
        {
            quantity = count.Value;
            if (isBitIndexed && quantity != 1)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.count", "count", quantity.ToString(CultureInfo.InvariantCulture), propertyLines, $"Step {stepIndex} ('{stepName}'): bit-indexed address '{startAddress}' only supports count 1."));
                return null;
            }

            var maxQuantity = isBitArea ? ModbusPduCodec.MaxBitQuantity : ModbusPduCodec.MaxRegisterQuantity;
            if (quantity < 1 || quantity > maxQuantity)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.count", "count", quantity.ToString(CultureInfo.InvariantCulture), propertyLines, $"Step {stepIndex} ('{stepName}'): count {quantity} for {startAddress.AreaToken} must be between 1 and {maxQuantity}."));
                return null;
            }

            if (quantity % elementWidth != 0)
            {
                errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{stepPath}.count", "count", quantity.ToString(CultureInfo.InvariantCulture), propertyLines, $"Step {stepIndex} ('{stepName}'): count {quantity} must be an exact multiple of {RawReadService.ToCanonicalDataTypeToken(dataType)} width ({elementWidth})."));
                return null;
            }
        }

        if (startAddress.Offset + quantity > ModbusPduCodec.AddressSpaceSize)
        {
            errors.Add(JsoncLineIndexer.ErrorAt(fullPath, stepPath, "count", quantity.ToString(CultureInfo.InvariantCulture), propertyLines, $"Step {stepIndex} ('{stepName}'): address range [{startAddress.Offset}, {startAddress.Offset + quantity - 1}] exceeds Modbus address space (0..65535)."));
            return null;
        }

        if (target is null)
        {
            return null;
        }

        return new RawReadRequest(
            target.ToTcpConnectionOptions(),
            target.UnitId,
            startAddress,
            (ushort)quantity,
            dataType,
            endianness,
            scale,
            TimeSpan.FromMilliseconds(target.PollTimeoutMs));
    }

    private static string? ReadOptionalNumericOrString(
        JsonElement obj,
        string objectPath,
        string propertyName,
        Dictionary<string, int> propertyLines,
        string fullPath,
        List<ValidationError> errors)
    {
        if (!obj.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.Number)
        {
            return el.GetRawText();
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        errors.Add(JsoncLineIndexer.ErrorAt(fullPath, $"{objectPath}.{propertyName}", propertyName, el.GetRawText(), propertyLines, $"Property '{propertyName}' must be a number or string."));
        return null;
    }

    private static bool TryElementToScalarString(JsonElement el, out string? value, out string? error)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                value = el.GetString();
                error = null;
                return true;
            case JsonValueKind.Number:
                value = el.GetRawText();
                error = null;
                return true;
            case JsonValueKind.True:
                value = "true";
                error = null;
                return true;
            case JsonValueKind.False:
                value = "false";
                error = null;
                return true;
            default:
                value = null;
                error = $"Expected string, number, or boolean (got {el.ValueKind}).";
                return false;
        }
    }

    private static bool TryElementToMaskString(JsonElement el, out string? maskText, out string? error)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                maskText = el.GetString();
                error = null;
                return true;
            case JsonValueKind.Number when el.TryGetInt32(out var intVal) && intVal is >= 0 and <= 65535:
                maskText = $"0x{intVal:X4}";
                error = null;
                return true;
            default:
                maskText = null;
                error = "Mask must be a hex string (e.g. '0xFFFE') or integer 0..65535.";
                return false;
        }
    }

    private static bool TryElementToHex(JsonElement el, TagDataType dataType, out ulong value, out string? error)
    {
        value = 0;
        if (!TryElementToScalarString(el, out var rawText, out error) || string.IsNullOrWhiteSpace(rawText))
        {
            error ??= $"Expected hexadecimal value for {RawReadService.ToCanonicalDataTypeToken(dataType)}.";
            return false;
        }

        var trimmed = rawText.Trim();
        ulong parsed;
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!ulong.TryParse(trimmed.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed))
            {
                error = $"Invalid hexadecimal value '{trimmed}'.";
                return false;
            }
        }
        else if (!ulong.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out parsed))
        {
            error = $"Invalid {RawReadService.ToCanonicalDataTypeToken(dataType)} value '{trimmed}'. Expected 0x... hex or non-negative integer.";
            return false;
        }

        var max = dataType == TagDataType.Hex16 ? (ulong)ushort.MaxValue : uint.MaxValue;
        if (parsed > max)
        {
            error = $"Value '{trimmed}' exceeds range for {RawReadService.ToCanonicalDataTypeToken(dataType)} (0..0x{max:X}).";
            return false;
        }

        value = parsed;
        error = null;
        return true;
    }

    private static bool TryParseFiniteNumber(
        JsonElement el,
        out decimal? decimalValue,
        out double doubleValue,
        out string text,
        out string? error)
    {
        decimalValue = null;
        doubleValue = 0.0;
        text = string.Empty;

        if (el.ValueKind == JsonValueKind.Number)
        {
            text = el.GetRawText();
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            text = el.GetString()?.Trim() ?? string.Empty;
        }
        else
        {
            error = $"Expected numeric value (got {el.ValueKind}).";
            return false;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out doubleValue) || !double.IsFinite(doubleValue))
        {
            error = $"'{text}' is not a valid finite number.";
            return false;
        }

        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDec))
        {
            decimalValue = parsedDec;
        }

        error = null;
        return true;
    }

    private static bool TryParseErrorPolicy(string? text, out BatchErrorPolicy policy)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "stop":
                policy = BatchErrorPolicy.Stop;
                return true;
            case "continue":
                policy = BatchErrorPolicy.Continue;
                return true;
            default:
                policy = BatchErrorPolicy.Stop;
                return false;
        }
    }

    private static bool TryParseOp(string? text, out BatchStepOp op)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "read":
                op = BatchStepOp.Read;
                return true;
            case "write":
                op = BatchStepOp.Write;
                return true;
            case "assert":
                op = BatchStepOp.Assert;
                return true;
            case "wait_until":
                op = BatchStepOp.WaitUntil;
                return true;
            case "delay":
                op = BatchStepOp.Delay;
                return true;
            case "start_polling":
                op = BatchStepOp.StartPolling;
                return true;
            case "stop_polling":
                op = BatchStepOp.StopPolling;
                return true;
            default:
                op = default;
                return false;
        }
    }

    private static bool TryParseConditionOperator(string? text, out BatchConditionOperator op)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "eq":
                op = BatchConditionOperator.Eq;
                return true;
            case "ne":
                op = BatchConditionOperator.Ne;
                return true;
            case "gt":
                op = BatchConditionOperator.Gt;
                return true;
            case "gte":
                op = BatchConditionOperator.Gte;
                return true;
            case "lt":
                op = BatchConditionOperator.Lt;
                return true;
            case "lte":
                op = BatchConditionOperator.Lte;
                return true;
            case "range":
                op = BatchConditionOperator.Range;
                return true;
            default:
                op = default;
                return false;
        }
    }

    private static string? ResolveCliManifestPath(string? cliManifestPath) =>
        string.IsNullOrWhiteSpace(cliManifestPath) ? null : Path.GetFullPath(cliManifestPath.Trim());
}
