using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RegionRecruitment(bool teamChannel = false)
{
    internal const string Region = @"地区(?:频道)?|[\p{IsCJKUnifiedIdeographs}]{2,7}(?:省|市|自治区)(?:频道)?";
    private readonly string channelName = teamChannel ? "组队频道" : "地区频道";
    private bool opened, sent;
    private int selections;
    private string? firstChannel;
    private long openedAt, nextRoom;
    public bool Active => opened;
    public bool Finished { get; private set; }
    public bool Sent { get; private set; }
    public bool Available(long now) => !opened && !Finished && now >= nextRoom;

    internal void Reset() => (opened, sent, Finished, Sent, selections, firstChannel) = (false, false, false, false, 0, null);

    internal bool Begin(long now, Func<ScreenPoint, bool> tap, ScreenPoint chat)
    {
        if (!Available(now) || !tap(chat)) return false;
        return BeginVisible(now);
    }

    // The game can remember the last drawer tab. Do not close a verified chat
    // drawer just to reopen the same tab, or click its selector blindly.
    internal bool BeginVisible(long now)
    {
        if (!Available(now)) return false;
        opened = true;
        openedAt = now;
        return true;
    }

    internal bool Run(long now, OcrQueue.Word[] words, Mat evidence, Mat current, Mat rgba,
        Func<ScreenPoint, bool> tap, Func<bool> close, Action<string>? status)
    {
        if (!opened) return false;
        if (now - openedAt > Qpc.Milliseconds(6500)) return Finish($"未确认可用的{channelName}。");
        OcrLabels.Hit? Find(string pattern, Rect area) => OcrLabels.FindStable(words, evidence, current, pattern, area);
        if (Find("选择频道", new(819, 396, 127, 94)) is not { } row) return true;
        if (Find("秒后可以再次发送消息", new(906, 627, 280, 75)) is not null)
        {
            Sent = sent;
            return Finish(sent ? (teamChannel ? "悬赏组队频道招募已发送。" : "地区频道招募已发送。") : "招募发送仍在冷却。");
        }
        if (sent) return true;

        Rect selector = new(1005, row.Center.Y - 28, 176, 58);
        if (Find(teamChannel ? "^组队频道$" : $"^(?:{Region})$", selector) is not null)
        {
            if (Find("^发送消息$", new(934, 575, 218, 58)) is { } button &&
                WeekendVision.Share(rgba, new(952, 586, 37, 29), BattlePassPage.IsGold, step: 2) > .5 && tap(button.Center))
            {
                sent = true;
                nextRoom = now + Qpc.Milliseconds(60_000);
            }
            return true;
        }
        if (Find($"组队频道|竞赛频道|家族频道|竞技频道|世界频道|{Region}", selector) is not { } channel) return true;
        if (selections >= 6 || selections > 0 && channel.Text == firstChannel)
            return Finish($"招募面板未提供{channelName}。");
        if (tap(new(1212, row.Center.Y)))
        {
            firstChannel ??= channel.Text;
            selections++;
        }
        return true;

        bool Finish(string message)
        {
            if (close())
            {
                opened = false;
                Finished = true;
                status?.Invoke(message);
            }
            return true;
        }
    }

    internal bool SelectTeamByImage(long now, GameScreenReader reader, Mat rgba, Func<ScreenPoint, bool> tap)
    {
        if (!teamChannel || !opened || sent || now - openedAt > Qpc.Milliseconds(6500) ||
            reader.Match("bounty-daily/channel-selector") is not { } row) return false;
        if (reader.Match("bounty-daily/channel-team") is not null)
        {
            if (reader.Match("bounty-daily/channel-send") is not { } button ||
                WeekendVision.Share(rgba, new(952, 586, 37, 29), BattlePassPage.IsGold, step: 2) <= .5)
                return false;
            if (tap(button))
            {
                sent = true;
                nextRoom = now + Qpc.Milliseconds(60_000);
            }
            return true;
        }
        string? channel = reader.Match("bounty-daily/channel-race") is not null ? "竞赛频道" :
            reader.Match("bounty-daily/channel-family") is not null ? "家族频道" : null;
        if (channel is null || selections >= 6 || selections > 0 && channel == firstChannel) return false;
        if (tap(new(1212, row.Y)))
        {
            firstChannel ??= channel;
            selections++;
        }
        return true;
    }
}
