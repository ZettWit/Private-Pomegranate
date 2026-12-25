namespace Pomegranate.Engines.PdfEditing;

/// <summary>A point in PDF page space (points, y up) or display space (points, y down), depending on use.</summary>
public readonly record struct PdfPoint(double X, double Y);

/// <summary>An axis-aligned rectangle. In page space Bottom &lt; Top; the class doesn't care.</summary>
public readonly record struct PdfBox(double Left, double Bottom, double Right, double Top)
{
    public double Width => Math.Abs(Right - Left);

    public double Height => Math.Abs(Top - Bottom);

    public double MinX => Math.Min(Left, Right);

    public double MaxX => Math.Max(Left, Right);

    public double MinY => Math.Min(Bottom, Top);

    public double MaxY => Math.Max(Bottom, Top);

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PdfBox FromPoints(PdfPoint a, PdfPoint b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    public PdfBox Normalized() => new(MinX, MinY, MaxX, MaxY);

    public bool Contains(PdfPoint p, double tolerance = 0) =>
        p.X >= MinX - tolerance && p.X <= MaxX + tolerance && p.Y >= MinY - tolerance && p.Y <= MaxY + tolerance;

    public bool Intersects(PdfBox other) =>
        MinX <= other.MaxX && MaxX >= other.MinX && MinY <= other.MaxY && MaxY >= other.MinY;

    public PdfBox Union(PdfBox other) =>
        IsEmptyBox(this) ? other.Normalized()
        : IsEmptyBox(other) ? Normalized()
        : new(Math.Min(MinX, other.MinX), Math.Min(MinY, other.MinY), Math.Max(MaxX, other.MaxX), Math.Max(MaxY, other.MaxY));

    public PdfBox Inflate(double by) => new(MinX - by, MinY - by, MaxX + by, MaxY + by);

    public PdfBox Offset(double dx, double dy) => new(Left + dx, Bottom + dy, Right + dx, Top + dy);

    public static readonly PdfBox Empty = new(0, 0, 0, 0);

    private static bool IsEmptyBox(PdfBox box) => box is { Left: 0, Bottom: 0, Right: 0, Top: 0 };
}

/// <summary>A 2D affine transform, PDF order: x' = a·x + c·y + e, y' = b·x + d·y + f.</summary>
public readonly record struct Affine(double A, double B, double C, double D, double E, double F)
{
    public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);

    public PdfPoint Apply(PdfPoint p) => new(A * p.X + C * p.Y + E, B * p.X + D * p.Y + F);

    public PdfPoint Apply(double x, double y) => new(A * x + C * y + E, B * x + D * y + F);

    /// <summary>The bounding box of a transformed box.</summary>
    public PdfBox Apply(PdfBox box)
    {
        var p1 = Apply(box.Left, box.Bottom);
        var p2 = Apply(box.Right, box.Bottom);
        var p3 = Apply(box.Left, box.Top);
        var p4 = Apply(box.Right, box.Top);
        return new(
            Math.Min(Math.Min(p1.X, p2.X), Math.Min(p3.X, p4.X)),
            Math.Min(Math.Min(p1.Y, p2.Y), Math.Min(p3.Y, p4.Y)),
            Math.Max(Math.Max(p1.X, p2.X), Math.Max(p3.X, p4.X)),
            Math.Max(Math.Max(p1.Y, p2.Y), Math.Max(p3.Y, p4.Y)));
    }

    /// <summary>this, then <paramref name="next"/>.</summary>
    public Affine Then(Affine next) => new(
        A * next.A + B * next.C,
        A * next.B + B * next.D,
        C * next.A + D * next.C,
        C * next.B + D * next.D,
        E * next.A + F * next.C + next.E,
        E * next.B + F * next.D + next.F);

    public Affine Invert()
    {
        var det = A * D - B * C;
        if (Math.Abs(det) < 1e-12)
        {
            return Identity;
        }

        return new(D / det, -B / det, -C / det, A / det, (C * F - D * E) / det, (B * E - A * F) / det);
    }

    public static Affine Translate(double dx, double dy) => new(1, 0, 0, 1, dx, dy);

    public static Affine Scale(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);

    /// <summary>Scales about a fixed point.</summary>
    public static Affine ScaleAbout(double sx, double sy, PdfPoint origin) =>
        Translate(-origin.X, -origin.Y).Then(Scale(sx, sy)).Then(Translate(origin.X, origin.Y));

    internal Pdfium.FsMatrix ToFs() => new(A, B, C, D, E, F);

    internal static Affine FromFs(Pdfium.FsMatrix m) => new(m.A, m.B, m.C, m.D, m.E, m.F);
}
