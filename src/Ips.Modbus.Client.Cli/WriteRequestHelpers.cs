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
        out string? error)
    {
        address = default;
        explicitFc = null;
        isPolicyBlock = false;

        var hasAddress = !string.IsNullOrWhiteSpace(addressText);
        var hasFcOrAddr = fc is not null || addr is not null;

        if (hasAddress && hasFcOrAddr)
        {
            error = "Specify either --address OR (--fc and --addr), not both.";
            return false;
        }

        if (!hasAddress && !hasFcOrAddr)
        {
            error = "Missing target address. Specify --address <HR|COIL>:<offset>[.<bit>] or both --fc and --addr.";
            return false;
        }

        if (hasAddress)
        {
            if (!ModbusAddress.TryParse(addressText, out address, out error))
            {
                return false;
            }

            if (address.Area is ModbusArea.InputRegister or ModbusArea.DiscreteInput)
            {
                isPolicyBlock = true;
                error = $"Area '{address.AreaToken}' ({address}) is inherently read-only and cannot be written.";
                return false;
            }

            error = null;
            return true;
        }

        if (fc is null || addr is null)
        {
            error = "Both --fc and --addr must be specified together.";
            return false;
        }

        if (addr.Value is < 0 or > 65535)
        {
            error = $"--addr {addr.Value} must be between 0 and 65535.";
            return false;
        }

        if (fc.Value is >= 1 and <= 4)
        {
            isPolicyBlock = true;
            error = $"Function code {fc.Value} (0x{fc.Value:X2}) is read-only and cannot be used with 'write'.";
            return false;
        }

        explicitFc = fc.Value switch
        {
            5 => ModbusFunctionCode.WriteSingleCoil,
            6 => ModbusFunctionCode.WriteSingleRegister,
            15 => ModbusFunctionCode.WriteMultipleCoils,
            16 => ModbusFunctionCode.WriteMultipleRegisters,
            22 => ModbusFunctionCode.MaskWriteRegister,
            _ => null,
        };

        if (explicitFc is null)
        {
            error = $"Invalid write --fc {fc.Value}. Expected 5, 6, 15, 16, or 22.";
            return false;
        }

        var area = explicitFc is ModbusFunctionCode.WriteSingleCoil or ModbusFunctionCode.WriteMultipleCoils
            ? ModbusArea.Coil
            : ModbusArea.HoldingRegister;
        address = new ModbusAddress(area, (ushort)addr.Value);
        error = null;
        return true;
    }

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
        out string? error)
    {
        request = null;

        if (verifyDelayMs < 0)
        {
            error = $"--verify-delay-ms {verifyDelayMs} must be >= 0.";
            return false;
        }

        if (verifyRetries < 0)
        {
            error = $"--verify-retries {verifyRetries} must be >= 0.";
            return false;
        }

        var hasMasks = !string.IsNullOrWhiteSpace(andMaskText) || !string.IsNullOrWhiteSpace(orMaskText);

        if (!LinearScale.TryParse(scaleMultText, scaleOffsetText, out var scale, out error))
        {
            return false;
        }

        // Case A: Explicit raw FC 0x16 (--fc 22 --addr <addr> --and-mask <mask> --or-mask <mask>)
        if (explicitFc == ModbusFunctionCode.MaskWriteRegister)
        {
            if (!rawBypass)
            {
                var scaleError = scale.ValidateForDataType(TagDataType.Hex16);
                if (scaleError is not null)
                {
                    error = scaleError;
                    return false;
                }
            }

            if (values.Count > 0)
            {
                error = "Raw --fc 22 uses --and-mask and --or-mask; do not specify --value.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(andMaskText) || string.IsNullOrWhiteSpace(orMaskText))
            {
                error = "Both --and-mask and --or-mask are required with --fc 22.";
                return false;
            }

            if (!ModbusValueEncoder.TryParseUInt16Mask(andMaskText, out var andMask, out var andErr))
            {
                error = $"Invalid --and-mask: {andErr}";
                return false;
            }

            if (!ModbusValueEncoder.TryParseUInt16Mask(orMaskText, out var orMask, out var orErr))
            {
                error = $"Invalid --or-mask: {orErr}";
                return false;
            }

            var maskText = RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask);
            request = new RawWriteRequest(
                connectionOptions,
                unitId,
                address,
                RawWriteOperationKind.MaskRegister,
                ModbusFunctionCode.MaskWriteRegister,
                ModbusFunctionCode.MaskWriteRegister,
                TagDataType.Hex16,
                RegisterEndianness.Abcd,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: null,
                Registers: null,
                AndMask: andMask,
                OrMask: orMask,
                RequestedValues: null,
                RequestedMaskText: maskText,
                RawHex: maskText);
            error = null;
            return true;
        }

        if (hasMasks)
        {
            error = "--and-mask and --or-mask can only be used with --fc 22.";
            return false;
        }

        if (values.Count == 0)
        {
            error = "At least one --value is required.";
            return false;
        }

        var isCoil = address.Area == ModbusArea.Coil;
        var isBitIndexed = address.BitIndex is not null;

        TagDataType dataType;
        if (string.IsNullOrWhiteSpace(typeText))
        {
            dataType = isCoil || isBitIndexed ? TagDataType.Bool : TagDataType.UInt16;
        }
        else if (!CliParsingHelpers.TryParseDataType(typeText, out dataType))
        {
            error = $"Invalid --type '{typeText}'. Expected BOOL, INT16, UINT16, INT32, UINT32, INT64, UINT64, FLOAT32, FLOAT64, HEX16, or HEX32.";
            return false;
        }

        if ((isCoil || isBitIndexed) && dataType != TagDataType.Bool)
        {
            error = $"Address '{address}' requires --type BOOL, not {dataType}.";
            return false;
        }

        if (!CliParsingHelpers.TryParseEndianness(endianText, out var endianness))
        {
            error = $"Invalid --endian '{endianText}'. Expected ABCD, CDAB, BADC, or DCBA.";
            return false;
        }

        if (isBitIndexed && endianness is RegisterEndianness.Badc or RegisterEndianness.Dcba)
        {
            error = $"Bit-indexed address '{address}' does not allow byte-swapped --endian {endianText}. Use ABCD or CDAB.";
            return false;
        }

        if (!rawBypass)
        {
            var scaleError = scale.ValidateForDataType(dataType);
            if (scaleError is not null)
            {
                error = scaleError;
                return false;
            }
        }

        // Case B: Atomic register-bit write (HR:<addr>.<bit> --value <bool>) via FC 0x16
        if (isBitIndexed)
        {
            if (values.Count != 1)
            {
                error = $"Bit-indexed write '{address}' requires exactly one --value (got {values.Count}).";
                return false;
            }

            if (!ModbusValueEncoder.TryEncodeBool(values[0], out var bitValue, out error))
            {
                return false;
            }

            var (andMask, orMask) = RegisterWireCodec.ComputeBitWriteMasks(address.BitIndex!.Value, bitValue);
            request = new RawWriteRequest(
                connectionOptions,
                unitId,
                address,
                RawWriteOperationKind.RegisterBit,
                ModbusFunctionCode.MaskWriteRegister,
                ModbusFunctionCode.MaskWriteRegister,
                TagDataType.Bool,
                endianness,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: null,
                Registers: null,
                AndMask: andMask,
                OrMask: orMask,
                RequestedValues: [DecodedModbusValue.FromBool(bitValue)],
                RequestedMaskText: null,
                RawHex: RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask));
            error = null;
            return true;
        }

        // Case C: Coil write (FC 0x05 or FC 0x0F)
        if (isCoil)
        {
            if (explicitFc is ModbusFunctionCode.WriteSingleRegister or ModbusFunctionCode.WriteMultipleRegisters)
            {
                error = $"Write function code 0x{(byte)explicitFc:X2} is for holding registers, not {address}.";
                return false;
            }

            if (explicitFc == ModbusFunctionCode.WriteSingleCoil && values.Count != 1)
            {
                error = $"FC 0x05 (Write Single Coil) accepts exactly one --value (got {values.Count}). Use FC 0x0F for multiple coils.";
                return false;
            }

            if (values.Count > ModbusPduCodec.MaxWriteBitQuantity)
            {
                error = $"Coil write quantity {values.Count} exceeds Modbus limit of {ModbusPduCodec.MaxWriteBitQuantity}.";
                return false;
            }

            if (address.Offset + values.Count > ModbusPduCodec.AddressSpaceSize)
            {
                error = $"Address range [{address.Offset}, {address.Offset + values.Count - 1}] exceeds Modbus address space (0..65535).";
                return false;
            }

            var coils = new bool[values.Count];
            var requested = new DecodedModbusValue[values.Count];
            for (var i = 0; i < values.Count; i++)
            {
                if (!ModbusValueEncoder.TryEncodeBool(values[i], out coils[i], out error))
                {
                    return false;
                }

                requested[i] = DecodedModbusValue.FromBool(coils[i]);
            }

            var effectiveFc = explicitFc
                ?? (coils.Length > 1 || forceMultipleWrites
                    ? ModbusFunctionCode.WriteMultipleCoils
                    : ModbusFunctionCode.WriteSingleCoil);
            var rawHex = effectiveFc == ModbusFunctionCode.WriteSingleCoil
                ? RegisterWireCodec.FormatWriteSingleCoilRawHex(coils[0])
                : RegisterWireCodec.FormatWriteMultipleCoilsRawHex(coils);

            request = new RawWriteRequest(
                connectionOptions,
                unitId,
                address,
                RawWriteOperationKind.Coil,
                explicitFc,
                effectiveFc,
                TagDataType.Bool,
                RegisterEndianness.Abcd,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: coils,
                Registers: null,
                AndMask: null,
                OrMask: null,
                RequestedValues: requested,
                RequestedMaskText: null,
                RawHex: rawHex);
            error = null;
            return true;
        }

        // Case D: Holding register write (FC 0x06 or FC 0x10)
        if (explicitFc is ModbusFunctionCode.WriteSingleCoil or ModbusFunctionCode.WriteMultipleCoils)
        {
            error = $"Write function code 0x{(byte)explicitFc:X2} is for coils, not {address}.";
            return false;
        }

        var elementWidth = RegisterWireCodec.GetRegisterWidth(dataType);
        var totalRegisters = values.Count * elementWidth;

        if (explicitFc == ModbusFunctionCode.WriteSingleRegister && totalRegisters != 1)
        {
            error = $"FC 0x06 (Write Single Register) writes exactly 1 register (got {totalRegisters} for {values.Count} value(s) of {RawReadService.ToCanonicalDataTypeToken(dataType)}). Use FC 0x10 for multiple registers.";
            return false;
        }

        if (totalRegisters > ModbusPduCodec.MaxWriteRegisterQuantity)
        {
            error = $"Register write quantity {totalRegisters} exceeds Modbus limit of {ModbusPduCodec.MaxWriteRegisterQuantity}.";
            return false;
        }

        if (address.Offset + totalRegisters > ModbusPduCodec.AddressSpaceSize)
        {
            error = $"Address range [{address.Offset}, {address.Offset + totalRegisters - 1}] exceeds Modbus address space (0..65535).";
            return false;
        }

        var allRegisters = new ushort[totalRegisters];
        var requestedValues = new DecodedModbusValue[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            if (!ModbusValueEncoder.TryEncodeRegisterValue(
                values[i],
                dataType,
                endianness,
                scale,
                rawBypass,
                out var elementRegisters,
                out var requestedValue,
                out error))
            {
                return false;
            }

            elementRegisters.CopyTo(allRegisters, i * elementWidth);
            requestedValues[i] = requestedValue;
        }

        var effectiveRegFc = explicitFc
            ?? (allRegisters.Length > 1 || forceMultipleWrites
                ? ModbusFunctionCode.WriteMultipleRegisters
                : ModbusFunctionCode.WriteSingleRegister);

        request = new RawWriteRequest(
            connectionOptions,
            unitId,
            address,
            RawWriteOperationKind.Register,
            explicitFc,
            effectiveRegFc,
            dataType,
            endianness,
            scale,
            rawBypass,
            forceMultipleWrites,
            ReadOnly: false,
            timeout,
            verify,
            TimeSpan.FromMilliseconds(verifyDelayMs),
            verifyRetries,
            Coils: null,
            Registers: allRegisters,
            AndMask: null,
            OrMask: null,
            RequestedValues: requestedValues,
            RequestedMaskText: null,
            RawHex: RegisterWireCodec.FormatRawHex(allRegisters));
        error = null;
        return true;
    }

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
        out string? error)
    {
        request = null;
        isPolicyBlock = false;
        var tag = target.Tag;

        // Pre-flight step 2: Target Server read_only: true blocks all writes.
        if (target.ServerReadOnly)
        {
            isPolicyBlock = true;
            error = $"Write blocked: Target Server for Tag '{target.TagName}' is configured with read_only: true.";
            return false;
        }

        // Pre-flight step 3: CSV Access = RO or inherently read-only area (IR/DI).
        if (tag.Access == TagAccess.Ro || tag.Address.Area is ModbusArea.InputRegister or ModbusArea.DiscreteInput)
        {
            isPolicyBlock = true;
            error = $"Write blocked: Tag '{target.TagName}' ({tag.Address}) is read-only (Access={tag.Access.ToString().ToUpperInvariant()}).";
            return false;
        }

        // Pre-flight step 4: Verify, WO+verify, and value/scaling validation.
        if (verifyDelayMs < 0)
        {
            error = $"--verify-delay-ms {verifyDelayMs} must be >= 0.";
            return false;
        }

        if (verifyRetries < 0)
        {
            error = $"--verify-retries {verifyRetries} must be >= 0.";
            return false;
        }

        if (tag.Access == TagAccess.Wo && verify)
        {
            isPolicyBlock = true;
            error = $"Cannot use --verify on write-only Tag '{target.TagName}' (Access=WO).";
            return false;
        }

        if (values.Count != 1)
        {
            error = $"Tag write '{target.TagName}' requires exactly one value (got {values.Count}).";
            return false;
        }

        var forceMultipleWrites = target.ServerForceMultipleWrites || forceMultipleWritesFlag;

        if (tag.Address.BitIndex is { } bitIndex)
        {
            if (!ModbusValueEncoder.TryEncodeBool(values[0], out var bitValue, out error))
            {
                return false;
            }

            var (andMask, orMask) = RegisterWireCodec.ComputeBitWriteMasks(bitIndex, bitValue);
            request = new RawWriteRequest(
                target.ConnectionOptions,
                target.UnitId,
                tag.Address,
                RawWriteOperationKind.RegisterBit,
                ModbusFunctionCode.MaskWriteRegister,
                ModbusFunctionCode.MaskWriteRegister,
                TagDataType.Bool,
                tag.Endianness,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                target.Timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: null,
                Registers: null,
                AndMask: andMask,
                OrMask: orMask,
                RequestedValues: [DecodedModbusValue.FromBool(bitValue)],
                RequestedMaskText: null,
                RawHex: RegisterWireCodec.FormatMaskWriteRawHex(andMask, orMask),
                Tag: target.TagName,
                Units: tag.Units);
            error = null;
            return true;
        }

        if (tag.Address.Area == ModbusArea.Coil)
        {
            if (!ModbusValueEncoder.TryEncodeBool(values[0], out var coilValue, out error))
            {
                return false;
            }

            var effectiveCoilFc = forceMultipleWrites
                ? ModbusFunctionCode.WriteMultipleCoils
                : ModbusFunctionCode.WriteSingleCoil;
            var rawHex = effectiveCoilFc == ModbusFunctionCode.WriteSingleCoil
                ? RegisterWireCodec.FormatWriteSingleCoilRawHex(coilValue)
                : RegisterWireCodec.FormatWriteMultipleCoilsRawHex([coilValue]);

            request = new RawWriteRequest(
                target.ConnectionOptions,
                target.UnitId,
                tag.Address,
                RawWriteOperationKind.Coil,
                ExplicitFunctionCode: null,
                effectiveCoilFc,
                TagDataType.Bool,
                RegisterEndianness.Abcd,
                LinearScale.Identity,
                rawBypass,
                forceMultipleWrites,
                ReadOnly: false,
                target.Timeout,
                verify,
                TimeSpan.FromMilliseconds(verifyDelayMs),
                verifyRetries,
                Coils: [coilValue],
                Registers: null,
                AndMask: null,
                OrMask: null,
                RequestedValues: [DecodedModbusValue.FromBool(coilValue)],
                RequestedMaskText: null,
                RawHex: rawHex,
                Tag: target.TagName,
                Units: tag.Units);
            error = null;
            return true;
        }

        if (!ModbusValueEncoder.TryEncodeRegisterValue(
            values[0],
            tag.DataType,
            tag.Endianness,
            tag.Scale,
            rawBypass,
            out var registers,
            out var requestedValue,
            out error))
        {
            return false;
        }

        var effectiveRegFc = registers.Length > 1 || forceMultipleWrites
            ? ModbusFunctionCode.WriteMultipleRegisters
            : ModbusFunctionCode.WriteSingleRegister;

        request = new RawWriteRequest(
            target.ConnectionOptions,
            target.UnitId,
            tag.Address,
            RawWriteOperationKind.Register,
            ExplicitFunctionCode: null,
            effectiveRegFc,
            tag.DataType,
            tag.Endianness,
            tag.Scale,
            rawBypass,
            forceMultipleWrites,
            ReadOnly: false,
            target.Timeout,
            verify,
            TimeSpan.FromMilliseconds(verifyDelayMs),
            verifyRetries,
            Coils: null,
            Registers: registers,
            AndMask: null,
            OrMask: null,
            RequestedValues: [requestedValue],
            RequestedMaskText: null,
            RawHex: RegisterWireCodec.FormatRawHex(registers),
            Tag: target.TagName,
            Units: tag.Units);
        error = null;
        return true;
    }
}
