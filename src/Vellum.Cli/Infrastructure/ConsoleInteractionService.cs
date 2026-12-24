using Spectre.Console;
using Vellum.Core.Abstractions;

namespace Vellum.Cli.Infrastructure;

public sealed class ConsoleInteractionService : IInteractionService
{
    private readonly TextWriter _rawStdout;
    private readonly TextWriter _rawStderr;
    private readonly IAnsiConsole _stdoutConsole;
    private readonly IAnsiConsole _stderrConsole;

    public ConsoleInteractionService(
        ConsoleStreams streams,
        OutputFormat format,
        bool nonInteractive,
        bool verbose,
        bool noColor)
    {
        _rawStdout = streams.Stdout;
        _rawStderr = streams.Stderr;
        Format = format;
        Verbose = verbose;
        IsInteractive = !nonInteractive &&
                        format != OutputFormat.Json &&
                        !streams.IsStdoutRedirected &&
                        !streams.IsStdinRedirected;

        var colorSystem = noColor || streams.IsStdoutRedirected
            ? ColorSystemSupport.NoColors
            : ColorSystemSupport.Detect;

        var stderrColorSystem = noColor || streams.IsStderrRedirected
            ? ColorSystemSupport.NoColors
            : ColorSystemSupport.Detect;

        _stdoutConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = noColor || streams.IsStdoutRedirected ? AnsiSupport.No : AnsiSupport.Detect,
            ColorSystem = colorSystem,
            Interactive = IsInteractive ? InteractionSupport.Yes : InteractionSupport.No,
            Out = new AnsiConsoleOutput(streams.Stdout)
        });

        _stderrConsole = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = noColor || streams.IsStderrRedirected ? AnsiSupport.No : AnsiSupport.Detect,
            ColorSystem = stderrColorSystem,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(streams.Stderr)
        });
    }

    public OutputFormat Format { get; }
    public bool IsInteractive { get; }
    public bool Verbose { get; }

    public void WriteStdout(string text)
    {
        _rawStdout.Write(text);
    }

    public void WriteStdoutLine(string text)
    {
        _rawStdout.WriteLine(text);
    }

    public void WriteStderrLine(string text)
    {
        _rawStderr.WriteLine(text);
    }

    public void WriteVerbose(string message)
    {
        if (!Verbose)
        {
            return;
        }

        _stderrConsole.MarkupLine($"[grey]{Markup.Escape(message)}[/]");
    }

    public void WriteWarning(string message)
    {
        _stderrConsole.MarkupLine($"[yellow]warning:[/] {Markup.Escape(message)}");
    }

    public void WriteError(string message)
    {
        _stderrConsole.MarkupLine($"[red]error:[/] {Markup.Escape(message)}");
    }

    public void WriteTable(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var table = new Table
        {
            Border = TableBorder.Rounded,
            Expand = false
        };

        foreach (var header in headers)
        {
            table.AddColumn(new TableColumn(Markup.Escape(header)));
        }

        foreach (var row in rows)
        {
            var cells = new string[headers.Count];
            for (var i = 0; i < headers.Count; i++)
            {
                cells[i] = i < row.Count ? Markup.Escape(row[i]) : string.Empty;
            }

            table.AddRow(cells);
        }

        _stdoutConsole.Write(table);
    }
}
