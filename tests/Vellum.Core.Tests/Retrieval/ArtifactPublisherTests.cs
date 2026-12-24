using System.Text;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;
using Vellum.Core.Tests.TestSupport;

namespace Vellum.Core.Tests.Retrieval;

public sealed class ArtifactPublisherTests
{
    private static readonly byte[] s_validPdfBytes = Encoding.ASCII.GetBytes(
        "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    [Fact]
    public void ValidatePdfFile_ValidPdf_Succeeds()
    {
        using var temp = new TempDirectory();
        var path = temp.SubPath("valid.pdf");
        File.WriteAllBytes(path, s_validPdfBytes);

        var publisher = new ArtifactPublisher();
        publisher.ValidatePdfFile(path);
    }

    [Fact]
    public void ValidatePdfFile_ValidPdfWithUtf8Bom_Succeeds()
    {
        using var temp = new TempDirectory();
        var path = temp.SubPath("bom.pdf");
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(s_validPdfBytes).ToArray();
        File.WriteAllBytes(path, bytes);

        var publisher = new ArtifactPublisher();
        publisher.ValidatePdfFile(path);
    }

    [Fact]
    public void ValidatePdfFile_HtmlPage_ThrowsIntegrityException()
    {
        using var temp = new TempDirectory();
        var path = temp.SubPath("error.html");
        File.WriteAllText(path, "<!DOCTYPE html><html><body>Not a PDF</body></html>");

        var publisher = new ArtifactPublisher();
        var ex = Assert.Throws<VellumIntegrityException>(() => publisher.ValidatePdfFile(path));
        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public void ValidatePdfFile_EmptyFile_ThrowsIntegrityException()
    {
        using var temp = new TempDirectory();
        var path = temp.SubPath("empty.pdf");
        File.WriteAllBytes(path, []);

        var publisher = new ArtifactPublisher();
        Assert.Throws<VellumIntegrityException>(() => publisher.ValidatePdfFile(path));
    }

    [Fact]
    public void ValidatePdfFile_MissingTrailer_ThrowsIntegrityException()
    {
        using var temp = new TempDirectory();
        var path = temp.SubPath("truncated.pdf");
        File.WriteAllText(path, "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\n");

        var publisher = new ArtifactPublisher();
        Assert.Throws<VellumIntegrityException>(() => publisher.ValidatePdfFile(path));
    }

    [Fact]
    public void ValidatePdfFile_TrailerOutsideFinal1024Bytes_ThrowsIntegrityException()
    {
        using var temp = new TempDirectory();
        var path = temp.SubPath("trailing-junk.pdf");
        var content = "%PDF-1.7\n%%EOF\n" + new string('X', 2048);
        File.WriteAllText(path, content);

        var publisher = new ArtifactPublisher();
        Assert.Throws<VellumIntegrityException>(() => publisher.ValidatePdfFile(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape.pdf")]
    [InlineData("sub/file.pdf")]
    [InlineData("sub\\file.pdf")]
    [InlineData("bad..name.pdf")]
    [InlineData("null\0byte.pdf")]
    [InlineData(" leading.pdf")]
    public void PublishAtomically_UnsafeFileName_ThrowsIntegrityExceptionAndCleansStagedFile(string unsafeName)
    {
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("out");
        var stagedPath = ArtifactPublisher.CreateStagingPath(outputDir);
        File.WriteAllBytes(stagedPath, s_validPdfBytes);

        var publisher = new ArtifactPublisher();
        var ex = Assert.Throws<VellumIntegrityException>(() =>
            publisher.PublishAtomically(stagedPath, outputDir, unsafeName, force: false));

        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
        Assert.False(File.Exists(stagedPath));
    }

    [Fact]
    public void PublishAtomically_NoClobberDefaultAndForceOverwrite()
    {
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("out");
        var publisher = new ArtifactPublisher();

        var firstStaged = ArtifactPublisher.CreateStagingPath(outputDir);
        File.WriteAllBytes(firstStaged, s_validPdfBytes);

        var publishedPath = publisher.PublishAtomically(firstStaged, outputDir, "paper.pdf", force: false);
        Assert.True(File.Exists(publishedPath));
        Assert.False(File.Exists(firstStaged));
        Assert.Equal(s_validPdfBytes, File.ReadAllBytes(publishedPath));

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(publishedPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        // Second publish without --force must fail and clean up staged file
        var updatedBytes = Encoding.ASCII.GetBytes("%PDF-1.7\n% updated\n%%EOF\n");
        var secondStaged = ArtifactPublisher.CreateStagingPath(outputDir);
        File.WriteAllBytes(secondStaged, updatedBytes);

        var opEx = Assert.Throws<VellumOperationalException>(() =>
            publisher.PublishAtomically(secondStaged, outputDir, "paper.pdf", force: false));

        Assert.Equal(CliExitCodes.OperationalError, opEx.ExitCode);
        Assert.Contains("--force", opEx.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(secondStaged));
        Assert.Equal(s_validPdfBytes, File.ReadAllBytes(publishedPath));

        // Third publish with --force must atomically overwrite
        var thirdStaged = ArtifactPublisher.CreateStagingPath(outputDir);
        File.WriteAllBytes(thirdStaged, updatedBytes);

        var overwrittenPath = publisher.PublishAtomically(thirdStaged, outputDir, "paper.pdf", force: true);
        Assert.Equal(publishedPath, overwrittenPath);
        Assert.False(File.Exists(thirdStaged));
        Assert.Equal(updatedBytes, File.ReadAllBytes(publishedPath));
    }

    [Fact]
    public void ValidateAndPublish_RejectsSymbolicLinkWhenSupportedByOs()
    {
        using var temp = new TempDirectory();
        var realFile = temp.SubPath("real.pdf");
        var linkFile = temp.SubPath("link.pdf");
        File.WriteAllBytes(realFile, s_validPdfBytes);

        try
        {
            File.CreateSymbolicLink(linkFile, realFile);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Non-elevated Windows without Developer Mode cannot create symlinks; skip safely.
            return;
        }

        var publisher = new ArtifactPublisher();
        Assert.Throws<VellumIntegrityException>(() => publisher.ValidatePdfFile(linkFile));
        Assert.Throws<VellumIntegrityException>(() =>
            publisher.PublishAtomically(linkFile, temp.SubPath("out"), "paper.pdf", force: false));
    }

    [Theory]
    [InlineData("10.1038/s41586-020-2649-2", "10.1038_s41586-020-2649-2.pdf")]
    [InlineData("10.1000/a..b/c:d", "10.1000_a_b_c_d.pdf")]
    public void BuildSafeDoiFileName_SanitizesDoiCleanly(string doi, string expected)
    {
        Assert.Equal(expected, ArtifactPublisher.BuildSafeDoiFileName(doi));
    }
}
