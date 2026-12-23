using System.Runtime.InteropServices;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Func<bool>? interactiveCancelHandler = null;

        void CancelHandler(object? _, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            var handler = Volatile.Read(ref interactiveCancelHandler);
            if (handler is not null && handler())
            {
                return;
            }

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
                Console.In,
                OpenOutFile: null,
                CreateReplLineReader: null,
                SetInteractiveCancelHandler: handler => Volatile.Write(ref interactiveCancelHandler, handler));

            return await CliApplication.RunAsync(args, Console.Out, Console.Error, runtime, cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= CancelHandler;
        }
    }
}
