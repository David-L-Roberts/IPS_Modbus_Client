using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Batch;

/// <summary>
/// Evaluates decoded Modbus values against <see cref="BatchConditionSpec"/> with exact <see cref="decimal"/>
/// precision for integer types, <c>tolerance</c> strictly for numeric <c>eq</c>/<c>ne</c>, inclusive
/// <c>range</c>, and spec §9.2 <c>NaN</c> semantics.
/// </summary>
public static class BatchConditionEvaluator
{
    public static BatchConditionEvalResult Evaluate(DecodedModbusValue actual, BatchConditionSpec condition)
    {
        ArgumentNullException.ThrowIfNull(condition);

        var actualDisplay = actual.ToInvariantString();

        if (condition.DataType == TagDataType.Bool)
        {
            var actualBool = actual.AsBool();
            var expectedBool = condition.ExpectedBool!.Value;
            var matched = condition.Operator switch
            {
                BatchConditionOperator.Eq => actualBool == expectedBool,
                BatchConditionOperator.Ne => actualBool != expectedBool,
                _ => throw new InvalidOperationException($"Unsupported condition operator '{condition.Operator}' for BOOL."),
            };

            return matched
                ? new BatchConditionEvalResult(true, actualDisplay, null)
                : new BatchConditionEvalResult(false, actualDisplay, $"Assertion failed: actual={actualDisplay}, expected {condition.DisplayText}.");
        }

        if (condition.DataType is TagDataType.Hex16 or TagDataType.Hex32)
        {
            var actualHex = actual.AsUnsignedInt();
            var expectedHex = condition.ExpectedHex!.Value;
            var matched = condition.Operator switch
            {
                BatchConditionOperator.Eq => actualHex == expectedHex,
                BatchConditionOperator.Ne => actualHex != expectedHex,
                _ => throw new InvalidOperationException($"Unsupported condition operator '{condition.Operator}' for {condition.DataType}."),
            };

            return matched
                ? new BatchConditionEvalResult(true, actualDisplay, null)
                : new BatchConditionEvalResult(false, actualDisplay, $"Assertion failed: actual={actualDisplay}, expected {condition.DisplayText}.");
        }

        // Check NaN explicitly for floating-point values (spec §9.2).
        if (IsNaN(actual))
        {
            var nanMatched = condition.Operator == BatchConditionOperator.Ne;
            return nanMatched
                ? new BatchConditionEvalResult(true, "NaN", null)
                : new BatchConditionEvalResult(false, "NaN", $"Assertion failed: actual: \"NaN\", expected {condition.DisplayText}.");
        }

        // Prefer exact decimal comparison when the actual value and condition bounds all have decimal representation.
        if (TryGetDecimal(actual, out var actualDec) && HasExactDecimalBounds(condition))
        {
            var decMatched = EvaluateDecimal(actualDec, condition);
            return decMatched
                ? new BatchConditionEvalResult(true, actualDisplay, null)
                : new BatchConditionEvalResult(false, actualDisplay, $"Assertion failed: actual={actualDisplay}, expected {condition.DisplayText}.");
        }

        var actualDouble = GetDouble(actual);
        var doubleMatched = EvaluateDouble(actualDouble, condition);
        return doubleMatched
            ? new BatchConditionEvalResult(true, actualDisplay, null)
            : new BatchConditionEvalResult(false, actualDisplay, $"Assertion failed: actual={actualDisplay}, expected {condition.DisplayText}.");
    }

    private static bool IsNaN(DecodedModbusValue value) => value.Kind switch
    {
        DecodedValueKind.Float32 => float.IsNaN(value.AsFloat32()),
        DecodedValueKind.Float64 => double.IsNaN(value.AsFloat64()),
        _ => false,
    };

    private static bool TryGetDecimal(DecodedModbusValue value, out decimal dec)
    {
        switch (value.Kind)
        {
            case DecodedValueKind.SignedInt:
                dec = value.AsSignedInt();
                return true;
            case DecodedValueKind.UnsignedInt:
                dec = value.AsUnsignedInt();
                return true;
            case DecodedValueKind.Decimal:
                dec = value.AsDecimal();
                return true;
            default:
                dec = 0m;
                return false;
        }
    }

