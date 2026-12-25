using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Microsoft.Win32;

namespace Pomegranate.Engines.PdfEditing;

/// <summary>One installed font face that can be embedded (TrueType outlines).</summary>
public sealed record FontFace(string Family, string Style, int Weight, bool Italic, string Path, int FaceOffset, bool InCollection)
{
    public string Id => $"{Path}#{FaceOffset}";

    public bool Bold => Weight >= 600;
}

/// <summary>
/// The fonts installed on this PC (from the registry, as Windows itself lists them), read straight from their
/// files: family, style and which characters each face has. Used for the font list and for letters a PDF's
/// own font doesn't contain.
/// </summary>
public static class InstalledFonts
{
    private static readonly Lazy<IReadOnlyList<FontFace>> All = new(Scan, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly ConcurrentDictionary<string, CharMap?> Maps = new();
    private static readonly ConcurrentDictionary<string, byte[]> Data = new();

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["helvetica"] = "arial",
        ["helveticaneue"] = "arial",
        ["arialmt"] = "arial",
        ["times"] = "timesnewroman",
        ["timesroman"] = "timesnewroman",
        ["timesnewromanps"] = "timesnewroman",
        ["courier"] = "couriernew",
        ["couriernewps"] = "couriernew",
        ["palatino"] = "palatinolinotype",
        ["bookman"] = "bookmanoldstyle",
        ["zapfdingbats"] = "wingdings",
        ["symbolmt"] = "symbol",
    };

    private static readonly string[] Suffixes = ["psmt", "ps", "mt", "std", "pro", "lt", "regular"];

    /// <summary>Starts reading the font list in the background so it's ready when needed.</summary>
    public static void Preload() => _ = Task.Run(() => All.Value);

    public static IReadOnlyList<FontFace> Faces => All.Value;

    /// <summary>Family names for a font picker, sorted.</summary>
    public static IReadOnlyList<string> Families =>
        Faces.Select(f => f.Family).Where(f => !f.StartsWith('@')).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

