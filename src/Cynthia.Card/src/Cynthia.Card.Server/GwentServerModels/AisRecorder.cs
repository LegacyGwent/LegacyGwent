using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;


namespace Cynthia.Card.Server
{
    // Single authoritative sequence for server operations, consumed seat inputs and gameplay
    // events. The live game records immutable strings; the writer only compresses sealed data.
    internal sealed class AisRecorder
    {
        private const int MaxPrivateRetainedBytes = 20 * 1024 * 1024;
        private const int MaxPublicRetainedBytes = 3 * 1024 * 1024;
        private const int MaxRecordBytes = 1024 * 1024;
        private const int MaxCompressedBytes = 12 * 1024 * 1024;
        private const int FormatVersion = 1;
        private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();
        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
            Converters = { new StringEnumConverter() }
        };

        private readonly object _gate = new object();
        private GwentServerGame _game;
        private readonly Dictionary<GameCard, int> _instances = new Dictionary<GameCard, int>();
        private readonly List<string> _private = new List<string>();
        private readonly List<string> _public = new List<string>();
        private readonly string _initial;
        private readonly Opponent _opponent;
        private long _sequence;
        private long _privateRetainedBytes = 4096;
        private long _publicRetainedBytes = 4096;
        private bool _privateTruncated;
        private bool _publicTruncated;
        private bool _sealed;

        internal int? FirstSeat { get; private set; }
        // Seat 0 is the challenger. A bot taking the first turn before an
        // immediate human surrender cannot convert a non-game into a counted challenge.
        internal bool Started { get; private set; }
        internal long RetainedBytes { get { lock (_gate) return _privateRetainedBytes + _publicRetainedBytes; } }

        internal AisRecorder(GwentServerGame game)
        {
            _game = game ?? throw new ArgumentNullException(nameof(game));
            if (game.HeadlessFastMode) throw new ArgumentException("AIS recording requires a live table.", nameof(game));
            if (game.Players[1] is NeuralAIPlayer ai && ai.Identity != null)
                _opponent = new Opponent
                {
                    PoolVersion = ai.Identity.PoolVersion,
                    AiId = ai.Identity.AiId,
                    DisplayName = ai.Identity.DisplayName
                };
            _initial = Serialize(new
            {
                randomSeed = game._randomSeed,
                cardMapVersion = GwentMap.CardMapVersion.ToString(),
                initialCoin = game.RedCoin[0],
                opponent = _opponent,
                decks = Enumerable.Range(0, 2).Select(seat => new
                {
                    seat,
                    leader = game.PlayerBaseDeck[seat].Leader.CardId,
                    deck = game.PlayerBaseDeck[seat].Deck.Select(card => card.CardId).ToArray(),
                    shuffled = game.PlayersDeck[seat].Select(PrivateCard).ToArray(),
                    leaders = game.PlayersLeader[seat].Select(PrivateCard).ToArray()
                }).ToArray()
            });
            if (Encoding.UTF8.GetByteCount(_initial) > MaxRecordBytes)
                throw new InvalidDataException("Initial AIS setup exceeds recording capacity.");
            _privateRetainedBytes += RetainedSize(_initial);
        }

        private static string Serialize(object value) => JsonConvert.SerializeObject(value, Settings);

        // UTF-16 backing storage, string/list overhead and conservative list spare capacity.
        private static long RetainedSize(string value) => 2L * value.Length + 128;

        private void Add(List<string> records, ref long bytes, int limit, ref bool truncated, Func<object> value)
        {
            if (truncated) return;
            try
            {
                var json = Serialize(value());
                long retained = RetainedSize(json);
                if (Encoding.UTF8.GetByteCount(json) + 1 > MaxRecordBytes || retained > limit - bytes)
                {
                    truncated = true;
                    return;
                }
                records.Add(json);
                bytes += retained;
            }
            catch (Exception error)
            {
                truncated = true;
                Log.Warn(error, "Unable to capture AIS process entry.");
            }
        }

