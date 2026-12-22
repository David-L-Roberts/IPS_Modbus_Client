using System.Globalization;
using Ips.Modbus.Client.Core;
using Ips.Modbus.Client.Core.Polling;
using Spectre.Console;

namespace Ips.Modbus.Client.Cli;

/// <summary>
/// Renders streaming <c>poll</c> cycles to <c>stdout</c> (spec §7.2, §7.4).
/// </summary>
internal interface IPollOutputWriter
{
    Task<PollRunSummary> ExecuteAsync(
        Func<Func<PollCycleEvent, Task>, CancellationToken, Task<PollRunSummary>> runPolling,
        CancellationToken cancellationToken);
}

internal static class PollOutputWriterFactory
{
    public static IPollOutputWriter Create(
        TextWriter outputWriter,
        OutputFormat format,
        bool isTagMode,
        bool stripAnsi,
        bool liveRequested,
        bool isOutputRedirected,
        bool onChangeOnly)
    {
        switch (format)
        {
            case OutputFormat.Json:
            case OutputFormat.Ndjson:
                // Streaming commands emit flushed NDJSON on both --format ndjson and --format json (spec §7.4).
                return new NdjsonPollOutputWriter(outputWriter);

            case OutputFormat.Csv:
                return new CsvPollOutputWriter(outputWriter);

            case OutputFormat.Table:
                // Opt-in --live is ignored when stdout is redirected or --on-change is set (spec §7.2).
                if (liveRequested && !isOutputRedirected && !onChangeOnly)
                {
                    return new LiveTablePollOutputWriter(outputWriter, isTagMode, stripAnsi);
                }

                return new ScrollingTablePollOutputWriter(outputWriter, isTagMode, stripAnsi);

            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
    }

    internal static string FormatShortUtcTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("HH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    internal static string FormatQuality(ReadSampleItem item) =>
        string.IsNullOrEmpty(item.QualityDetail)
            ? item.Quality.ToString()
            : $"{item.Quality} ({item.QualityDetail})";
}

internal sealed class NdjsonPollOutputWriter(TextWriter outputWriter) : IPollOutputWriter
{
    public Task<PollRunSummary> ExecuteAsync(
        Func<Func<PollCycleEvent, Task>, CancellationToken, Task<PollRunSummary>> runPolling,
        CancellationToken cancellationToken) =>
        runPolling(
            cycle =>
            {
                if (cycle.Samples.Count > 0)
                {
                    JsonReadOutputWriter.WriteSamplesNdjson(outputWriter, cycle.Samples, flush: true);
                }

                return Task.CompletedTask;
            },
            cancellationToken);
}

internal sealed class CsvPollOutputWriter(TextWriter outputWriter) : IPollOutputWriter
{
    public Task<PollRunSummary> ExecuteAsync(
        Func<Func<PollCycleEvent, Task>, CancellationToken, Task<PollRunSummary>> runPolling,
        CancellationToken cancellationToken)
    {
        CsvReadOutputWriter.WriteHeader(outputWriter, flush: true);
        return runPolling(
            cycle =>
            {
                if (cycle.Samples.Count > 0)
                {
                    CsvReadOutputWriter.WriteSamples(outputWriter, cycle.Samples, includeHeader: false, flush: true);
                }

                return Task.CompletedTask;
            },
            cancellationToken);
    }
}

internal sealed class ScrollingTablePollOutputWriter(
    TextWriter outputWriter,
    bool isTagMode,
    bool stripAnsi,
    bool includeTarget = false) : IPollOutputWriter
{
    private readonly IAnsiConsole? _ansiConsole = stripAnsi
        ? null
        : AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(outputWriter),
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.Detect,
            Interactive = InteractionSupport.No,
        });
    private bool _headerWritten;

    public Task<PollRunSummary> ExecuteAsync(
        Func<Func<PollCycleEvent, Task>, CancellationToken, Task<PollRunSummary>> runPolling,
        CancellationToken cancellationToken) =>
        runPolling(
            cycle =>
            {
                WriteSamples(cycle.Samples);
                return Task.CompletedTask;
            },
            cancellationToken);

    public void WriteSamples(IReadOnlyList<ReadSampleItem> samples)
    {
        if (samples.Count == 0)
        {
            return;
        }

        if (!_headerWritten)
        {
            WriteHeader();
            _headerWritten = true;
        }

        foreach (var item in samples)
        {
            WriteRow(item);
        }

        outputWriter.Flush();
    }

