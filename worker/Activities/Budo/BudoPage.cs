using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal enum BudoAction
{
    Wait, Home, Duel, Official, Event, Rewards, Claim, Dismiss, Back, Complete, ClaimOnly,
    Match, Accept, Ready, Relay, Result, Blocked
}

internal readonly record struct BudoGoal(string Counter, int Value, int Target);
internal readonly record struct BudoView(BudoAction Action, ScreenPoint? Point = null, BudoGoal? Goal = null);

internal static class BudoPage
{
    // The 12/24 duel menu also contains 竞技场 and 3v3. Never use the card position alone.
    public static ScreenPoint? Card(GameScreenReader reader, Mat rgba)
    {
        static bool Ink(Vec4b p) => WeekendVision.Maximum(p) < 70;
        static bool Paper(Vec4b p) => WeekendVision.Minimum(p) > 198;
        return reader.Match("daily-cleanup/duel-arena-menu") is not null &&
            WeekendVision.Share(rgba, new(1004, 141, 4, 441), Ink, step: 2) > .9 &&
            WeekendVision.Share(rgba, new(1018, 149, 225, 132), static p =>
                p.Item0 > 180 && p.Item1 is > 90 and < 179 && p.Item2 < 103, step: 2) > .74 &&
            WeekendVision.Share(rgba, new(1017, 320, 230, 88), Ink, step: 2) is > .33 and < .56 &&
            WeekendVision.Share(rgba, new(1017, 320, 230, 88), Paper, step: 2) is > .12 and < .28 &&
            WeekendVision.Share(rgba, new(1065, 407, 167, 44), Ink, step: 2) is > .39 and < .65 &&
            WeekendVision.Share(rgba, new(1065, 407, 167, 44), Paper, step: 2) is > .16 and < .34
            ? new(1132, 389) : null;
    }

    private const string Cost = "购买|消耗|花费|扣除|充值|支付|付费|兑换|勾玉|忍币|入场券|竞猜下注";
    private const string Invalid = "未开放|暂未开启|暂未开放|未开始|未报名|无参赛资格|未获得资格|未晋级|次数不足|已结束|维护中|无法参赛";
    private const string Rewards = "参与奖励|参赛奖励|参与任务|参赛任务|赛事任务|武道大会任务|武道大会奖励";
    private const string Participation = "参与|参加|参赛|累计对战|完成对战|完成.*比赛|完成.*积分赛|进行.*对战";
    private const string Competitive = "排名|获胜|胜利|连胜|竞猜|淘汰赛|晋级|前[0-9]+名";

    // The account's tasks, counts, group and available actions are read together. A changing
    // digit invalidates the observation just as a changing button does.
    public static OcrQueue.Word[] Labels(IEnumerable<OcrQueue.Word> words)
    {
        // OnnxOCR locates individual CTC tokens. Join adjacent glyphs on one baseline,
        // retaining the gap between a task description, its count and its action.
        List<OcrQueue.Word> labels = [];
        foreach (var word in words)
        {
            string text = OcrLabels.Compact(word.Text);
            if (text.Length == 0) continue;
            if (labels.Count > 0 && labels[^1] is { } last &&
                Math.Abs(word.Center.Y - last.Center.Y) <= Math.Min(word.Height, last.Height) * .45 &&
                word.X >= last.X && word.X - (last.X + last.Width) <= Math.Max(6, word.Height / 2))
            {
                int y = Math.Min(word.Y, last.Y);
                labels[^1] = new(last.Text + text, last.X, y, word.X + word.Width - last.X,
                    Math.Max(word.Y + word.Height, last.Y + last.Height) - y);
            }
            else labels.Add(word with { Text = text });
        }
        return [.. labels];
    }