        private void Capture(string kind, int? seat, Func<object> data, Func<PublicEntry> project = null)
        {
            lock (_gate)
            {
                if (_sealed) return;
                var sequence = ++_sequence;
                int round = Math.Min(_game.CurrentRoundCount + 1, 3);
                Add(_private, ref _privateRetainedBytes, MaxPrivateRetainedBytes, ref _privateTruncated,
                    () => new { sequence, round, kind, seat, data = data() });
                if (project == null || _publicTruncated) return;
                try
                {
                    var entry = project();
                    if (entry == null) return;
                    entry.Sequence = sequence;
                    entry.Round = round;
                    entry.Seat ??= seat;
                    Add(_public, ref _publicRetainedBytes, MaxPublicRetainedBytes, ref _publicTruncated, () => entry);
                }
                catch (Exception error)
                {
                    _publicTruncated = true;
                    Log.Warn(error, "Unable to capture AIS public process entry.");
                }
            }
        }

        private static object WireArguments(IEnumerable<string> arguments)
        {
            var values = arguments?.ToArray() ?? Array.Empty<string>();
            if (values.Sum(value => (long)(value?.Length ?? 0)) > MaxRecordBytes)
                throw new InvalidDataException("AIS operation exceeds recording capacity.");
            return values;
        }

        internal void RecordOperation(int seat, Operation<ServerOperationType> operation) =>
            Capture("operation", seat, () => new { type = operation.OperationType, arguments = WireArguments(operation.Arguments) });

        internal void RecordInput(int seat, Operation<UserOperationType> operation) =>
            Capture("decision", seat, () => new
            {
                type = operation.OperationType,
                arguments = WireArguments(operation.Arguments),
                state = PrivateState()
            });

        internal void RecordMulliganEnd(int seat) => Capture("mulliganEnd", seat, () => new { state = PrivateState() });

        internal void RecordFirstSeat(int seat, int balance)
        {
            lock (_gate)
            {
                if (_sealed) return;
                FirstSeat = seat;
                Capture("opening", seat, () => new { balance }, () => new PublicEntry { Kind = PublicKind.Opening, Amount = balance });
            }
        }

        internal void RecordPassDecision(int seat)
        {
            lock (_gate)
            {
                if (_sealed) return;
                if (seat == 0) Started = true;
                Capture("passDecision", seat, () => new { });
            }
        }

        internal void RecordPlay(int seat, GameCard card, CardLocation location)
        {
            lock (_gate)
            {
                if (_sealed) return;
                if (seat == 0) Started = true;
                Capture("play", seat, () => new { card = PrivateCard(card), location }, () => new PublicEntry
                {
                    Kind = PublicKind.Play,
                    // An ambush is still visible to its owner in hand before deployment. Its ID
                    // must stay private until it actually turns face up on the battlefield.
                    Card = card.Status.IsConcealCard || card.Status.Conceal || card.Status.IsCardBack ||
                        !(location.RowPosition.IsOnPlace() || location.RowPosition == RowPosition.SpecialPlace)
                        ? null : new PublicCard { CardId = card.Status.CardId },
                    Location = location.RowPosition.IsOnPlace() || location.RowPosition == RowPosition.SpecialPlace ||
                        location.RowPosition.IsInCemetery()
                        ? new PublicLocation { Row = location.RowPosition, Index = location.CardIndex } : null
                });
            }
        }

        internal void RecordPlayResult(int seat) => Capture("playResult", seat,
            () => new { scores = Scores(), state = PrivateState() },
            () => BoardEntry(PublicKind.PlayResult));

        internal void RecordRoundResult(int round, int seat0Score, int seat1Score) => Capture("roundResult", null,
            () => new { round = round + 1, scores = new[] { seat0Score, seat1Score }, wins = _game.PlayersWinCount.ToArray() },
            () => new PublicEntry
            {
                Kind = PublicKind.RoundResult,
                Round = round + 1,
                Scores = new[] { seat0Score, seat1Score },
                Wins = _game.PlayersWinCount.ToArray()
            });

