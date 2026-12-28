using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Crimson.Core;

namespace Crimson.Providers.Ea;

public sealed record EaManifestLauncher(string Uid, string Name, string FilePath, string Arguments, bool Elevated, bool Trial);
public sealed record EaTouchup(string FilePath, string InstallArguments, string UpdateArguments, string RepairArguments);

public sealed class EaManifest
{
    public const int MaximumBytes = 16 * 1024 * 1024;
    public required string Version { get; init; }
    public required IReadOnlyList<string> ContentIds { get; init; }
    public required IReadOnlyList<string> Locales { get; init; }
    public required IReadOnlyList<EaManifestLauncher> Launchers { get; init; }
    public required EaTouchup Touchup { get; init; }
    /// <summary>Setup arguments for extra components, such as PunkBuster. Setup leaves out a component whose argument is missing.</summary>
    public IReadOnlyList<string> SetupOptions { get; init; } = [];
    /// <summary>Files that belong to a language: any other language leaves them out.</summary>
    private IReadOnlyDictionary<string, string[]> LocaleFilters { get; init; } = new Dictionary<string, string[]>();
    /// <summary>Files a language leaves out, which is how packages from before DiP 4.0 describe the same thing.</summary>
    private IReadOnlyDictionary<string, string[]> LocaleExclusions { get; init; } = new Dictionary<string, string[]>();

    public bool BelongsTo(EaOffer offer) =>
        ContentIds.Contains(offer.ContentId, StringComparer.Ordinal) || ContentIds.Contains(offer.PackageContentId, StringComparer.Ordinal);

