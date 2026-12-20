using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core;

/// <summary>
/// Linear engineering scaling parameters (<c>y = mx + c</c>) with exact identity bypass
/// and lossless <see cref="decimal"/> support for integer types.
/// </summary>
public readonly record struct LinearScale
{
    public static LinearScale Identity { get; } = new(1.0, 0.0, 1m, 0m);

    public double Multiplier { get; }
    public double Offset { get; }
    public decimal? ExactMultiplier { get; }
    public decimal? ExactOffset { get; }

    public bool IsIdentity =>
        (ExactMultiplier is { } em ? em == 1m : Multiplier == 1.0)
        && (ExactOffset is { } ec ? ec == 0m : Offset == 0.0);

    public LinearScale(decimal multiplier, decimal offset)
        : this((double)multiplier, (double)offset, multiplier, offset)
    {
    }

    public LinearScale(double multiplier, double offset, decimal? exactMultiplier = null, decimal? exactOffset = null)
    {
        if (!double.IsFinite(multiplier) || multiplier == 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(multiplier), multiplier, "Scale multiplier must be finite and non-zero.");
        }

        if (!double.IsFinite(offset))
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Scale offset must be finite.");
        }

        Multiplier = multiplier;
        Offset = offset;
        ExactMultiplier = exactMultiplier;
        ExactOffset = exactOffset;
    }

    public static bool TryParse(
        string? multiplierText,
        string? offsetText,
        out LinearScale scale,
        out string? error)
    {
        scale = default;

        var multStr = string.IsNullOrWhiteSpace(multiplierText) ? "1.0" : multiplierText.Trim();
        var offStr = string.IsNullOrWhiteSpace(offsetText) ? "0.0" : offsetText.Trim();

        if (!double.TryParse(multStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var multDouble)
            || !double.IsFinite(multDouble))
        {
            error = $"Scale multiplier '{multiplierText}' must be a finite number.";
            return false;
        }

        if (multDouble == 0.0)
        {
            error = "Scale multiplier cannot be 0.";
            return false;
        }

        if (!double.TryParse(offStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var offDouble)
            || !double.IsFinite(offDouble))
        {
            error = $"Scale offset '{offsetText}' must be a finite number.";
            return false;
        }

        decimal? exactMult = decimal.TryParse(multStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var dm) ? dm : null;
        decimal? exactOff = decimal.TryParse(offStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var dOff) ? dOff : null;

        scale = new LinearScale(multDouble, offDouble, exactMult, exactOff);
        error = null;
        return true;
    }

    public string? ValidateForDataType(TagDataType dataType)
    {
        if (!IsIdentity && dataType is TagDataType.Bool or TagDataType.Hex16 or TagDataType.Hex32)
        {
            return $"Non-identity scaling (m={Multiplier.ToString(CultureInfo.InvariantCulture)}, c={Offset.ToString(CultureInfo.InvariantCulture)}) is not allowed for data type {dataType}.";
        }

        return null;
    }
}