        internal void RecordMove(GameCard card, int fromSeat, RowPosition fromRow, int fromIndex, int toIndex) =>
            Capture("move", card.PlayerIndex, () => new { card = PrivateCard(card), fromSeat, fromRow, fromIndex, toIndex }, () =>
            {
                bool fromBoard = fromRow.IsOnPlace();
                bool toBoard = card.Status.CardRow.IsOnPlace();
                if (!fromBoard && !toBoard) return null;
                // Source hand/deck indices and destination hidden cards never enter this view.
                return new PublicEntry
                {
                    Kind = PublicKind.Move,
                    FromSeat = fromBoard ? fromSeat : null,
                    FromLocation = fromBoard ? new PublicLocation { Row = fromRow, Index = fromIndex } : null,
                    Location = toBoard ? new PublicLocation { Row = card.Status.CardRow, Index = toIndex } : null,
                    Card = toBoard ? PublicCard.From(card, toIndex) : null
                };
            });

        private object PrivateCard(GameCard card)
        {
            if (card == null) return null;
            return new { instance = Instance(card), seat = card.PlayerIndex, status = card.Status };
        }

        private int Instance(GameCard card)
        {
            if (!_instances.TryGetValue(card, out int instance))
            {
                instance = _instances.Count;
                _instances.Add(card, instance);
            }
            return instance;
        }

        // Capture authoritative order and gameplay state at the decision boundary. In
        // particular, the mulligan blacklist temporarily removes and reinserts cards
        // outside LogicCardMove, and client-facing deck snapshots are sorted by metadata.
        private object[] PrivateState() => Enumerable.Range(0, 2).Select(seat => new
        {
            seat,
            passed = _game.IsPlayersPass[seat],
            leaderAvailable = _game.IsPlayersLeader[seat],
            leader = _game.PlayersLeader[seat].Select(CheckpointCard).ToArray(),
            deck = _game.PlayersDeck[seat].Select(CheckpointCard).ToArray(),
            hand = _game.PlayersHandCard[seat].Select(CheckpointCard).ToArray(),
            rows = _game.PlayersPlace[seat].Select(row => row.Select(CheckpointCard).ToArray()).ToArray(),
            cemetery = _game.PlayersCemetery[seat].Select(CheckpointCard).ToArray(),
            stay = _game.PlayersStay[seat].Select(CheckpointCard).ToArray(),
            weather = _game.GameRowEffect[seat].Select(row => row.RowStatus).ToArray()
        }).ToArray();

        private object CheckpointCard(GameCard card)
        {
            var status = card.Status;
            return new
            {
                instance = Instance(card), status.CardId, status.Strength, status.HealthStatus,
                status.Armor, status.Countdown, status.IsCountdown, status.CrewCount, status.IsPremium,
                status.IsDoomed, status.Conceal, status.IsReveal, status.IsShield, status.IsSpying,
                status.IsResilience, status.IsLock, status.IsImmue, status.Group, status.Type,
                status.Faction, status.Categories, status.HideTags
            };
        }

        private object EventData(Event item)
        {
            var values = new Dictionary<string, object>();
            foreach (var property in item.GetType().GetProperties())
            {
                // GameCard contains a Game reference and executable effects. Never serialize
                // the object graph; preserve its identity and the current card status instead.
                object value = property.GetValue(item);
                if (value is GameCard card) values[property.Name] = PrivateCard(card);
                else if (value == null || value is string || value is CardLocation || value.GetType().IsValueType || value is Categorie[])
                    values[property.Name] = value;
            }
            return new { type = item.GetType().Name, values };
        }

        internal void RecordEvent(Event item) => Capture("event", null, () => EventData(item), () => PublicEvent(item));

        internal void RecordEventApplied(Event item) => Capture("eventApplied", null, () => EventData(item));

        private int[] Scores() => new[] { _game.GetPlayersPoint(0), _game.GetPlayersPoint(1) };

