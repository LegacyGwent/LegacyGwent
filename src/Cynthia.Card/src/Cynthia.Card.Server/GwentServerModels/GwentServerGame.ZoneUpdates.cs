using System;
using System.Threading.Tasks;
using Cynthia.Card.Common.GwentGame;

namespace Cynthia.Card.Server
{
    public partial class GwentServerGame
    {
        // Only replaceable views are deferred. Moves, counts, events and animations
        // continue through their ordinary paths, including the replay recorder.
        [Flags]
        private enum Zones : byte
        {
            None = 0,
            FirstDeck = 1,
            SecondDeck = 2,
            FirstCemetery = 4,
            SecondCemetery = 8,
            Decks = FirstDeck | SecondDeck,
            Cemeteries = FirstCemetery | SecondCemetery,
            All = Decks | Cemeteries
        }

        private bool _batchPlayZones;
        private Zones _batchDeckStatus;
        private Zones _pendingZones;
        private Zones _deckMembershipChanges;
        private (int First, int Second) _publishedBalance;

        private Zones DeckZone(int seat) => seat == Player1Index ? Zones.FirstDeck : Zones.SecondDeck;
        private Zones CemeteryZone(int seat) => seat == Player1Index ? Zones.FirstCemetery : Zones.SecondCemetery;

        private async Task PlayWithZoneUpdates(int seat, RoundInfo play, bool autoCemetery, bool autoDeck)
        {
            var outer = _batchPlayZones;
            _batchPlayZones = true;
            var first = Players[Player1Index] as ClientPlayer;
            var second = Players[Player2Index] as ClientPlayer;
            if (first != null) first.DeferAutoSend = true;
            if (second != null) second.DeferAutoSend = true;
            try
            {
                await ResolvePlay(seat, play, autoCemetery, autoDeck);
            }
            finally
            {
                if (!outer)
                {
                    try
                    {
                        // Discards, disabled final refreshes and exceptional exits
                        // can leave work that normal end-of-play views would consume.
                        await FlushZoneUpdates();
                    }
                    finally
                    {
                        _batchPlayZones = false;
                        if (first != null) first.DeferAutoSend = false;
                        if (second != null) second.DeferAutoSend = false;
                    }
                    if (first?.PacketReady == true) await first.SendOperactionList();
                    if (second?.PacketReady == true) await second.SendOperactionList();
                }
            }
            AisRecorder?.RecordPlayResult(seat);
        }

        // Preserve the narrower scope for callers outside RoundPlayCard.
        public Task BatchDeckStatusUpdates(int playerIndex, Func<Task> update)
        {
            if (HeadlessFastMode) return update();
            var zone = DeckZone(playerIndex);
            return (_batchDeckStatus & zone) != 0 ? update() : BatchStatus(zone, update);
        }

        private async Task BatchStatus(Zones zone, Func<Task> update)
        {
            _batchDeckStatus |= zone;
            try
            {
                await update();
            }
            finally
            {
                _batchDeckStatus &= ~zone;
                if (!_batchPlayZones) await FlushZoneUpdates(zone);
            }
        }

        public Task NotifyZoneRemoval(int playerIndex, RowPosition from)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            // Banish removes directly, bypassing LogicCardMove. Keep its cemetery
            // refresh and invalidate a removed deck card before the next choice.
            var zones = CemeteryZone(playerIndex);
            if (from.IsInDeck()) zones |= DeckZone(playerIndex);
            return RequestZoneUpdate(zones);
        }

        private Task RequestZoneUpdate(Zones zones, bool statusOnly = false)
        {
            if (!_batchPlayZones && !(statusOnly && (_batchDeckStatus & zones) != 0))
                return PublishZones(zones);

            _pendingZones |= zones;
            if (!statusOnly) _deckMembershipChanges |= zones & Zones.Decks;
            // The point HUD derives its balance value from the last cemetery
            // snapshot. Preserve that value at every point update, even mid-play.
            if (((zones & Zones.FirstCemetery) != 0 && CemeteryDisplay(Player1Index) != _publishedBalance.First) ||
                ((zones & Zones.SecondCemetery) != 0 && CemeteryDisplay(Player2Index) != _publishedBalance.Second))
                return FlushZoneUpdates(Zones.Cemeteries);
            return Task.CompletedTask;
        }

        private int CemeteryDisplay(int seat)
        {
            var cards = PlayersCemetery[seat];
            for (var i = 0; i < cards.Count; ++i)
                if (cards[i].Status.CardId == Balance.ShowCardId)
                    return cards[i].Status.Strength;
            return 0;
        }

        private void RememberCemeteryDisplay(int seat)
        {
            _pendingZones &= ~CemeteryZone(seat);
            if (seat == Player1Index) _publishedBalance.First = CemeteryDisplay(seat);
            else _publishedBalance.Second = CemeteryDisplay(seat);
        }

        private Task FlushZoneUpdates(Zones mask = Zones.All)
        {
            var pending = _pendingZones & mask;
            return pending == Zones.None ? Task.CompletedTask : PublishZones(pending);
        }

        // A transport packet may end mid-resolution. Only flush views this
        // recipient can see. An explicit status batch stays atomic across packet
        // boundaries, but a decision or explicit publication still interrupts it.
        private async Task CompletePacket(Task sending, int seat, ClientPlayer client)
        {
            await sending;
            if (!client.PacketReady) return;
            var held = _batchDeckStatus & ~_deckMembershipChanges;
            await FlushZoneUpdates(~held & (DeckZone(seat) | Zones.Cemeteries));
            await client.SendOperactionList();
        }

        private async Task PublishZones(Zones zones)
        {
            switch (zones & Zones.Cemeteries)
            {
                case Zones.Cemeteries: await SetCemeteryInfo(); break;
                case Zones.FirstCemetery: await SetCemeteryInfo(Player1Index); break;
                case Zones.SecondCemetery: await SetCemeteryInfo(Player2Index); break;
            }
            switch (zones & Zones.Decks)
            {
                case Zones.Decks: await SetDeckInfo(); break;
                case Zones.FirstDeck: await SetDeckInfo(Player1Index); break;
                case Zones.SecondDeck: await SetDeckInfo(Player2Index); break;
            }
        }
    }
}
