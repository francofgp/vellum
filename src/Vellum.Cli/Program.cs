using System.Text;
using Vellum.Cli;
using Vellum.Core.Abstractions;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var exitCode = await VellumCliApplication.RunAsync(args, cancellationToken: cts.Token);
return exitCode == 0 && cts.IsCancellationRequested ? CliExitCodes.Cancelled : exitCode;
