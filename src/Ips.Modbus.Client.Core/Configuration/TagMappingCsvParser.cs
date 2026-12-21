using System.Globalization;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Zero-dependency collect-all parser and validator for 15-column Tag Mapping CSV files (spec §4.1–§4.6).
/// </summary>
public static class TagMappingCsvParser
{
    public const string ColProtocol = "Protocol";
    public const string ColAddress = "Address";
    public const string ColTagName = "TagName";
    public const string ColAccess = "Access";
    public const string ColDataType = "DataType";
    public const string ColEndianness = "Endianness";
    public const string ColScaleMultiplier = "ScaleMultiplier";
    public const string ColScaleOffset = "ScaleOffset";
    public const string ColUnits = "Units";
    public const string ColPollMultiplier = "PollMultiplier";
    public const string ColHistoryMode = "HistoryMode";
    public const string ColHistoryDeadband = "HistoryDeadband";
    public const string ColHistoryMinSampleTimeMs = "HistoryMinSampleTimeMs";
    public const string ColHistoryMaxSampleTimeMs = "HistoryMaxSampleTimeMs";
    public const string ColDescription = "Description";

    private static readonly string[] RequiredColumns =
    [
        ColProtocol,
        ColAddress,
        ColTagName,
        ColAccess,
        ColDataType,
        ColEndianness,
        ColScaleMultiplier,
        ColScaleOffset,
        ColUnits,
        ColPollMultiplier,
        ColHistoryMode,
        ColHistoryDeadband,
        ColHistoryMinSampleTimeMs,
        ColHistoryMaxSampleTimeMs,
        ColDescription,
    ];

    private static readonly HashSet<string> RequiredColumnSet = new(RequiredColumns, StringComparer.OrdinalIgnoreCase);

    public static TagMappingCsvResult LoadFromFile(string filePath, ProtocolKind targetProtocol)
    {
        if (!ConfigurationParsingHelpers.TryReadStrictUtf8File(filePath, "Tag Mapping CSV", out var fullPath, out var content, out var error))
        {
            return new TagMappingCsvResult(fullPath, [], [error!]);
        }

        return Parse(content!, fullPath, targetProtocol);
    }

