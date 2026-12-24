using System.CommandLine;
using System.Text.Json;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Commands.Doctor;

public sealed class DoctorCommand : BaseCommand
{
    private readonly DoctorService _doctorService;

    public DoctorCommand(
        DoctorService doctorService,
        GlobalOptions globalOptions,
        VellumConfigLoader configLoader,
        ConsoleStreams streams)
        : base(
            "doctor",
            "Check Library Directory health, SQLite FTS5 availability, and environment status.",
            globalOptions,
            configLoader,
            streams)
    {
        _doctorService = doctorService;
    }

    protected override Task<int> ExecuteAsync(
        ParseResult parseResult,
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var report = _doctorService.Run(context.Config);

        if (context.Config.Format == OutputFormat.Json)
        {
            var json = JsonSerializer.Serialize(report, VellumJsonContext.Default.DoctorReport);
            context.Interaction.WriteStdoutLine(json);
        }
        else
        {
            var rows = report.Checks
                .Select(static c => (IReadOnlyList<string>)[c.Name, c.Status.ToUpperInvariant(), c.Detail])
                .ToList();
            context.Interaction.WriteTable(["Check", "Status", "Detail"], rows);
        }

        return Task.FromResult(report.Healthy ? CliExitCodes.Success : CliExitCodes.OperationalError);
    }
}
