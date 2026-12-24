namespace Vellum.Core.Abstractions;

public static class CliExitCodes
{
    public const int Success = 0;
    public const int OperationalError = 1;
    public const int UsageError = 2;
    public const int IntegrityError = 3;
    public const int Cancelled = 130;
}