    /// <summary>The closest face of a family, or null if the family isn't installed.</summary>
    public static FontFace? Find(string family, bool bold, bool italic)
    {
        var faces = Faces.Where(f => f.Family.Equals(family, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (faces.Length == 0)
        {
            return null;
        }

        var weight = bold ? 700 : 400;
        return faces.MinBy(f => Math.Abs(f.Weight - weight) + (f.Italic == italic ? 0 : 1000) + (f.Style.Contains("Narrow", StringComparison.OrdinalIgnoreCase) ? 50 : 0));
    }

    /// <summary>An installed family matching a PDF font's name ("ABCDEF+TimesNewRomanPS-BoldMT" → "Times New Roman").</summary>
    public static string? MatchFamily(IEnumerable<string?> names)
    {
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var family in Families)
        {
            byKey.TryAdd(Normalize(family), family);
        }

        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            foreach (var key in Keys(name))
            {
                if (byKey.TryGetValue(key, out var hit))
                {
                    return hit;
                }

                if (Aliases.TryGetValue(key, out var alias) && byKey.TryGetValue(alias, out hit))
                {
                    return hit;
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> Keys(string name)
    {
        var plus = name.IndexOf('+');
        if (plus == 6)
        {
            name = name[(plus + 1)..];
        }

        yield return Normalize(name);
        var family = name.Split('-', ',')[0];
        var key = Normalize(family);
        yield return key;
        var trimmed = true;
        while (trimmed)
        {
            trimmed = false;
            foreach (var suffix in Suffixes)
            {
                if (key.Length > suffix.Length + 2 && key.EndsWith(suffix, StringComparison.Ordinal))
                {
                    key = key[..^suffix.Length];
                    trimmed = true;
                    yield return key;
                }
            }
        }
    }

    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    /// <summary>Whether a face has a glyph for a character.</summary>
    public static bool Covers(FontFace face, int codepoint)
    {
        var map = Maps.GetOrAdd(face.Id, _ => LoadMap(face));
        return map is not null && map.Glyph(codepoint) != 0;
    }

    /// <summary>The face as a standalone TrueType file (taken out of a .ttc when needed).</summary>
    public static byte[] FileData(FontFace face) => Data.GetOrAdd(face.Id, _ =>
    {
        var bytes = File.ReadAllBytes(face.Path);
        return face.InCollection ? ExtractFace(bytes, face.FaceOffset) : bytes;
    });

    // ---- Scanning ---------------------------------------------------------------------------------

    private static IReadOnlyList<FontFace> Scan()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fontsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
                if (key is null)
                {
                    continue;
                }

                foreach (var name in key.GetValueNames())
                {
                    if (key.GetValue(name) is not string file || file.Length == 0)
                    {
                        continue;
                    }

                    var path = Path.IsPathRooted(file) ? file : Path.Combine(fontsFolder, file);
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext is ".ttf" or ".ttc" or ".otf")
                    {
                        files.Add(path);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }
        }

        var faces = new List<FontFace>();
        foreach (var path in files)
        {
            try
            {
                faces.AddRange(ReadFaces(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
            }
        }

        return faces;
    }

    private static IEnumerable<FontFace> ReadFaces(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var header = Read(file, 0, 12);
        if (header.Length < 12)
        {
            yield break;
        }

        var offsets = new List<int>();
        var collection = BinaryPrimitives.ReadUInt32BigEndian(header) == 0x74746366; // 'ttcf'
        if (collection)
        {
            var count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)), 64);
            var table = Read(file, 12, count * 4);
            for (var i = 0; i < count; i++)
            {
                offsets.Add((int)BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(i * 4)));
            }
        }
        else
        {
            offsets.Add(0);
        }

        foreach (var offset in offsets)
        {
            var tables = ReadTables(file, offset);
            if (tables is null || !tables.ContainsKey("glyf") || !tables.TryGetValue("name", out var name))
            {
                continue;
            }

            var names = ReadNames(Read(file, name.Offset, name.Length));
            if (names.Family is null)
            {
                continue;
            }

            var weight = 400;
            var italic = false;
            if (tables.TryGetValue("OS/2", out var os2) && os2.Length >= 64)
            {
                var data = Read(file, os2.Offset, 64);
                weight = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
                italic = (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(62)) & 1) != 0;
            }
            else if (tables.TryGetValue("head", out var head) && head.Length >= 46)
            {
                var style = BinaryPrimitives.ReadUInt16BigEndian(Read(file, head.Offset + 44, 2));
                weight = (style & 1) != 0 ? 700 : 400;
                italic = (style & 2) != 0;
            }

            yield return new FontFace(names.Family, names.Style ?? "Regular", weight, italic, path, offset, collection);
        }
    }

    private sealed record TableEntry(int Offset, int Length);

    private static Dictionary<string, TableEntry>? ReadTables(Microsoft.Win32.SafeHandles.SafeFileHandle file, int offset)
    {
        var head = Read(file, offset, 12);
        if (head.Length < 12)
        {
            return null;
        }

        var version = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (version is not (0x00010000 or 0x74727565)) // TrueType or 'true'
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(4));
        var records = Read(file, offset + 12, count * 16);
        var tables = new Dictionary<string, TableEntry>(StringComparer.Ordinal);
        for (var i = 0; i + 16 <= records.Length; i += 16)
        {
            var tag = Encoding.ASCII.GetString(records, i, 4);
            tables[tag] = new TableEntry(
                (int)BinaryPrimitives.ReadUInt32BigEndian(records.AsSpan(i + 8)),
                (int)BinaryPrimitives.ReadUInt32BigEndian(records.AsSpan(i + 12)));
        }

        return tables;
    }

    private static byte[] Read(Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset, int length)
    {
        if (length <= 0 || length > 32 * 1024 * 1024)
        {
            return [];
        }

        var buffer = new byte[length];
        var read = RandomAccess.Read(file, buffer, offset);
        return read == length ? buffer : buffer[..read];
    }

    private static (string? Family, string? Style) ReadNames(byte[] table)
    {
        if (table.Length < 6)
        {
            return (null, null);
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(2));
        var strings = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4));
        string? family = null, style = null, typoFamily = null, typoStyle = null;
        var familyScore = -1;
        var styleScore = -1;
        var typoFamilyScore = -1;
        var typoStyleScore = -1;
        for (var i = 0; i < count; i++)
        {
            var r = 6 + (i * 12);
            if (r + 12 > table.Length)
            {
                break;
            }

            var platform = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(r));
            var language = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(r + 4));
            var id = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(r + 6));
            var length = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(r + 8));
            var offset = strings + BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(r + 10));
            if (id is not (1 or 2 or 16 or 17) || offset + length > table.Length)
            {
                continue;
            }

            // English Windows names first, then any Windows name, then Mac Roman.
            var score = platform == 3 ? (language == 0x409 ? 3 : 2) : platform == 0 ? 2 : platform == 1 && language == 0 ? 1 : 0;
            if (score == 0)
            {
                continue;
            }

            var text = platform == 1
                ? Encoding.Latin1.GetString(table, offset, length)
                : Encoding.BigEndianUnicode.GetString(table, offset, length);
            switch (id)
            {
                case 1 when score > familyScore:
                    family = text;
                    familyScore = score;
                    break;
                case 2 when score > styleScore:
                    style = text;
                    styleScore = score;
                    break;
                case 16 when score > typoFamilyScore:
                    typoFamily = text;
                    typoFamilyScore = score;
                    break;
                case 17 when score > typoStyleScore:
                    typoStyle = text;
                    typoStyleScore = score;
                    break;
            }
        }

        return (typoFamily ?? family, typoStyle ?? style);
    }

    // ---- Character maps -----------------------------------------------------------------------------

    private static CharMap? LoadMap(FontFace face)
    {
        try
        {
            using var file = File.OpenHandle(face.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var tables = ReadTables(file, face.FaceOffset);
            return tables is not null && tables.TryGetValue("cmap", out var cmap) ? CharMap.Parse(Read(file, cmap.Offset, cmap.Length)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A font's Unicode character map (cmap format 4 or 12).</summary>
    internal sealed class CharMap
    {
        private readonly byte[] _data;
        private readonly int _offset;
        private readonly int _format;

        private CharMap(byte[] data, int offset, int format)
        {
            _data = data;
            _offset = offset;
            _format = format;
        }

        public static CharMap? Parse(byte[] cmap)
        {
            if (cmap.Length < 4)
            {
                return null;
            }

            var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(2));
            var best = -1;
            var bestScore = 0;
            for (var i = 0; i < count; i++)
            {
                var r = 4 + (i * 8);
                if (r + 8 > cmap.Length)
                {
                    break;
                }

                var platform = BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(r));
                var encoding = BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(r + 2));
                var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(cmap.AsSpan(r + 4));
                if (offset + 2 > cmap.Length)
                {
                    continue;
                }

                var format = BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(offset));
                var score = (platform, encoding, format) switch
                {
                    (3, 10, 12) => 4,
                    (0, _, 12) => 3,
                    (3, 1, 4) => 2,
                    (0, _, 4) => 1,
                    _ => 0,
                };
                if (score > bestScore)
                {
                    bestScore = score;
                    best = offset;
                }
            }

            return best < 0 ? null : new CharMap(cmap, best, BinaryPrimitives.ReadUInt16BigEndian(cmap.AsSpan(best)));
        }

        public int Glyph(int codepoint)
        {
            var d = _data.AsSpan();
            if (_format == 12)
            {
                var groups = (int)BinaryPrimitives.ReadUInt32BigEndian(d[(_offset + 12)..]);
                var lo = 0;
                var hi = groups - 1;
                while (lo <= hi)
                {
                    var mid = (lo + hi) / 2;
                    var g = _offset + 16 + (mid * 12);
                    if (g + 12 > d.Length)
                    {
                        return 0;
                    }

                    var start = BinaryPrimitives.ReadUInt32BigEndian(d[g..]);
                    var end = BinaryPrimitives.ReadUInt32BigEndian(d[(g + 4)..]);
                    if (codepoint < start)
                    {
                        hi = mid - 1;
                    }
                    else if (codepoint > end)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        return (int)(BinaryPrimitives.ReadUInt32BigEndian(d[(g + 8)..]) + (codepoint - start));
                    }
                }

                return 0;
            }

            if (_format != 4 || codepoint > 0xFFFF)
            {
                return 0;
            }

            var segX2 = BinaryPrimitives.ReadUInt16BigEndian(d[(_offset + 6)..]);
            var ends = _offset + 14;
            var starts = ends + segX2 + 2;
            var deltas = starts + segX2;
            var ranges = deltas + segX2;
            for (var i = 0; i < segX2 / 2; i++)
            {
                if (ranges + (i * 2) + 2 > d.Length)
                {
                    return 0;
                }

                var end = BinaryPrimitives.ReadUInt16BigEndian(d[(ends + (i * 2))..]);
                if (codepoint > end)
                {
                    continue;
                }

                var start = BinaryPrimitives.ReadUInt16BigEndian(d[(starts + (i * 2))..]);
                if (codepoint < start)
                {
                    return 0;
                }

                var delta = BinaryPrimitives.ReadInt16BigEndian(d[(deltas + (i * 2))..]);
                var rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(d[(ranges + (i * 2))..]);
                if (rangeOffset == 0)
                {
                    return (codepoint + delta) & 0xFFFF;
                }

                var at = ranges + (i * 2) + rangeOffset + ((codepoint - start) * 2);
                if (at + 2 > d.Length)
                {
                    return 0;
                }

                var glyph = BinaryPrimitives.ReadUInt16BigEndian(d[at..]);
                return glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
            }

            return 0;
        }
    }

    // ---- Collections ----------------------------------------------------------------------------------

    /// <summary>Copies one face of a TrueType collection into a standalone font file.</summary>
    internal static byte[] ExtractFace(byte[] collection, int faceOffset)
    {
        var span = collection.AsSpan();
        var count = BinaryPrimitives.ReadUInt16BigEndian(span[(faceOffset + 4)..]);
        var headerLength = 12 + (count * 16);
        var tables = new List<(uint Tag, uint Checksum, int Offset, int Length)>();
        for (var i = 0; i < count; i++)
        {
            var r = faceOffset + 12 + (i * 16);
            tables.Add((
                BinaryPrimitives.ReadUInt32BigEndian(span[r..]),
                BinaryPrimitives.ReadUInt32BigEndian(span[(r + 4)..]),
                (int)BinaryPrimitives.ReadUInt32BigEndian(span[(r + 8)..]),
                (int)BinaryPrimitives.ReadUInt32BigEndian(span[(r + 12)..])));
        }

        var size = headerLength + tables.Sum(t => (t.Length + 3) & ~3);
        var output = new byte[size];
        span.Slice(faceOffset, 12).CopyTo(output);
        var position = headerLength;
        for (var i = 0; i < tables.Count; i++)
        {
            var (tag, checksum, offset, length) = tables[i];
            var r = 12 + (i * 16);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(r), tag);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(r + 4), checksum);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(r + 8), (uint)position);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(r + 12), (uint)length);
            span.Slice(offset, Math.Min(length, collection.Length - offset)).CopyTo(output.AsSpan(position));
            position += (length + 3) & ~3;
        }

        return output;
    }
}
