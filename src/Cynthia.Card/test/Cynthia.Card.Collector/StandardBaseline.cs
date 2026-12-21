using Cynthia.Card;
using Cynthia.Card.AI.Neural;

// A fixed public-information opponent. Scores are generic estimates in points.
internal sealed class StandardBaseline
{
    private const double TypicalPlay = 8;
    private readonly Random _rng;
    private readonly bool _random;

    public StandardBaseline(string mode, int seed)
    {
        if (mode is not ("random" or "greedy")) throw new ArgumentException("Unknown baseline.", nameof(mode));
        _rng = new Random(seed);
        _random = mode == "random";
    }

    public int Choose(ClientGameData view, Decision d)
    {
        if (d.Options.Length == 0) throw new ArgumentException("No legal baseline actions.", nameof(d));
        if (_random) return _rng.Next(d.Options.Length);
        return d.Kind switch
        {
            DecisionKind.Mulligan => Mulligan(view, d),
            DecisionKind.Turn => Turn(view, d),
            DecisionKind.Row => Best(d, o => RowScore(view, d, o)),
            DecisionKind.Place => Best(d, o => TargetScore(view, d, o)),
            DecisionKind.Menu => Best(d, o => MenuScore(d, o)),
            _ => throw new ArgumentOutOfRangeException(nameof(d))
        };
    }

    private int Best(Decision d, Func<DecisionOption, double> score)
    {
        int chosen = 0, ties = 0;
        double best = double.NegativeInfinity;
        for (int i = 0; i < d.Options.Length; i++)
        {
            double value = score(d.Options[i]);
            if (value > best)
            {
                best = value;
                chosen = i;
                ties = 1;
            }
            else if (value == best && _rng.Next(++ties) == 0)
                chosen = i;
        }
        return chosen;
    }

    private static bool Visible(CardStatus? c) => c != null && !c.IsCardBack && c.CardId != null;
    private static bool Enemy(RowPosition row) => row is RowPosition.EnemyRow1 or RowPosition.EnemyRow2
        or RowPosition.EnemyRow3 or RowPosition.EnemyHand or RowPosition.EnemyStay or RowPosition.EnemyLeader;
    private static bool Has(CardStatus? c, Categorie tag) => Visible(c) && c!.Categories?.Contains(tag) == true;
    private static double Points(CardStatus? c) => Visible(c) ? Math.Max(0, c!.Strength + c.HealthStatus) : 0;
    private static bool TextHas(string text, params string[] words) =>
        words.Any(word => text.Contains(word, StringComparison.Ordinal));

    private static CardStatus? At(ClientGameData view, CardLocation? location)
    {
        if (location == null) return null;
        var row = view.GetRow(location.RowPosition);
        if (row == null || (uint)location.CardIndex >= (uint)row.Count) return null;
        var c = row[location.CardIndex];
        if (!Visible(c)) return null;
        if (Enemy(location.RowPosition) && (c.Conceal ||
            (location.RowPosition == RowPosition.EnemyHand && !c.IsReveal) ||
            (location.RowPosition == RowPosition.EnemyStay && c.IsConcealCard))) return null;
        return c;
    }

    // Effects have very different actual values. Use rarity and public traits
    // as a conservative prior instead of introspecting or simulating card code.
    private static double Ability(CardStatus c) => c.Group switch
    {
        Group.Copper => 3,
        Group.Silver => 5,
        Group.Gold => 7,
        Group.Leader => 9,
        _ => 3
    };

    private static double Quality(CardStatus? c)
    {
        if (!Visible(c)) return TypicalPlay;
        double body = c!.Type == CardType.Unit ? Points(c) : 3;
        double value = body + Ability(c);
        if (c.CardInfo.CardUseInfo == CardUseInfo.EnemyRow) value = Ability(c) + TypicalPlay;
        if (c.IsResilience || c.IsCountdown) value += 1.5;
        return value;
    }

    private int Mulligan(ClientGameData view, Decision d)
    {
        double expected = view.MyDeck.Where(Visible).Select(Quality).DefaultIfEmpty(TypicalPlay).Average();
        // Only exchange below the known composition's mean, with a small margin
        // for the actual draw being uncertain. Deck order is never consulted.
        return Best(d, o => o.Kind == PointerKind.EndMulligan ? 0 :
            expected - Quality(At(view, o.Location)) - 1);
    }

