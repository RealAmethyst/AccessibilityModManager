using AccessibilityModManager.Core.Models;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>One choice in a Mods filter: the id that filtering and the saved settings use, and what the user hears.</summary>
public sealed record FilterOption(string Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The choices both managers offer in the Mods filters, so the lists read the same on every
/// platform. Tags and languages always offer their curated catalogs, so a filter can be chosen
/// before any loaded mod declares it, followed by anything the loaded mods declare that the
/// catalogs don't list. Authors are the developers of the loaded mods, keyed by plugin id.
/// </summary>
public static class FilterOptions
{
    public static IReadOnlyList<FilterOption> Tags(IEnumerable<string> declared) =>
        TagCatalog.Core.Select(tag => new FilterOption(tag.Id, tag.Label))
            .Concat(Extras(declared, id => TagCatalog.FindById(id) is not null)
                .Select(id => new FilterOption(id, id)))
            .ToList();

    public static IReadOnlyList<FilterOption> Languages(IEnumerable<string> declared) =>
        LanguageCatalog.All.Select(language => new FilterOption(language.Code, language.Label))
            .Concat(Extras(declared, code => LanguageCatalog.All.Any(language =>
                    language.Code.Equals(code, StringComparison.OrdinalIgnoreCase)))
                .Select(code => new FilterOption(code, LanguageCatalog.LabelFor(code))))
            .ToList();

    /// <summary>Sorted by what the user reads, not by the internal id.</summary>
    public static IReadOnlyList<FilterOption> Authors(IEnumerable<FilterOption> developers) =>
        developers.Where(developer => !string.IsNullOrWhiteSpace(developer.Id))
            .DistinctBy(developer => developer.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(developer => developer.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(developer => developer.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static IEnumerable<string> Extras(IEnumerable<string> declared, Func<string, bool> inCatalog) =>
        declared.Where(value => !string.IsNullOrWhiteSpace(value) && !inCatalog(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase);
}
