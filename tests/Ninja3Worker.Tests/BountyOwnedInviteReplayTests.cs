using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BountyOwnedInviteReplayTests
{
    private const string Folder = "tests/fixtures/evidence/2026-12-20/bounty-152/";
    private const string Friends = "075722-942", Clan = "075733-394", Team = "075741-647";
    private const string Send = "081131-279", Cooldown = "081133-473", FiveLoading = "081150-539";
    private static readonly ReplayStep[] Steps =
    [
        new("075708-651", 1115, 670), new("075712-475", 241, 336, 16), new("075718-559", 640, 338),
        Top(Friends), Top(Friends), new(Friends, 1211, 133), new("075728-438", 1040, 60),
        Top(Clan), Top(Clan), new(Clan, 1211, 331), new("075736-705", 750, 350),
        // The five-slot S room needs three players. One ready friend is still insufficient.
        new("075739-446", 640, 338), new("075740-537", 1196, 59), new(Team, 1048, 603),
        // Hold the same enabled button until the drawer times out. No second send or success report.
        new(Team, 750, 350), new("075744-973")
    ];

    private static readonly ReplayStep[] PostedSteps =
    [
        new("081053-819", 1115, 670), new("081100-457", 240, 336, 16), new("081104-867", 640, 338),
        Top("081110-909"), Top("081110-909"), new("081110-909", 1211, 133), new("081116-951", 1040, 60),
        Top("081121-909"), Top("081121-909"), new("081121-909", 1211, 232), new("081125-756", 750, 350),
        new("081128-489", 640, 338), new("081130-721", 1196, 59),
        // The actual receipt shows 59 seconds left. Any second send fails the expected close.
        new(Send, 1048, 603), new(Cooldown, 750, 350),
        new("081136-222", 1110, 663), new("081137-876")
    ];

    private static ReplayStep Top(string file) => new(file, 1050, 245, SwipeEnd: new(1050, 610));

    [LocalReplay(hasReceipt: false)]
    public async Task OwnedOrderInvitesBothListsThenPostsOnlyOnceWithOneReadyGuestAndNoReceipt()
    {
        var messages = await Replay(Steps, 1300);
        Assert.Collection(messages.Where(m => m.Contains("本轮已尝试邀请")),
            m => Assert.Contains("1名在线好友", m), m => Assert.Contains("1名在线族员", m));
        Assert.DoesNotContain(messages, m => m.Contains("招募已发送"));
    }

    [LocalReplay(hasReceipt: true)]
    public async Task TwoPlayersRecruitOnceConfirmCooldownThenDepartWithFive()
    {
        var messages = await Replay(PostedSteps, 1300, FiveLoading);
        Assert.Collection(messages.Where(m => m.Contains("本轮已尝试邀请") || m.Contains("招募已发送")),
            m => Assert.Contains("1名在线好友", m),
            m => Assert.Contains("1名在线族员", m),
            m => Assert.Equal("悬赏组队频道招募已发送。", m));
    }

    [Fact]
    public void OnlyConfirmedDepartureExtendsLoadingAndCannotRenewTheDeadline()
    {
        long start = Qpc.Now;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var departure = new BountyCaptainDeparture(start, pending.Task);
        Assert.False(departure.Loading(GameScene.Unknown));
        Assert.False(departure.MayRetry(start + Qpc.Milliseconds(4000)));
        pending.SetResult(false);
        Assert.True(departure.MayRetry(start + Qpc.Milliseconds(800)));
        Assert.False(departure.Loading(GameScene.Unknown));

        departure = new(start, Task.FromResult(true));
        Assert.False(departure.MayRetry(start + Qpc.Milliseconds(2200)));
        Assert.True(departure.MayRetry(start + Qpc.Milliseconds(3500)));
        Assert.False(departure.Loading(GameScene.TeamRoom));
        Assert.False(departure.Loading(GameScene.Battle));
        Assert.True(departure.Loading(GameScene.Unknown));
        Assert.False(departure.Expired(start + Qpc.Milliseconds(46_000)));
        Assert.True(departure.Loading(GameScene.Unknown));
        Assert.True(departure.Expired(start + Qpc.Milliseconds(90_000)));
    }

    [LocalReplay("075708-651", "075712-475", "080651-836", "080655-706", "080704-522", "080733-809")]
    public async Task TwoReadyFriendsStartOnceAndLoadingCardsReceiveNoInput()
    {
        // The first dispatch is rejected. After the real press, the departure
        // button stayed on screen for over two seconds before the black frame.
        await Replay([Steps[0], Steps[1], new("080651-836", 1110, 663, ExpireFirstPress: true), new("080651-836")],
            2300, "080655-706", "080704-522", "080733-809");
    }

    private static async Task<List<string>> Replay(ReplayStep[] steps, int observeMs, params string[] loading)
    {
        var frames = steps.Select(step =>
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Folder, step.File + ".png"));
            return SimulationReplay.ToCapture(image);
        }).ToArray();
        var device = new ReplayDevice(steps, frames);
        var messages = new List<string>();
        await using var ocr = new OcrQueue(Assets);
        using var bounty = new DailyBounty(Assets, ocr, 'S', null, activeInvite: true, passiveInvite: false,
            status: messages.Add, ownedOrdersOnly: true);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        for (int i = 0; i < steps.Length - 1; i++)
        {
            long until = Qpc.Now + Qpc.Milliseconds(12_000);
            while (device.Index == i && touch.Fault is null && !bounty.Completion.IsCompleted && Qpc.Now < until)
                await Pump(frames[i]);
            Assert.Null(touch.Fault);
            Assert.True(device.Index == i + 1, $"Step {i}, {steps[i].File}, {bounty.Scene}: {string.Join(" / ", messages)}");
            if (steps[i].File == Send) Assert.DoesNotContain(messages, m => m.Contains("招募已发送"));
            if (steps[i].File == Cooldown) Assert.Contains("悬赏组队频道招募已发送。", messages);
        }
        Assert.Equal(steps.Count(step => step.ExpireFirstPress), device.ExpiredPresses);
        long observe = Qpc.Now + Qpc.Milliseconds(observeMs);
        while (Qpc.Now < observe && touch.Fault is null) await Pump(frames[^1]);
        foreach (string file in loading)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Folder, file + ".png"));
            var pixels = SimulationReplay.ToCapture(image);
            await Pump(pixels);
            await Pump(pixels);
            Assert.Equal(GameScene.Unknown, bounty.Scene);
        }
        Assert.Null(touch.Fault);
        Assert.False(bounty.Completion.IsCompleted);
        return messages;

        async Task Pump(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            bounty.Recognize(stamp, pixels);
            bounty.Decide(stamp, touch);
            await Task.Delay(45);
        }
    }

    [LocalReplay("075742-204", "075742-764", "075743-873")]
    public void CompetitionAndFamilyChannelsAreSkippedBeforeSendingToTeam()
    {
        using var reader = new GameScreenReader(Assets, navigation: true, dailyBounty: true);
        var recruitment = new RegionRecruitment(teamChannel: true);
        var taps = new List<ScreenPoint>();
        long now = Qpc.Now;
        Assert.True(recruitment.BeginVisible(now));
        Assert.True(Feed("075742-204"));
        Assert.True(Feed("075742-764"));
        Assert.True(Feed("075743-873"));
        Assert.False(Feed("075743-873"));
        Assert.Collection(taps, CheckSelector, CheckSelector, p =>
        {
            Assert.InRange(p.X, 1000, 1100);
            Assert.InRange(p.Y, 580, 630);
        });
        Assert.False(recruitment.Sent);

        static void CheckSelector(ScreenPoint p)
        {
            Assert.Equal(1212, p.X);
            Assert.InRange(p.Y, 430, 450);
        }

        bool Feed(string name)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, Folder, name + ".png"));
            using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            Assert.Equal(BountyRecruitTab.Chat, BountyRosterPage.Read(default, rgba)?.Tab);
            reader.PrepareUprightGray(rgba);
            now += Qpc.Milliseconds(800);
            return recruitment.SelectTeamByImage(now, reader, rgba, point => { taps.Add(point); return true; });
        }
    }

    private static readonly string? Root = FindRepository();
    private static string Assets => Path.Combine(Root!, "assets");

    private static string? FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
        return null;
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute(bool hasReceipt) : this(hasReceipt
            ? PostedSteps.Select(step => step.File).Append(FiveLoading).ToArray()
            : Steps.Select(step => step.File).ToArray()) { }

        public LocalReplayAttribute(params string[] names)
        {
            if (Root is not { } root || names.Any(name => !File.Exists(Path.Combine(root, Folder, name + ".png"))) ||
                !File.Exists(Path.Combine(Assets, "bounty-daily/channel-team.png")) ||
                (names.Contains(Steps[0].File) || names.Contains(PostedSteps[0].File)) &&
                    new[] { "det.onnx", "rec.onnx", "characters.txt" }
                    .Any(file => !File.Exists(Path.Combine(Assets, "ocr/ppocrv6-small", file))))
                Skip = "需要本地 152 自有 S 级召令组队实拍和识别素材。";
        }
    }
}
