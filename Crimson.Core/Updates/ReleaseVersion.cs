using System;
using System.Globalization;
using System.Reflection;

namespace Crimson.Updates;

/// <summary>A stable <c>major.minor.patch</c> release. Pre-release and build metadata never take part in ordering.</summary>
public readonly record struct ReleaseVersion(int Major, int Minor, int Patch) : IComparable<ReleaseVersion>
{
    /// <summary>Parses a release tag such as <c>1.2.3</c> or <c>v1.2.3</c>. Pre-release tags are rejected.</summary>
    public static bool TryParse(string? text, out ReleaseVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var span = text.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V')) span = span[1..];
        var metadata = span.IndexOf('+');
        if (metadata >= 0) span = span[..metadata];

        Span<Range> parts = stackalloc Range[4];
        if (span.Split(parts, '.') != 3) return false;
        if (!TryParsePart(span[parts[0]], out var major) ||
            !TryParsePart(span[parts[1]], out var minor) ||
            !TryParsePart(span[parts[2]], out var patch)) return false;
        version = new ReleaseVersion(major, minor, patch);
        return true;
    }

    /// <summary>Reads the running build's version from its informational version, ignoring pre-release and source-link suffixes.</summary>
    public static ReleaseVersion FromAssembly(Assembly assembly)
    {
        var text = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3);
        var core = text?.Split('+', '-')[0];
        return TryParse(core, out var version) ? version : default;
    }

    public int CompareTo(ReleaseVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0) return major;
        var minor = Minor.CompareTo(other.Minor);
        return minor != 0 ? minor : Patch.CompareTo(other.Patch);
    }

    public static bool operator <(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(ReleaseVersion left, ReleaseVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    private static bool TryParsePart(ReadOnlySpan<char> text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
