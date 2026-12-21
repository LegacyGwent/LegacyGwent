using System;
using System.Collections.Generic;
using System.Linq;

namespace Cynthia.Card.AI.Neural
{
    // Dense rows for the wire. The batcher zero-pads rows, so the masks also cover padding.
    public sealed class PublicObservation
    {
        public const int Version = 1, EntityWidth = 64, ActionWidth = 8;
        public const int EntityMask = 2, ActionMask = 1, CopyCount = 22, Selected = 23;
        public float[] Entities { get; }
        public float[] Actions { get; }
        public int Count => Entities.Length / EntityWidth;
        public int Choices => Actions.Length / ActionWidth;
        // Local inverse permutation only. Original menu order is never serialized.
        private readonly int[] _toOption;
        public int ToOption(int action) => _toOption[action];
        internal PublicObservation(float[] entities, float[] actions, int[] toOption)
        {
            Entities = entities;
            Actions = actions;
            _toOption = toOption;
        }
        public byte[] ToBytes()
        {
            var bytes = new byte[12 + (Entities.Length + Actions.Length) * sizeof(float)];
            Buffer.BlockCopy(new[] { Version, Count, Choices }, 0, bytes, 0, 12);
            Buffer.BlockCopy(Entities, 0, bytes, 12, Entities.Length * sizeof(float));
            Buffer.BlockCopy(Actions, 0, bytes, 12 + Entities.Length * sizeof(float), Actions.Length * sizeof(float));
            return bytes;
        }
    }

    public interface IObservationGame : IGwentServerGame
    {
        bool[] IsPlayersLeader { get; }
    }

    public static class PublicEncoder
    {
        private const int Width = PublicObservation.EntityWidth;
        public const int RowZone = 19, MenuZone = 20, PassZone = 21, EndZone = 22, ConfirmZone = 23;
        private static readonly Categorie[] Tags = {
            Categorie.Spell, Categorie.Machine, Categorie.Alchemy, Categorie.Soldier, Categorie.Agent,
            Categorie.Witcher, Categorie.Elf, Categorie.Dwarf, Categorie.Weather, Categorie.Hazard,
            Categorie.SiegeSupport, Categorie.SiegeEngine, Categorie.Tactic, Categorie.Item, Categorie.Beast,
            Categorie.Vampire, Categorie.Specter, Categorie.Insectoid, Categorie.Dragon, Categorie.Draconid,
            Categorie.Cursed, Categorie.Dryad, Categorie.Mage, Categorie.Officer, Categorie.Ambush,
            Categorie.WildHunt, Categorie.Devourer, Categorie.Token, Categorie.Pirate, Categorie.Medic,
            Categorie.Boon, Categorie.Human, Categorie.Organic, Categorie.Nature
        };

