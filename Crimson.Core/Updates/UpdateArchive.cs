using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace Crimson.Updates;

/// <summary>Reads checksum lists and unpacks an update archive without letting it write outside its folder.</summary>
internal static class UpdateArchive
{
    public const string EntryExecutable = "Crimson.exe";

    /// <summary>Finds the SHA-256 listed for <paramref name="fileName"/> in <c>sha256sum</c> output.</summary>
    public static string? FindChecksum(string checksums, string fileName)
    {
        foreach (var raw in checksums.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length < 66 || !IsSha256Hex(line.AsSpan(0, 64))) continue;
            var name = line[64..].TrimStart();
            if (name.StartsWith('*')) name = name[1..];
            if (string.Equals(name, fileName, StringComparison.Ordinal)) return line[..64].ToLowerInvariant();
        }
        return null;
    }

    public static void Extract(
        string archivePath, string destination, long maxExtractedBytes, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(destination);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);

        using var zip = ZipFile.OpenRead(archivePath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = entry.FullName.Replace('\\', '/');
            var isDirectory = relative.EndsWith('/');
            relative = relative.TrimEnd('/');
            if (relative.Length == 0) continue;
            if (!IsSafeRelativePath(relative))
                throw new UpdateVerificationException($"The archive contains an unsafe path: {entry.FullName}");

            var target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new UpdateVerificationException($"The archive contains an unsafe path: {entry.FullName}");
            if (!seen.Add(relative))
                throw new UpdateVerificationException($"The archive lists {entry.FullName} twice.");

            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            if (entry.Length < 0 || entry.Length > maxExtractedBytes - total)
                throw new UpdateVerificationException("The archive expands to more than the allowed size.");
            total += entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyEntry(entry, target, cancellationToken);
        }

        var executable = Path.Combine(root, EntryExecutable);
        if (!File.Exists(executable))
            throw new UpdateVerificationException($"The archive does not contain {EntryExecutable}.");
        if (!IsPortableExecutable(executable))
            throw new UpdateVerificationException($"{EntryExecutable} in the archive is not a Windows program.");
    }

    private static bool IsPortableExecutable(string path)
    {
        // Windows runs a file with only an MZ header as a 16-bit DOS program and shows an error instead of failing cleanly.
        Span<byte> dos = stackalloc byte[64];
        using var stream = File.OpenRead(path);
        if (stream.Read(dos) != dos.Length || dos[0] != (byte)'M' || dos[1] != (byte)'Z') return false;
        var offset = BinaryPrimitives.ReadInt32LittleEndian(dos[0x3C..]);
        if (offset < dos.Length || offset > stream.Length - 4) return false;
        stream.Position = offset;
        Span<byte> signature = stackalloc byte[4];
        return stream.Read(signature) == 4 && signature[0] == (byte)'P' && signature[1] == (byte)'E' && signature[2] == 0 && signature[3] == 0;
    }

    /// <summary>Relative, forward-slash path with no traversal, drive, stream or reserved-character segments.</summary>
    internal static bool IsSafeRelativePath(string path)
    {
        if (path.Length == 0 || path[0] == '/' || path.Contains(':')) return false;
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..") return false;
            if (segment.IndexOfAny(invalid) >= 0) return false;
            if (segment[^1] is '.' or ' ') return false;
        }
        return true;
    }

    private static void CopyEntry(ZipArchiveEntry entry, string target, CancellationToken cancellationToken)
    {
        using var input = entry.Open();
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long remaining = entry.Length;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0) throw new UpdateVerificationException($"{entry.FullName} ended before its declared size.");
            output.Write(buffer, 0, read);
            remaining -= read;
        }
        if (input.ReadByte() >= 0)
            throw new UpdateVerificationException($"{entry.FullName} is larger than its declared size.");
    }

    private static bool IsSha256Hex(ReadOnlySpan<char> text)
    {
        foreach (var character in text)
            if (!char.IsAsciiHexDigit(character)) return false;
        return true;
    }
}