    public static BudoView Read(OcrQueue.Word[] labels, BudoWindow window, bool inMatch, bool fought,
        bool relayed, BudoGoal? need, ScreenPoint? back)
    {
        bool Has(string pattern) => labels.Any(w => Regex.IsMatch(w.Text, pattern));
        ScreenPoint? Button(string pattern, int minY = 0) => labels.FirstOrDefault(w =>
            w.Center.Y >= minY && Regex.IsMatch(w.Text, $"^(?:{pattern})$"))?.Center;
        bool title = labels.Any(w => w.Y < 180 && w.Text.Contains("武道大会", StringComparison.Ordinal));
        bool group = Has(window.Group + "组") && !labels.Any(w =>
            Regex.IsMatch(w.Text.Replace(window.Group + "组", ""), "(?:天枢|天璇|天玑|天权)组"));
        bool phase = Has(window.Phase) && !Has(window.Points ? "淘汰赛" : "积分赛");
        if (Has(Cost)) return new(BudoAction.Blocked);
        if (inMatch)
        {
            if (fought && Has("战斗结算|比赛结算|对战结果|比赛结束|战斗胜利|战斗失败|^胜利$|^失败$") &&
                (title || Has("参赛积分|本场积分|积分变化|获得积分|积分赛")) &&
                Button("返回大厅|返回赛事|确定|点击任意位置继续", 480) is { } result)
                return new(BudoAction.Result, result);
            if (Has(Invalid)) return new(BudoAction.Blocked);
            if (fought && !relayed && Has("选择忍者接力|选择接力忍者") &&
                Button("免费接力|接力\\(免费\\)", 300) is { } relay &&
                labels.Any(w => window.Allows(w.Text) && Math.Abs(w.Center.X - relay.X) < 100 &&
                    relay.Y - w.Center.Y is > 0 and < 165))
                return new(BudoAction.Relay, relay);
            if (!fought && Has("匹配成功|对手已找到") && Button("确认匹配|接受比赛|确认参赛", 320) is { } accept)
                return new(BudoAction.Accept, accept);
            if (!fought && title && group && phase && ValidLead() &&
                Button("准备就绪|开始战斗|确认出战", 380) is { } ready)
                return new(BudoAction.Ready, ready);
            return default;
        }

        if (Has(Invalid)) return title ? new(BudoAction.Blocked, back) : default;
        if (Has("^官方赛事$") && Has("^自定义赛事$"))
        {
            if (Has("暂无自定义赛事|输入赛事ID")) return new(BudoAction.Official, Button("官方赛事"));
            return new(BudoAction.Event, Button("(?:第.{1,5}届)?(?:忍界第一)?武道大会", 145));
        }
        if (!title || !group) return default;
        if (Has("参与奖励已全部领取|全部参与奖励已领取|参赛奖励已全部领取|本组参与奖励已领完|本组奖励已全部领取") &&
            !Has("未领取|可领取|尚未完成|未达成|^领取$|^领取奖励$"))
            return new(BudoAction.Complete, back);

        // Keep claim buttons and fractions tied to a participation row. A win or ranking
        // target elsewhere on the same page must never initiate another match.
        BudoGoal? missing = null;
        bool foundRow = false, ambiguous = false;
        foreach (var row in labels.Where(w => w.Center.Y >= 125 && Regex.IsMatch(w.Text, Participation) &&
            !Regex.IsMatch(w.Text, $"^(?:{Rewards})$|{Competitive}")))
        {
            var line = labels.Where(w => Math.Abs(w.Center.Y - row.Center.Y) < 28).OrderBy(w => w.X).ToArray();
            string text = string.Concat(line.Select(w => w.Text));
            if (Regex.IsMatch(text, Competitive)) continue;
            if (text.Contains("已领取", StringComparison.Ordinal)) { foundRow = true; continue; }
            var claim = line.FirstOrDefault(w => (w.Text is "领取" or "可领取" or "领取奖励") && w.X > row.X + row.Width);
            var counts = Regex.Matches(text, @"(?<!\d)(\d{1,5})/(\d{1,5})(?!\d)");
            if (!text.Contains('/'))
            {
                if (claim is not null && !Regex.IsMatch(text, "未达成|未完成")) return new(BudoAction.Claim, claim.Center);
                if (Regex.IsMatch(text, "本组未参与|本组未参赛|尚未参加本组"))
                    missing ??= new("本组参与", 0, 1);
                continue;
            }
            if (counts.Count != 1 || text.Count(c => c == '/') != 1) { ambiguous = true; continue; }
            int value = int.Parse(counts[0].Groups[1].Value);
            int target = int.Parse(counts[0].Groups[2].Value);
            if (target <= 0 || value > target) { ambiguous = true; continue; }
            foundRow = true;
            if (value == target)
            {
                if (claim is not null && !Regex.IsMatch(text, "未达成|未完成")) return new(BudoAction.Claim, claim.Center);
                continue;
            }
            if (claim is not null) { ambiguous = true; continue; }
            // An aggregate count of participating groups cannot be advanced twice today.
            if (Regex.IsMatch(text, "组别|[0-9一二三四]个?组|所有组|不同组")) continue;
            missing ??= new(text.Contains("积分", StringComparison.Ordinal) && !Regex.IsMatch(text, "场|局|次")
                ? "积分" : "场次", value, target);
        }
        if (ambiguous) return default;
        if (!window.Points && (foundRow || Has("没有可领取|暂无可领取"))) return new(BudoAction.ClaimOnly, back);
        if (foundRow || missing.HasValue) need = missing;
        if (need is null && Button(Rewards, 130) is { } rewards && !foundRow)
            return new(BudoAction.Rewards, rewards);
        if (window.Points && need.HasValue && phase && ValidLead() &&
            Button("开始匹配|立即匹配|开始比赛|参加比赛", 350) is { } match)
            return new(BudoAction.Match, match, need);
        if (missing is not null && back.HasValue && Has(Rewards))
            return new(BudoAction.Back, back, missing);
        return default;

        bool ValidLead()
        {
            var lead = labels.FirstOrDefault(w => Regex.IsMatch(w.Text, "^(?:首发忍者|首发|出战忍者):"));
            return lead is null || window.Allows(lead.Text.Split(':')[^1]);
        }
    }
}
