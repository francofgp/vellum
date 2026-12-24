using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Tests.TestSupport;

namespace Vellum.Core.Tests.Diagnostics;

public sealed class DoctorServiceTests
{
    [Fact]
    public void Run_ReportsHealthySqliteFts5AndWritableLibraryDirectory()
    {
        using var temp = new TempDirectory();
        var libDir = temp.SubPath("lib");
        Directory.CreateDirectory(libDir);

        var config = new VellumConfig
        {
            LibraryDirectory = libDir,
            OutputDirectory = temp.SubPath("downloads")
        };

        var service = new DoctorService();
        var report = service.Run(config);

        Assert.True(report.Healthy);
        Assert.True(report.LibraryDirectoryExists);
        Assert.True(report.LibraryDirectoryWritable);
        Assert.True(report.Fts5Available);
        Assert.False(string.IsNullOrWhiteSpace(report.SqliteVersion));
        Assert.NotNull(report.AvailableDiskBytes);
        Assert.True(report.AvailableDiskBytes > 0);
    }

    [Fact]
    public void Run_ReportsWritableParentWhenLibraryDirectoryDoesNotExistYet()
    {
        using var temp = new TempDirectory();
        var notYetCreated = temp.SubPath("nested", "library");

        var config = new VellumConfig
        {
            LibraryDirectory = notYetCreated,
            OutputDirectory = temp.SubPath("downloads")
        };

        var service = new DoctorService();
        var report = service.Run(config);

        Assert.True(report.Healthy);
        Assert.False(report.LibraryDirectoryExists);
        Assert.True(report.LibraryDirectoryWritable);
        Assert.True(report.Fts5Available);
    }
}
