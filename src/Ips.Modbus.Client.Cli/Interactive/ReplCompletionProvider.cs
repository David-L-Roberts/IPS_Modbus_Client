using Ips.Modbus.Client.Core.Interactive;

namespace Ips.Modbus.Client.Cli.Interactive;

/// <summary>
/// Provides command-name, flag, target-name, toggle, and loaded **Tag Name** tab completions
/// for <see cref="IReplLineReader"/> (spec §8.2).
/// </summary>
public sealed class ReplCompletionProvider(IInteractiveHost host) : IReplCompletionProvider
{
    private readonly IInteractiveHost _host = host ?? throw new ArgumentNullException(nameof(host));

    private static readonly (string Name, string Description)[] SharedCommands =
    [
        ("read", "Read a mapped Tag or raw Modbus address."),
        ("write", "Write a mapped Tag or raw Modbus address (requires [y/N] or --yes)."),
        ("watch", "Modally watch live values until Enter or Ctrl+C."),
        ("tags", "List loaded Tags matching an optional filter."),
        ("status", "Show Connection, target, and safety state."),
        ("target", "Display or select the active Target Server."),
        ("hex", "Toggle or set --hex-dump wire tracing [on|off]."),
        ("verbose", "Toggle or set Debug logging [on|off]."),
        ("help", "Show help for all commands or a specific command."),
        ("exit", "Exit the interactive shell."),
        ("quit", "Exit the interactive shell."),
    ];

    private static readonly (string Name, string Description)[] ReplOnlyCommands =
    [
        ("connect", "Connect to a Modbus TCP server."),
        ("disconnect", "Disconnect from all active servers."),
        ("load-tags", "Load a Tag Mapping CSV into the active target."),
    ];

    private static readonly Dictionary<string, string[]> CommandFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["read"] = ["--target", "--type", "--endian", "--count", "--scale-mult", "--scale-offset", "--fc", "--addr"],
        ["write"] = ["--target", "--raw", "--verify", "--verify-delay-ms", "--verify-retries", "--yes", "-y", "--force", "--fc", "--addr", "--type", "--endian", "--scale-mult", "--scale-offset", "--and-mask", "--or-mask", "--force-multiple-writes"],
        ["watch"] = ["--on-change", "--interval-ms"],
        ["connect"] = ["--port", "--unit-id", "--timeout-ms", "--connect-timeout-ms", "--client-ip", "--client-port", "--inter-frame-delay-ms", "--read-only", "--tags"],
    };

    public IReadOnlyList<ReplCompletionItem> GetCompletions(string text, int caret)
    {
        text ??= string.Empty;
        var clamped = Math.Clamp(caret, 0, text.Length);

        var tokenStart = clamped;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]))
        {
            tokenStart--;
        }

        var prefix = text[tokenStart..clamped];
        var beforeToken = text[..tokenStart];
        var priorTokens = beforeToken.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (priorTokens.Length == 0)
        {
            return GetCommandCompletions(prefix);
        }

        var command = priorTokens[0];
        var previous = priorTokens[^1];

        if (string.Equals(previous, "--target", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "target", StringComparison.OrdinalIgnoreCase))
        {
            return FilterStrings(_host.GetCompletionTargetNames(), prefix, "Target Server");
        }

        if (string.Equals(command, "hex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "verbose", StringComparison.OrdinalIgnoreCase))
        {
            return FilterStrings(["on", "off"], prefix, "Toggle");
        }

        if (string.Equals(command, "help", StringComparison.OrdinalIgnoreCase))
        {
            return GetCommandCompletions(prefix);
        }

        if (prefix.StartsWith('-'))
        {
            if (CommandFlags.TryGetValue(command, out var flags))
            {
                IEnumerable<string> available = flags;
                if (!_host.AllowWatchIntervalOverride && string.Equals(command, "watch", StringComparison.OrdinalIgnoreCase))
                {
                    available = available.Where(static f => !string.Equals(f, "--interval-ms", StringComparison.OrdinalIgnoreCase));
                }

                if (!_host.AllowRawWrites && string.Equals(command, "write", StringComparison.OrdinalIgnoreCase))
                {
                    available = available.Where(static f => f is not ("--fc" or "--addr" or "--type" or "--endian" or "--scale-mult" or "--scale-offset" or "--and-mask" or "--or-mask"));
                }

                return FilterStrings(available, prefix, "Option");
            }

            return [];
        }

        if (string.Equals(command, "read", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "write", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "watch", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "tags", StringComparison.OrdinalIgnoreCase))
        {
            return FilterStrings(_host.GetCompletionTagNames(), prefix, "Tag");
        }

        return [];
    }

    private List<ReplCompletionItem> GetCommandCompletions(string prefix)
    {
        IEnumerable<(string Name, string Description)> commands = _host.AllowConnectionMutation
            ? SharedCommands.Concat(ReplOnlyCommands)
            : SharedCommands;

        return commands
            .Where(c => c.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(static c => new ReplCompletionItem(c.Name, c.Name, c.Description))
            .ToList();
    }

    private static List<ReplCompletionItem> FilterStrings(IEnumerable<string> candidates, string prefix, string description) =>
        candidates
            .Where(c => c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static c => c, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ReplCompletionItem(c, c, description))
            .ToList();
}
