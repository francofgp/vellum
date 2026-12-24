namespace Vellum.Cli.Infrastructure;

public sealed class ConsoleStreams
{
    public ConsoleStreams(
        TextWriter stdout,
        TextWriter stderr,
        bool isStdoutRedirected,
        bool isStderrRedirected,
        bool isStdinRedirected)
    {
        Stdout = stdout;
        Stderr = stderr;
        IsStdoutRedirected = isStdoutRedirected;
        IsStderrRedirected = isStderrRedirected;
        IsStdinRedirected = isStdinRedirected;
    }

    public TextWriter Stdout { get; }
    public TextWriter Stderr { get; }
    public bool IsStdoutRedirected { get; }
    public bool IsStderrRedirected { get; }
    public bool IsStdinRedirected { get; }

    public static ConsoleStreams System() => new(
        Console.Out,
        Console.Error,
        Console.IsOutputRedirected,
        Console.IsErrorRedirected,
        Console.IsInputRedirected);
}
