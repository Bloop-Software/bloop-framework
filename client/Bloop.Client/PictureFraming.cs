namespace Bloop.Client;

// The square part of a picture that is kept, in the picture's own pixels.
public readonly record struct PictureSelection(double X, double Y, double Side);

// A picture seen through a square opening, behind which it can be moved and enlarged. It
// always covers the opening, so whatever shows through is picture. Lengths are in whatever
// unit the opening's side is given in; offsets are of the picture's middle from the
// opening's.
public sealed class PictureFraming
{
    public const double MaxZoom = 4;

    private readonly double _pixelWidth;
    private readonly double _pixelHeight;

    public PictureFraming(int pixelWidth, int pixelHeight, double side = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pixelWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pixelHeight, 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(side);

        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;
        Side = side;
    }

    public double Side { get; private set; }

    // 1 is the picture's shorter side filling the opening.
    public double Zoom { get; private set; } = 1;

    public double OffsetX { get; private set; }

    public double OffsetY { get; private set; }

    // The picture's size at a zoom of 1, which is the size to lay it out at.
    public double FittedWidth => _pixelWidth * Side / ShorterSide;

    public double FittedHeight => _pixelHeight * Side / ShorterSide;

    public PictureSelection Selection
    {
        get
        {
            var perPixel = PerPixel;
            var side = Side / perPixel;
            return new PictureSelection(
                Math.Clamp((_pixelWidth - side) / 2 - OffsetX / perPixel, 0, _pixelWidth - side),
                Math.Clamp((_pixelHeight - side) / 2 - OffsetY / perPixel, 0, _pixelHeight - side),
                side);
        }
    }

    private double ShorterSide => Math.Min(_pixelWidth, _pixelHeight);

    private double PerPixel => Side / ShorterSide * Zoom;

    // The opening changed size, as when a phone is turned: the same part stays in it.
    public void Resize(double side)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(side);

        var by = side / Side;
        Side = side;
        OffsetX *= by;
        OffsetY *= by;
        KeepCovered();
    }

    public void MoveBy(double x, double y)
    {
        OffsetX += x;
        OffsetY += y;
        KeepCovered();
    }

    // The point of the opening at (aboutX, aboutY) from its middle stays over the same
    // part of the picture, as it does between two fingers.
    public void ZoomTo(double zoom, double aboutX = 0, double aboutY = 0)
    {
        zoom = Math.Clamp(zoom, 1, MaxZoom);
        var by = zoom / Zoom;
        Zoom = zoom;
        OffsetX = aboutX - (aboutX - OffsetX) * by;
        OffsetY = aboutY - (aboutY - OffsetY) * by;
        KeepCovered();
    }

    private void KeepCovered()
    {
        var x = Math.Max(0, (FittedWidth * Zoom - Side) / 2);
        var y = Math.Max(0, (FittedHeight * Zoom - Side) / 2);
        OffsetX = Math.Clamp(OffsetX, -x, x);
        OffsetY = Math.Clamp(OffsetY, -y, y);
    }
}
