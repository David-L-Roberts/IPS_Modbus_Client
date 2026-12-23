using System.Runtime.InteropServices;
using Ips.Modbus.Protocol;

namespace Ips.Modbus.Client.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        using var forceAbortCts = new CancellationTokenSource();
        var cancelCount = 0;
        Func<bool>? interactiveCancelHandler = null;

        void SignalCancel()
        {
            var count = Interlocked.Increment(ref cancelCount);
            if (count == 1)
            {
                cts.Cancel();
            }
            else
            {
                // Second Ctrl+C / SIGTERM aborts waiting on TimescaleDB shutdown flush immediately (spec §6.5).
                forceAbortCts.Cancel();
            }
        }

        void CancelHandler(object? _, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            var handler = Volatile.Read(ref interactiveCancelHandler);
            if (handler is not null && handler())
            {
                return;
            }

            SignalCancel();
        }

        Console.CancelKeyPress += CancelHandler;
        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            SignalCancel();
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
                SetInteractiveCancelHandler: handler => Volatile.Write(ref interactiveCancelHandler, handler),
                ForceAbortToken: forceAbortCts.Token);

            return await CliApplication.RunAsync(args, Console.Out, Console.Error, runtime, cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            Console.CancelKeyPress -= CancelHandler;
        }
    }
}
