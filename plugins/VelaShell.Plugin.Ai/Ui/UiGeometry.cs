namespace VelaShell.Plugin.Ai.Ui;

/// <summary>2D point in logical pixels (UI-framework-neutral geometry used by topology layout and image preview).</summary>
internal readonly record struct UiPoint(double X, double Y)
{
    public static UiVector operator -(UiPoint a, UiPoint b) => new(a.X - b.X, a.Y - b.Y);
}

/// <summary>2D vector in logical pixels.</summary>
internal readonly record struct UiVector(double X, double Y)
{
    public double Length => Math.Sqrt((X * X) + (Y * Y));
}

/// <summary>Axis-aligned rectangle in logical pixels.</summary>
internal readonly record struct UiRect(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public bool Intersects(UiRect other)
        => Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
}

/// <summary>Integer pixel dimensions.</summary>
internal readonly record struct UiPixelSize(int Width, int Height);

/// <summary>Logical size.</summary>
internal readonly record struct UiSize(double Width, double Height);
