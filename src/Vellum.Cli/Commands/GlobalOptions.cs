using System.CommandLine;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;

namespace Vellum.Cli.Commands;

public sealed class GlobalOptions
{
    public Option<string?> DataDir { get; } = new("--data-dir")
    {
        Description = "Override the Library Directory path.",
        Recursive = true
    };

    public Option<string?> Format { get; } = new("--format")
    {
        Description = "Output format (table or json).",
        Recursive = true
    };

    public Option<bool> Json { get; } = new("--json")
    {
        Description = "Shorthand for --format json.",
        Recursive = true
    };

    public Option<bool> NonInteractive { get; } = new("--non-interactive")
    {
        Description = "Disable interactive prompts and animations.",
        Recursive = true
    };

    public Option<bool> Verbose { get; } = new("--verbose")
    {
        Description = "Write diagnostic details to stderr.",
        Recursive = true
    };

    public Option<bool> NoColor { get; } = new("--no-color")
    {
        Description = "Disable ANSI color output.",
        Recursive = true
    };

    public void RegisterOn(RootCommand rootCommand)
    {
        rootCommand.Options.Add(DataDir);
        rootCommand.Options.Add(Format);
        rootCommand.Options.Add(Json);
        rootCommand.Options.Add(NonInteractive);
        rootCommand.Options.Add(Verbose);
        rootCommand.Options.Add(NoColor);
    }

    public VellumConfigOverrides ReadOverrides(ParseResult parseResult)
    {
        var jsonFlag = parseResult.GetValue(Json);
        var formatRaw = parseResult.GetValue(Format);

        OutputFormat? format = null;
        if (jsonFlag && !string.IsNullOrWhiteSpace(formatRaw))
        {
            var parsed = VellumConfigLoader.ParseFormat(formatRaw);
            if (parsed != OutputFormat.Json)
            {
                throw new VellumUsageException("Cannot combine --json with --format table.");
            }

            format = OutputFormat.Json;
        }
        else if (jsonFlag)
        {
            format = OutputFormat.Json;
        }
        else if (!string.IsNullOrWhiteSpace(formatRaw))
        {
            format = VellumConfigLoader.ParseFormat(formatRaw);
        }

        return new VellumConfigOverrides
        {
            LibraryDirectory = parseResult.GetValue(DataDir),
            Format = format,
            NonInteractive = parseResult.GetResult(NonInteractive) is not null ? parseResult.GetValue(NonInteractive) : null,
            Verbose = parseResult.GetResult(Verbose) is not null ? parseResult.GetValue(Verbose) : null,
            NoColor = parseResult.GetResult(NoColor) is not null ? parseResult.GetValue(NoColor) : null
        };
    }
}
