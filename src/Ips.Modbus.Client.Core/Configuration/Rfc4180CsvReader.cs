using System.Text;

namespace Ips.Modbus.Client.Core.Configuration;

/// <summary>
/// Parsed RFC 4180 CSV record with its 1-based starting physical line number.
/// </summary>
internal sealed record CsvRecord(int LineNumber, IReadOnlyList<string> Fields);

/// <summary>
/// Zero-dependency RFC 4180 CSV parser supporting UTF-8 BOM stripping, <c>CRLF</c>/<c>LF</c>,
/// blank-line skipping, quoted fields with escaped quotes and embedded newlines, and accurate
/// 1-based physical line tracking for collect-all error reporting (spec §4.1).
/// </summary>
internal static class Rfc4180CsvReader
{
    public static (IReadOnlyList<CsvRecord> Records, IReadOnlyList<ValidationError> Errors) Read(
        string content,
        string sourcePath)
    {
        var records = new List<CsvRecord>();
        var errors = new List<ValidationError>();

        var index = 0;
        var length = content.Length;
        var line = 1;

        if (length > 0 && content[0] == '\uFEFF')
        {
            index = 1;
        }

        while (index < length)
        {
            if (SkipBlankLine(content, ref index, ref line))
            {
                continue;
            }

            if (index >= length)
            {
                break;
            }

            var recordStartLine = line;
            var fields = new List<string>();
            var fieldBuffer = new StringBuilder();
            var skipRecord = false;

            while (true)
            {
                fieldBuffer.Clear();
                if (index < length && content[index] == '"')
                {
                    var quoteStartLine = line;
                    index++; // consume opening quote
                    var closed = false;

                    while (index < length)
                    {
                        var ch = content[index];
                        if (ch == '"')
                        {
                            if (index + 1 < length && content[index + 1] == '"')
                            {
                                fieldBuffer.Append('"');
                                index += 2;
                            }
                            else
                            {
                                index++; // consume closing quote
                                closed = true;
                                break;
                            }
                        }
                        else if (ch == '\r')
                        {
                            fieldBuffer.Append('\r');
                            index++;
                            if (index < length && content[index] == '\n')
                            {
                                fieldBuffer.Append('\n');
                                index++;
                            }

                            line++;
                        }
                        else if (ch == '\n')
                        {
                            fieldBuffer.Append('\n');
                            index++;
                            line++;
                        }
                        else
                        {
                            fieldBuffer.Append(ch);
                            index++;
                        }
                    }

                    if (!closed)
                    {
                        errors.Add(new ValidationError(
                            sourcePath,
                            quoteStartLine,
                            Column: null,
                            Value: fieldBuffer.ToString(),
                            "Unterminated quoted field in CSV."));
                        skipRecord = true;
                        break;
                    }

                    // Allow optional horizontal whitespace between closing quote and delimiter/EOL.
                    while (index < length && (content[index] == ' ' || content[index] == '\t'))
                    {
                        index++;
                    }

                    if (index < length && content[index] != ',' && content[index] != '\r' && content[index] != '\n')
                    {
                        var strayStart = index;
                        while (index < length && content[index] != '\r' && content[index] != '\n')
                        {
                            index++;
                        }

                        var stray = content[strayStart..index];
                        errors.Add(new ValidationError(
                            sourcePath,
                            line,
                            Column: null,
                            Value: stray,
                            $"Unexpected characters '{stray}' after closing quote."));
                        ConsumeLineEnding(content, ref index, ref line);
                        skipRecord = true;
                        break;
                    }
                }
                else
                {
                    while (index < length)
                    {
                        var ch = content[index];
                        if (ch == ',' || ch == '\r' || ch == '\n')
                        {
                            break;
                        }

                        fieldBuffer.Append(ch);
                        index++;
                    }
                }

                fields.Add(fieldBuffer.ToString());

                if (index >= length)
                {
                    break;
                }

                if (content[index] == ',')
                {
                    index++;
                    continue;
                }

                ConsumeLineEnding(content, ref index, ref line);
                break;
            }

            if (!skipRecord)
            {
                records.Add(new CsvRecord(recordStartLine, fields));
            }
        }

        return (records, errors);
    }

    private static bool SkipBlankLine(string content, ref int index, ref int line)
    {
        var scan = index;
        while (scan < content.Length)
        {
            var ch = content[scan];
            if (ch == '\r' || ch == '\n')
            {
                index = scan;
                ConsumeLineEnding(content, ref index, ref line);
                return true;
            }

            if (ch != ' ' && ch != '\t')
            {
                return false;
            }

            scan++;
        }

        // Trailing whitespace-only line at EOF.
        index = content.Length;
        return true;
    }

    private static void ConsumeLineEnding(string content, ref int index, ref int line)
    {
        if (index >= content.Length)
        {
            return;
        }

        if (content[index] == '\r')
        {
            index++;
            if (index < content.Length && content[index] == '\n')
            {
                index++;
            }

            line++;
        }
        else if (content[index] == '\n')
        {
            index++;
            line++;
        }
    }
}
