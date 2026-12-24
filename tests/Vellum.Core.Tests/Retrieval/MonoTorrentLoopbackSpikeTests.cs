using Vellum.P2pSpike;

namespace Vellum.Core.Tests.Retrieval;

public sealed class MonoTorrentLoopbackSpikeTests
{
    [Fact]
    public async Task SelectiveSingleFileRetrieval_DownloadsOnlyTargetFileAndExcludesNeighborsFromDestination()
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        await using var harness = await LoopbackSwarmHarness.StartAsync(timeoutCts.Token);
        var result = await harness.RetrieveSingleFileAsync("file2.bin", timeoutCts.Token);

        Assert.Equal("file2.bin", result.TargetFileName);
        Assert.Equal(LoopbackSwarmHarness.File2LengthBytes, result.TargetFileBytes);
        Assert.Equal(result.ExpectedSha256Hex, result.DownloadedSha256Hex, StringComparer.OrdinalIgnoreCase);
        Assert.True(result.NeighborFilesExcludedFromDestination);
        Assert.True(result.UnselectedFilesSkippedSomePieces);
        Assert.True(result.StagingHadBoundaryNeighborFiles);
        Assert.True(harness.TrackerAnnounceCount >= 2);
    }

    [Fact]
    public async Task Bep9MagnetMetadataRetrieval_RecoversExactV1InfoHashAndAllFiles()
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        await using var harness = await LoopbackSwarmHarness.StartAsync(timeoutCts.Token);
        var result = await harness.RetrieveBep9MetadataAsync(timeoutCts.Token);

        Assert.Equal(harness.InfoHashV1Hex, result.RecoveredInfoHashV1Hex, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(harness.InfoHashV1Hex, result.IndependentSha1OfInfoMetadataHex, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, result.RecoveredFiles.Count);
        Assert.Equal(LoopbackSwarmHarness.File1LengthBytes, result.RecoveredFiles["file1.bin"]);
        Assert.Equal(LoopbackSwarmHarness.File2LengthBytes, result.RecoveredFiles["file2.bin"]);
        Assert.Equal(LoopbackSwarmHarness.File3LengthBytes, result.RecoveredFiles["file3.bin"]);
    }
}