        private PublicEntry BoardEntry(PublicKind kind, int? seat = null) => new PublicEntry
        {
            Kind = kind,
            Seat = seat,
            Scores = Scores(),
            Board = Enumerable.Range(0, 2).Select(side => new PublicSide
            {
                Seat = side,
                HandCount = _game.PlayersHandCard[side].Count,
                Passed = _game.IsPlayersPass[side],
                Rows = _game.PlayersPlace[side].Select(row => row.Select(PublicCard.From).ToArray()).ToArray(),
                Weather = _game.GameRowEffect[side].Select(row => row.RowStatus).ToArray()
            }).ToArray()
        };

        private PublicEntry VisibleEvent(PublicKind kind, GameCard card, int? amount = null)
        {
            // A hand, deck or pending card can participate in effects that look just like
            // battlefield effects. Neither its ID nor the fact of a private effect is public.
            if (card == null || card.Status.Conceal || card.Status.IsCardBack ||
                !(card.Status.CardRow.IsOnPlace() || (card.Status.CardRow.IsInHand() && card.Status.IsReveal)))
                return null;
            return new PublicEntry { Kind = kind, Seat = card.PlayerIndex, Card = PublicCard.From(card, null), Amount = amount };
        }

        private PublicEntry BoardRemoval(PublicKind kind, GameCard card, CardLocation location, bool beforeRemoval)
        {
            if (location == null || !location.RowPosition.IsOnPlace()) return null;
            return new PublicEntry
            {
                Kind = kind,
                Seat = card.PlayerIndex,
                Location = new PublicLocation { Row = location.RowPosition, Index = location.CardIndex },
                // Preserve the visibility at the actual removal boundary. Cemetery repair
                // later clears concealment, so a later event cannot identify that old card.
                Card = beforeRemoval ? PublicCard.From(card, location.CardIndex) : null
            };
        }

        private PublicEntry CemeteryArrival(PublicKind kind, GameCard card)
        {
            // Both seats receive the cemetery. A private discard does not expose the
            // former hand/deck index or a concealed identity here.
            if (!card.Status.CardRow.IsInCemetery() || card.Status.IsConcealCard || card.Status.Conceal || card.Status.IsCardBack)
                return null;
            return new PublicEntry { Kind = kind, Seat = card.PlayerIndex, Card = new PublicCard { CardId = card.Status.CardId } };
        }

