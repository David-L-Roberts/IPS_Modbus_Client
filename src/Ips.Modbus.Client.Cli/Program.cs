using System.Runtime.InteropServices;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();

        void CancelHandler(object? _, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cts.Cancel();
        }

        Console.CancelKeyPress += CancelHandler;
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            cts.Cancel();
        });

        try
        {
            var runtime = new CliRuntimeContext(
                new TcpSocketStreamConnector(),
                TimeProvider.System,
                Console.IsOutputRedirected,
                Environment.GetEnvironmentVariable("NO_COLOR"),
                Console.IsErrorRedirected,
                Environment.GetEnvironmentVariable,
                AppContext.BaseDirectory,
                ConfigureObservability: null,
                Console.IsInputRedirected,
                Console.In);

            return await CliApplication.RunAsync(args, Console.Out, Console.Error, runtime, cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= CancelHandler;
        }
    }
}
