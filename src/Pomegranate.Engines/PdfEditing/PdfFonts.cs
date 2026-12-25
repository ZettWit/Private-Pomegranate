using System.Text;

namespace Pomegranate.Engines.PdfEditing;

/// <summary>A font text can be written in: one of the PDF's own fonts, or an installed font embedded on demand.</summary>
public sealed class FontRef : IEquatable<FontRef>
{
    internal FontRef(string key, IntPtr handle, string family, string displayName, bool bold, bool italic, bool serif, bool mono, FontFace? face)
    {
        Key = key;
        Handle = handle;
        Family = family;
        DisplayName = displayName;
        Bold = bold;
        Italic = italic;
        Serif = serif;
        Mono = mono;
        Face = face;
    }

    /// <summary>Identifies the font across page loads ("pdf:…" or "sys:…").</summary>
    public string Key { get; }

    internal IntPtr Handle { get; }

    /// <summary>The installed family it matches, or the PDF font's cleaned-up name.</summary>
    public string Family { get; }

    public string DisplayName { get; }

    public bool Bold { get; }

    public bool Italic { get; }

    public bool Serif { get; }

    public bool Mono { get; }

    /// <summary>The installed face, for fonts Pomegranate embedded; null for the PDF's own fonts.</summary>
    public FontFace? Face { get; }

    public bool IsSystem => Face is not null;

    public bool Equals(FontRef? other) => other is not null && other.Key == Key;

    public override bool Equals(object? obj) => Equals(obj as FontRef);

    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => DisplayName;
}

/// <summary>
/// Fonts for editing one document. A PDF usually embeds only the letters it uses, so a font is only trusted for
/// letters seen drawn in it; anything else is written in the closest installed font (same family when it's
/// installed, else a similar serif/sans/mono face), which is embedded and trimmed to the letters used on save.
/// </summary>
public sealed unsafe class PdfFonts : IDisposable
{
    private static readonly string[] Coverage =
    [
        "Segoe UI", "Arial", "Segoe UI Symbol", "Segoe UI Emoji", "Nirmala UI", "Leelawadee UI", "Ebrima", "Gadugi",
        "Malgun Gothic", "Yu Gothic", "Microsoft YaHei", "Microsoft JhengHei", "Myanmar Text", "Javanese Text",
        "Mongolian Baiti", "Segoe UI Historic", "Sylfaen", "Arial Unicode MS", "SimSun",
    ];

    private readonly PdfDoc _doc;
    private readonly Dictionary<string, HashSet<char>> _seen = [];
    private readonly Dictionary<string, HashSet<char>> _bad = [];
    private readonly Dictionary<string, FontRef> _system = [];
    private readonly Dictionary<(string, char), FontRef> _fallback = [];
    private readonly Dictionary<(string, char), float> _widths = [];
    private readonly Dictionary<string, (float, float)> _metrics = [];
    private readonly HashSet<int> _observed = [];

    internal PdfFonts(PdfDoc doc) => _doc = doc;

    /// <summary>Describes a font used by the PDF.</summary>
    public FontRef FromPdf(IntPtr font)
    {
        var baseName = ReadName(font, &Pdfium.FPDFFont_GetBaseFontName) ?? "Unknown";
        var familyName = ReadName(font, &Pdfium.FPDFFont_GetFamilyName);
        var flags = Pdfium.FPDFFont_GetFlags(font);
        var weight = Pdfium.FPDFFont_GetWeight(font);
        int angle;
        var italicAngle = Pdfium.FPDFFont_GetItalicAngle(font, &angle) != 0 ? angle : 0;
        var embedded = Pdfium.FPDFFont_GetIsEmbedded(font) == 1;

        var plain = baseName.Length > 7 && baseName[6] == '+' ? baseName[7..] : baseName;
        var style = plain.Contains('-') ? plain[(plain.IndexOf('-') + 1)..] : plain.Contains(',') ? plain[(plain.IndexOf(',') + 1)..] : "";
        var lower = (style + " " + plain).ToLowerInvariant();
        var bold = weight >= 600 || (flags & (1 << 18)) != 0 || lower.Contains("bold") || lower.Contains("black") || lower.Contains("heavy") || lower.Contains("semibold") || lower.Contains("demi");
        var italic = italicAngle != 0 || (flags & 64) != 0 || lower.Contains("italic") || lower.Contains("oblique");
        var serif = (flags & 2) != 0;
        var mono = (flags & 1) != 0;

        var family = InstalledFonts.MatchFamily([familyName, baseName]) ?? CleanFamily(plain);
        var key = $"pdf:{baseName}|{flags}|{weight}|{(embedded ? 1 : 0)}";
        return new FontRef(key, font, family, family, bold, italic, serif, mono, null);
    }

