using Vellum.P2pSpike;

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

try
{
    var result = await LoopbackSwarmSpike.RunAsync(cts.Token);

    Console.WriteLine(
        $"P2P AOT spike OK: infohash={result.InfoHashV1Hex}, " +
        $"pieces={result.PieceCount}x{result.PieceLength}B, " +
        $"selective={result.SelectiveRetrieval.TargetFileName} ({result.SelectiveRetrieval.TargetFileBytes}B, " +
        $"sha256={result.SelectiveRetrieval.DownloadedSha256Hex}, " +
        $"stagingHadNeighbors={result.SelectiveRetrieval.StagingHadBoundaryNeighborFiles}, " +
        $"neighborsExcluded={result.SelectiveRetrieval.NeighborFilesExcludedFromDestination}, " +
        $"skippedNonBoundary={result.SelectiveRetrieval.UnselectedFilesSkippedSomePieces}), " +
        $"bep9={result.Bep9Metadata.RecoveredInfoHashV1Hex} (sha1Verified={result.Bep9Metadata.IndependentSha1OfInfoMetadataHex}, " +
        $"files={result.Bep9Metadata.RecoveredFiles.Count}), " +
        $"announces={result.TrackerAnnounceCount}, elapsed={result.Elapsed.TotalMilliseconds:F0}ms.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"P2P AOT spike FAILED: {ex}");
    return 1;
}
