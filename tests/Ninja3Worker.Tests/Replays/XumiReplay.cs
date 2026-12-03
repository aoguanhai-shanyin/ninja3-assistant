using OpenCvSharp;

namespace Ninja3Worker;

internal static class XumiReplay
{
    public static object Verify(string runs, string assets)
    {
        using var ghost = new XumiGhost(assets);
        var checks = new List<string>();
        foreach (var (run, first, last, expectedFrame, expectedX) in new[]
        {
            ("20261119-172722-780500", 77, 99, 89, 1088),
            ("20261119-175126-264800", 96, 110, 105, 190),
            ("20261119-173128-841800", 92, 95, 95, 190),
            ("20261119-175412-705700", 56, 68, 60, 1088),
            ("20261119-181037-971800", 64, 74, 70, 190),
            ("20261119-180655-104900", 97, 103, 101, 1088),
            ("20261119-182024-476800", 90, 95, 93, 1088),
            ("20261119-182619-858400", 67, 68, 0, 0)
        })
        {
            ghost.Reset();
            for (int n = first; n <= last; n++)
            {
                using var frame = LoadFrame(runs, run, n);
                var stamp = new FrameStamp(n, 1, Qpc.Milliseconds(n * 250));
                ScreenPoint? proposed = ghost.Observe(frame, stamp);
                ScreenPoint? expected = n == expectedFrame ? new ScreenPoint(expectedX, 630) : null;
                if (proposed != expected)
                    throw new InvalidDataException($"{run}/battle-{n:D4} expected {expected}, observed {proposed}.");
                if (proposed is not null)
                    ghost.Accepted(stamp);
            }
            checks.Add($"{run} {first}-{last}");
        }
        string gallery = Path.GetFullPath(Path.Combine(runs, "..", "..", "..", "evidence", "2026-11-19", "xumi-152"));
        var menus = VerifyMenus(gallery, assets);
        var controls = VerifyBossControls(runs, gallery, assets);
        var feathers = VerifyCrow(runs, gallery, assets);
        return new { passed = true, ghost = checks, menus, controls, feathers };
    }

    private static int VerifyMenus(string gallery, string assets)
    {
        using var vision = new XumiVision(assets);
        var cases = new (string Name, XumiPhase Page, XumiEditor? Editor, ScreenPoint? Action)[]
        {
            ("002-event", XumiPhase.Guide, null, new(1083,595)),
            ("003-guide-2", XumiPhase.Guide, null, new(1083,595)),
            ("004-guide-3", XumiPhase.Guide, null, new(1083,595)),
            ("005-guide-4", XumiPhase.Guide, null, new(1083,595)),
            ("006-guide-5", XumiPhase.Guide, null, new(640,100)),
            ("008-lobby", XumiPhase.Lobby, null, new(1104,52)),
            ("009-daily", XumiPhase.Tasks, null, null),
            ("012-system-team", XumiPhase.ManualTeam, XumiEditor.Team, null),
            ("013-system-roster", XumiPhase.ManualTeam, XumiEditor.FixedRoster, null),
            ("020-own-roster", XumiPhase.ManualTeam, XumiEditor.OwnRoster, null),
            ("029-own-equipment", XumiPhase.ManualTeam, XumiEditor.Equipment, null),
            ("031-own-weapon-selected", XumiPhase.ManualTeam, XumiEditor.EquipmentDetail, null),
            ("032-own-weapon-targets", XumiPhase.ManualTeam, XumiEditor.EquipmentTarget, null),
            ("034-own-equipment-saved", XumiPhase.ManualTeam, XumiEditor.Team, null),
            ("035-own-gear-progress", XumiPhase.ManualTeam, XumiEditor.EquipmentSave, null),
            ("054-fangcun-score-confirm", XumiPhase.ScoreReset, null, null),
            ("024-fangcun-transition", XumiPhase.NextTrial, null, new(976,635)),
            ("025-fangcun-final", XumiPhase.Settled, null, new(890,635))
        };
        foreach (var (name, page, editor, action) in cases)
        {
            using var frame = Load(Path.Combine(gallery, name + ".png"));
            var screen = vision.Read(default, frame, false);
            if (screen.Phase != page || screen.Editor != editor || screen.Action != action)
                throw new InvalidDataException($"{name} expected {page}/{editor}/{action}, observed {screen}.");
        }
        return cases.Length;
    }

