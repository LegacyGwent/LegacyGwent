using System;
using System.Collections.Generic;
using System.Linq;
using MongoDB.Bson;

namespace Cynthia.Card.Server
{
    internal sealed class AisOpponentSampler
    {
        private static readonly TimeSpan MaxHeartbeatAge = TimeSpan.FromSeconds(15);
        private const int UndefeatedWeight = 5;
        private readonly string _poolVersion;
        private readonly IReadOnlyList<AisDeck> _decks;
        private readonly HashSet<string> _activeIds;
        private readonly HashSet<string> _defeated = new(StringComparer.Ordinal);
        private readonly TimeProvider _clock;
        private readonly object _gate = new();
        private bool _hydrated;
        private long _lastHeartbeat;
        private long _generation;
        private HashSet<string> _winsDuringRefresh;

        internal AisOpponentSampler(string poolVersion, IReadOnlyList<AisDeck> decks, TimeProvider clock = null)
        {
            _poolVersion = poolVersion;
            _decks = decks;
            _activeIds = decks.Select(deck => deck.AiId).ToHashSet(StringComparer.Ordinal);
            _clock = clock ?? TimeProvider.System;
        }

        internal BsonDocument DefeatedFilter() => new BsonDocument
        {
            { "poolVersion", _poolVersion },
            { "aiId", new BsonDocument("$in", new BsonArray(_activeIds)) },
            { "counted", true },
            { "outcome", "PlayerWin" }
        };

        internal (bool Hydrate, long Generation) GetRefreshPlan()
        {
            lock (_gate)
            {
                bool hydrate = !IsFresh();
                // Keep wins observed while any prior refresh was in flight, including failed retries.
                if (hydrate) _winsDuringRefresh ??= new(StringComparer.Ordinal);
                return (hydrate, _generation);
            }
        }

        internal void ApplyHydration(long generation, IEnumerable<string> defeatedIds)
        {
            lock (_gate)
            {
                // Use the current primary's snapshot after an outage, plus any
                // locally acknowledged wins that raced that exact query.
                if (generation != _generation) return;
                _defeated.Clear();
                foreach (string aiId in defeatedIds)
                    if (_activeIds.Contains(aiId)) _defeated.Add(aiId);
                if (_winsDuringRefresh != null) _defeated.UnionWith(_winsDuringRefresh);
                _winsDuringRefresh = null;
                _hydrated = true;
                _lastHeartbeat = _clock.GetTimestamp();
            }
        }

        internal void ConfirmHeartbeat(long generation)
        {
            lock (_gate)
            {
                if (_hydrated && generation == _generation)
                    _lastHeartbeat = _clock.GetTimestamp();
            }
        }

        internal void MarkUnavailable()
        {
            lock (_gate)
            {
                _hydrated = false;
                _generation++;
            }
        }

        internal void RecordPersisted(BsonDocument document)
        {
            if (document.GetValue("poolVersion", BsonNull.Value) != (BsonValue)_poolVersion ||
                document.GetValue("counted", BsonNull.Value) != BsonBoolean.True ||
                document.GetValue("outcome", BsonNull.Value) != (BsonValue)"PlayerWin" ||
                !document.TryGetValue("aiId", out var id) || !id.IsString || !_activeIds.Contains(id.AsString)) return;

            lock (_gate)
            {
                _defeated.Add(id.AsString);
                _winsDuringRefresh?.Add(id.AsString);
            }
        }

        internal AisDeck Draw(Random random)
        {
            lock (_gate)
            {
                if (!IsFresh()) return _decks[random.Next(_decks.Count)];

                int totalWeight = (_decks.Count - _defeated.Count) * UndefeatedWeight + _defeated.Count;
                int ticket = random.Next(totalWeight);
                foreach (var deck in _decks)
                {
                    ticket -= _defeated.Contains(deck.AiId) ? 1 : UndefeatedWeight;
                    if (ticket < 0) return deck;
                }

                throw new InvalidOperationException("AIS opponent weights do not match the active pool.");
            }
        }

        private bool IsFresh() => _hydrated && _clock.GetElapsedTime(_lastHeartbeat) < MaxHeartbeatAge;
    }
}