        // Snapshot is consumed synchronously on the game thread. Only numeric tensors cross threads.
        public static ClientGameData View(IObservationGame game, Decision d, ClientGameData beforeMulligan = null)
        {
            int me = d.Seat, them = game.AnotherPlayer(me);
            IList<CardStatus> Visible(IList<GameCard> cards, bool hiddenHand = false, bool hiddenStay = false, bool enemyRow = false)
            {
                var visible = new List<CardStatus>(cards.Count);
                foreach (var card in cards)
                {
                    var c = card.Status;
                    visible.Add(c.IsCardBack || (enemyRow && c.Conceal) || (hiddenHand && !c.IsReveal) ||
                        (hiddenStay && c.IsConcealCard) ? new CardStatus() : c);
                }
                return visible;
            }
            int Score(IList<CardStatus> row) => row.Where(c => !c.IsCardBack && !c.Conceal)
                .Sum(c => c.Strength + c.HealthStatus);
            var state = new ClientGameData {
                MyHandCard = Visible(game.PlayersHandCard[me]), EnemyHandCard = beforeMulligan?.EnemyHandCard ?? Visible(game.PlayersHandCard[them], true),
                MyLeader = Visible(game.PlayersLeader[me]), EnemyLeader = Visible(game.PlayersLeader[them]),
                MyCemetery = Visible(game.PlayersCemetery[me]), EnemyCemetery = Visible(game.PlayersCemetery[them]),
                MyStay = Visible(game.PlayersStay[me]), EnemyStay = Visible(game.PlayersStay[them], false, true),
                MyDeck = game.PlayersDeck[me].Select(c => c.Status).Concat(d.MulliganPool.Select(id => new CardStatus(id)))
                    .OrderBy(c => c.CardId, StringComparer.Ordinal).ToList(),
                EnemyDeckCount = beforeMulligan?.EnemyDeckCount ?? game.PlayersDeck[them].Count,
                MyWinCount = game.PlayersWinCount[me], EnemyWinCount = game.PlayersWinCount[them],
                IsMyPlayerPass = game.IsPlayersPass[me], IsEnemyPlayerPass = game.IsPlayersPass[them],
                IsMyLeader = game.IsPlayersLeader[me], IsEnemyLeader = game.IsPlayersLeader[them],
                IsMyTurn = (game.GameRound == TwoPlayer.Player1 ? 0 : 1) == me && !d.IsBid
            };
            for (int r = 0; r < 3; r++)
            {
                state.MyPlace[r] = Visible(game.PlayersPlace[me][r]);
                state.EnemyPlace[r] = Visible(game.PlayersPlace[them][r], enemyRow: true);
                state.MyRowStatus[r] = game.GameRowEffect[me][r].RowStatus;
                state.EnemyRowStatus[r] = game.GameRowEffect[them][r].RowStatus;
            }
            state.MyHandCount = state.MyHandCard.Count + (state.IsMyLeader ? 1 : 0);
            state.EnemyHandCount = state.EnemyHandCard.Count + (state.IsEnemyLeader ? 1 : 0);
            state.MyDeckCount = state.MyDeck.Count;
            state.MyCemeteryCount = state.MyCemetery.Count;
            state.EnemyCemeteryCount = state.EnemyCemetery.Count;
            state.MyRow1Point = Score(state.MyPlace[0]);
            state.MyRow2Point = Score(state.MyPlace[1]);
            state.MyRow3Point = Score(state.MyPlace[2]);
            state.EnemyRow1Point = Score(state.EnemyPlace[0]);
            state.EnemyRow2Point = Score(state.EnemyPlace[1]);
            state.EnemyRow3Point = Score(state.EnemyPlace[2]);
            return state;
        }

        public static PublicObservation Encode(IObservationGame game, Decision request) =>
            Encode(View(game, request), game.CurrentRoundCount, request);