    private static int VerifyBossControls(string runs, string gallery, string assets)
    {
        using var reader = new BountyBattleReader(assets, XumiCombat.ReadyNinjutsu);
        string first = Path.Combine(runs, "20261119-135458-511800");
        string third = Path.Combine(runs, "20261119-172722-780500");
        var skills = new[] { Path.Combine(first, "battle-0044.png"), Path.Combine(first, "battle-0064.png"),
            Path.Combine(gallery, "daqian-blue-ninjutsu-boss1.png"), Path.Combine(gallery, "daqian-red-ninjutsu-boss2.png") }
            .Concat(new[] {10, 13, 19, 34, 45, 60, 77, 80, 100}.Select(n => Path.Combine(third, $"battle-{n:D4}.png"))).ToArray();
        foreach (string path in skills)
        {
            using var frame = Load(path);
            reader.Reset();
            var screen = reader.Read(default, frame);
            if (screen.Terrain != BountyTerrain.Boss || screen.Ninjutsu != new ScreenPoint(55, 60))
                throw new InvalidDataException($"{path} missing boss ninjutsu: {screen}.");
        }
        foreach (string name in new[] { "0018-unknown-wait", "0030-result_done-settle", "battle-0074" })
        {
            using var frame = Load(Path.Combine(first, name + ".png"));
            using var gray = frame.CvtColor(ColorConversionCodes.RGBA2GRAY);
            if (XumiCombat.ReadyNinjutsu(frame, gray) is not null)
                throw new InvalidDataException($"{name} animation or settlement recognized as ninjutsu.");
        }
        foreach (int n in new[] {73, 76})
        {
            using var frame = LoadFrame(runs, "20261119-175126-264800", n);
            var formation = XumiCombat.ReadyFormation(frame);
            if (formation.HasValue != (n == 76))
                throw new InvalidDataException($"Incorrect formation readiness on frame {n}.");
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            touch.Initialized.GetAwaiter().GetResult();
            var battle = new BountyBattle();
            touch.TryStamp(1, out var init);
            battle.Update(new(init, BountyTerrain.Unconfirmed, null), touch);
            touch.TryStamp(2, out var active);
            battle.Update(new(active, BountyTerrain.Boss, null, AdditionalWeapon: formation), touch);
            ScreenPoint[] expected = formation is { } thirdSlot
                ? [new(380, 630), new(900, 630), thirdSlot] : [new(380, 630), new(900, 630)];
            if (!SpinWait.SpinUntil(() => device.UpCount == expected.Length, 1000) ||
                !device.Presses.SequenceEqual(expected))
                throw new InvalidDataException($"Incorrect weapon input on frame {n}: {string.Join(", ", device.Presses)}.");
        }
        return skills.Length + 5;
    }

    private static int VerifyCrow(string runs, string gallery, string assets)
    {
        using var crow = new XumiCrow(assets);
        foreach (var (run, n, elapsed, expected) in new[]
        {
            ("20261119-135458-511800", 12, 0, XumiCrow.Dodge.FlipDown),
            ("20261119-172722-780500", 9, 0, XumiCrow.Dodge.FlipDown),
            ("20261119-172722-780500", 48, 9840, XumiCrow.Dodge.None),
            ("20261119-172722-780500", 50, 10370, XumiCrow.Dodge.JumpCharge),
            ("20261119-173128-841800", 6, 0, XumiCrow.Dodge.None)
        })
        {
            crow.Reset();
            using var frame = LoadFrame(runs, run, n);
            var action = crow.Observe(frame, new(n, 1, Qpc.Milliseconds(elapsed)), 0);
            if (action.Kind != expected) throw new InvalidDataException($"{run}/{n} expected {expected}, observed {action}.");
        }
        crow.Reset();
        foreach (var (n, elapsed) in new[] {(1979, 6300), (1983, 6378), (1987, 6457), (1991, 6535)})
        {
            using var frame = Load(Path.Combine(gallery, "crow-third-fan", $"{n:D5}-find_rope-below.png"));
            var action = crow.Observe(frame, new(n, 1, Qpc.Milliseconds(elapsed)), 0);
            if (action.Kind != (n == 1987 ? XumiCrow.Dodge.Feather : XumiCrow.Dodge.None) ||
                n == 1987 && action.Wave != 3)
                throw new InvalidDataException($"Third feather fan {n}: {action}.");
            if (action.Kind != XumiCrow.Dodge.None) crow.Accepted(action);
        }
        return 9;
    }

    private static Mat LoadFrame(string runs, string run, int number) =>
        Load(Path.Combine(runs, run, $"battle-{number:D4}.png"));

    private static Mat Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Missing Xumi replay frame.", path);
        using var bgr = Cv2.ImRead(path);
        return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
    }
}
