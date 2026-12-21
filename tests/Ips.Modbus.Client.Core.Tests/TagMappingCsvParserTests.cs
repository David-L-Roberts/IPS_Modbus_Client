using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Configuration;
using Ips.Modbus.Protocol;
using Xunit;

namespace Ips.Modbus.Client.Core.Tests;

public sealed class TagMappingCsvParserTests
{
    private const string StandardHeader =
        "Protocol,Address,TagName,Access,DataType,Endianness,ScaleMultiplier,ScaleOffset,Units,PollMultiplier,HistoryMode,HistoryDeadband,HistoryMinSampleTimeMs,HistoryMaxSampleTimeMs,Description";

    [Fact]
    public void ParseRealisticVendorCsvLoadsAllTagsWithExpectedNormalization()
    {
        var csvPath = FindRepoFile("docs", "refs", "projectInitDef", "Modbus IO List-EMS3000-3x4x_Filt.csv");

        var result = TagMappingCsvParser.LoadFromFile(csvPath, ProtocolKind.ModbusTcp);

        Assert.True(result.IsValid, string.Join(Environment.NewLine, result.Errors.Select(static e => $"{e.Line}:{e.Column}={e.Value} {e.Message}")));
        Assert.Equal(88, result.Tags.Count);

        var spP = Assert.Single(result.Tags, static t => t.BaseTagName == "Sp_P");
        Assert.Equal(ModbusArea.HoldingRegister, spP.Address.Area);
        Assert.Equal((ushort)8199, spP.Address.Offset);
        Assert.Equal(TagAccess.Rw, spP.Access);
        Assert.Equal(TagDataType.Int32, spP.DataType);
        Assert.Equal(RegisterEndianness.Abcd, spP.Endianness);
        Assert.Equal(1.0, spP.Scale.Multiplier);
        Assert.Equal(1.0, spP.Scale.Offset);
        Assert.Equal("kW", spP.Units);
        Assert.Equal(HistoryMode.EveryPoll, spP.HistoryMode);
        Assert.Null(spP.HistoryDeadband);
        Assert.Equal(50.0, spP.HistoryMinSampleTimeMs);
        Assert.Null(spP.HistoryMaxSampleTimeMs);

        var stsStopped = Assert.Single(result.Tags, static t => t.BaseTagName == "Sts_Stopped");
        Assert.Null(stsStopped.Units); // "/" normalized to null

        var almBadData = Assert.Single(result.Tags, static t => t.BaseTagName == "Alm_PQM_BadData");
        Assert.Null(almBadData.Units); // "\" normalized to null

        var pCmdReset = Assert.Single(result.Tags, static t => t.BaseTagName == "PCmd_Reset");
        Assert.Null(pCmdReset.Units); // blank normalized to null
        Assert.Equal(HistoryMode.None, pCmdReset.HistoryMode);

        var valPBess = Assert.Single(result.Tags, static t => t.BaseTagName == "Val_P_BESS");
        Assert.Equal(TagDataType.Float32, valPBess.DataType);
        Assert.Equal(RegisterEndianness.Cdab, valPBess.Endianness);
    }