        private PublicEntry PublicEvent(Event item)
        {
            // This is the explicit allowlist of public rule events. Never pass a private
            // event's fields, a seat's operation arguments or a GameResult through this view.
            return item switch
            {
                BeforeRoundStart => BoardEntry(PublicKind.RoundStart),
                AfterTurnStart e => BoardEntry(PublicKind.TurnStart, e.PlayerIndex),
                AfterTurnOver e => BoardEntry(PublicKind.TurnEnd, e.PlayerIndex),
                AfterPlayerPass e => BoardEntry(PublicKind.Pass, e.PlayerIndex),
                AfterWeatherApply e => new PublicEntry { Kind = PublicKind.Weather, Seat = e.PlayerIndex, Weather = e.Type, Location = new PublicLocation { Row = e.Row } },
                BeforeSpecialPlay e when e.Target.Status.CardRow.IsOnStay() && !e.Target.Status.IsConcealCard &&
                    !e.Target.Status.Conceal && !e.Target.Status.IsCardBack => new PublicEntry
                    { Kind = PublicKind.SpecialPlay, Seat = e.Target.PlayerIndex, Card = new PublicCard { CardId = e.Target.Status.CardId } },
                AfterUnitPlay e => VisibleEvent(PublicKind.UnitPlay, e.PlayedCard),
                AfterUnitDown e => VisibleEvent(PublicKind.UnitDown, e.Target),
                BeforeCardToCemetery e => BoardRemoval(PublicKind.ToCemetery, e.Target, e.DeathLocation, true),
                AfterCardToCemetery e => CemeteryArrival(PublicKind.CemeteryArrival, e.Target),
                AfterCardDiscard e => CemeteryArrival(PublicKind.Discard, e.Target),
                AfterCardDeath e => BoardRemoval(PublicKind.Death, e.Target, e.DeathLocation, false),
                BeforeCardBanish e => BoardRemoval(PublicKind.Banish, e.Target, e.BanishLocation, true),
                AfterCardConsume e => VisibleEvent(PublicKind.Consume, e.Source),
                AfterCardHurt e => VisibleEvent(PublicKind.Damage, e.Target, e.Num),
                AfterCardBoost e => VisibleEvent(PublicKind.Boost, e.Target, e.Num),
                AfterCardHeal e => VisibleEvent(PublicKind.Heal, e.Target),
                AfterCardDrain e => VisibleEvent(PublicKind.Drain, e.Target, e.Num),
                AfterCardStrengthen e => VisibleEvent(PublicKind.Strengthen, e.Target, e.Num),
                AfterCardWeaken e => VisibleEvent(PublicKind.Weaken, e.Target, e.Num),
                AfterCardAddArmor e => VisibleEvent(PublicKind.AddArmor, e.Target, e.Num),
                AfterCardSubArmor e => VisibleEvent(PublicKind.SubArmor, e.Target, e.Num),
                AfterCardArmorBreak e => VisibleEvent(PublicKind.ArmorBreak, e.Target),
                AfterCardReset e => VisibleEvent(PublicKind.Reset, e.Target),
                AfterCardLock e => VisibleEvent(PublicKind.Lock, e.Target),
                AfterCardUnLock e => VisibleEvent(PublicKind.Unlock, e.Target),
                AfterCardTransform e => VisibleEvent(PublicKind.Transform, e.Target),
                AfterCardReveal e => VisibleEvent(PublicKind.Reveal, e.Target),
                AfterCardAmbush e => VisibleEvent(PublicKind.Ambush, e.Target),
                AfterCardMove e => VisibleEvent(PublicKind.Move, e.Target),
                AfterCardResurrect e => VisibleEvent(PublicKind.Resurrect, e.Target),
                AfterCardSpying e => VisibleEvent(PublicKind.Spying, e.Target),
                AfterCardUnSpying e => VisibleEvent(PublicKind.UnSpying, e.Target),
                AfterCardResilience e => VisibleEvent(PublicKind.Resilience, e.Target),
                AfterCardUnResilience e => VisibleEvent(PublicKind.UnResilience, e.Target),
                _ => null
            };
        }

        internal void Seal(GameResult result, int? forfeitWinner)
        {
            lock (_gate)
            {
                if (_sealed) return;
                int red = _game.RedCoin[0];
                FirstSeat = red;
                int? winner = result.RedPlayerGameResultStatus switch
                {
                    GameStatus.Win => red,
                    GameStatus.Lose => 1 - red,
                    _ => null
                };
                // Always retain a terminal result even after an unusually large process.
                _result = new Result
                {
                    Winner = winner,
                    Forfeit = forfeitWinner.HasValue,
                    Surrender = result.isSurrender,
                    ValidRounds = result.ValidCount,
                    Wins = _game.PlayersWinCount.ToArray(),
                    Scores = _game.PlayersRoundResult.Take(result.ValidCount).Select(scores => scores.ToArray()).ToArray()
                };
                Capture("finish", winner, () => _result, () => BoardEntry(PublicKind.Finish, winner));
                _sealed = true;
                _instances.Clear();
                _game = null;
            }
        }

        private Result _result;