    private void WriteHeader()
    {
        var header = isTagMode
            ? includeTarget
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "{0,-13}  {1,-16}  {2,-24}  {3,-10}  {4,-19}  {5,12}  {6,-8}  {7}",
                    "Timestamp",
                    "Target",
                    "Tag",
                    "Address",
                    "Raw Hex",
                    "Value",
                    "Units",
                    "Quality")
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "{0,-13}  {1,-24}  {2,-10}  {3,-19}  {4,12}  {5,-8}  {6}",
                    "Timestamp",
                    "Tag",
                    "Address",
                    "Raw Hex",
                    "Value",
                    "Units",
                    "Quality")
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0,-13}  {1,-10}  {2,-19}  {3,-8}  {4,12}  {5}",
                "Timestamp",
                "Address",
                "Raw Hex",
                "Type",
                "Value",
                "Quality");

        if (_ansiConsole is null)
        {
            outputWriter.WriteLine(header);
            outputWriter.WriteLine(new string('-', header.Length));
        }
        else
        {
            _ansiConsole.MarkupLine($"[bold]{Markup.Escape(header)}[/]");
            _ansiConsole.WriteLine(new string('─', header.Length));
        }
    }

    private void WriteRow(ReadSampleItem item)
    {
        var ts = PollOutputWriterFactory.FormatShortUtcTimestamp(item.Timestamp);
        var rawHex = item.RawHex ?? string.Empty;
        var value = item.Value?.ToInvariantString() ?? string.Empty;
        var quality = PollOutputWriterFactory.FormatQuality(item);

        var line = isTagMode
            ? includeTarget
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "{0,-13}  {1,-16}  {2,-24}  {3,-10}  {4,-19}  {5,12}  {6,-8}  {7}",
                    ts,
                    item.Target,
                    item.Tag ?? string.Empty,
                    item.Address,
                    rawHex,
                    value,
                    item.Units ?? string.Empty,
                    quality)
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "{0,-13}  {1,-24}  {2,-10}  {3,-19}  {4,12}  {5,-8}  {6}",
                    ts,
                    item.Tag ?? string.Empty,
                    item.Address,
                    rawHex,
                    value,
                    item.Units ?? string.Empty,
                    quality)
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0,-13}  {1,-10}  {2,-19}  {3,-8}  {4,12}  {5}",
                ts,
                item.Address,
                rawHex,
                item.DataType,
                value,
                quality);

        if (_ansiConsole is not null && item.Quality != SampleQuality.Good)
        {
            _ansiConsole.MarkupLine($"[red]{Markup.Escape(line)}[/]");
        }
        else
        {
            outputWriter.WriteLine(line);
        }
    }
}

internal sealed class LiveTablePollOutputWriter(
    TextWriter outputWriter,
    bool isTagMode,
    bool stripAnsi) : IPollOutputWriter
{
    public async Task<PollRunSummary> ExecuteAsync(
        Func<Func<PollCycleEvent, Task>, CancellationToken, Task<PollRunSummary>> runPolling,
        CancellationToken cancellationToken)
    {
        var settings = new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(outputWriter),
            Ansi = stripAnsi ? AnsiSupport.No : AnsiSupport.Yes,
            ColorSystem = stripAnsi ? ColorSystemSupport.NoColors : ColorSystemSupport.Detect,
            Interactive = stripAnsi ? InteractionSupport.No : InteractionSupport.Yes,
        };

        var console = AnsiConsole.Create(settings);
        var table = BuildTable();
        var latestByKey = new Dictionary<string, ReadSampleItem>(StringComparer.OrdinalIgnoreCase);
        var keyOrder = new List<string>();
        PollRunSummary? summary = null;

        await console.Live(table)
            .AutoClear(false)
            .StartAsync(async ctx =>
            {
                summary = await runPolling(
                    cycle =>
                    {
                        if (cycle.Samples.Count == 0)
                        {
                            return Task.CompletedTask;
                        }

                        foreach (var sample in cycle.Samples)
                        {
                            var key = sample.Tag ?? sample.Address;
                            if (!latestByKey.ContainsKey(key))
                            {
                                keyOrder.Add(key);
                            }

                            latestByKey[key] = sample;
                        }

                        table.Rows.Clear();
                        foreach (var key in keyOrder)
                        {
                            AddTableRow(table, latestByKey[key]);
                        }

                        ctx.Refresh();
                        outputWriter.Flush();
                        return Task.CompletedTask;
                    },
                    cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);

        outputWriter.Flush();
        return summary ?? new PollRunSummary(0, 0, 0, CompletedByLimit: false);
    }

    private Table BuildTable()
    {
        var table = new Table
        {
            Border = stripAnsi ? TableBorder.Ascii : TableBorder.Rounded,
        };

        table.AddColumn("Timestamp");
        if (isTagMode)
        {
            table.AddColumn("Tag");
            table.AddColumn("Address");
            table.AddColumn("Raw Hex");
            table.AddColumn("Value");
            table.AddColumn("Units");
            table.AddColumn("Quality");
        }
        else
        {
            table.AddColumn("Address");
            table.AddColumn("Raw Hex");
            table.AddColumn("Type");
            table.AddColumn("Value");
            table.AddColumn("Quality");
        }

        return table;
    }

    private void AddTableRow(Table table, ReadSampleItem item)
    {
        var ts = Markup.Escape(PollOutputWriterFactory.FormatShortUtcTimestamp(item.Timestamp));
        var addr = Markup.Escape(item.Address);
        var rawHex = Markup.Escape(item.RawHex ?? string.Empty);
        var value = Markup.Escape(item.Value?.ToInvariantString() ?? string.Empty);
        var quality = Markup.Escape(PollOutputWriterFactory.FormatQuality(item));

        if (isTagMode)
        {
            table.AddRow(
                ts,
                Markup.Escape(item.Tag ?? string.Empty),
                addr,
                rawHex,
                value,
                Markup.Escape(item.Units ?? string.Empty),
                quality);
        }
        else
        {
            table.AddRow(
                ts,
                addr,
                rawHex,
                Markup.Escape(item.DataType),
                value,
                quality);
        }
    }
}
