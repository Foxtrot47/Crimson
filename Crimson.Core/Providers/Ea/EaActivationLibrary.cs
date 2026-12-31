using System;
using System.Buffers.Binary;
using System.IO;

namespace Crimson.Providers.Ea;

/// <summary>Works out how an installed game's license is bound to the computer from its activation library, as the EA app does.</summary>
internal static class EaActivationLibrary
{
    private const int MaximumBytes = 16 * 1024 * 1024;

    /// <summary>The start of a <c>VS_FIXEDFILEINFO</c>: its signature and structure version.</summary>
    private static ReadOnlySpan<byte> VersionHeader => [0xBD, 0x04, 0xEF, 0xFE, 0x00, 0x00, 0x01, 0x00];

    /// <summary>Null when the game has no activation library or one Crimson cannot satisfy.</summary>
    public static EaMachineBinding? FindBinding(string root, string executable)
    {
        // Some games keep their executable, with the library beside it, in a subfolder.
        for (var folder = Path.GetDirectoryName(executable); folder?.Length >= root.Length; folder = Path.GetDirectoryName(folder))
            foreach (var name in new[] { "Activation.dll", "awc.dll" })
                if (new FileInfo(Path.Combine(folder, "Core", name)) is { Exists: true, Length: <= MaximumBytes } library)
                    return ReadVersion(File.ReadAllBytes(library.FullName)) is { } version ? BindingOf(version) : null;
        return null;
    }

    /// <summary>EA Desktop 13.809's own table, except for 4.7.0 to 4.7.5, whose hash Crimson does not implement.</summary>
    internal static EaMachineBinding? BindingOf(Version version) => version switch
    {
        { Major: >= 5 } => EaMachineBinding.Fingerprint,
        { Major: 4 } when version >= new Version(4, 7, 6) => EaMachineBinding.Legacy,
        { Major: 4 } when version < new Version(4, 7) => EaMachineBinding.OriginAccess,
        { Major: 3 } => EaMachineBinding.AccessDrm,
        _ => null
    };

    internal static Version? ReadVersion(ReadOnlySpan<byte> library)
    {
        var start = library.IndexOf(VersionHeader);
        if (start < 0 || library.Length < start + 16) return null;
        var high = BinaryPrimitives.ReadUInt32LittleEndian(library[(start + 8)..]);
        var low = BinaryPrimitives.ReadUInt32LittleEndian(library[(start + 12)..]);
        return new Version((int)(high >> 16), (int)(high & 0xFFFF), (int)(low >> 16), (int)(low & 0xFFFF));
    }
}
