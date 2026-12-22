using System;
using System.Collections.Generic;
using System.Linq;
using MongoDB.Bson;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public sealed class AisOpponentSamplerTests
    {
        private static readonly AisDeck[] Decks = Enumerable.Range(1, 3)
            .Select(rank => new AisDeck("v2", $"v2-mo-{rank:00}", $"AI {rank}", $"AI {rank}",
                "Monsters", rank, 1500, "leader", "style", new[] { "card" })).ToArray();

        [Fact]
        public void DefeatQuerySelectsOnlyCountedPlayerWinsInTheActiveRoster()
        {
            var sampler = new AisOpponentSampler("v2", Decks);
            var filter = sampler.DefeatedFilter();
            Assert.Equal("v2", filter["poolVersion"].AsString);
            Assert.True(filter["counted"].AsBoolean);
            Assert.Equal("PlayerWin", filter["outcome"].AsString);
            Assert.Equal(Decks.Select(deck => deck.AiId).Order(),
                filter["aiId"]["$in"].AsBsonArray.Select(id => id.AsString).Order());
        }

        [Fact]
        public void InitialUniformDrawBecomesFiveToOneIncludingEveryActiveDeck()
        {
            var sampler = new AisOpponentSampler("v2", Decks);
            AssertWeights(sampler, 1, 1, 1);
            var startup = sampler.GetRefreshPlan();
            Assert.True(startup.Hydrate);
            sampler.ApplyHydration(startup.Generation, new[] { Decks[1].AiId, "v1-mo-01", "v2-mo-99" });
            Assert.False(sampler.GetRefreshPlan().Hydrate);
            AssertWeights(sampler, 5, 1, 5);
        }

        [Fact]
        public void AcknowledgedCountedWinChangesWeightEvenWhileLegacySettlementIsPending()
        {
            var sampler = new AisOpponentSampler("v2", Decks);
            sampler.ApplyHydration(sampler.GetRefreshPlan().Generation, Array.Empty<string>());
            sampler.RecordPersisted(Match("v1", Decks[0].AiId, "PlayerWin", true));
            sampler.RecordPersisted(Match("v2", "v2-mo-99", "PlayerWin", true));
            sampler.RecordPersisted(Match("v2", Decks[0].AiId, "PlayerWin", false));
            sampler.RecordPersisted(Match("v2", Decks[1].AiId, "AiWin", true));
            sampler.RecordPersisted(Match("v2", Decks[2].AiId, "Draw", true));
            var legacy = Match("v2", Decks[0].AiId, "PlayerWin", true);
            legacy.Remove("counted");
            sampler.RecordPersisted(legacy);
            AssertWeights(sampler, 5, 5, 5);

            var persisted = Match("v2", Decks[0].AiId, "PlayerWin", true);
            sampler.RecordPersisted(persisted);
            AssertWeights(sampler, 1, 5, 5);
            sampler.RecordPersisted(persisted);
            sampler.RecordPersisted(Match("v2", Decks[0].AiId, "AiWin", true));
            AssertWeights(sampler, 1, 5, 5);

            sampler.RecordPersisted(Match("v2", Decks[1].AiId, "PlayerWin", true));
            sampler.RecordPersisted(Match("v2", Decks[2].AiId, "PlayerWin", true));
            AssertWeights(sampler, 1, 1, 1);
        }

        [Fact]
        public void HydrationAndAvailabilityFailuresPreserveConcurrentDurableWins()
        {
            var sampler = new AisOpponentSampler("v2", Decks);
            var startup = sampler.GetRefreshPlan();
            sampler.RecordPersisted(Match("v2", Decks[0].AiId, "PlayerWin", true));
            sampler.ApplyHydration(startup.Generation, Array.Empty<string>());
            AssertWeights(sampler, 1, 5, 5);

            var heartbeat = sampler.GetRefreshPlan();
            sampler.MarkUnavailable();
            sampler.ConfirmHeartbeat(heartbeat.Generation);
            AssertWeights(sampler, 1, 1, 1);
            var retry = sampler.GetRefreshPlan();
            Assert.True(retry.Hydrate);
            sampler.RecordPersisted(Match("v2", Decks[1].AiId, "PlayerWin", true));
            sampler.MarkUnavailable();
            sampler.ApplyHydration(retry.Generation, new[] { Decks[0].AiId });
            AssertWeights(sampler, 1, 1, 1);

            retry = sampler.GetRefreshPlan();
            Assert.True(retry.Hydrate);
            sampler.ApplyHydration(retry.Generation, new[] { Decks[0].AiId });
            AssertWeights(sampler, 1, 1, 5);
        }

        [Fact]
        public void StaleHeartbeatFallsBackToUniformUntilHydratedAgain()
        {
            var clock = new ManualClock();
            var sampler = new AisOpponentSampler("v2", Decks, clock);
            sampler.ApplyHydration(sampler.GetRefreshPlan().Generation, new[] { Decks[0].AiId });
            clock.Advance(TimeSpan.FromSeconds(5));
            var heartbeat = sampler.GetRefreshPlan();
            Assert.False(heartbeat.Hydrate);
            sampler.ConfirmHeartbeat(heartbeat.Generation);
            clock.Advance(TimeSpan.FromSeconds(12));
            AssertWeights(sampler, 1, 5, 5);
            clock.Advance(TimeSpan.FromSeconds(4));
            AssertWeights(sampler, 1, 1, 1);
            var recovery = sampler.GetRefreshPlan();
            Assert.True(recovery.Hydrate);
            sampler.ApplyHydration(recovery.Generation, new[] { Decks[0].AiId, Decks[2].AiId });
            AssertWeights(sampler, 1, 5, 1);
        }

        [Fact]
        public void RecoveryReplacesStaleWinsButRetainsConcurrentSettlements()
        {
            var sampler = new AisOpponentSampler("v2", Decks);
            sampler.ApplyHydration(sampler.GetRefreshPlan().Generation, new[] { Decks[0].AiId });
            sampler.MarkUnavailable();
            var refresh = sampler.GetRefreshPlan();
            sampler.RecordPersisted(Match("v2", Decks[1].AiId, "PlayerWin", true));
            sampler.ApplyHydration(refresh.Generation, new[] { Decks[2].AiId });
            AssertWeights(sampler, 5, 1, 1);
        }

        private static BsonDocument Match(string poolVersion, string aiId, string outcome, bool counted) =>
            new BsonDocument
            {
                { "poolVersion", poolVersion }, { "aiId", aiId }, { "outcome", outcome },
                { "counted", counted }, { "legacyPending", true }
            };

        // Inspect each possible random ticket to verify exact probabilities without
        // a fluctuating statistical tolerance or dependence on a lucky random seed.
        private static void AssertWeights(AisOpponentSampler sampler, params int[] expected)
        {
            int total = expected.Sum();
            var counts = new Dictionary<string, int>();
            for (int ticket = 0; ticket < total; ticket++)
            {
                var deck = sampler.Draw(new TicketRandom(ticket, total));
                counts[deck.AiId] = counts.GetValueOrDefault(deck.AiId) + 1;
            }
            Assert.Equal(expected, Decks.Select(deck => counts.GetValueOrDefault(deck.AiId)));
        }

        private sealed class TicketRandom : Random
        {
            private readonly int _ticket;
            private readonly int _total;

            internal TicketRandom(int ticket, int total) { _ticket = ticket; _total = total; }

            public override int Next(int maxValue)
            {
                Assert.Equal(_total, maxValue);
                return _ticket;
            }
        }

        private sealed class ManualClock : TimeProvider
        {
            private long _timestamp;
            public override long TimestampFrequency => TimeSpan.TicksPerSecond;
            public override long GetTimestamp() => _timestamp;
            internal void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
        }
    }
}
