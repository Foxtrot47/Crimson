using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Crimson.Core;

namespace Crimson.Providers.Ea;

/// <summary>
/// A game's <c>saveFileCriteria</c>, matched the way the EA app does. <c>%Root%/folder/</c> selects everything below the
/// folder and <c>%Root%/folder/pattern</c> the matching names below it. A rule starting with <c>*</c> selects nothing: as an
/// exclude it ignores that extension everywhere, as an include it stops ignoring it. A file is synced when an include matches,
/// no exclude does and its extension is not ignored.
/// </summary>
internal sealed class EaCloudSaveRules
{
    /// <summary>Extension of Crimson's own partial downloads, which are never saves.</summary>
    internal const string TemporaryExtension = ".crimson-tmp";

    private readonly IReadOnlyDictionary<string, string> _folders;
    private readonly List<Rule> _includes = [];
    private readonly List<Rule> _excludes = [];
    private readonly HashSet<string> _ignoredExtensions = new(StringComparer.OrdinalIgnoreCase) { TemporaryExtension };

    private EaCloudSaveRules(IReadOnlyDictionary<string, string> folders) => _folders = folders;

    /// <summary>The path variables EA defines, for this user and installation.</summary>
    public static IReadOnlyDictionary<string, string> Folders(string? installPath)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["%Documents%"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["%SavedGames%"] = Path.Combine(profile, "Saved Games"),
            ["%LocalAppData%"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["%LocalLowAppData%"] = Path.Combine(profile, "AppData", "LocalLow"),
            ["%AppData%"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["%ProgramData%"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["%Profile%"] = profile
        };
        if (installPath is not null) folders["%InstallDir%"] = installPath;
        return folders;
    }

    /// <summary>Null when the criteria select nothing or use syntax whose meaning is unknown: a guess could lose saves.</summary>
    public static EaCloudSaveRules? Parse(string criteria, IReadOnlyDictionary<string, string> folders)
    {
        var rules = new EaCloudSaveRules(folders);
        try
        {
            foreach (var element in EaXml.Parse(criteria, "saveFileCriteria").Elements())
                rules.Add(element);
        }
        catch (Exception error) when (error is XmlException or InvalidDataException) { return null; }
        return rules._includes.Count > 0 ? rules : null;
    }

    private void Add(XElement element)
    {
        var include = element.Name.LocalName switch
        {
            "include" => true,
            "exclude" => false,
            _ => throw new InvalidDataException("Unknown EA save rule.")
        };
        var value = element.Value.Trim().Replace('\\', '/');
        if (value.StartsWith('*'))
        {
            if (include) _ignoredExtensions.Remove(value[1..]);
            else _ignoredExtensions.Add(value[1..]);
        }
        // Like the EA app, a rule under an unknown variable is left out.
        else if (Split(value) is { } path)
            (include ? _includes : _excludes).Add(ToRule(path.Folder, path.Relative));
    }

    private static Rule ToRule(string folder, string relative)
    {
        var separator = relative.LastIndexOf('/');
        // Every rule searches its folder recursively, so one directly under a root would read the whole profile.
        if (separator <= 0) throw new InvalidDataException("An EA save rule names no folder.");
        var pattern = relative[(separator + 1)..];
        return new Rule(InstallPathPolicy.ResolveFile(folder, EaPaths.Relative(relative[..separator])), pattern.Length == 0 ? "*" : pattern);
    }

    private (string Folder, string Relative)? Split(string value)
    {
        var end = value.IndexOf("%/", StringComparison.Ordinal);
        if (!value.StartsWith('%') || end < 1) throw new InvalidDataException("An EA save path has no root.");
        if (!_folders.TryGetValue(value[..(end + 1)], out var folder)) return null;
        // Windows has no path for a folder on a missing drive. Leaving such a rule out would make its saves look deleted.
        return Path.IsPathFullyQualified(folder) ? (folder, value[(end + 2)..]) : throw new InvalidDataException("An EA save folder is unavailable.");
    }

    public bool Matches(string path) => !_ignoredExtensions.Contains(Path.GetExtension(path)) &&
        _includes.Any(rule => rule.Matches(path)) && !_excludes.Any(rule => rule.Matches(path));

    /// <summary>Every existing save file. An unreadable folder fails the scan, so its saves never look deleted.</summary>
    public IReadOnlyList<string> FindFiles()
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
        };
        return _includes.Where(rule => Directory.Exists(rule.Folder))
            .SelectMany(rule => Directory.EnumerateFiles(rule.Folder, "*", options))
            .Where(Matches).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The machine-independent name of a save file.</summary>
    public string ToPortable(string path)
    {
        // The deepest root wins: Documents usually lies inside the profile.
        var root = _folders.Where(pair => Rule.IsBelow(pair.Value, path)).MaxBy(pair => pair.Value.Length);
        return root.Key + "/" + Path.GetRelativePath(root.Value, path).Replace('\\', '/');
    }

    /// <summary>The local file for a name from the cloud, which may only point at a file these rules select.</summary>
    public string ToLocal(string name)
    {
        if (Split(name.Replace('\\', '/')) is not { } path)
            throw new InvalidDataException("An EA cloud save has an unknown root.");
        var file = InstallPathPolicy.ResolveFile(path.Folder, EaPaths.Relative(path.Relative));
        return Matches(file) ? file : throw new InvalidDataException("An EA cloud save lies outside the game's save files.");
    }

    private sealed record Rule(string Folder, string Pattern)
    {
        public bool Matches(string path) =>
            IsBelow(Folder, path) && FileSystemName.MatchesSimpleExpression(Pattern, Path.GetFileName(path));
        public static bool IsBelow(string folder, string path) =>
            path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class EaXml
{
    /// <summary>Parses untrusted XML without DTDs or external entities and checks its root element.</summary>
    public static XElement Parse(string xml, string root)
    {
        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text,
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
        var element = XElement.Load(reader);
        return element.Name.LocalName == root ? element : throw new InvalidDataException("Unexpected EA XML document.");
    }
}
