using PhotoWeaving.Cli.Commands;

namespace PhotoWeaving.Cli;

public static class Program
{
    public static int Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        return CliApp.Run(args, new CliContext(Console.Out, Console.Error, cts.Token));
    }
}
