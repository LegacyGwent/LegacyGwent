using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Cynthia.Card.Server
{
    public sealed partial class AisArchive : BackgroundService
    {
        internal const int MaxReplayBytes = 12 * 1024 * 1024;
        // Each admitted recorder has its own finite retention limit. Slots cover live
        // challenges, queued settlements and the current write, so an admitted game
        // always has room to submit its result without waiting on the database.
        private const int MaxPendingMatches = 16;
        private readonly GwentDatabaseService _database;
        private readonly AisPool _pool;
        private readonly AisRosterCatalog _roster;
        private readonly AisOpponentSampler _opponents;
        private readonly ILogger<AisArchive> _logger;
        private readonly Channel<ArchiveWork> _pending = Channel.CreateBounded<ArchiveWork>(
            new BoundedChannelOptions(MaxPendingMatches)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        private readonly object _admissionGate = new object();
        private int _reservedCount;
        private bool _admissionClosed;

        public AisArchive(GwentDatabaseService database, AisPool pool, ILogger<AisArchive> logger,
            AisRosterCatalog roster)
        {
            _database = database;
            _pool = pool;
            _roster = roster;
            _logger = logger;
            if (pool != null) _opponents = new AisOpponentSampler(pool.PoolVersion, pool.Decks);
        }

        internal bool IsCurrentPool(string poolVersion) =>
            !string.IsNullOrWhiteSpace(poolVersion) && _pool.PoolVersion == poolVersion;

        internal bool IsCurrentAi(string poolVersion, string aiId) =>
            IsCurrentPool(poolVersion) && _pool.Decks.Any(deck => deck.AiId == aiId);

        internal AisDeck DrawOpponent() => _opponents.Draw(Random.Shared);

        internal MatchReservation TryReserveMatch()
        {
            lock (_admissionGate)
            {
                if (_admissionClosed || _reservedCount == MaxPendingMatches) return null;
                _reservedCount++;
                return new MatchReservation(this);
            }
        }

        internal bool Enqueue(MatchReservation reservation, string matchId, DateTime startedUtc, AisDeck ai,
            string playerUserName, string playerName, DeckModel playerDeck, GameResult result, AisRecorder recorder,
            int settlementRedSeat)
        {
            if (reservation == null || !reservation.Transfer(this)) return false;
            bool submitted = false;
            try
            {
                if (ai == null || !IsCurrentAi(ai.PoolVersion, ai.AiId)) return false;
                var record = CreateMatchDocument(matchId, startedUtc, ai, playerUserName, playerName,
                    playerDeck, result, settlementRedSeat, recorder?.Started == true);
                if (record == null)
                {
                    _logger.LogWarning("AIS match {MatchId} lacked a valid settlement and was not archived.", matchId);
                    return false;
                }
                // Only small, copied settlement metadata is serialized on the game thread.
                // The sealed recorder is compressed by the archive worker.
                var legacyResult = BsonSerializer.Deserialize<GameResult>(result.ToBsonDocument());
                submitted = _pending.Writer.TryWrite(new ArchiveWork(record, legacyResult, recorder, reservation));
                if (!submitted)
                    _logger.LogCritical("AIS reserved slot did not accept match {MatchId}.", matchId);
            }
            catch (Exception error)
            {
                _logger.LogError("Could not enqueue AIS match {MatchId}: {ErrorType}.", matchId, error.GetType().Name);
            }
            finally
            {
                if (!submitted) reservation.ReleaseTransferred();
            }
            return submitted;
        }

        private void ReleaseReservation()
        {
            lock (_admissionGate)
            {
                _reservedCount--;
                if (_admissionClosed && _reservedCount == 0) _pending.Writer.TryComplete();
            }
        }

        internal static BsonDocument CreateMatchDocument(string matchId, DateTime startedUtc, AisDeck ai,
            string playerUserName, string playerName, DeckModel playerDeck, GameResult result, int? firstSeat,
            bool counted)
        {
            var outcome = result == null ? null : GetAiOutcome(result.RedPlayerGameResultStatus, firstSeat);
            if (outcome == null || string.IsNullOrWhiteSpace(matchId) || matchId.Length > 128 ||
                string.IsNullOrWhiteSpace(playerUserName) || playerDeck == null ||
                result.Time == default || startedUtc == default) return null;

            return new BsonDocument
            {
                { "_id", ai.PoolVersion + ":" + matchId },
                { "poolVersion", ai.PoolVersion }, { "matchId", matchId },
                { "aiId", ai.AiId }, { "aiDisplayName", ai.DisplayName }, { "aiEnglishName", ai.EnglishName },
                { "aiFaction", ai.Faction }, { "aiRank", ai.Rank }, { "aiElo", ai.Elo }, { "aiStyle", ai.Style },
                { "aiLeaderId", ai.Leader }, { "aiDeck", new BsonArray(ai.Deck) },
                { "playerUserName", playerUserName }, { "playerName", playerName ?? "" },
                { "playerDeckName", playerDeck.Name ?? "" }, { "playerLeaderId", playerDeck.Leader ?? "" },
                { "playerDeck", new BsonArray(playerDeck.Deck ?? new List<string>()) },
                { "startedUtc", startedUtc.ToUniversalTime() }, { "finishedUtc", result.Time.ToUniversalTime() },
                { "firstSeat", firstSeat.Value }, { "outcome", outcome }, { "counted", counted },
                { "isSurrender", result.isSurrender }, { "validCount", result.ValidCount },
                { "redWinCount", result.RedWinCount }, { "blueWinCount", result.BlueWinCount },
                { "redScore", new BsonArray(result.RedScore ?? Array.Empty<int>()) },
                { "blueScore", new BsonArray(result.BlueScore ?? Array.Empty<int>()) },
                { "hasReplay", false }
            };
        }

        internal static string GetAiOutcome(GameStatus redStatus, int? firstSeat)
        {
            if (firstSeat != 0 && firstSeat != 1) return null;
            return redStatus switch
            {
                GameStatus.Win => firstSeat == 1 ? "AiWin" : "PlayerWin",
                GameStatus.Lose => firstSeat == 1 ? "PlayerWin" : "AiWin",
                GameStatus.Draw => "Draw",
                _ => null
            };
        }

        // Drain all accepted work on a normal host shutdown. The host's shutdown deadline
        // remains authoritative if MongoDB is unavailable.
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            int reserved;
            lock (_admissionGate)
            {
                _admissionClosed = true;
                reserved = _reservedCount;
                if (reserved == 0) _pending.Writer.TryComplete();
            }
            try
            {
                if (ExecuteTask != null && reserved != 0)
                    await ExecuteTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogError("AIS archive shutdown deadline reached with {Pending} live or pending matches.",
                    Volatile.Read(ref _reservedCount));
            }
            finally
            {
                await base.StopAsync(cancellationToken);
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            bool indexed = false;
            try
            {
                // Index initialization is also retried while idle; match acceptance does
                // not depend on an available MongoDB connection.
                while (!indexed)
                {
                    try
                    {
                        await EnsureIndexesAsync(stoppingToken);
                        indexed = true;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                    catch (Exception error)
                    {
                        _logger.LogError("AIS archive initialization failed ({ErrorType}); retrying in 5 seconds.",
                            error.GetType().Name);
                        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    }
                }

                // Only one compressor, at most MaxPendingMatches independent retry loops.
                // A single failing settlement must not strand later healthy rooms.
                using var recovery = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var recover = RecoverLegacyResultsAsync(recovery.Token);
                var refresh = RefreshOpponentsAsync(recovery.Token);
                var writes = new List<Task>(MaxPendingMatches);
                try
                {
                    await foreach (var work in _pending.Reader.ReadAllAsync(stoppingToken))
                    {
                        PrepareReplay(work);
                        writes.RemoveAll(task => task.IsCompletedSuccessfully);
                        writes.Add(PersistReservedAsync(work, stoppingToken));
                    }
                }
                finally
                {
                    recovery.Cancel();
                    writes.Add(recover);
                    writes.Add(refresh);
                    try { await Task.WhenAll(writes); }
                    catch (OperationCanceledException) when (recovery.IsCancellationRequested) { }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }

        private async Task RefreshOpponentsAsync(CancellationToken cancellationToken)
        {
            // Hydrate the current pool once and after any outage. While healthy, a
            // cheap heartbeat checks availability without rescanning match history.
            while (!cancellationToken.IsCancellationRequested)
            {
                var plan = _opponents.GetRefreshPlan();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var collection = _database.AisMatches.WithReadPreference(ReadPreference.Primary);
                    if (plan.Hydrate)
                    {
                        using var cursor = await collection.DistinctAsync<string>("aiId", _opponents.DefeatedFilter(),
                            cancellationToken: timeout.Token);
                        var defeated = await cursor.ToListAsync(timeout.Token);
                        _opponents.ApplyHydration(plan.Generation, defeated);
                    }
                    else
                    {
                        await collection.Database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1),
                            ReadPreference.Primary, timeout.Token);
                        _opponents.ConfirmHeartbeat(plan.Generation);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    _opponents.MarkUnavailable();
                    _logger.LogWarning("AIS opponent selection unavailable ({ErrorType}); using uniform draws until recovery.",
                        error.GetType().Name);
                }

                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }

        private async Task PersistReservedAsync(ArchiveWork work, CancellationToken stoppingToken)
        {
            try { await PersistWithRetryAsync(work, stoppingToken); }
            finally { work.Reservation.ReleaseTransferred(); }
        }

        private void PrepareReplay(ArchiveWork work)
        {
            if (work.Recorder == null) return;
            try
            {
                var compressed = work.Recorder.Compress();
                if (compressed == null || compressed.Length == 0 || compressed.Length > MaxReplayBytes)
                {
                    work.Document["replayOmission"] = "replayCapacity";
                    _logger.LogError("AIS replay exceeded capacity for match {MatchId}.", work.Document["matchId"].AsString);
                    return;
                }
                work.Document["replayGzip"] = new BsonBinaryData(compressed);
                work.Document["hasReplay"] = true;
            }
            catch (Exception error)
            {
                work.Document["replayOmission"] = "compressionFailed";
                _logger.LogError("AIS replay compression failed for match {MatchId}: {ErrorType}.",
                    work.Document["matchId"].AsString, error.GetType().Name);
            }
            finally
            {
                work.Recorder = null;
            }
        }

        private async Task PersistWithRetryAsync(ArchiveWork work, CancellationToken stoppingToken)
        {
            var document = work.Document;
            var key = document["_id"].AsString;
            var fields = new BsonDocument(document.Elements.Where(element => element.Name != "_id"));
            // Preserve the compatibility write in the same atomic document insertion.
            // These temporary fields are removed once the legacy result is acknowledged.
            fields["legacyPending"] = true;
            fields["legacyResult"] = work.LegacyResult.ToBsonDocument();
            var update = new BsonDocument("$setOnInsert", fields);
            BsonDocument persisted = null;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (persisted == null)
                    {
                        persisted = await _database.AisMatches.FindOneAndUpdateAsync(new BsonDocument("_id", key), update,
                            new FindOneAndUpdateOptions<BsonDocument>
                            {
                                IsUpsert = true,
                                ReturnDocument = ReturnDocument.After,
                                Projection = LegacyPendingProjection()
                            }, stoppingToken);
                        // The authoritative insert is acknowledged. Use the actual stored
                        // outcome before the second write, even if legacy recovery is pending.
                        _opponents.RecordPersisted(persisted);
                    }
                    // Read the persisted snapshot so a duplicate submission cannot replace
                    // the original legacy settlement with a different payload.
                    if (persisted.GetValue("legacyPending", false).AsBoolean)
                        await PublishLegacyResultAsync(persisted, stoppingToken);
                    return;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    if (persisted == null && (error is MongoConnectionException or TimeoutException))
                        _opponents.MarkUnavailable();
                    // Driver write errors may include rejected values from the private document.
                    _logger.LogError("AIS match {MatchId} write failed ({ErrorType}); retrying in 5 seconds.",
                        document["matchId"].AsString, error.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }

        private static ProjectionDefinition<BsonDocument> LegacyPendingProjection() =>
            Builders<BsonDocument>.Projection.Include("_id").Include("poolVersion").Include("matchId")
                .Include("aiId").Include("counted").Include("outcome")
                .Include("legacyPending").Include("legacyResult");

        private async Task RecoverLegacyResultsAsync(CancellationToken cancellationToken)
        {
            // The partial pending index covers this query even if the archive contains many
            // completed matches. A prior pool version may have been stopped between its
            // two writes; completing its own legacy match does not mix pool statistics.
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    bool failed = false;
                    using var pending = await _database.AisMatches.Find(new BsonDocument("legacyPending", true))
                        .Project(LegacyPendingProjection()).ToCursorAsync(cancellationToken);
                    while (await pending.MoveNextAsync(cancellationToken))
                    {
                        foreach (var item in pending.Current)
                        {
                            try { await PublishLegacyResultAsync(item, cancellationToken); }
                            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                            {
                                failed = true;
                                _logger.LogError("AIS summary recovery failed ({ErrorType}).", error.GetType().Name);
                            }
                        }
                    }
                    if (!failed) return;
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogError("AIS recovery scan failed ({ErrorType}).", error.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }

        private async Task PublishLegacyResultAsync(BsonDocument pending, CancellationToken cancellationToken)
        {
            var matchId = pending["matchId"].AsString;
            var key = pending["_id"].AsString;
            var result = BsonSerializer.Deserialize<GameResult>(pending["legacyResult"].AsBsonDocument);
            if (key != pending["poolVersion"].AsString + ":" + matchId || result.Id != matchId)
                throw new InvalidOperationException("AIS pending legacy result identity mismatch.");

            await _database.AisLegacyResults.ReplaceOneAsync(item => item.Id == matchId, result,
                new ReplaceOptions { IsUpsert = true }, cancellationToken);
            await _database.AisMatches.UpdateOneAsync(new BsonDocument("_id", key),
                Builders<BsonDocument>.Update.Unset("legacyPending").Unset("legacyResult"),
                cancellationToken: cancellationToken);
        }

        private Task EnsureIndexesAsync(CancellationToken cancellationToken)
        {
            var keys = Builders<BsonDocument>.IndexKeys;
            var indexes = new[]
            {
                new CreateIndexModel<BsonDocument>(keys.Ascending("poolVersion").Ascending("matchId"),
                    new CreateIndexOptions { Name = "pool_match", Unique = true }),
                new CreateIndexModel<BsonDocument>(keys.Ascending("poolVersion").Ascending("aiId")
                    .Descending("finishedUtc").Descending("matchId")
                    // Cover the leaderboard and history projections without fetching replay documents.
                    .Ascending("playerUserName").Ascending("playerName").Ascending("outcome").Ascending("counted")
                    .Ascending("startedUtc"), new CreateIndexOptions { Name = "pool_ai_summary" }),
                new CreateIndexModel<BsonDocument>(keys.Ascending("poolVersion").Ascending("playerUserName")
                    .Descending("finishedUtc"), new CreateIndexOptions { Name = "pool_player_history" }),
                new CreateIndexModel<BsonDocument>(keys.Ascending("legacyPending"), new CreateIndexOptions<BsonDocument>
                {
                    Name = "legacy_pending",
                    PartialFilterExpression = Builders<BsonDocument>.Filter.Eq("legacyPending", true)
                })
            };
            return _database.AisMatches.Indexes.CreateManyAsync(indexes, cancellationToken);
        }

        private sealed class ArchiveWork
        {
            public BsonDocument Document { get; }
            public GameResult LegacyResult { get; }
            public AisRecorder Recorder { get; set; }
            public MatchReservation Reservation { get; }

            public ArchiveWork(BsonDocument document, GameResult legacyResult, AisRecorder recorder,
                MatchReservation reservation)
            {
                Document = document;
                LegacyResult = legacyResult;
                Recorder = recorder;
                Reservation = reservation;
            }
        }

        internal sealed class MatchReservation : IDisposable
        {
            private readonly AisArchive _archive;
            private int _state;

            internal MatchReservation(AisArchive archive) => _archive = archive;

            internal bool Transfer(AisArchive archive) =>
                archive == _archive && Interlocked.CompareExchange(ref _state, 1, 0) == 0;

            internal void ReleaseTransferred()
            {
                if (Interlocked.CompareExchange(ref _state, 2, 1) == 1) _archive.ReleaseReservation();
            }

            public void Dispose()
            {
                if (Interlocked.CompareExchange(ref _state, 2, 0) == 0) _archive.ReleaseReservation();
            }
        }
    }
}
