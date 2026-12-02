using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ninja3Worker;

internal sealed record IntelligenceCard(string Id, int Attack, int Cost, string Element, string Profession, string Effect)
{
    public IntelligenceRule Rule { get; } = new(Regex.Replace(Effect, @"[\s\[\]【】,，。；;]", ""));
}

internal sealed record IntelligenceRule(string Text)
{
    public Match Neighbors { get; } = Regex.Match(Text, @"^在场时相邻卡攻击\+(\d+)(?:([火水风雷])系卡额外\+(\d+))?$");
    public Match Row { get; } = Regex.Match(Text, @"^在场时同行其他([火水风雷])系卡攻击\+(\d+)$");
    public Match Groups { get; } = Regex.Match(Text, @"^每上场1种(属性|职业)卡同行其他卡攻击\+(\d+)$");
    public Match Damage { get; } = Regex.Match(Text, @"上场回合造成(\d+)点伤害");
    public Match Formation { get; } = Regex.Match(Text, @"上场回合造成本([行列])卡攻击和(×2)?的伤害");
    public Match Elements { get; } = Regex.Match(Text, @"上场回合造成([火水风雷])系卡×(\d+)的伤害");
    public Match Weapons { get; } = Regex.Match(Text, @"上场回合造成武器卡×(\d+)的伤害");
    public Match TemporaryFormation { get; } = Regex.Match(Text, @"^同([行列])其他(?:([火水风雷])系)?卡攻击\+(\d+)持续2回合$");
    public Match TemporaryElements { get; } = Regex.Match(Text, @"^([火水风雷])系卡攻击\+(\d+)持续2回合$");
    public bool Equals(IntelligenceRule? other) => Text == other?.Text;
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Text);
}

internal static class IntelligenceStrategy
{
    internal readonly record struct Purchase(int Shop, int Cell);
    private sealed record Node(IntelligenceCard?[] Board, Purchase[] Purchases, int Used, int Spent, double Burst);
    private static readonly IReadOnlyDictionary<char, string> Elements = new Dictionary<char, string>
    {
        ['火'] = "fire", ['水'] = "water", ['风'] = "wind", ['雷'] = "thunder"
    };
    private static readonly IntelligenceCard Unknown = new("unrecognized", 0, 0, "", "", "");

