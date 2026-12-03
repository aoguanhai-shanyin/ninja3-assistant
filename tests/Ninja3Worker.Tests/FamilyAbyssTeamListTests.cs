using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyAbyssTeamListTests
{
    [Fact]
    public void JoinBelongsToAWholeTeamCardWithAnEnabledPlus()
    {
        using var image = List();
        Team(image, 207, plus: true);
        Team(image, 607, plus: true);
        // A visible but disabled plus on the second team.
        Cv2.Line(image, new(934, 665), new(966, 665), Scalar.All(154), 8);
        Cv2.Line(image, new(950, 649), new(950, 681), Scalar.All(154), 8);
        Team(image, 1007, plus: true); // Only part of the third card fits.
        var page = Assert.IsType<FamilyAbyssTeamList.View>(FamilyAbyssTeamList.Read(image));
        Assert.Equal(2, page.Teams.Length);
        Assert.Equal(new ScreenPoint(550, 665), page.Teams[0].Join);
        Assert.Null(page.Teams[1].Join);
        Assert.Equal(page.Teams[0].ListingId, page.Teams[1].ListingId);
        Assert.True(page.CanScrollRight);
        Assert.False(page.CanScrollLeft);

        Cv2.Rectangle(image, new Rect(369, 664, 120, 32), Scalar.Black, -1);
        for (int i = 0; i < 4; i++)
            Cv2.Rectangle(image, new Rect(382 + i * 14, 670, 7, 21), Scalar.White, -1);
        Assert.Equal(page.Signature, FamilyAbyssTeamList.Read(image)!.Signature);
        Cv2.Rectangle(image, new Rect(438, 670, 7, 21), Scalar.White, -1);
        var full = FamilyAbyssTeamList.Read(image)!;
        Assert.Null(full.Teams[0].Join); // 10/10 with an apparently bright plus.
        Assert.NotEqual(page.Signature, full.Signature);
        Assert.Equal(page.Teams[0].ListingId, full.Teams[0].ListingId);
        Cv2.Rectangle(image, new Rect(322, 632, 13, 15), Scalar.Black, -1);
        var renamed = FamilyAbyssTeamList.Read(image)!;
        Assert.Equal(full.Teams[0].Avatar, renamed.Teams[0].Avatar);
        Assert.NotEqual(full.Teams[0].ListingId, renamed.Teams[0].ListingId);
        Assert.NotEqual(full.Signature, renamed.Signature);
    }

    [Fact]
    public void ClippedPortraitWithVisiblePlusDoesNotOfferAnUnknownTeam()
    {
        using var image = List();
        Team(image, 62, plus: true);
        Cv2.Rectangle(image, new Rect(0, 608, 205, 112), Scalar.Black, -1);
        DrawRefresh(image);
        Team(image, 462, plus: true);
        var page = FamilyAbyssTeamList.Read(image)!;
        Assert.True(page.CanScrollLeft);
        Assert.False(page.CanScrollRight);
        Assert.Equal(new ScreenPoint(805, 665), Assert.Single(page.Teams).Join);
    }

    [Fact]
    public void OnlyASingleClosedZeroStopsTheSearch()
    {
        using var image = List();
        var empty = FamilyAbyssTeamList.Read(image)!;
        Assert.Empty(empty.Teams);
        Assert.False(empty.CanScrollLeft || empty.CanScrollRight || empty.NoAttempts);
        Cv2.Ellipse(image, new Point(837, 518), new Size(5, 8), 0, 0, 360, Scalar.White, 2);
        Assert.True(FamilyAbyssTeamList.Read(image)!.NoAttempts);
        Cv2.Line(image, new(832, 518), new(842, 518), Scalar.White, 2);
        Assert.False(FamilyAbyssTeamList.Read(image)!.NoAttempts);
    }

    private static Mat List()
    {
        var image = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Line(image, new(70, 138), new(1216, 138), new Scalar(167, 127, 215, 255), 3);
        DrawRefresh(image);
        return image;
    }

    private static void DrawRefresh(Mat image)
    {
        foreach (var point in new Point[] { new(142, 640), new(150, 654), new(159, 651) })
            Cv2.Circle(image, point, 2, Scalar.White, -1);
    }

    private static void Team(Mat image, int left, bool plus)
    {
        Cv2.Rectangle(image, new Rect(left, 609, 390, 111), new Scalar(179, 145, 215, 255), -1);
        int x = left + 343;
        if (!plus) return;
        Cv2.Line(image, new(x - 16, 665), new(x + 16, 665), Scalar.White, 8);
        Cv2.Line(image, new(x, 649), new(x, 681), Scalar.White, 8);
    }
}
