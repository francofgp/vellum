namespace Vellum.Core.Abstractions;

public abstract class VellumException : Exception
{
    protected VellumException(string message, int exitCode, Exception? innerException = null)
        : base(message, innerException)
    {
        ExitCode = exitCode;
    }

    public int ExitCode { get; }
}

public sealed class VellumUsageException : VellumException
{
    public VellumUsageException(string message, Exception? innerException = null)
        : base(message, CliExitCodes.UsageError, innerException)
    {
    }
}

public sealed class VellumIntegrityException : VellumException
{
    public VellumIntegrityException(string message, Exception? innerException = null)
        : base(message, CliExitCodes.IntegrityError, innerException)
    {
    }
}

public sealed class VellumOperationalException : VellumException
{
    public VellumOperationalException(string message, Exception? innerException = null)
        : base(message, CliExitCodes.OperationalError, innerException)
    {
    }
}
