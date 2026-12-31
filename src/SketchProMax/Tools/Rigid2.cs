namespace SketchProMax.Tools;

/// <summary>Rigid motion in a view's 2D frame: p' = Rot(Angle) p + (Tx, Ty). Lengths in internal feet.</summary>
internal readonly record struct Rigid2(double Angle, double Tx, double Ty)
{
    public static Rigid2 Identity => new(0, 0, 0);

    public (double X, double Y) Apply((double X, double Y) p)
    {
        double c = Math.Cos(Angle), s = Math.Sin(Angle);
        return (c * p.X - s * p.Y + Tx, s * p.X + c * p.Y + Ty);
    }

    /// <summary>This motion, then <paramref name="next"/>.</summary>
    public Rigid2 Then(Rigid2 next)
    {
        var t = next.Apply((Tx, Ty));
        return new(Normalize(Angle + next.Angle), t.X, t.Y);
    }

    public Rigid2 Inverse()
    {
        double c = Math.Cos(-Angle), s = Math.Sin(-Angle);
        return new(-Angle, -(c * Tx - s * Ty), -(s * Tx + c * Ty));
    }

    public static Rigid2 RotationAbout((double X, double Y) center, double angle)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return new(angle, center.X - (c * center.X - s * center.Y), center.Y - (s * center.X + c * center.Y));
    }

    public bool IsIdentity(double length = 1e-6, double angle = 1e-9) =>
        Math.Abs(Normalize(Angle)) < angle && Math.Abs(Tx) < length && Math.Abs(Ty) < length;

    /// <summary>Least-squares rigid fit (2D Kabsch) taking <paramref name="from"/> onto <paramref name="to"/>.</summary>
    public static Rigid2 Fit(IList<(double X, double Y)> from, IList<(double X, double Y)> to, bool rotate = true)
    {
        if (from.Count == 0 || from.Count != to.Count) throw new ArgumentException("Point pairs must be given in equal, non-zero numbers.");
        double fx = from.Average(p => p.X), fy = from.Average(p => p.Y), tx = to.Average(p => p.X), ty = to.Average(p => p.Y);
        double angle = 0;
        if (rotate && from.Count > 1)
        {
            double sCross = 0, sDot = 0;
            for (var i = 0; i < from.Count; i++)
            {
                double ax = from[i].X - fx, ay = from[i].Y - fy, bx = to[i].X - tx, by = to[i].Y - ty;
                sCross += ax * by - ay * bx;
                sDot += ax * bx + ay * by;
            }
            if (Math.Abs(sCross) + Math.Abs(sDot) > 1e-12) angle = Math.Atan2(sCross, sDot);
        }
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return new(angle, tx - (c * fx - s * fy), ty - (s * fx + c * fy));
    }

    public double Rms(IList<(double X, double Y)> from, IList<(double X, double Y)> to)
    {
        if (from.Count == 0) return 0;
        double sum = 0;
        for (var i = 0; i < from.Count; i++)
        {
            var p = Apply(from[i]);
            sum += (p.X - to[i].X) * (p.X - to[i].X) + (p.Y - to[i].Y) * (p.Y - to[i].Y);
        }
        return Math.Sqrt(sum / from.Count);
    }

    public static double Normalize(double a)
    {
        while (a > Math.PI) a -= 2 * Math.PI;
        while (a <= -Math.PI) a += 2 * Math.PI;
        return a;
    }
}