    private static bool HasExactDecimalBounds(BatchConditionSpec condition) => condition.Operator switch
    {
        BatchConditionOperator.Range => condition.MinDecimal is not null && condition.MaxDecimal is not null,
        BatchConditionOperator.Eq or BatchConditionOperator.Ne =>
            condition.ExpectedDecimal is not null
            && (condition.ToleranceDecimal is not null || condition.ToleranceDouble is null),
        _ => condition.ExpectedDecimal is not null,
    };

    private static double GetDouble(DecodedModbusValue value) => value.Kind switch
    {
        DecodedValueKind.SignedInt => value.AsSignedInt(),
        DecodedValueKind.UnsignedInt => value.AsUnsignedInt(),
        DecodedValueKind.Decimal => (double)value.AsDecimal(),
        DecodedValueKind.Float32 => value.AsFloat32(),
        DecodedValueKind.Float64 => value.AsFloat64(),
        _ => throw new InvalidOperationException($"Cannot convert {value.Kind} to double."),
    };

    private static bool EvaluateDecimal(decimal actual, BatchConditionSpec condition)
    {
        if (condition.Operator == BatchConditionOperator.Range)
        {
            return actual >= condition.MinDecimal!.Value && actual <= condition.MaxDecimal!.Value;
        }

        var expected = condition.ExpectedDecimal!.Value;
        var tolerance = condition.ToleranceDecimal ?? 0m;
        return condition.Operator switch
        {
            BatchConditionOperator.Eq => Math.Abs(actual - expected) <= tolerance,
            BatchConditionOperator.Ne => Math.Abs(actual - expected) > tolerance,
            BatchConditionOperator.Gt => actual > expected,
            BatchConditionOperator.Gte => actual >= expected,
            BatchConditionOperator.Lt => actual < expected,
            BatchConditionOperator.Lte => actual <= expected,
            _ => throw new InvalidOperationException($"Unsupported condition operator '{condition.Operator}'."),
        };
    }

    private static bool EvaluateDouble(double actual, BatchConditionSpec condition)
    {
        if (condition.Operator == BatchConditionOperator.Range)
        {
            var min = condition.MinDouble ?? (double)condition.MinDecimal!.Value;
            var max = condition.MaxDouble ?? (double)condition.MaxDecimal!.Value;
            return actual >= min && actual <= max;
        }

        var expected = condition.ExpectedDouble ?? (double)condition.ExpectedDecimal!.Value;
        var tolerance = condition.ToleranceDouble ?? (condition.ToleranceDecimal is { } td ? (double)td : 0.0);
        return condition.Operator switch
        {
            BatchConditionOperator.Eq => Math.Abs(actual - expected) <= tolerance,
            BatchConditionOperator.Ne => Math.Abs(actual - expected) > tolerance,
            BatchConditionOperator.Gt => actual > expected,
            BatchConditionOperator.Gte => actual >= expected,
            BatchConditionOperator.Lt => actual < expected,
            BatchConditionOperator.Lte => actual <= expected,
            _ => throw new InvalidOperationException($"Unsupported condition operator '{condition.Operator}'."),
        };
    }

    public static string FormatConditionText(
        BatchConditionOperator op,
        string? expectedText,
        string? minText,
        string? maxText,
        string? toleranceText)
    {
        var opToken = BatchTokens.ToOperatorToken(op);
        if (op == BatchConditionOperator.Range)
        {
            return $"range [{minText}, {maxText}]";
        }

        if (!string.IsNullOrEmpty(toleranceText))
        {
            return $"{opToken} {expectedText} (+/- {toleranceText})";
        }

        return $"{opToken} {expectedText}";
    }

    public static string FormatHex(TagDataType dataType, ulong value) =>
        dataType == TagDataType.Hex16
            ? $"0x{value.ToString("X4", CultureInfo.InvariantCulture)}"
            : $"0x{value.ToString("X8", CultureInfo.InvariantCulture)}";
}