    public static EaManifest Parse(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaximumBytes });
        var root = XDocument.Load(reader).Root;
        return root?.Name.LocalName switch
        {
            "DiPManifest" when Child(root, "installMetaData") is { } metadata => new EaManifest
            {
                Version = (string?)Child(Child(root, "buildMetaData"), "gameVersion")?.Attribute("version") ?? "",
                ContentIds = ReadContentIds(root),
                Locales = Text(metadata, "locales").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                LocaleFilters = ReadLocalePaths(Children(Child(metadata, "localeFilters"), "includes"), "include"),
                Launchers = ReadLaunchers(root),
                Touchup = ReadTouchup(Child(root, "touchup"))
            },
            // Manifest versions 2.x and 3.0, which older games such as Battlefield 3 still ship.
            "game" when Children(Child(root, "metadata"), "localeInfo").ToArray() is var locales => new EaManifest
            {
                Version = (string?)root.Attribute("gameVersion") ?? "",
                ContentIds = ReadContentIds(root),
                Locales = locales.Select(node => (string?)node.Attribute("locale")).OfType<string>().Where(locale => locale.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                LocaleExclusions = ReadLocalePaths(locales, "exclude"),
                Launchers = ReadLaunchers(root),
                Touchup = ReadTouchup(Child(root, "executable")),
                SetupOptions = locales.SelectMany(node => Children(node, "optinstall")).Select(node => (string?)node.Attribute("optFlag"))
                    .OfType<string>().Where(option => option.Length > 0).Distinct(StringComparer.Ordinal).ToArray()
            },
            _ => throw new InvalidDataException("The package has no supported EA installation manifest.")
        };
    }

    private static string[] ReadContentIds(XElement root) =>
        Children(Child(root, "contentIDs"), "contentID").Select(node => node.Value.Trim()).ToArray();

    private static Dictionary<string, string[]> ReadLocalePaths(IEnumerable<XElement> groups, string name) =>
        groups.Where(group => !string.IsNullOrEmpty((string?)group.Attribute("locale")))
            .GroupBy(group => (string)group.Attribute("locale")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(locale => locale.Key, locale => locale.SelectMany(group => Children(group, name))
                .Select(node => node.Value.Trim()).Where(value => value.Length > 0).ToArray(), StringComparer.OrdinalIgnoreCase);

    private static EaManifestLauncher[] ReadLaunchers(XElement root) =>
        Children(Child(root, "runtime"), "launcher").Select(node => new EaManifestLauncher(
            (string?)node.Attribute("uid") ?? "",
            Children(node, "name").FirstOrDefault(name => (string?)name.Attribute("locale") == "en_US")?.Value ??
                Children(node, "name").FirstOrDefault()?.Value ?? "",
            Text(node, "filePath"), Text(node, "parameters"), True(Text(node, "executeElevated")), True(Text(node, "trial")))).ToArray();

    private static EaTouchup ReadTouchup(XElement? node) =>
        new(Text(node, "filePath"), Text(node, "parameters"), Text(node, "updateParameters"), Text(node, "repairParameters"));

    public string ResolveLocale(string requested)
    {
        if (Locales.Count == 0) return "en_US";
        if (Locales.FirstOrDefault(value => value.Replace('-', '_').Equals(requested.Replace('-', '_'), StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        if (requested.Replace('-', '_').ToLowerInvariant() is "zh_tw" or "zh_hk")
            foreach (var candidate in new[] { "zh_TW", "zh_HK" })
                if (Locales.Contains(candidate, StringComparer.OrdinalIgnoreCase)) return candidate;
        var language = requested.Split('_', '-')[0];
        return Locales.FirstOrDefault(value => value.Split('_', '-')[0].Equals(language, StringComparison.OrdinalIgnoreCase)) ??
            Locales.FirstOrDefault(value => value.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ??
            throw new InvalidDataException("The package does not support the selected language.");
    }

    public IReadOnlyList<ZipArchiveEntry> SelectFiles(ZipArchive archive, string locale) =>
        Select(archive.Entries, entry => entry.FullName, entry => entry.ExternalAttributes, locale);
    internal IReadOnlyList<EaArchiveEntry> SelectFiles(IEnumerable<EaArchiveEntry> entries, string locale) =>
        Select(entries, entry => entry.FullName, entry => entry.ExternalAttributes, locale);

    private List<T> Select<T>(IEnumerable<T> entries, Func<T, string> fullName, Func<T, int> attributes, string locale)
    {
        locale = ResolveLocale(locale);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<T>();
        foreach (var entry in entries)
        {
            var name = fullName(entry);
            if (name.EndsWith('/') || name.EndsWith('\\')) continue;
            var path = EaPaths.Relative(name);
            if (!paths.Add(path)) throw new InvalidDataException("The package contains duplicate Windows paths.");
            if (((attributes(entry) >> 16) & 0xF000) is not (0 or 0x8000))
                throw new InvalidDataException("Package links and special files are not supported.");
            if (path.Contains(".eapatch", StringComparison.OrdinalIgnoreCase) || !AppliesTo(path, locale)) continue;
            files.Add(entry);
        }
        RequireNoNestedFiles(paths);
        return files;
    }

    /// <summary>Files no locale filter names are shared by every language.</summary>
    private bool AppliesTo(string path, string locale)
    {
        if (LocaleExclusions.TryGetValue(locale, out var excluded) && excluded.Any(pattern => Matches(path, pattern))) return false;
        var languages = LocaleFilters.Where(pair => pair.Value.Any(pattern => Matches(path, pattern))).Select(pair => pair.Key).ToArray();
        return languages.Length == 0 || languages.Contains(locale, StringComparer.OrdinalIgnoreCase);
    }

    private static void RequireNoNestedFiles(HashSet<string> paths)
    {
        foreach (var path in paths)
        {
            var slash = path.LastIndexOf('/');
            while (slash >= 0)
            {
                if (paths.Contains(path[..slash])) throw new InvalidDataException("The package contains conflicting file paths.");
                slash = path.LastIndexOf('/', slash - 1);
            }
        }
    }

    private static bool Matches(string path, string pattern)
    {
        pattern = pattern.Trim().Replace('\\', '/').TrimStart('/');
        return pattern.EndsWith('/')
            ? path.StartsWith(pattern, StringComparison.OrdinalIgnoreCase)
            : FileSystemName.MatchesSimpleExpression(pattern, path);
    }

    internal static string LanguageName(string locale)
    {
        try { return CultureInfo.GetCultureInfo(locale.Replace('_', '-')).DisplayName; }
        catch (CultureNotFoundException) { return locale; }
    }
    private static XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(node => node.Name.LocalName == name);
    private static IEnumerable<XElement> Children(XElement? parent, string name) => parent?.Elements().Where(node => node.Name.LocalName == name) ?? [];
    private static string Text(XElement? parent, string name) => Child(parent, name)?.Value.Trim() ?? "";
    private static bool True(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase) || value is "1" or "yes";
}

internal static class EaPaths
{
    public static string Relative(string value)
    {
        var path = value.Replace('\\', '/');
        var parts = path.Split('/');
        if (parts.Any(part => part is "" or "." or ".." || InstallPathPolicy.GetDirectoryName(part) != part))
            throw new InvalidDataException("The EA package contains an unsafe Windows path.");
        return path;
    }

    public static string Root(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("An absolute installation folder is required.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Directory.GetParent(root) is null) throw new InvalidDataException("A drive root is not an installation folder.");
        for (var current = root; current is not null; current = Path.GetDirectoryName(current))
            InstallPathPolicy.RequireSafeRoot(current);
        return root;
    }

    public static string Resolve(string root, string relative) => InstallPathPolicy.ResolveFile(Root(root), Relative(relative));

    /// <summary>Whether two folders are the same or one contains the other.</summary>
    public static bool Overlap(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase) || Contains(first, second) || Contains(second, first);
    private static bool Contains(string folder, string path) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