    private static string CleanFamily(string plain)
    {
        var family = plain.Split('-', ',')[0];
        foreach (var suffix in new[] { "PSMT", "PS", "MT" })
        {
            if (family.Length > suffix.Length + 2 && family.EndsWith(suffix, StringComparison.Ordinal))
            {
                family = family[..^suffix.Length];
            }
        }

        return family;
    }

    private static string? ReadName(IntPtr font, delegate*<IntPtr, byte*, nuint, nuint> read)
    {
        var length = (int)read(font, null, 0);
        if (length <= 1 || length > 4096)
        {
            return null;
        }

        var buffer = new byte[length];
        fixed (byte* p = buffer)
        {
            read(font, p, (nuint)length);
        }

        return Encoding.UTF8.GetString(buffer, 0, length - 1);
    }

    /// <summary>Notes which letters each font on a page draws, so those letters can be reused.</summary>
    public void Observe(PageText text)
    {
        var keys = new Dictionary<IntPtr, string>();
        for (var i = 0; i < text.Count; i++)
        {
            var obj = text.Objects[i];
            if (obj == IntPtr.Zero || text.Generated[i] || text.Broken[i])
            {
                continue;
            }

            if (!keys.TryGetValue(obj, out var key))
            {
                var font = Pdfium.FPDFTextObj_GetFont(obj);
                key = font == IntPtr.Zero ? "" : FromPdf(font).Key;
                keys[obj] = key;
            }

            if (key.Length == 0)
            {
                continue;
            }

            // A ligature (one glyph, several letters) shares one origin; those letters aren't single glyphs.
            var shared = (i > 0 && text.Objects[i - 1] == obj && Near(text.Origins[i - 1], text.Origins[i]))
                || (i + 1 < text.Count && text.Objects[i + 1] == obj && Near(text.Origins[i + 1], text.Origins[i]));
            if (shared)
            {
                continue;
            }

            if (!_seen.TryGetValue(key, out var set))
            {
                _seen[key] = set = [];
            }

            set.Add(text.Chars[i]);
        }

        static bool Near(PdfPoint a, PdfPoint b) => Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01;
    }

    /// <summary>Looks at every page once (up to a limit) so letters used anywhere in a font can be reused.</summary>
    public void ObserveDocument(int maxPages = 400)
    {
        foreach (var slot in _doc.Pages.Take(maxPages))
        {
            var wasLoaded = slot.Handle != IntPtr.Zero;
            if (!_observed.Add(slot.Id))
            {
                continue;
            }

            Observe(_doc.Text(slot));
            if (!wasLoaded)
            {
                _doc.TrimPages();
            }
        }
    }

    public bool CanUse(FontRef font, char c)
    {
        if (font.Face is { } face)
        {
            return InstalledFonts.Covers(face, c);
        }

        return _seen.TryGetValue(font.Key, out var set) && set.Contains(c) && !(_bad.TryGetValue(font.Key, out var bad) && bad.Contains(c));
    }

    /// <summary>Letters that didn't come back right when written in a PDF font; they'll use a fallback from now on.</summary>
    public void MarkBad(FontRef font, IEnumerable<char> chars)
    {
        if (!_bad.TryGetValue(font.Key, out var set))
        {
            _bad[font.Key] = set = [];
        }

        foreach (var c in chars)
        {
            set.Add(c);
        }

        foreach (var key in _fallback.Keys.Where(k => k.Item1 == font.Key).ToArray())
        {
            _fallback.Remove(key);
        }
    }

    /// <summary>The font to draw <paramref name="c"/> in, given the font the text is styled with.</summary>
    public FontRef ForChar(FontRef wanted, char c)
    {
        if (CanUse(wanted, c))
        {
            return wanted;
        }

        if (_fallback.TryGetValue((wanted.Key, c), out var cached))
        {
            return cached;
        }

        var result = FindFallback(wanted, c);
        _fallback[(wanted.Key, c)] = result;
        return result;
    }