    public static TagMappingCsvResult Parse(string csvContent, string sourcePath, ProtocolKind targetProtocol)
    {
        ArgumentNullException.ThrowIfNull(csvContent);
        ArgumentNullException.ThrowIfNull(sourcePath);

        var (records, syntaxErrors) = Rfc4180CsvReader.Read(csvContent, sourcePath);
        var errors = new List<ValidationError>(syntaxErrors);

        if (records.Count == 0)
        {
            errors.Add(new ValidationError(
                sourcePath,
                Line: null,
                Column: null,
                Value: null,
                "Tag Mapping CSV is empty or missing the header row."));
            return new TagMappingCsvResult(sourcePath, [], errors);
        }

        var headerRecord = records[0];
        var headerCount = headerRecord.Fields.Count;
        var columnMap = ValidateHeaders(headerRecord, sourcePath, errors, out var canValidateRows);

        if (!canValidateRows)
        {
            return new TagMappingCsvResult(sourcePath, [], errors);
        }

        var tags = new List<TagDefinition>();
        var seenTagLines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var matchedProtocolRows = 0;

        for (var i = 1; i < records.Count; i++)
        {
            var record = records[i];
            if (record.Fields.Count != headerCount)
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    record.LineNumber,
                    Column: null,
                    Value: record.Fields.Count.ToString(CultureInfo.InvariantCulture),
                    $"Expected {headerCount} column(s) to match header, found {record.Fields.Count}."));
                continue;
            }

            var tag = ValidateRow(record, columnMap, sourcePath, targetProtocol, seenTagLines, errors, ref matchedProtocolRows);
            if (tag is not null)
            {
                tags.Add(tag);
            }
        }

        if (matchedProtocolRows == 0)
        {
            var protocolToken = ConfigurationParsingHelpers.FormatProtocol(targetProtocol);
            errors.Add(new ValidationError(
                sourcePath,
                Line: null,
                Column: ColProtocol,
                Value: protocolToken,
                $"Zero rows matched Target Server protocol '{protocolToken}'."));
        }

        return new TagMappingCsvResult(sourcePath, tags, errors);
    }

    private static Dictionary<string, int> ValidateHeaders(
        CsvRecord headerRecord,
        string sourcePath,
        List<ValidationError> errors,
        out bool canValidateRows)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hasDuplicate = false;

        for (var col = 0; col < headerRecord.Fields.Count; col++)
        {
            var header = headerRecord.Fields[col].Trim();
            if (string.IsNullOrEmpty(header))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    headerRecord.LineNumber,
                    Column: $"Column[{col + 1}]",
                    Value: headerRecord.Fields[col],
                    "Header column name cannot be blank."));
                hasDuplicate = true;
                continue;
            }

            if (!RequiredColumnSet.Contains(header))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    headerRecord.LineNumber,
                    Column: header,
                    Value: header,
                    $"Unknown extra header column '{header}'."));
                continue;
            }

            if (!map.TryAdd(header, col))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    headerRecord.LineNumber,
                    Column: header,
                    Value: header,
                    $"Duplicate header column '{header}'."));
                hasDuplicate = true;
            }
        }

        var missingAny = false;
        foreach (var required in RequiredColumns)
        {
            if (!map.ContainsKey(required))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    headerRecord.LineNumber,
                    Column: required,
                    Value: null,
                    $"Missing required header column '{required}'."));
                missingAny = true;
            }
        }

        canValidateRows = !missingAny && !hasDuplicate;
        return map;
    }

    private static TagDefinition? ValidateRow(
        CsvRecord record,
        Dictionary<string, int> columnMap,
        string sourcePath,
        ProtocolKind targetProtocol,
        Dictionary<string, int> seenTagLines,
        List<ValidationError> errors,
        ref int matchedProtocolRows)
    {
        var line = record.LineNumber;
        var rowErrorCountStart = errors.Count;

        string Cell(string col) => record.Fields[columnMap[col]].Trim();
        string RawCell(string col) => record.Fields[columnMap[col]];

        // 1. Protocol (validated on every row before filtering)
        var protocolRaw = Cell(ColProtocol);
        var hasProtocol = ConfigurationParsingHelpers.TryParseProtocol(protocolRaw, out var protocol);
        if (!hasProtocol)
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColProtocol,
                protocolRaw,
                $"Invalid Protocol '{protocolRaw}'. Expected ModbusTCP, ModbusRTU, or ModbusUDP."));
        }

        // 2. TagName / Base Tag Name (validated and uniqueness-checked across the ENTIRE file regardless of Protocol)
        var tagName = Cell(ColTagName);
        if (string.IsNullOrEmpty(tagName) || IsNaToken(tagName))
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColTagName,
                tagName,
                "TagName is required and cannot be blank or NA."));
        }
        else
        {
            if (ConfigurationParsingHelpers.ContainsWhitespaceOrControl(tagName))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColTagName,
                    tagName,
                    $"TagName '{tagName}' cannot contain internal whitespace or control characters."));
            }

            if (seenTagLines.TryGetValue(tagName, out var firstLine))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColTagName,
                    tagName,
                    $"Duplicate Base Tag Name '{tagName}' (case-insensitive match with line {firstLine})."));
            }
            else
            {
                seenTagLines[tagName] = line;
            }
        }

        // Filter out valid rows belonging to other protocols after Protocol and whole-file TagName checks.
        if (!hasProtocol)
        {
            return null;
        }

        if (protocol != targetProtocol)
        {
            return null;
        }

        matchedProtocolRows++;

        // 3. Address
        var addressRaw = Cell(ColAddress);
        var hasAddress = false;
        ModbusAddress address = default;
        if (string.IsNullOrEmpty(addressRaw) || IsNaToken(addressRaw))
        {
            errors.Add(new ValidationError(sourcePath, line, ColAddress, addressRaw, "Address is required."));
        }
        else if (ModbusAddress.TryParse(addressRaw, out address, out var addressError))
        {
            hasAddress = true;
        }
        else
        {
            errors.Add(new ValidationError(sourcePath, line, ColAddress, addressRaw, addressError!));
        }

        var isBitArea = hasAddress && address.Area is ModbusArea.Coil or ModbusArea.DiscreteInput;
        var isBitIndexed = hasAddress && address.BitIndex is not null;

        // 4. Access (default RO)
        var accessRaw = Cell(ColAccess);
        TagAccess access = TagAccess.Ro;
        if (IsBlankOrNa(accessRaw))
        {
            access = TagAccess.Ro;
        }
        else if (TryParseAccess(accessRaw, out access))
        {
            if (hasAddress && address.Area is ModbusArea.InputRegister or ModbusArea.DiscreteInput && access is TagAccess.Rw or TagAccess.Wo)
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColAccess,
                    accessRaw,
                    $"Access '{accessRaw}' is not allowed on inherently read-only area {address.AreaToken}."));
            }
        }
        else
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColAccess,
                accessRaw,
                $"Invalid Access '{accessRaw}'. Expected RO, RW, or WO."));
        }

        // 5. DataType (required)
        var dataTypeRaw = Cell(ColDataType);
        TagDataType dataType = default;
        var hasDataType = false;
        if (string.IsNullOrEmpty(dataTypeRaw) || IsNaToken(dataTypeRaw))
        {
            errors.Add(new ValidationError(sourcePath, line, ColDataType, dataTypeRaw, "DataType is required."));
        }
        else if (ConfigurationParsingHelpers.TryParseDataType(dataTypeRaw, out dataType))
        {
            hasDataType = true;
            if ((isBitArea || isBitIndexed) && dataType != TagDataType.Bool)
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColDataType,
                    dataTypeRaw,
                    $"Address '{address}' requires DataType BOOL, not {dataTypeRaw}."));
            }
        }
        else
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColDataType,
                dataTypeRaw,
                $"Invalid DataType '{dataTypeRaw}'. Expected one of BOOL, INT16, UINT16, INT32, UINT32, INT64, UINT64, FLOAT32, FLOAT64, HEX16, HEX32."));
        }

        // Check address wrap-around (startAddress + registerCount <= 65536)
        if (hasAddress && hasDataType)
        {
            var width = isBitArea || isBitIndexed ? 1 : RegisterWireCodec.GetRegisterWidth(dataType);
            if (address.Offset + width > ModbusPduCodec.AddressSpaceSize)
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColAddress,
                    addressRaw,
                    $"Address '{addressRaw}' with DataType {dataTypeRaw} ({width} register(s)) wraps past 65535."));
            }
        }

        // 6. Endianness (default ABCD; ignored and normalized to ABCD on COIL/DI; reject BADC/DCBA on .bit)
        var endianRaw = Cell(ColEndianness);
        var endianness = RegisterEndianness.Abcd;
        if (!isBitArea && !IsBlankOrNa(endianRaw))
        {
            if (ConfigurationParsingHelpers.TryParseEndianness(endianRaw, out var parsedEndian))
            {
                if (isBitIndexed && parsedEndian is RegisterEndianness.Badc or RegisterEndianness.Dcba)
                {
                    errors.Add(new ValidationError(
                        sourcePath,
                        line,
                        ColEndianness,
                        endianRaw,
                        $"Bit-addressed Tag '{address}' does not allow byte-swapped Endianness '{endianRaw}'. Use ABCD or CDAB."));
                }
                else
                {
                    endianness = parsedEndian;
                }
            }
            else
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColEndianness,
                    endianRaw,
                    $"Invalid Endianness '{endianRaw}'. Expected ABCD, CDAB, BADC, or DCBA."));
            }
        }

        // 7 & 8. ScaleMultiplier (default 1.0) & ScaleOffset (default 0.0)
        var multRaw = Cell(ColScaleMultiplier);
        var hasMult = false;
        double multDouble = 1.0;
        decimal? multDecimal = 1m;
        if (IsBlankOrNa(multRaw))
        {
            hasMult = true;
        }
        else if (!double.TryParse(multRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out multDouble)
            || !double.IsFinite(multDouble))
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColScaleMultiplier,
                multRaw,
                $"ScaleMultiplier '{multRaw}' must be a finite number."));
        }
        else if (multDouble == 0.0)
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColScaleMultiplier,
                multRaw,
                "ScaleMultiplier cannot be 0."));
        }
        else
        {
            multDecimal = decimal.TryParse(multRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var dm) ? dm : null;
            hasMult = true;
        }

        var offRaw = Cell(ColScaleOffset);
        var hasOff = false;
        double offDouble = 0.0;
        decimal? offDecimal = 0m;
        if (IsBlankOrNa(offRaw))
        {
            hasOff = true;
        }
        else if (!double.TryParse(offRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out offDouble)
            || !double.IsFinite(offDouble))
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColScaleOffset,
                offRaw,
                $"ScaleOffset '{offRaw}' must be a finite number."));
        }
        else
        {
            offDecimal = decimal.TryParse(offRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var dOff) ? dOff : null;
            hasOff = true;
        }

        if (hasDataType && dataType is TagDataType.Bool or TagDataType.Hex16 or TagDataType.Hex32)
        {
            if (hasMult && (multDecimal is { } em ? em != 1m : multDouble != 1.0))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColScaleMultiplier,
                    multRaw,
                    $"ScaleMultiplier must be 1 for DataType {dataTypeRaw}."));
            }

            if (hasOff && (offDecimal is { } ec ? ec != 0m : offDouble != 0.0))
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColScaleOffset,
                    offRaw,
                    $"ScaleOffset must be 0 for DataType {dataTypeRaw}."));
            }
        }

        // 9. Units (normalize /, \, NA, blank -> null)
        var unitsRaw = Cell(ColUnits);
        string? units = IsBlankOrNa(unitsRaw) || unitsRaw is "/" or "\\"
            ? null
            : unitsRaw;

        // 10. PollMultiplier (default 1, int >= 1)
        var pollRaw = Cell(ColPollMultiplier);
        var pollMultiplier = 1;
        if (!IsBlankOrNa(pollRaw))
        {
            if (!int.TryParse(pollRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out pollMultiplier)
                || pollMultiplier < 1)
            {
                errors.Add(new ValidationError(
                    sourcePath,
                    line,
                    ColPollMultiplier,
                    pollRaw,
                    $"PollMultiplier '{pollRaw}' must be an integer >= 1."));
            }
        }

        // 11. HistoryMode (default OnChange)
        var historyModeRaw = Cell(ColHistoryMode);
        var historyMode = HistoryMode.OnChange;
        if (!IsBlankOrNa(historyModeRaw) && !TryParseHistoryMode(historyModeRaw, out historyMode))
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColHistoryMode,
                historyModeRaw,
                $"Invalid HistoryMode '{historyModeRaw}'. Expected OnChange, EveryPoll, or None."));
        }

        // 12–14. History thresholds (validated even on EveryPoll/None)
        var deadband = ParseOptionalNonNegativeFinite(Cell(ColHistoryDeadband), ColHistoryDeadband, sourcePath, line, errors, out _);
        var minSampleMs = ParseOptionalNonNegativeFinite(Cell(ColHistoryMinSampleTimeMs), ColHistoryMinSampleTimeMs, sourcePath, line, errors, out var minValid);
        var maxSampleMs = ParseOptionalNonNegativeFinite(Cell(ColHistoryMaxSampleTimeMs), ColHistoryMaxSampleTimeMs, sourcePath, line, errors, out var maxValid);

        if (minValid && maxValid && minSampleMs is { } minVal && maxSampleMs is { } maxVal && minVal > maxVal)
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                ColHistoryMinSampleTimeMs,
                Cell(ColHistoryMinSampleTimeMs),
                $"HistoryMinSampleTimeMs ({minVal.ToString(CultureInfo.InvariantCulture)}) must be <= HistoryMaxSampleTimeMs ({maxVal.ToString(CultureInfo.InvariantCulture)})."));
        }

        // 15. Description (whitespace preserved)
        var descriptionRaw = RawCell(ColDescription);
        var description = descriptionRaw.Length == 0 ? null : descriptionRaw;

        if (errors.Count > rowErrorCountStart)
        {
            return null;
        }

        var scale = new LinearScale(multDouble, offDouble, multDecimal, offDecimal);
        return new TagDefinition(
            protocol,
            address,
            tagName,
            access,
            dataType,
            endianness,
            scale,
            units,
            pollMultiplier,
            historyMode,
            deadband,
            minSampleMs,
            maxSampleMs,
            description,
            sourcePath,
            line);
    }

    private static double? ParseOptionalNonNegativeFinite(
        string raw,
        string columnName,
        string sourcePath,
        int line,
        List<ValidationError> errors,
        out bool valid)
    {
        if (IsBlankOrNa(raw))
        {
            valid = true;
            return null;
        }

        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            || !double.IsFinite(parsed)
            || parsed < 0.0)
        {
            errors.Add(new ValidationError(
                sourcePath,
                line,
                columnName,
                raw,
                $"{columnName} '{raw}' must be a finite number >= 0."));
            valid = false;
            return null;
        }

        valid = true;
        return parsed;
    }

    private static bool IsNaToken(string value) =>
        string.Equals(value, "NA", StringComparison.OrdinalIgnoreCase);

    private static bool IsBlankOrNa(string value) =>
        string.IsNullOrEmpty(value) || IsNaToken(value);

    private static bool TryParseAccess(string value, out TagAccess access)
    {
        switch (value.ToUpperInvariant())
        {
            case "RO":
                access = TagAccess.Ro;
                return true;
            case "RW":
                access = TagAccess.Rw;
                return true;
            case "WO":
                access = TagAccess.Wo;
                return true;
            default:
                access = default;
                return false;
        }
    }

    private static bool TryParseHistoryMode(string value, out HistoryMode mode)
    {
        switch (value.ToUpperInvariant())
        {
            case "ONCHANGE":
                mode = HistoryMode.OnChange;
                return true;
            case "EVERYPOLL":
                mode = HistoryMode.EveryPoll;
                return true;
            case "NONE":
                mode = HistoryMode.None;
                return true;
            default:
                mode = default;
                return false;
        }
    }
}
