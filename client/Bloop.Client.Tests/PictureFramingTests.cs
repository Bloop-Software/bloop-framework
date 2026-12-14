using Xunit;

namespace Bloop.Client.Tests;

public class PictureFramingTests
{
    [Fact]
    public void APictureStartsWithItsMiddleSquareInTheOpening()
    {
        var wide = new PictureFraming(400, 200, side: 300);

        Assert.Equal(600, wide.FittedWidth);
        Assert.Equal(300, wide.FittedHeight);
        Assert.Equal(new PictureSelection(100, 0, 200), wide.Selection);
        Assert.Equal(new PictureSelection(0, 150, 300), new PictureFraming(300, 600).Selection);
    }

    [Fact]
    public void MovingThePicture_ShowsThePartThatCameIntoTheOpening_AndStopsAtItsEdge()
    {
        var framing = new PictureFraming(400, 200, side: 300);

        framing.MoveBy(75, 40);

        Assert.Equal(75, framing.OffsetX);
        Assert.Equal(0, framing.OffsetY);
        Assert.Equal(new PictureSelection(50, 0, 200), framing.Selection);

        framing.MoveBy(500, 0);

        Assert.Equal(150, framing.OffsetX);
        Assert.Equal(new PictureSelection(0, 0, 200), framing.Selection);

        framing.MoveBy(-1000, 0);

        Assert.Equal(new PictureSelection(200, 0, 200), framing.Selection);
    }

    [Fact]
    public void Enlarging_KeepsThePartUnderThePointItIsDoneAbout()
    {
        var framing = new PictureFraming(200, 200, side: 300);

        framing.ZoomTo(2);

        Assert.Equal(new PictureSelection(50, 50, 100), framing.Selection);

        // The opening's top left corner showed the picture's pixel (50, 50) and still does.
        framing.ZoomTo(4, aboutX: -150, aboutY: -150);

        Assert.Equal(new PictureSelection(50, 50, 50), framing.Selection);
    }

    [Fact]
    public void Zoom_StaysBetweenFillingTheOpeningAndItsLimit_AndThePictureKeepsCoveringIt()
    {
        var framing = new PictureFraming(200, 200, side: 300);

        framing.ZoomTo(100);
        Assert.Equal(PictureFraming.MaxZoom, framing.Zoom);

        framing.MoveBy(10_000, 10_000);
        framing.ZoomTo(0.2);

        Assert.Equal(1, framing.Zoom);
        Assert.Equal(0, framing.OffsetX);
        Assert.Equal(0, framing.OffsetY);
        Assert.Equal(new PictureSelection(0, 0, 200), framing.Selection);
    }

    [Fact]
    public void AnOpeningThatChangesSize_KeepsTheSamePartInIt()
    {
        var framing = new PictureFraming(400, 200, side: 300);
        framing.ZoomTo(2);
        framing.MoveBy(90, -60);
        var before = framing.Selection;

        framing.Resize(150);

        Assert.Equal(45, framing.OffsetX);
        Assert.Equal(-30, framing.OffsetY);
        Assert.Equal(before.X, framing.Selection.X, 6);
        Assert.Equal(before.Y, framing.Selection.Y, 6);
        Assert.Equal(before.Side, framing.Selection.Side, 6);
    }
}
