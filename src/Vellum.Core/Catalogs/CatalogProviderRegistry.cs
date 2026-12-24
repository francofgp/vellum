using Vellum.Core.Abstractions;

namespace Vellum.Core.Catalogs;

public sealed class CatalogProviderRegistry
{
    private readonly Dictionary<string, ICatalogProvider> _providersByName;
    private readonly List<ICatalogProvider> _orderedProviders;

    public CatalogProviderRegistry(IEnumerable<ICatalogProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        _providersByName = new Dictionary<string, ICatalogProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null || string.IsNullOrWhiteSpace(provider.Name))
            {
                continue;
            }

            _providersByName[provider.Name.Trim()] = provider;
        }

        var sorted = new List<ICatalogProvider>(_providersByName.Values);
        sorted.Sort(static (left, right) =>
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(left.Name, right.Name);
        });

        _orderedProviders = sorted;
    }

    public IReadOnlyList<ICatalogProvider> GetAll() => _orderedProviders;

    public bool TryGet(string? providerName, out ICatalogProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            provider = null;
            return false;
        }

        return _providersByName.TryGetValue(providerName.Trim(), out provider);
    }

    public ICatalogProvider Resolve(string? providerName)
    {
        var available = FormatAvailableProviders();

        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new VellumUsageException(
                $"Catalog Provider name must not be empty. Available Catalog Providers: {available}.");
        }

        var normalized = providerName.Trim();
        if (_providersByName.TryGetValue(normalized, out var provider))
        {
            return provider;
        }

        throw new VellumUsageException(
            $"Unknown Catalog Provider '{normalized}'. Available Catalog Providers: {available}.");
    }

    private string FormatAvailableProviders()
    {
        if (_orderedProviders.Count == 0)
        {
            return "(none)";
        }

        return string.Join(", ", _orderedProviders.Select(static p => p.Name));
    }
}
