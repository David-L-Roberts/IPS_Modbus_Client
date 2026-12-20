using Ips.Modbus.Client.Core;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Renders raw <c>read</c> results as a <see cref="Spectre.Console"/> table,
/// automatically stripping ANSI escape codes and Unicode box-drawing when redirected or color is disabled.
/// </summary>
public static class TableReadOutputWriter
{
    public static void Write(TextWriter outputWriter, RawReadResult result, bool stripAnsi)
    {
        ArgumentNullException.ThrowIfNull(outputWriter);
        ArgumentNullException.ThrowIfNull(result);

        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(outputWriter),
            Ansi = stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = InteractionSupport.No,
        };

        var console = AnsiConsole.Create(settings);
        var table = new Table
        {
            Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
        };

        table.AddColumn("Address");
        table.AddColumn("Raw Hex");
        table.AddColumn("Type");
        table.AddColumn("Value");

        foreach (var item in result.Items)
        {
            table.AddRow(
                Markup.Escape(item.Address),
                Markup.Escape(item.RawHex ?? string.Empty),
                Markup.Escape(item.DataType),
                Markup.Escape(item.Value?.ToInvariantString() ?? string.Empty));
        }

        console.Write(table);
        outputWriter.Flush();
    }
}