    [Fact]
    public void ParseSupportsBomCrlfBlankLinesReorderedHeadersAndQuotedDescriptions()
    {
        var reorderedHeader =
            " TagName , Description , Protocol , Address , DataType , Access , Endianness , ScaleMultiplier , ScaleOffset , Units , PollMultiplier , HistoryMode , HistoryDeadband , HistoryMinSampleTimeMs , HistoryMaxSampleTimeMs ";
        var csv = "\uFEFF" + reorderedHeader + "\r\n"
            + "\r\n"
            + "   \r\n"
            + " Status_Word ,\"  has, \"\"quotes\"\" and\nnewline  \", modbustcp , hr:10 , uint16 , na , na , na , na , na , na , onchange , 0 , 0 , 1000 \r\n"
            + "\n"
            + "Status_Bit0,bit desc,MODBUSTCP,HR:10.0,bool,rw,cdab,1,0,NA,2,everypoll,5,10,20\r\n"
            + "Status_Bit15,top bit,ModbusTCP,IR:20.15,BOOL,RO,ABCD,1,0,/,1,none,0,0,0";

        var result = TagMappingCsvParser.Parse(csv, "vendor.csv", ProtocolKind.ModbusTcp);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(static e => e.Message)));
        Assert.Equal(3, result.Tags.Count);

        var word = result.Tags[0];
        Assert.Equal(4, word.SourceLine); // line 1 header, 2 blank, 3 whitespace, 4 data
        Assert.Equal("Status_Word", word.BaseTagName);
        Assert.Equal("  has, \"quotes\" and\nnewline  ", word.Description); // whitespace preserved
        Assert.Equal(TagAccess.Ro, word.Access);
        Assert.Equal(RegisterEndianness.Abcd, word.Endianness);
        Assert.True(word.Scale.IsIdentity);
        Assert.Null(word.Units);
        Assert.Equal(1, word.PollMultiplier);
        Assert.Equal(HistoryMode.OnChange, word.HistoryMode);

        var bit0 = result.Tags[1];
        Assert.Equal(7, bit0.SourceLine); // embedded newline in row 4 pushes line count to 7
        Assert.Equal(new ModbusAddress(ModbusArea.HoldingRegister, 10, 0), bit0.Address);
        Assert.Equal(TagAccess.Rw, bit0.Access);
        Assert.Equal(RegisterEndianness.Cdab, bit0.Endianness);
        Assert.Equal(2, bit0.PollMultiplier);
        Assert.Equal(HistoryMode.EveryPoll, bit0.HistoryMode);

        var bit15 = result.Tags[2];
        Assert.Equal(new ModbusAddress(ModbusArea.InputRegister, 20, 15), bit15.Address);
        Assert.Equal(HistoryMode.None, bit15.HistoryMode);
    }

    [Fact]
    public void ParseNormalizesCoilAndDiscreteInputEndiannessAndAllowsOverlappingAddresses()
    {
        var csv = string.Join(
            '\n',
            StandardHeader,
            "ModbusTCP,COIL:5,Coil_Run,RW,BOOL,DCBA,1,0,NA,1,OnChange,NA,NA,NA,Run coil",
            "ModbusTCP,DI:12,Di_Fault,RO,BOOL,IGNORED_TOKEN,NA,NA,/,1,OnChange,NA,NA,NA,Fault DI",
            "ModbusTCP,HR:65534,Last_U32,RW,UINT32,ABCD,1,0,/,1,OnChange,NA,NA,NA,Fits at end",
            "ModbusTCP,HR:65535,Last_U16,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,Overlaps Last_U32");

        var result = TagMappingCsvParser.Parse(csv, "overlap.csv", ProtocolKind.ModbusTcp);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(static e => e.Message)));
        Assert.Equal(4, result.Tags.Count);
        Assert.Equal(RegisterEndianness.Abcd, result.Tags[0].Endianness);
        Assert.Equal(RegisterEndianness.Abcd, result.Tags[1].Endianness);
        Assert.Equal((ushort)65534, result.Tags[2].Address.Offset);
        Assert.Equal((ushort)65535, result.Tags[3].Address.Offset);
    }

    [Fact]
    public void ParseValidatesHeaderCompletenessUnknownHeadersAndDuplicates()
    {
        Assert.False(TagMappingCsvParser.Parse("", "empty.csv", ProtocolKind.ModbusTcp).IsValid);

        var missingAndExtra = "Protocol,Address,TagName,ExtraCol\nModbusTCP,HR:1,A,x";
        var headerRes = TagMappingCsvParser.Parse(missingAndExtra, "badhdr.csv", ProtocolKind.ModbusTcp);
        Assert.False(headerRes.IsValid);
        Assert.Contains(headerRes.Errors, static e => e.Column == "ExtraCol");
        Assert.Contains(headerRes.Errors, static e => e.Column == "Access");
        Assert.Contains(headerRes.Errors, static e => e.Column == "Description");

        var dupHeader = StandardHeader + ",TagName\n";
        var dupRes = TagMappingCsvParser.Parse(dupHeader, "duphdr.csv", ProtocolKind.ModbusTcp);
        Assert.False(dupRes.IsValid);
        Assert.Contains(dupRes.Errors, static e => e.Column == "TagName" && e.Message.Contains("Duplicate", StringComparison.OrdinalIgnoreCase));

        var extraOnly = StandardHeader + ",Bonus\nModbusTCP,HR:1,A,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,desc,x";
        var extraRes = TagMappingCsvParser.Parse(extraOnly, "extra.csv", ProtocolKind.ModbusTcp);
        Assert.False(extraRes.IsValid);
        Assert.Contains(extraRes.Errors, static e => e.Column == "Bonus" && e.Line == 1);
    }

    [Fact]
    public void ParseValidatesProtocolBeforeFilteringAndEnforcesWholeFileTagUniqueness()
    {
        var csvWithTypo = string.Join(
            '\n',
            StandardHeader,
            "ModbusTCP,HR:1,Tag_A,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,ok",
            "ModbusTPC,HR:2,Tag_B,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,typo",
            "ModbusRTU,HR:3,tag_a,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,dup across proto");

        var result = TagMappingCsvParser.Parse(csvWithTypo, "proto.csv", ProtocolKind.ModbusTcp);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, static e => e.Line == 3 && e.Column == "Protocol" && e.Value == "ModbusTPC");
        Assert.Contains(result.Errors, static e => e.Line == 4 && e.Column == "TagName" && e.Value == "tag_a");

        var zeroMatchCsv = string.Join(
            '\n',
            StandardHeader,
            "ModbusRTU,HR:1,Rtu_Only,RO,UINT16,ABCD,1,0,/,1,OnChange,NA,NA,NA,rtu");

        var zeroRes = TagMappingCsvParser.Parse(zeroMatchCsv, "rtu.csv", ProtocolKind.ModbusTcp);
        Assert.False(zeroRes.IsValid);
        Assert.Contains(zeroRes.Errors, static e => e.Column == "Protocol" && e.Message.Contains("zero", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseCollectsAllRowAndColumnErrorsWithFileLineColumnAndValue()
    {
        var csv = string.Join(
            '\n',
            StandardHeader,
            "ModbusTCP,HR:65535,Wrap_Tag,RO,UINT32,ABCD,1,0,/,1,OnChange,NA,NA,NA,wrap",
            "ModbusTCP,IR:10,Bad Name,RW,UINT16,ABCD,0,NaN,kW,0,EveryPoll,-1,200,100,multi",
            "ModbusTCP,DI:1,Di_Bad,WO,INT16,ABCD,1,0,/,1,None,NaN,Infinity,-5,di",
            "ModbusTCP,COIL:2.0,Coil_Bit,RO,UINT16,BADC,2,1,/,1,OnChange,NA,NA,NA,coilbit",
            "ModbusTCP,HR:5.2,Hr_BitBad,RW,BOOL,DCBA,2,3,/,1,OnChange,NA,NA,NA,hrbit",
            "ModbusTCP,HR:6,Hex_Scaled,RW,HEX16,ABCD,1.5,0.5,/,1,OnChange,NA,NA,NA,hex",
            "ModbusTCP,HR:7,Ctrl\tTag,RO,UINT16,ABCD,Infinity,0,/,1,OnChange,NA,NA,NA,ctrl");

        var result = TagMappingCsvParser.Parse(csv, "all_errors.csv", ProtocolKind.ModbusTcp);

        Assert.False(result.IsValid);
        Assert.All(result.Errors, e => Assert.Equal("all_errors.csv", e.File));

        AssertError(result.Errors, 2, "Address", "HR:65535");
        AssertError(result.Errors, 3, "TagName", "Bad Name");
        AssertError(result.Errors, 3, "Access", "RW");
        AssertError(result.Errors, 3, "ScaleMultiplier", "0");
        AssertError(result.Errors, 3, "ScaleOffset", "NaN");
        AssertError(result.Errors, 3, "PollMultiplier", "0");
        AssertError(result.Errors, 3, "HistoryDeadband", "-1");
        AssertError(result.Errors, 3, "HistoryMinSampleTimeMs", "200");
        AssertError(result.Errors, 4, "Access", "WO");
        AssertError(result.Errors, 4, "DataType", "INT16");
        AssertError(result.Errors, 4, "HistoryDeadband", "NaN");
        AssertError(result.Errors, 4, "HistoryMinSampleTimeMs", "Infinity");
        AssertError(result.Errors, 4, "HistoryMaxSampleTimeMs", "-5");
        AssertError(result.Errors, 5, "Address", "COIL:2.0");
        AssertError(result.Errors, 6, "Endianness", "DCBA");
        AssertError(result.Errors, 6, "ScaleMultiplier", "2");
        AssertError(result.Errors, 6, "ScaleOffset", "3");
        AssertError(result.Errors, 7, "ScaleMultiplier", "1.5");
        AssertError(result.Errors, 7, "ScaleOffset", "0.5");
        AssertError(result.Errors, 8, "TagName", "Ctrl\tTag");
        AssertError(result.Errors, 8, "ScaleMultiplier", "Infinity");
    }

    private static void AssertError(IReadOnlyList<ValidationError> errors, int line, string column, string value)
    {
        Assert.Contains(
            errors,
            e => e.Line == line
                && string.Equals(e.Column, column, StringComparison.Ordinal)
                && string.Equals(e.Value, value, StringComparison.Ordinal));
    }

    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "IpsModbusClient.sln")))
            {
                return Path.Combine([dir.FullName, .. relativeParts]);
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate IpsModbusClient.sln root directory.");
    }
}