    public static IReadOnlyDictionary<string, IntelligenceCard> ReadCards(string assets)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "intelligence-cards.json")));
        return catalog.RootElement.GetProperty("cards").EnumerateArray().Select(entry => new IntelligenceCard(
            Text(entry, "id"), entry.GetProperty("attack").GetInt32(), entry.GetProperty("cost").GetInt32(),
            Text(entry, "element"), Text(entry, "profession"), Text(entry, "effect")))
            .ToDictionary(card => card.Id, StringComparer.Ordinal);

        static string Text(JsonElement entry, string key) => entry.GetProperty(key).GetString() ?? "";
    }

    public static Purchase[] Choose(IntelligenceScreen screen, int coins, IReadOnlyDictionary<string, IntelligenceCard> catalog)
    {
        if (screen.Phase != IntelligencePhase.Placement || screen.Round is not { } round ||
            screen.Board is not { } board || screen.Shop is not { } shop)
            throw new ArgumentException("当前帧没有可用于规划的情报模拟战棋盘。");
        return Choose(board.Select(cell => cell.Card is { } id ? catalog[id] :
                cell.State == CardSlotState.Unknown ? Unknown : null).ToArray(),
            shop.Select(slot => slot.Card is { } id ? catalog[id] : null).ToArray(), coins, round);
    }

    public static Purchase[] Choose(IntelligenceCard?[] board, IntelligenceCard?[] shop, int coins, int round)
    {
        if (board.Length != 9 || shop.Length != 5 || round is < 1 or > 5 || coins < 0)
            throw new ArgumentException("情报模拟战需要已确认的棋盘、商店、金币和回合。");
        if (SpecialWin(board))
            return [];

        int remaining = 6 - round, future = remaining - 1;
        int futureBudget = coins + Income(board) * future;
        var samples = shop.OfType<IntelligenceCard>().Where(card => card.Cost <= futureBudget).ToArray();
        double[] ratios = samples.Select(card => card.Attack / (double)Math.Max(card.Cost, 1)).Order().ToArray();
        int[] costs = samples.Where(card => card.Cost > 0).Select(card => card.Cost).Order().ToArray();
        double coinValue = ratios.Length > 0 ? Math.Clamp(ratios[ratios.Length / 2], .5, 2) : 1;
        int expectedCost = costs.Length > 0 ? costs[costs.Length / 2] : 2;
        Span<double> attacks = stackalloc double[9];
        ComputeAttacks(board, round, attacks);
        double baseDamage = Damage(board, attacks), baseEconomy = Economy(board, coins);
        Node best = new(board, [], 0, 0, 0);
        (bool, double, int, double) bestScore = (false, 0, 0, 0);
        List<Node> frontier = [best];
        Span<int> retained = stackalloc int[32];
        for (int depth = 0; depth < Math.Min(5, board.Count(card => card is null)) && frontier.Count > 0; depth++)
        {
            Dictionary<string, (Node Node, (bool Victory, double Gain, int Balance, double Burst) Score)> candidates = [];
            foreach (Node node in frontier)
            {
                for (int i = 0; i < shop.Length; i++)
                {
                    int bit = 1 << i;
                    if ((node.Used & bit) != 0 || shop[i] is not { } card || node.Spent + card.Cost > coins)
                        continue;
                    for (int cell = 0; cell < 9; cell++)
                    {
                        if (node.Board[cell] is not null)
                            continue;
                        var placed = (IntelligenceCard?[])node.Board.Clone();
                        placed[cell] = card;
                        ComputeAttacks(placed, round, attacks);
                        var next = new Node(placed, [.. node.Purchases, new(i, cell)], node.Used | bit,
                            node.Spent + card.Cost, node.Burst + Placement(placed, cell, attacks));
                        var score = (SpecialWin(placed), Evaluate(next, attacks), -next.Spent, next.Burst);
                        if (score.CompareTo(bestScore) > 0)
                        {
                            best = next;
                            bestScore = score;
                        }
                        string key = next.Used + ":" + string.Join(',', placed.Select(item => item?.Id ?? ""));
                        if (!candidates.TryGetValue(key, out var saved) || score.Item2 > saved.Score.Gain)
                            candidates[key] = (next, score);
                    }
                }
            }
            frontier.Clear();
            retained.Clear();
            foreach (var candidate in candidates.Values.OrderByDescending(candidate => candidate.Score))
                if (retained[candidate.Node.Used]++ < 3)
                    frontier.Add(candidate.Node);
        }
        return best.Purchases;

        double Economy(IntelligenceCard?[] state, int balance)
        {
            int earned = Income(state) * future;
            int freeCells = state.Count(card => card is null);
            double pressure = future > 0 ? Math.Clamp((future + 1 - freeCells) / (double)future, 0, 1) : 0;
            double available = Math.Min(earned + balance * pressure, freeCells * expectedCost);
            double invested = available * coinValue * (future + 1) / 2;
            int coinCards = state.Count(card => Has(card, "第5回合造成剩余金币数×4的伤害"));
            return Math.Max(invested + 4 * coinCards * (balance + earned - available), 4 * coinCards * (balance + earned));
        }

        double Damage(IntelligenceCard?[] state, Span<double> currentAttacks)
        {
            int early = Math.Max(0, 4 - round);
            double earlySum = 0;
            if (early > 0)
            {
                foreach (double attack in currentAttacks)
                    earlySum += attack;
                ComputeAttacks(state, 4, currentAttacks);
            }
            double late = 0;
            foreach (double attack in currentAttacks)
                late += attack;
            for (int cell = 0; cell < state.Length; cell++)
                if (Has(state[cell], "第4/5回合造成自身攻击×3的伤害"))
                    late += currentAttacks[cell] * 3;
            return early * earlySum + (remaining - early) * late;
        }

        double Evaluate(Node node, Span<double> currentAttacks)
        {
            int refreshes = 0;
            double temporary = 0;
            foreach (var purchase in node.Purchases)
            {
                temporary += Temporary(node.Board, purchase.Cell);
                if (Has(node.Board[purchase.Cell], "上场回合结束时刷新+2"))
                    refreshes += 2;
            }
            int free = node.Board.Count(card => card is null);
            double refreshValue = Math.Min(refreshes, free) * .5 * coinValue * future;
            return Damage(node.Board, currentAttacks) - baseDamage + node.Burst + temporary * Math.Min(2, remaining) +
                Economy(node.Board, coins - node.Spent) - baseEconomy + refreshValue;
        }
    }

    private static void ComputeAttacks(IntelligenceCard?[] board, int round, Span<double> attacks)
    {
        int weapons = 0, fire = 0, thunder = 0, tigers = 0;
        for (int i = 0; i < board.Length; i++)
        {
            var card = board[i];
            attacks[i] = card?.Attack ?? 0;
            if (card?.Profession == "weapon") weapons++;
            if (card?.Element == "fire") fire++;
            if (card?.Element == "thunder") thunder++;
            if (Has(card, "忍村5虎")) tigers++;
        }
        for (int i = 0; i < board.Length; i++)
        {
            if (board[i] is not { } card)
                continue;
            string text = card.Rule.Text;
            if (tigers >= 2 && text.Contains("上场2虎后自身攻击+2")) attacks[i] += 2;
            if (tigers >= 5 && text.Contains("上场5虎后自身攻击×4")) attacks[i] *= 4;
            if (text.Contains("每上场1张武器卡牌攻击+2")) attacks[i] += 2 * weapons;
            if (text.Contains("每上场1张火系卡自身攻击+2")) attacks[i] += 2 * fire;
            int rowStart = i / 3 * 3;
            if (text.Contains("若同行有3张水系卡自身攻击×2") && board[rowStart]?.Element == "water" &&
                board[rowStart + 1]?.Element == "water" && board[rowStart + 2]?.Element == "water") attacks[i] *= 2;
            if (thunder >= 5 && text.Contains("上场5张雷系卡后自身攻击×3")) attacks[i] *= 3;
            if (round >= 4 && text.Contains("第4/5回合自身攻击×3")) attacks[i] *= 3;
        }
        for (int i = 0; i < board.Length; i++)
        {
            if (board[i] is not { } card)
                continue;
            string text = card.Rule.Text;
            var neighbors = card.Rule.Neighbors;
            var row = card.Rule.Row;
            var groups = card.Rule.Groups;
            bool tigerBonus = tigers >= 4 && text.Contains("上场4虎后角色卡攻击+1");
            bool weaponBonus = text.Contains("在场时相邻武器卡攻击+2");
            bool thunderBonus = thunder >= 5 && text.Contains("上场5张雷系卡后同行其他卡攻击+4");
            if (!tigerBonus && !weaponBonus && !thunderBonus && !neighbors.Success && !row.Success && !groups.Success)
                continue;
            int distinct = groups.Success ? board.OfType<IntelligenceCard>()
                .Select(other => groups.Groups[1].Value == "属性" ? other.Element : other.Profession)
                .Where(group => group is not ("" or "none")).Distinct().Count() : 0;
            for (int cell = 0; cell < board.Length; cell++)
            {
                if (board[cell] is not { } other)
                    continue;
                if (tigerBonus && other.Profession == "character")
                    attacks[cell]++;
                if (Math.Abs(i / 3 - cell / 3) + Math.Abs(i % 3 - cell % 3) == 1)
                {
                    if (weaponBonus && other.Profession == "weapon") attacks[cell] += 2;
                    if (neighbors.Success)
                    {
                        attacks[cell] += Number(neighbors, 1);
                        if (neighbors.Groups[2].Success && other.Element == Element(neighbors, 2))
                            attacks[cell] += Number(neighbors, 3);
                    }
                }
                if (cell == i || cell / 3 != i / 3)
                    continue;
                if (row.Success && other.Element == Element(row, 1)) attacks[cell] += Number(row, 2);
                if (thunderBonus) attacks[cell] += 4;
                if (groups.Success) attacks[cell] += distinct * Number(groups, 2);
            }
        }
    }

    private static double Placement(IntelligenceCard?[] board, int cell, ReadOnlySpan<double> attacks)
    {
        var rule = board[cell]!.Rule;
        var damage = rule.Damage;
        double sum = damage.Success ? Number(damage, 1) : 0;
        if (rule.Text.Contains("上场回合造成自身攻击×3的伤害")) sum += attacks[cell] * 3;
        var formation = rule.Formation;
        if (formation.Success)
        {
            double power = 0;
            for (int i = 0; i < attacks.Length; i++)
                if (SameLine(cell, i, formation.Groups[1].Value)) power += attacks[i];
            sum += power * (formation.Groups[2].Success ? 2 : 1);
        }
        var elements = rule.Elements;
        if (elements.Success) sum += Number(elements, 2) * board.Count(card => card?.Element == Element(elements, 1));
        var weapons = rule.Weapons;
        if (weapons.Success) sum += Number(weapons, 1) * board.Count(card => card?.Profession == "weapon");
        return sum;
    }

    private static int Temporary(IntelligenceCard?[] board, int cell)
    {
        var rule = board[cell]!.Rule;
        var formation = rule.TemporaryFormation;
        if (formation.Success)
            return Number(formation, 3) * board.Where((other, i) => other is not null && i != cell &&
                SameLine(cell, i, formation.Groups[1].Value) &&
                (!formation.Groups[2].Success || other.Element == Element(formation, 2))).Count();
        var elements = rule.TemporaryElements;
        return elements.Success ? Number(elements, 2) * board.Count(other => other?.Element == Element(elements, 1)) : 0;
    }

    private static int Income(IntelligenceCard?[] board)
    {
        int fixedIncome = board.Count(card => Has(card, "每回合结束金币+1"));
        int perElement = board.Count(card => Has(card, "每回合结束每有1种属性卡金币+1"));
        return perElement == 0 ? fixedIncome : fixedIncome + perElement * board.OfType<IntelligenceCard>()
            .Select(card => card.Element).Where(element => element is not ("" or "none")).Distinct().Count();
    }

    private static bool SpecialWin(IntelligenceCard?[] board) =>
        board.Any(card => Has(card, "若上场3种鬼斩之铠直接胜利")) &&
        board.OfType<IntelligenceCard>().Where(card => card.Rule.Text == "鬼斩之铠").Select(card => card.Id).Distinct().Count() >= 3;

    public static bool SpecialWin(IntelligenceSlot[] board, IReadOnlyDictionary<string, IntelligenceCard> catalog) =>
        SpecialWin(board.Select(cell => cell.Card is { } id ? catalog[id] : null).ToArray());

    private static bool Has(IntelligenceCard? card, string rule) => card?.Rule.Text.Contains(rule, StringComparison.Ordinal) == true;
    private static bool SameLine(int a, int b, string line) => line == "行" ? a / 3 == b / 3 : a % 3 == b % 3;
    private static int Number(Match match, int group) => int.Parse(match.Groups[group].ValueSpan, System.Globalization.CultureInfo.InvariantCulture);
    private static string Element(Match match, int group) => Elements[match.Groups[group].ValueSpan[0]];
}
