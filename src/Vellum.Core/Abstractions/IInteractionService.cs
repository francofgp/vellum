namespace Vellum.Core.Abstractions;

public interface IInteractionService
{
    OutputFormat Format { get; }
    bool IsInteractive { get; }
    bool Verbose { get; }

    void WriteStdout(string text);
    void WriteStdoutLine(string text);
    void WriteStderrLine(string text);
    void WriteVerbose(string message);
    void WriteWarning(string message);
    void WriteError(string message);
    void WriteTable(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows);
}
