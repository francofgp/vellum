namespace Vellum.Cli.Commands.Serve;

internal sealed record EmbeddedWebAsset(
    string ContentType,
    byte[] Bytes);

internal static class EmbeddedWebAssets
{
    private const string ResourcePrefix = "Vellum.Cli.Commands.Serve.Assets.";

    private static readonly Lazy<EmbeddedWebAsset> s_indexHtml = new(() =>
        Load("index.html", "text/html; charset=utf-8"));

    private static readonly Lazy<EmbeddedWebAsset> s_simpleCss = new(() =>
        Load("simple.min.css", "text/css; charset=utf-8"));

    private static readonly Lazy<EmbeddedWebAsset> s_vellumCss = new(() =>
        Load("vellum.css", "text/css; charset=utf-8"));

    private static readonly Lazy<EmbeddedWebAsset> s_appJs = new(() =>
        Load("app.js", "text/javascript; charset=utf-8"));

    private static readonly Lazy<EmbeddedWebAsset> s_simpleCssLicense = new(() =>
        Load("SIMPLE-CSS-LICENSE", "text/plain; charset=utf-8"));

    public static EmbeddedWebAsset IndexHtml => s_indexHtml.Value;
    public static EmbeddedWebAsset SimpleMinCss => s_simpleCss.Value;
    public static EmbeddedWebAsset VellumCss => s_vellumCss.Value;
    public static EmbeddedWebAsset AppJs => s_appJs.Value;
    public static EmbeddedWebAsset SimpleCssLicense => s_simpleCssLicense.Value;

    private static EmbeddedWebAsset Load(string fileName, string contentType)
    {
        var assembly = typeof(EmbeddedWebAssets).Assembly;
        var resourceName = ResourcePrefix + fileName;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"Embedded web UI asset '{resourceName}' was not found in assembly '{assembly.GetName().Name}'.");

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return new EmbeddedWebAsset(contentType, ms.ToArray());
    }
}
