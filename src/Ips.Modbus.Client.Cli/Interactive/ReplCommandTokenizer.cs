using System.Text;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Splits interactive command lines into tokens, honoring single/double quotes and stripping
/// blank lines and unquoted <c>#</c> comments (spec §8.1).
/// </summary>
public static class ReplCommandTokenizer
{
    public static bool TryTokenize(string line, out IReadOnlyList<string> tokens, out string? error)
    {
        ArgumentNullException.ThrowIfNull(line);

        var result = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char quote = '\0';

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];

            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(ch);
                }

                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }

                continue;
            }

            if (ch == '#' && !inToken)
            {
                break;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                inToken = true;
                continue;
            }

            current.Append(ch);
            inToken = true;
        }

        if (quote != '\0')
        {
            tokens = [];
            error = $"Unclosed {quote} quote in command line.";
            return false;
        }

        if (inToken)
        {
            result.Add(current.ToString());
        }

        tokens = result;
        error = null;
        return true;
    }
}