        // Also used by a client-view policy. Never read EnemyDeck or an unrevealed enemy card.
        public static PublicObservation Encode(ClientGameData v, int round, Decision d)
        {
            var deck = v.MyDeck.GroupBy(c => c.CardId, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
            int menuSize = d.Menu?.SelectList.Count ?? 0;
            int entities = 1 + 6 + 3 + menuSize + deck.Length + v.MyHandCard.Count + v.EnemyHandCard.Count
                + v.MyLeader.Count + v.EnemyLeader.Count + v.MyStay.Count + v.EnemyStay.Count
                + v.MyCemetery.Count + v.EnemyCemetery.Count + v.MyPlace.Sum(r => r.Count) + v.EnemyPlace.Sum(r => r.Count);
            var x = new float[entities * Width];
            var a = new float[d.Options.Length * PublicObservation.ActionWidth];
            int next = 0;
            int Token(int zone)
            {
                int i = next++;
                x[i * Width + 1] = zone;
                x[i * Width + PublicObservation.EntityMask] = 1;
                return i;
            }
            int Bit(bool value) => value ? 1 : 0;
            Token(0);
            x[3 + Math.Min(round, 2)] = 1;
            x[6] = v.MyWinCount; x[7] = v.EnemyWinCount; x[8] = d.IsBid ? 0 : (d.First ? 1 : -1);
            x[9] = v.MyPoint / 100f; x[10] = v.EnemyPoint / 100f; x[11] = (v.MyPoint - v.EnemyPoint) / 50f;
            x[12] = Bit(v.IsEnemyPlayerPass); x[13] = v.MyHandCard.Count / 10f; x[14] = v.EnemyHandCard.Count / 10f;
            x[15] = v.MyDeckCount / 30f; x[16] = v.EnemyDeckCount / 30f;
            x[17] = Bit(v.IsMyLeader); x[18] = Bit(v.IsEnemyLeader);
            x[19 + (int)d.Kind] = 1; x[24] = d.Remaining;
            var rules = DeckRuleset.Standard;
            x[31] = rules.MinSize / 40f; x[32] = rules.MaxSize / 40f;
            x[33] = rules.Gold / 10f; x[34] = rules.Silver / 10f;
            x[35] = rules.GoldCopies; x[36] = rules.SilverCopies; x[37] = rules.CopperCopies;
            x[38] = Bit(rules.CrossFaction); x[39] = Bit(d.IsBid); x[40] = Bit(v.IsMyPlayerPass);
            x[41] = (v.MyHandCard.Count - v.EnemyHandCard.Count) / 5f;
            x[42] = Bit(v.MyPoint > v.EnemyPoint); x[43] = Bit(v.MyPoint == v.EnemyPoint);
            x[44] = d.PlaceInfo?.Range ?? 0;
            var starts = new Dictionary<RowPosition, (int Start, int Count)>();
            void Card(int index, CardStatus c, int copies = 1)
            {
                int b = index * Width;
                x[b + PublicObservation.CopyCount] = copies;
                if (c == null || c.IsCardBack) return;
                if (c.CardId != null && GwentMap.CardIdMap.TryGetValue(c.CardId, out int id)) x[b] = id + 1;
                x[b + 3] = (int)c.Faction; x[b + 4] = (int)c.Group; x[b + 5] = (int)c.Type;
                x[b + 7] = c.CardInfo.Strength / 20f; x[b + 8] = c.Strength / 20f;
                x[b + 9] = (c.Strength + c.HealthStatus) / 20f;
                x[b + 10] = Math.Max(0, c.HealthStatus) / 10f; x[b + 11] = Math.Max(0, -c.HealthStatus) / 10f;
                x[b + 12] = c.Armor / 10f; x[b + 13] = c.IsCountdown ? c.Countdown / 10f : 0;
                x[b + 14] = Bit(c.IsLock); x[b + 15] = Bit(c.IsResilience); x[b + 16] = Bit(c.IsShield);
                x[b + 17] = Bit(c.IsSpying); x[b + 18] = Bit(c.IsDoomed); x[b + 19] = Bit(c.IsReveal);
                x[b + 20] = Bit(c.IsImmue); x[b + 21] = Bit(c.IsCountdown);
                x[b + 62] = Bit(c.Conceal);
                x[b + 25] = Bit(c.CardInfo.CardUseInfo == CardUseInfo.EnemyRow);
                x[b + 26] = Bit(Array.IndexOf(c.HideTags, HideTag.Deathwish) >= 0);
                x[b + 27] = c.CrewCount / 3f;
                foreach (var tag in c.Categories ?? Array.Empty<Categorie>())
                {
                    int pos = Array.IndexOf(Tags, tag);
                    if (pos >= 0) x[b + 28 + pos] = 1;
                }
            }
            void Zone(RowPosition row, IList<CardStatus> cards)
            {
                starts.Add(row, (next, cards.Count));
                for (int i = 0; i < cards.Count; ++i)
                {
                    int idx = Token((int)row + 1);
                    var c = cards[i];
                    bool hidden = c.IsCardBack || (row == RowPosition.EnemyHand && !c.IsReveal)
                        || (row == RowPosition.EnemyStay && c.IsConcealCard)
                        || (row >= RowPosition.EnemyRow1 && row <= RowPosition.EnemyRow3 && c.Conceal);
                    Card(idx, hidden ? null : c);
                    x[idx * Width + 6] = i / (float)Math.Max(1, cards.Count - 1);
                }
            }
            Zone(RowPosition.MyHand, v.MyHandCard); Zone(RowPosition.EnemyHand, v.EnemyHandCard);
            Zone(RowPosition.MyLeader, v.MyLeader); Zone(RowPosition.EnemyLeader, v.EnemyLeader);
            Zone(RowPosition.MyStay, v.MyStay); Zone(RowPosition.EnemyStay, v.EnemyStay);
            Zone(RowPosition.MyCemetery, v.MyCemetery); Zone(RowPosition.EnemyCemetery, v.EnemyCemetery);
            int rowBase = next;
            for (int r = 0; r < 6; ++r)
            {
                int b = Token(RowZone) * Width;
                var cards = r < 3 ? v.MyPlace[r] : v.EnemyPlace[r - 3];
                x[25 + r] = (int)(r < 3 ? v.MyRowStatus[r] : v.EnemyRowStatus[r - 3]) / 12f;
                x[b + 6] = (r % 3) * 0.5f; x[b + 7] = r < 3 ? 1 : -1;
                x[b + 8] = x[25 + r]; x[b + 9] = cards.Count / 10f;
                x[b + 10] = cards.Where(c => !c.IsCardBack && !c.Conceal).Sum(c => c.Strength + c.HealthStatus) / 50f;
            }
            for (int r = 0; r < 6; ++r) Zone((RowPosition)r, r < 3 ? v.MyPlace[r] : v.EnemyPlace[r - 3]);
            foreach (var group in deck)
                Card(Token((int)RowPosition.MyDeck + 1), new CardStatus(group.Key), group.Count());
            int menuBase = next;
            for (int i = 0; i < menuSize; i++)
            {
                int idx = Token(MenuZone);
                var c = d.Menu.SelectList[i];
                if (c.IsCardBack || c.Conceal) continue;
                Card(idx, c);
                // Some public choices share the same card ID and only override the label or text.
                uint hash = 2166136261;
                foreach (var ch in c.Name + "\0" + c.Info) hash = unchecked((hash ^ ch) * 16777619);
                x[idx * Width + 62] = (hash >> 16) / 65535f;
                x[idx * Width + 63] = (hash & 65535) / 65535f;
            }
            // Some effects enumerate the remaining deck directly. Canonicalize by visible
            // tensor only, including the order of already selected menu items.
            var menuIndex = Enumerable.Range(0, menuSize).ToArray();
            if (menuSize > 1 && !d.IsBid)
            {
                int start = menuBase * Width;
                var menu = new float[menuSize * Width];
                Array.Copy(x, start, menu, 0, menu.Length);
                for (int i = 0; i < d.Selected.Length; ++i)
                    menu[d.Selected[i].Index * Width + PublicObservation.Selected] = i + 1;
                var order = (int[])menuIndex.Clone();
                Array.Sort(order, (l, r) => {
                    for (int k = 0; k < Width; ++k)
                    {
                        int diff = menu[l * Width + k].CompareTo(menu[r * Width + k]);
                        if (diff != 0) return diff;
                    }
                    return l.CompareTo(r);
                });
                for (int i = 0; i < order.Length; ++i)
                {
                    menuIndex[order[i]] = i;
                    Array.Copy(menu, order[i] * Width, x, start + i * Width, Width);
                }
            }
            int pass = Token(PassZone), end = Token(EndZone), confirm = Token(ConfirmZone);
            int Locate(CardLocation location)
            {
                if (starts.TryGetValue(location.RowPosition, out var z) &&
                    (uint)location.CardIndex < (uint)z.Count) return z.Start + location.CardIndex;
                return -1;
            }
            if (d.Source != null)
            {
                int index = Locate(d.Source);
                if (index >= 0) x[index * Width + 24] = 1;
            }
            int Resolve(DecisionOption op) => op.Kind switch
            {
                PointerKind.Card => Locate(op.Location),
                PointerKind.Row when (uint)op.Location.RowPosition < 6 => rowBase + (int)op.Location.RowPosition,
                PointerKind.Menu when (uint)op.Index < (uint)menuSize => menuBase + menuIndex[op.Index],
                PointerKind.Pass => pass,
                PointerKind.EndMulligan => end,
                PointerKind.Confirm => confirm,
                _ => throw new InvalidOperationException("Unsupported action pointer.")
            };
            for (int i = 0; i < d.Selected.Length; ++i)
                x[checked(Resolve(d.Selected[i]) * Width + PublicObservation.Selected)] = i + 1;
            var toOption = Enumerable.Range(0, d.Options.Length).ToArray();
            if (menuSize > 1 && !d.IsBid)
                Array.Sort(toOption, (l, r) => Resolve(d.Options[l]).CompareTo(Resolve(d.Options[r])));
            for (int i = 0; i < d.Options.Length; i++)
            {
                var op = d.Options[toOption[i]];
                int idx = Resolve(op), b = i * PublicObservation.ActionWidth;
                if ((uint)idx >= (uint)next || x[idx * Width + PublicObservation.Selected] != 0)
                    throw new InvalidOperationException("Invalid or already selected pointer.");
                a[b] = idx; a[b + PublicObservation.ActionMask] = 1;
                if (op.Kind == PointerKind.Row)
                {
                    a[b + 2] = op.Index < 0 ? -1 : op.Index / Math.Max(1, starts[op.Location.RowPosition].Count * 1f);
                    a[b + 3] = x[idx * Width + 8]; a[b + 4] = x[idx * Width + 9]; a[b + 5] = x[idx * Width + 10];
                    a[b + 6] = Bit(op.Index == 0); a[b + 7] = Bit(op.Index == starts[op.Location.RowPosition].Count);
                }
            }
            if (next != entities) throw new InvalidOperationException("Entity count mismatch.");
            return new PublicObservation(x, a, toOption);
        }
    }
}