    private FontRef FindFallback(FontRef wanted, char c)
    {
        var families = new List<string>();
        if (InstalledFonts.Find(wanted.Family, wanted.Bold, wanted.Italic) is not null)
        {
            families.Add(wanted.Family);
        }

        families.Add(wanted.Mono ? "Courier New" : wanted.Serif ? "Times New Roman" : "Arial");
        families.AddRange(Coverage);
        foreach (var family in families)
        {
            var face = InstalledFonts.Find(family, wanted.Bold, wanted.Italic);
            if (face is not null && InstalledFonts.Covers(face, c))
            {
                return System(face);
            }
        }

        return Default(wanted.Bold, wanted.Italic);
    }

    /// <summary>An installed font, embedded into the document the first time it's needed.</summary>
    public FontRef System(FontFace face)
    {
        if (_system.TryGetValue(face.Id, out var existing))
        {
            return existing;
        }

        var data = InstalledFonts.FileData(face);
        IntPtr handle;
        fixed (byte* p = data)
        {
            handle = Pdfium.FPDFText_LoadFont(_doc.Handle, p, (uint)data.Length, Pdfium.FONT_TRUETYPE, 1);
        }

        if (handle == IntPtr.Zero)
        {
            throw new PdfEditorException($"The font {face.Family} couldn't be used.");
        }

        var serif = face.Family.Contains("Times", StringComparison.OrdinalIgnoreCase) || face.Family.Contains("Georgia", StringComparison.OrdinalIgnoreCase) || face.Family.Contains("Cambria", StringComparison.OrdinalIgnoreCase);
        var mono = face.Family.Contains("Courier", StringComparison.OrdinalIgnoreCase) || face.Family.Contains("Consolas", StringComparison.OrdinalIgnoreCase);
        var font = new FontRef("sys:" + face.Id, handle, face.Family, face.Family, face.Bold, face.Italic, serif, mono, face);
        _system[face.Id] = font;
        return font;
    }

    /// <summary>A face of an installed family, or null if the family isn't installed.</summary>
    public FontRef? Family(string family, bool bold, bool italic) =>
        InstalledFonts.Find(family, bold, italic) is { } face ? System(face) : null;

    /// <summary>
    /// The bold/italic version of a font: one of the PDF's own fonts of the same family if the page has it,
    /// else the installed family, else Arial.
    /// </summary>
    public FontRef Variant(FontRef font, bool bold, bool italic, IEnumerable<FontRef> pageFonts)
    {
        if (font.Bold == bold && font.Italic == italic)
        {
            return font;
        }

        var own = pageFonts.FirstOrDefault(f => !f.IsSystem && f.Bold == bold && f.Italic == italic
            && string.Equals(f.Family, font.Family, StringComparison.OrdinalIgnoreCase));
        return own ?? Family(font.Family, bold, italic) ?? Default(bold, italic);
    }

    /// <summary>The font for new text.</summary>
    public FontRef Default(bool bold = false, bool italic = false) =>
        Family("Arial", bold, italic) ?? Family("Segoe UI", bold, italic)
        ?? System(InstalledFonts.Faces.FirstOrDefault() ?? throw new PdfEditorException("No fonts are installed."));

    /// <summary>A glyph's advance for a 1-point font.</summary>
    public float Advance(FontRef font, char c)
    {
        if (_widths.TryGetValue((font.Key, c), out var width))
        {
            return width;
        }

        float w;
        if (Pdfium.FPDFFont_GetGlyphWidth(font.Handle, c, 1f, &w) == 0 || float.IsNaN(w) || w < 0 || w > 4)
        {
            w = c == ' ' ? 0.25f : 0.5f;
        }

        _widths[(font.Key, c)] = w;
        return w;
    }

    /// <summary>Ascent (positive) and descent (negative) for a 1-point font.</summary>
    public (float Ascent, float Descent) Metrics(FontRef font)
    {
        if (_metrics.TryGetValue(font.Key, out var m))
        {
            return m;
        }

        float a, d;
        if (Pdfium.FPDFFont_GetAscent(font.Handle, 1f, &a) == 0 || a < 0.4f || a > 1.6f)
        {
            a = 0.8f;
        }

        if (Pdfium.FPDFFont_GetDescent(font.Handle, 1f, &d) == 0 || d > -0.05f || d < -0.8f)
        {
            d = -0.22f;
        }

        m = (a, d);
        _metrics[font.Key] = m;
        return m;
    }

    public void Dispose()
    {
        foreach (var font in _system.Values)
        {
            Pdfium.FPDFFont_Close(font.Handle);
        }

        _system.Clear();
    }
}
