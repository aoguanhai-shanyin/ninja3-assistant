using OpenCvSharp;

namespace Ninja3Worker;

internal enum BountyRecruitTab { Friends, Family, Chat }

[Flags]
internal enum BountySocialGoal { None = 0, Friend = 1, Family = 2, Both = Friend | Family }

internal readonly record struct BountyRosterPage(GameScreen Screen, BountyRecruitTab Tab, bool FamilyOnlyLayout = false)
{
    public sealed record Candidate(string Name, ScreenPoint Button, int LabelWidth, byte[] Label, byte[] Portrait, byte[] Glyphs)
    {
        public bool SamePlayer(Candidate other) => Name.Length != 0 && Name == other.Name ||
            Similar(Label, other.Label, 6) && Similar(Portrait, other.Portrait, 8);
    }

    public BountySocialGoal Source => SourceOf(Tab);
    public static BountySocialGoal SourceOf(BountyRecruitTab tab) => tab switch
    {
        BountyRecruitTab.Friends => BountySocialGoal.Friend,
        BountyRecruitTab.Family => BountySocialGoal.Family,
        _ => BountySocialGoal.None
    };

    public bool SelectSource(BountyRecruitTab source, TouchLoop touch)
    {
        if (source == Tab || source == BountyRecruitTab.Chat || FamilyOnlyLayout && source != BountyRecruitTab.Family)
            return false;
        return Screen.TapAt(source == BountyRecruitTab.Friends || FamilyOnlyLayout ? new(885, 60) : new(1040, 60),
            touch, holdMs: 70);
    }

    public bool Close(TouchLoop touch) => Screen.Tap(GameControl.Back, touch, holdMs: 70);

    public Task<bool>? Invite(Candidate player, TouchLoop touch)
    {
        var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Screen.TapAt(player.Button, touch, holdMs: 70, pressed: pressed) ? pressed.Task : null;
    }

    public Task<bool>? ScrollPlayers(TouchLoop touch, bool towardTop)
    {
        var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return touch.Swipe(Screen.Frame, new(1050, towardTop ? 245 : 610), new(1050, towardTop ? 610 : 245),
            durationMs: 520, pressed: pressed)
            ? pressed.Task : null;
    }

    public static ScreenPoint? FindRoomInviteButton(GameScreenReader reader) =>
        reader.Match("bounty-daily/invite-slot") ?? reader.Match("bounty-daily/invite-slot", new(845, 300, 90, 76));

    public static bool HasInvitedGuest(OcrQueue.Word[] words, Mat evidence, Mat current,
        IReadOnlyList<(BountyRecruitTab Tab, Candidate Player)> sent, Func<int, bool>? eligibleSlot = null)
    {
        if (sent.Count == 0) return false;
        // Only the two guest cards can satisfy the captain's team objective.
        for (int slot = 0; slot < 2; slot++)
        {
            if (eligibleSlot?.Invoke(slot) == false) continue;
            int x = 583 + 253 * slot;
            Rect name = new(x, 149, 165, 43);
            if (!OcrLabels.SameGlyphs(evidence, current, name)) continue;
            string player = OcrLabels.Compact(string.Concat(words.Where(w => name.Contains(new Point(w.Center.X, w.Center.Y)))
                .Select(w => w.Text)));
            if (player.Length > 0 && sent.Any(s => s.Player.Name == player)) return true;
            using var header = new Mat(current, name);
            using var gray = header.CvtColor(ColorConversionCodes.BGRA2GRAY);
            using var ink = gray.Threshold(160, 255, ThresholdTypes.Binary);
            Rect bounds = Cv2.BoundingRect(ink);
            if (bounds.Width == 0 || bounds.Height == 0) continue;
            using var glyphs = new Mat(ink, bounds);
            using var avatar = new Mat(current, new Rect(x - 52, 153, 35, 31));
            using var portrait = avatar.CvtColor(ColorConversionCodes.BGRA2GRAY);
            var label = Thumbnail(glyphs, 64, 16);
            var face = Thumbnail(portrait, 16, 14);
            foreach (var (_, guest) in sent)
            {
                if (!Similar(guest.Portrait, face, 25)) continue;
                if (Math.Abs(guest.LabelWidth - bounds.Width) <= 3 && Similar(guest.Label, label, 30)) return true;
                if (MatchesRoomName(guest, ink)) return true;
            }
        }
        return false;
    }

    private static bool MatchesRoomName(Candidate guest, Mat header)
    {
        // The character artwork may overlap the bottom of the name. Locate the roster glyphs
        // at their original size, then check that the match covers the entire name on the card.
        using var name = Mat.FromPixelData(guest.Glyphs.Length / guest.LabelWidth, guest.LabelWidth, MatType.CV_8UC1, guest.Glyphs);
        if (name.Width > header.Width || name.Height > header.Height) return false;
        using var glyphs = name.GaussianBlur(new(3, 3), 0);
        using var card = header.GaussianBlur(new(3, 3), 0);
        using var upperGlyphs = new Mat(glyphs, new Rect(0, 0, name.Width, Math.Max(1, name.Height * 2 / 3)));
        using var scores = card.MatchTemplate(upperGlyphs, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point at);
        if (score < .86) return false;
        using var textBand = new Mat(header, new Rect(0, at.Y, header.Width, upperGlyphs.Height));
        Rect text = Cv2.BoundingRect(textBand);
        return Math.Abs(at.X - text.X) <= 3 && Math.Abs(at.X + name.Width - text.Right) <= 3;
    }
    private static readonly Rect Names = new(910, 90, 160, 584);
    private const double NameScale = 1.2;

    public static void EnlargeNames(Mat bgra, Mat destination)
    {
        using var names = new Mat(bgra, Names);
        // The colored friend-row background made the OCR confuse 黑 with 黒.
        using var gray = names.CvtColor(ColorConversionCodes.BGRA2GRAY);
        Cv2.Resize(gray, destination, default, NameScale, NameScale, InterpolationFlags.Cubic);
        Cv2.CvtColor(destination, destination, ColorConversionCodes.GRAY2BGRA);
    }

    public static OcrQueue.Word[] PlaceNames(OcrQueue.Word[] words) => words.Select(w =>
        new OcrQueue.Word(w.Text, Names.X + (int)(w.X / NameScale), Names.Y + (int)(w.Y / NameScale),
            (int)Math.Ceiling(w.Width / NameScale), (int)Math.Ceiling(w.Height / NameScale))).ToArray();

    public static BountyRosterPage? Read(FrameStamp frame, Mat uprightRgba, bool hasFamilyTab = true,
        bool familyOnly = false, bool bottomUp = false)
    {
        Rect Box(int x, int y, int width, int height) =>
            new(x, bottomUp ? uprightRgba.Rows - y - height : y, width, height);
        BountyRecruitTab? selected = null;
        for (int i = 0; i < (hasFamilyTab ? 3 : 2); i++)
        {
            using var background = new Mat(uprightRgba, Box(830 + 160 * i, 76, 18, 6));
            Scalar c = Cv2.Mean(background);
            if (Math.Max(c.Val0, Math.Max(c.Val1, c.Val2)) < 40) continue;
            if (selected is not null || c.Val0 is < 40 or > 100 || c.Val1 is < 55 or > 120 ||
                c.Val2 is < 90 or > 155 || c.Val2 < c.Val0 + 25)
                return null;
            selected = !hasFamilyTab && i == 1 ? BountyRecruitTab.Chat : (BountyRecruitTab)i;
        }
        if (selected is null) return null;
        if (familyOnly && selected == BountyRecruitTab.Friends)
        {
            // A clipped invite button can cover the bottom of the family list.
            // Check the blank header beside Chat where a bounty drawer has its third tab.
            using var header = new Mat(uprightRgba, Box(1132, 38, 123, 38));
            Cv2.MeanStdDev(header, out Scalar color, out Scalar spread);
            if (color.Val0 is < 25 or > 39 || color.Val1 is < 31 or > 45 || color.Val2 is < 44 or > 60 ||
                Math.Max(spread.Val0, Math.Max(spread.Val1, spread.Val2)) > 6)
                return null;
            selected = BountyRecruitTab.Family;
        }
        else
        {
            using var footer = new Mat(uprightRgba, Box(1220, 704, 30, 7));
            Scalar bar = Cv2.Mean(footer);
            bool expected = selected == BountyRecruitTab.Chat
                ? bar.Val0 is > 64 and < 85 && bar.Val1 is > 79 and < 101 && bar.Val2 is > 109 and < 132
                : bar.Val0 is > 28 and < 47 && bar.Val1 is > 41 and < 60 && bar.Val2 is > 65 and < 86;
            if (!expected) return null;
        }
        return new(new(frame, GameScene.TeamRoom, Back: new(750, 350)), selected.Value, FamilyOnlyLayout: familyOnly);
    }

    // Only the left edge of the third card is visible while the drawer is open.
    // Empty guest cards have a solid tan background in both of these portrait strips.
    public static bool RoomLooksFull(Mat rgba) => !IsFlatGuestStrip(rgba, 535, out _) &&
        !IsFlatGuestStrip(rgba, 785, out _);

    public static bool RoomLooksSolo(Mat rgba) => IsEmptyGuestStrip(rgba, 535) && IsEmptyGuestStrip(rgba, 785);

    private static bool IsEmptyGuestStrip(Mat rgba, int x) => IsFlatGuestStrip(rgba, x, out Scalar color) &&
        color.Val0 >= 45 && color.Val0 - color.Val1 >= 10 && color.Val1 - color.Val2 >= 15;

    private static bool IsFlatGuestStrip(Mat rgba, int x, out Scalar color)
    {
        using var strip = new Mat(rgba, new Rect(x, 165, 16, 45));
        Cv2.MeanStdDev(strip, out color, out Scalar deviation);
        return Math.Max(deviation.Val0, Math.Max(deviation.Val1, deviation.Val2)) < 10;
    }

    private static bool ToastCoversRoster(Mat bgra)
    {
        using var inside = new Mat(bgra, new Rect(904, 247, 7, 20));
        using var outside = new Mat(bgra, new Rect(1069, 247, 7, 20));
        return Cv2.Mean(inside).Val0 < .55 * Cv2.Mean(outside).Val0;
    }

    public static byte[]? ReadStablePage(Mat evidence, Mat current)
    {
        if (ToastCoversRoster(current)) return null;
        var page = PageSignature(current);
        return SamePage(PageSignature(evidence), page) ? page : null;
    }

    public static byte[]? ReadStableScrollPosition(Mat evidence, Mat current)
    {
        if (ToastCoversRoster(current)) return null;
        var position = ScrollPosition(current);
        return SameScrollPosition(ScrollPosition(evidence), position) ? position : null;
    }

    private static byte[] ScrollPosition(Mat bgra)
    {
        // Offline names are gray, so the white-text page signature cannot detect their movement.
        using var roster = new Mat(bgra, new Rect(820, 90, 255, 585));
        using var gray = roster.CvtColor(ColorConversionCodes.BGRA2GRAY);
        Cv2.Rectangle(gray, new Rect(0, 143, gray.Width, 54), Scalar.Black, -1);
        return Thumbnail(gray, 85, 117);
    }

    public static bool SameScrollPosition(byte[] previous, byte[] current) => Similar(previous, current, 3);

    private static byte[] PageSignature(Mat bgra)
    {
        // The invitation toast crosses the second row. Mask its fixed band in both snapshots.
        using var roster = new Mat(bgra, new Rect(910, 90, 166, 585));
        using var gray = roster.CvtColor(ColorConversionCodes.BGRA2GRAY);
        Cv2.Threshold(gray, gray, 160, 255, ThresholdTypes.Binary);
        Cv2.Rectangle(gray, new Rect(0, 143, gray.Width, 54), Scalar.Black, -1);
        return Thumbnail(gray, 54, 117);
    }

    public static bool SamePage(byte[] previous, byte[] current) => Similar(previous, current, .8);

    private static bool Similar(byte[] before, byte[] after, double tolerance)
    {
        if (before.Length != after.Length) return false;
        int delta = 0;
        for (int i = 0; i < before.Length; i++)
            delta += Math.Abs(before[i] - after[i]);
        return delta <= before.Length * tolerance;
    }

    private static byte[] Thumbnail(Mat gray, int width, int height)
    {
        using var reduced = gray.Resize(new Size(width, height), interpolation: InterpolationFlags.Area);
        var values = new byte[width * height];
        System.Runtime.InteropServices.Marshal.Copy(reduced.Data, values, 0, values.Length);
        return values;
    }

    public int? FirstOfflineRow(Mat evidence, Mat current, GameScreenReader reader)
    {
        // Overlapping strips keep a scrolling row intact and return the first visible label.
        for (int y = 88; y + 33 <= 675; y += 64)
        {
            var strip = new Rect(1180, y, 68, Math.Min(96, 675 - y));
            if (reader.Match("bounty-daily/recruit-offline", strip) is { } label &&
                OcrLabels.SameGlyphs(evidence, current, new(label.X - 26, label.Y - 16, 53, 33)))
                return label.Y;
        }
        return null;
    }

    public IEnumerable<Candidate> OnlinePlayers(OcrQueue.Word[] words, Mat evidence,
        Mat current, GameScreenReader reader, int? firstOfflineRow, string? exactName = null)
    {
        if (Tab == BountyRecruitTab.Chat) yield break;
        Rect column = new(1140, 90, 140, 585);
        using var cells = new Mat(current, column);
        using var hsv = new Mat();
        using var yellow = new Mat();
        Cv2.CvtColor(cells, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(15, 120, 150), new Scalar(40, 255, 255), yellow);
        Cv2.FindContours(yellow, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var buttons = contours.Select(Cv2.BoundingRect).Where(r => r.Width is >= 90 and <= 125 && r.Height is >= 25 and <= 50)
            .OrderBy(r => r.Y);
        foreach (var r in buttons)
        {
            Rect button = new(column.X + r.X, column.Y + r.Y, r.Width, r.Height);
            if (!reader.BountyMatches("recruit-invite", button) || !OcrLabels.SameGlyphs(evidence, current, button, dark: true))
                continue;
            var center = new ScreenPoint(button.X + button.Width / 2, button.Y + button.Height / 2);
            if (center.Y >= firstOfflineRow) continue;
            if (center.Y - 28 < 89 || center.Y + 28 >= 675 ||
                center.Y is >= 219 and <= 303 && ToastCoversRoster(current)) continue;
            Rect name = new(910, center.Y - 17, 166, 37);
            string text = string.Concat(words.Where(w => name.Contains(new Point(w.Center.X, w.Center.Y))).Select(w => w.Text));
            if (exactName is not null && !MatchesExactName(exactName, text)) continue;
            using var crop = new Mat(current, name);
            using var gray = crop.CvtColor(ColorConversionCodes.BGRA2GRAY);
            using var ink = gray.Threshold(160, 255, ThresholdTypes.Binary);
            Rect bounds = Cv2.BoundingRect(ink);
            if (bounds.Width == 0 || bounds.Height == 0 || !OcrLabels.SameGlyphs(evidence, current, name))
                continue;
            using var glyphs = new Mat(ink, bounds);
            using var avatar = new Mat(current, new Rect(830, center.Y - 26, 60, 52));
            using var portrait = avatar.CvtColor(ColorConversionCodes.BGRA2GRAY);
            using var contiguous = glyphs.Clone();
            contiguous.GetArray(out byte[] originalGlyphs);
            yield return new(OcrLabels.Compact(text), center, bounds.Width, Thumbnail(glyphs, 64, 16), Thumbnail(portrait, 16, 14), originalGlyphs);
        }
    }

    internal static bool MatchesExactName(string requested, string recognized) =>
        string.Equals(requested, recognized.Trim().Normalize(), StringComparison.Ordinal);
}

internal sealed class BountyRoomInvitations
{
    private readonly List<(BountyRecruitTab Tab, BountyRosterPage.Candidate Player)> sent = [];
    private (BountyRecruitTab Tab, BountyRosterPage.Candidate Player, Task<bool> Pressed)? pending;

    public bool WaitingForPress => pending is not null;
    public int CountFrom(BountyRecruitTab tab) => sent.Count(invite => invite.Tab == tab);
    public bool AlreadyInvited(BountyRosterPage.Candidate player) => sent.Any(invite => invite.Player.SamePlayer(player));
    public bool HasInvitedTeammate(OcrQueue.Word[] words, Mat evidence, Mat current, Func<int, bool>? eligibleSlot = null) =>
        BountyRosterPage.HasInvitedGuest(words, evidence, current, sent, eligibleSlot);

    public bool Invite(BountyRosterPage page, BountyRosterPage.Candidate player, TouchLoop touch)
    {
        if (pending is not null || AlreadyInvited(player) || page.Invite(player, touch) is not { } pressed) return false;
        pending = (page.Tab, player, pressed);
        return true;
    }

    public bool ConfirmPress()
    {
        if (pending is not { } invite || !invite.Pressed.IsCompleted) return false;
        pending = null;
        if (!invite.Pressed.IsCompletedSuccessfully || !invite.Pressed.Result) return false;
        sent.Add((invite.Tab, invite.Player));
        return true;
    }
}

internal enum RoomRosterStep { Waiting, Invited, Scrolled, Exhausted }

// Room owners share the same cursor. A queued input or an unconfirmed frame cannot
// finish a page. Only an SDK-acknowledged scroll followed by a stable list can do so.
internal sealed class RoomRosterScan
{
    private byte[]? beforeSwipe;
    private Task<bool>? pressed;
    private int unmoved;
    private bool? lastTowardTop;
    private readonly List<(BountyRecruitTab Tab, byte[] Page)> pages = [];
    internal void ResetCursor() => (beforeSwipe, pressed, unmoved, lastTowardTop) = (null, null, 0, null);
    internal void ResetRoom() { ResetCursor(); pages.Clear(); }

    internal static RoomRosterStep InviteVisible(BountyRosterPage roster, OcrQueue.Word[] words, Mat evidence,
        Mat current, GameScreenReader reader, BountyRoomInvitations invitations, TouchLoop touch, string? exactName = null)
    {
        if (invitations.WaitingForPress) return RoomRosterStep.Waiting;
        var player = roster.OnlinePlayers(words, evidence, current, reader, null, exactName)
            .FirstOrDefault(candidate => !invitations.AlreadyInvited(candidate));
        return player is null ? RoomRosterStep.Exhausted :
            invitations.Invite(roster, player, touch) ? RoomRosterStep.Invited : RoomRosterStep.Waiting;
    }

    internal RoomRosterStep Scroll(BountyRosterPage roster, byte[] page, bool towardTop, TouchLoop touch,
        Action progress)
    {
        if (lastTowardTop != towardTop)
        {
            ResetCursor();
            lastTowardTop = towardTop;
        }
        if (pressed is { } previous)
        {
            if (!previous.IsCompleted) return RoomRosterStep.Waiting;
            pressed = null;
            if (previous.IsCompletedSuccessfully && previous.Result && beforeSwipe is { } before)
            {
                bool same = towardTop ? BountyRosterPage.SameScrollPosition(before, page) :
                    BountyRosterPage.SamePage(before, page);
                unmoved = same ? unmoved + 1 : 0;
                if (!same && (towardTop || Remember(roster.Tab, page))) progress();
                if (unmoved >= 2)
                {
                    ResetCursor();
                    return RoomRosterStep.Exhausted;
                }
            }
            else unmoved = 0;
        }
        if (roster.ScrollPlayers(touch, towardTop) is not { } receipt) return RoomRosterStep.Waiting;
        if (!towardTop) Remember(roster.Tab, page);
        (beforeSwipe, pressed) = (page, receipt);
        return RoomRosterStep.Scrolled;
    }

    private bool Remember(BountyRecruitTab tab, byte[] page)
    {
        if (pages.Any(seen => seen.Tab == tab && BountyRosterPage.SamePage(seen.Page, page))) return false;
        pages.Add((tab, page));
        return true;
    }
}

internal static class RoomRecruitmentOrder
{
    internal static BountyRecruitTab? NextSource(BountySocialGoal requested, BountySocialGoal scanned)
    {
        var remaining = requested & ~scanned;
        return remaining.HasFlag(BountySocialGoal.Friend) ? BountyRecruitTab.Friends :
            remaining.HasFlag(BountySocialGoal.Family) ? BountyRecruitTab.Family : null;
    }

    internal static bool MayPostOwnedOrder(BountySocialGoal scanned, bool canDepart, bool hasVacancy) =>
        NextSource(BountySocialGoal.Both, scanned) is null && !canDepart && hasVacancy;
}