    private static double Immediate(ClientGameData v, CardStatus? c)
    {
        if (!Visible(c)) return TypicalPlay;
        var use = c!.CardInfo.CardUseInfo;
        bool spy = use == CardUseInfo.EnemyRow;
        if ((use == CardUseInfo.MyRow && v.MyPlace.All(r => r.Count >= GwentGlobalSetting.RowMaxCount)) ||
            (spy && v.EnemyPlace.All(r => r.Count >= GwentGlobalSetting.RowMaxCount)) ||
            (use == CardUseInfo.AnyRow && v.MyPlace.Concat(v.EnemyPlace).All(r => r.Count >= GwentGlobalSetting.RowMaxCount)))
            return 0;
        if (use is CardUseInfo.MyRow or CardUseInfo.EnemyRow or CardUseInfo.AnyRow)
            return (spy ? -Points(c) : Points(c)) + Ability(c);

        double estimate = Ability(c) + 2;
        if (Has(c, Categorie.Weather) || Has(c, Categorie.Hazard))
            return estimate / 2 + Math.Min(6, v.EnemyPlace.Max(r => r.Count) * 1.5);
        if (Has(c, Categorie.Boon))
            return estimate / 2 + Math.Min(6, v.MyPlace.Max(r => r.Count) * 1.5);
        if (use == CardUseInfo.EnemyPlace && !v.EnemyPlace.Any(r => r.Count > 0))
            return estimate / 2;
        if (use == CardUseInfo.MyPlace && !v.MyPlace.Any(r => r.Count > 0))
            return estimate / 2;
        return estimate;
    }

    private int Turn(ClientGameData v, Decision d)
    {
        int pass = Array.FindIndex(d.Options, o => o.Kind == PointerKind.Pass);
        var plays = d.Options.Where(o => o.Kind == PointerKind.Card).ToArray();
        if (plays.Length == 0) return pass;
        double margin = v.MyPoint - v.EnemyPoint;
        int myActions = plays.Length;
        int enemyActions = v.EnemyHandCard.Count + (v.IsEnemyLeader ? 1 : 0);
        bool mustWin = v.EnemyWinCount == 1;
        bool roundUp = v.MyWinCount == 1 && !mustWin;
        bool enemyDone = v.IsEnemyPlayerPass || enemyActions == 0;
        double Gain(DecisionOption o) => Immediate(v, At(v, o.Location));
        double maxGain = plays.Max(Gain);
        if (pass >= 0)
        {
            if (enemyDone)
            {
                if (margin > 0 || (margin == 0 && roundUp)) return pass;
                if (margin == 0 && v.MyWinCount == v.EnemyWinCount && maxGain <= 0) return pass;
                double need = 1 - margin;
                // Once the opponent stops, spend the cheapest credible winning
                // card. Reserve an unused leader if another card can do the job.
                if (plays.Any(o => Gain(o) >= need))
                    return Best(d, o => o.Kind == PointerKind.Card && Gain(o) >= need
                        ? -Gain(o) - (o.Location.RowPosition == RowPosition.MyLeader ? 3 : 0)
                        : double.NegativeInfinity);
                if (!mustWin && (maxGain <= 0 || need > TypicalPlay * 2 ||
                    (myActions <= enemyActions + 1 && need > maxGain + 3)))
                    return pass;
            }
            else
            {
                // A comfortable lead over all remaining enemy actions is enough
                // even in a must-win round. Use an allowance for large cards.
                if (margin >= TypicalPlay * 1.5 * enemyActions + 4) return pass;
                if (!mustWin)
                {
                    // After winning R1, dry pass to force the opponent to spend
                    // an action when there is little card advantage to bleed with.
                    if (roundUp && v.MyPoint == 0 && v.EnemyPoint == 0 &&
                        myActions <= enemyActions + 1) return pass;
                    // The opening player has already committed first; requiring
                    // fewer excess points before passing recovers that tempo.
                    if (margin >= (d.First ? 12 : 16) && myActions <= enemyActions + 1) return pass;
                    if (margin < -TypicalPlay * 2 && myActions <= enemyActions + 1) return pass;
                }
            }
        }
        return Best(d, o =>
        {
            if (o.Kind != PointerKind.Card) return double.NegativeInfinity;
            var card = At(v, o.Location);
            double value = Immediate(v, card);
            if (!mustWin && !enemyDone)
            {
                // Spies often trade current points for tempo or card resources.
                // Give a flat early-round credit without predicting draws.
                if (card?.CardInfo.CardUseInfo == CardUseInfo.EnemyRow) value += TypicalPlay * 1.5;
                if (o.Location.RowPosition == RowPosition.MyLeader && v.MyHandCard.Count > 0) value -= 5;
            }
            return value;
        });
    }