        internal byte[] Compress()
        {
            lock (_gate)
            {
                if (!_sealed) throw new InvalidOperationException("AIS recording is still active.");
                using var compressed = new MemoryStream();
                using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, true))
                using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
                {
                    writer.Write("{\"version\":");
                    writer.Write(FormatVersion);
                    writer.Write(",\"initial\":");
                    writer.Write(_initial);
                    writer.Write(",\"truncated\":");
                    writer.Write(_privateTruncated ? "true" : "false");
                    writer.Write(",\"entries\":[");
                    WriteEntries(writer, _private);
                    writer.Write("],\"public\":");
                    // Board-visible timeline for internal analysis. Both sections are
                    // private and remain inside the same database-only gzip document.
                    writer.Write("{\"version\":");
                    writer.Write(FormatVersion);
                    writer.Write(",\"firstSeat\":");
                    writer.Write(Serialize(FirstSeat));
                    writer.Write(",\"opponent\":");
                    writer.Write(Serialize(_opponent));
                    writer.Write(",\"started\":");
                    writer.Write(Started ? "true" : "false");
                    writer.Write(",\"truncated\":");
                    writer.Write(_publicTruncated ? "true" : "false");
                    writer.Write(",\"result\":");
                    writer.Write(Serialize(_result));
                    writer.Write(",\"entries\":[");
                    WriteEntries(writer, _public);
                    writer.Write("]}}");
                }
                if (compressed.Length > MaxCompressedBytes)
                    throw new InvalidDataException("Compressed AIS process exceeds capacity.");
                return compressed.ToArray();
            }
        }

        private static void WriteEntries(StreamWriter writer, List<string> entries)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (i != 0) writer.Write(',');
                writer.Write(entries[i]);
            }
        }

        private enum PublicKind
        {
            Opening, RoundStart, TurnStart, TurnEnd, Pass, Play, PlayResult, RoundResult, Finish,
            Weather, SpecialPlay, UnitPlay, UnitDown, ToCemetery, CemeteryArrival, Discard, Death, Banish, Consume, Damage, Boost, Heal, Drain, Strengthen, Weaken, AddArmor, SubArmor,
            ArmorBreak, Reset, Lock, Unlock, Transform, Reveal, Ambush, Move, Resurrect, Spying, UnSpying,
            Resilience, UnResilience
        }

        private sealed class Opponent
        {
            public string PoolVersion { get; set; }
            public string AiId { get; set; }
            public string DisplayName { get; set; }
        }

        private sealed class Result
        {
            public int? Winner { get; set; }
            public bool Forfeit { get; set; }
            public bool Surrender { get; set; }
            public int ValidRounds { get; set; }
            public int[] Wins { get; set; }
            public int[][] Scores { get; set; }
        }

        private sealed class PublicEntry
        {
            public long Sequence { get; set; }
            public int Round { get; set; }
            public PublicKind Kind { get; set; }
            public int? Seat { get; set; }
            public PublicCard Card { get; set; }
            public PublicLocation Location { get; set; }
            public int? FromSeat { get; set; }
            public PublicLocation FromLocation { get; set; }
            public int? Amount { get; set; }
            public int[] Scores { get; set; }
            public int[] Wins { get; set; }
            public PublicSide[] Board { get; set; }
            public RowStatus? Weather { get; set; }
        }

        private sealed class PublicLocation
        {
            public RowPosition Row { get; set; }
            public int? Index { get; set; }
        }

        private sealed class PublicSide
        {
            public int Seat { get; set; }
            public int HandCount { get; set; }
            public bool Passed { get; set; }
            public PublicCard[][] Rows { get; set; }
            public RowStatus[] Weather { get; set; }
        }

        private sealed class PublicCard
        {
            public string CardId { get; set; }
            public int? Index { get; set; }
            public bool? FaceDown { get; set; }
            public int? Power { get; set; }
            public int? Strength { get; set; }
            public int? Armor { get; set; }
            public int? Countdown { get; set; }
            public bool? Shield { get; set; }
            public bool? Locked { get; set; }
            public bool? Spying { get; set; }
            public bool? Resilience { get; set; }

            public static PublicCard From(GameCard card, int index) => From(card, (int?)index);

            public static PublicCard From(GameCard card, int? index)
            {
                var status = card.Status;
                if (status.Conceal || status.IsCardBack) return new PublicCard { FaceDown = true, Index = index };
                return new PublicCard
                {
                    CardId = status.CardId,
                    Index = index,
                    Power = status.Strength + status.HealthStatus,
                    Strength = status.Strength,
                    Armor = status.Armor,
                    Countdown = status.IsCountdown ? status.Countdown : null,
                    Shield = status.IsShield,
                    Locked = status.IsLock,
                    Spying = status.IsSpying,
                    Resilience = status.IsResilience
                };
            }
        }
    }
}