    private static double RowScore(ClientGameData v, Decision d, DecisionOption o)
    {
        var row = o.Location.RowPosition;
        if (!row.IsOnPlace()) return 0;
        bool enemy = Enemy(row);
        int r = (enemy ? row.Mirror() : row).MyRowToIndex();
        var cards = (enemy ? v.EnemyPlace : v.MyPlace)[r];
        var weather = (enemy ? v.EnemyRowStatus : v.MyRowStatus)[r];
        var source = At(v, d.Source);
        bool boon = weather is RowStatus.GoldenFroth or RowStatus.FullMoon;
        bool hazard = weather != RowStatus.None && !boon;
        if (o.Index < 0)
        {
            // Row-targeted weather/boons prefer occupied rows with no redundant
            // existing effect. Unknown row effects follow the same side bias.
            bool friendly = Has(source, Categorie.Boon);
            double value = cards.Count * 2 + cards.Sum(Points) * .15;
            return (enemy == friendly ? -8 : 0) + value - (weather != RowStatus.None ? 3 : 0);
        }
        double placement = (enemy ? -8 : 0) - cards.Count * .5;
        if (enemy)
        {
            // When giving the enemy a spy, a damaging row is preferable to a boon.
            return placement + (hazard ? 3 : boon ? -2 : 0);
        }
        placement += hazard ? -4 : boon ? 2 : 0;
        // Place machines adjacent to available crew, and vice versa.
        foreach (int i in new[] { o.Index - 1, o.Index })
        {
            if ((uint)i >= (uint)cards.Count || !Visible(cards[i])) continue;
            var neighbor = cards[i];
            if (neighbor.IsLock) continue;
            if (Has(source, Categorie.Machine) || Has(source, Categorie.SiegeEngine))
                placement += neighbor.CrewCount * 2;
            if (source != null && (Has(neighbor, Categorie.Machine) || Has(neighbor, Categorie.SiegeEngine)))
                placement += source.CrewCount * 2;
        }
        return placement;
    }

    private static double TargetScore(ClientGameData v, Decision d, DecisionOption o)
    {
        if (o.Kind == PointerKind.Confirm) return 0;
        var location = o.Location;
        var target = At(v, location);
        if (target == null) return 1;
        var source = At(v, d.Source);
        string info = source?.Info ?? "";
        bool enemy = Enemy(location.RowPosition);
        bool damage = TextHas(info, "伤害", "摧毁", "放逐", "锁定");
        bool boost = TextHas(info, "增益", "强化", "护甲", "护盾", "治疗");
        bool consume = Has(source, Categorie.Devourer) || TextHas(info, "吞噬");
        double value = Points(target);
        if (enemy)
        {
            if (boost && !damage && !consume) value -= 12;
            if (target.IsShield) value -= 2;
            if (target.IsImmue) value -= 4;
            value -= target.Armor * .35;
            if (TextHas(info, "锁定") && !target.IsLock && target.IsCountdown) value += 4;
            if (TextHas(info, "重置")) value += Math.Max(0, target.HealthStatus);
            if (target.HideTags.Contains(HideTag.Deathwish)) value -= 2;
        }
        else
        {
            if (consume) value = 8 - value + (target.HideTags.Contains(HideTag.Deathwish) ? 6 : 0);
            else if (damage && !boost) value = 2 - value;
            else value = 3 + value * .35 + Math.Max(0, -target.HealthStatus) * .5 + (target.IsCountdown ? 1 : 0);
        }
        if (location.RowPosition.IsOnPlace() && d.PlaceInfo?.Range > 0)
        {
            var row = v.GetRow(location.RowPosition);
            for (int i = Math.Max(0, location.CardIndex - d.PlaceInfo.Range);
                i <= Math.Min(row.Count - 1, location.CardIndex + d.PlaceInfo.Range); ++i)
                if (i != location.CardIndex && At(v, new CardLocation(location.RowPosition, i)) != null)
                    value += 1.5;
        }
        return value;
    }

    private static double MenuScore(Decision d, DecisionOption o)
    {
        if (o.Kind == PointerKind.Confirm) return 0;
        var card = d.Menu.SelectList[o.Index];
        // Face-down menu entries are indistinguishable, even when the server has
        // a real card underneath. Use only visible characteristics.
        if (!Visible(card) || card.Conceal) return TypicalPlay;
        double value = Quality(card);
        string title = d.Menu.Title ?? "";
        if (TextHas(title, "丢弃", "弃牌", "放回", "交换", "调度")) value = TypicalPlay - value;
        return value;
    }
}
