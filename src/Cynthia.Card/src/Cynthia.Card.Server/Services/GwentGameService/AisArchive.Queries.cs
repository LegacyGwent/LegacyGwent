using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Cynthia.Card.Server
{
    public sealed partial class AisArchive
    {
        public async Task<IReadOnlyList<AisAiStats>> GetStatsAsync(string poolVersion,
            CancellationToken cancellationToken = default)
        {
            if (!_roster.TryGetEntries(poolVersion, out var entries)) return Array.Empty<AisAiStats>();

            var rows = await _database.AisMatches.Aggregate<BsonDocument>(
                StatsPipeline(poolVersion, entries.Select(entry => entry.AiId)),
                new AggregateOptions { AllowDiskUse = true }).ToListAsync(cancellationToken);
            return SummarizeParticipants(rows);
        }

        internal static BsonDocument[] StatsPipeline(string poolVersion, IEnumerable<string> aiIds)
        {
            return new[]
            {
                new BsonDocument("$match", new BsonDocument
                {
                    { "poolVersion", poolVersion }, { "aiId", new BsonDocument("$in", new BsonArray(aiIds)) }
                }),
                // Project only fields needed for statistics before sorting or grouping.
                new BsonDocument("$project", new BsonDocument
                {
                    { "_id", 0 }, { "aiId", 1 }, { "playerUserName", 1 }, { "playerName", 1 },
                    { "outcome", 1 }, { "counted", 1 }, { "finishedUtc", 1 }, { "matchId", 1 }
                }),
                new BsonDocument("$sort", new BsonDocument { { "finishedUtc", -1 }, { "matchId", -1 } }),
                new BsonDocument("$group", new BsonDocument
                {
                    { "_id", new BsonDocument { { "aiId", "$aiId" }, { "playerUserName", "$playerUserName" } } },
                    { "playerName", new BsonDocument("$first", "$playerName") },
                    { "latestEndedUtc", new BsonDocument("$first", "$finishedUtc") },
                    { "latestMatchId", new BsonDocument("$first", "$matchId") },
                    { "wins", CountOutcome("AiWin") }, { "draws", CountOutcome("Draw") },
                    { "losses", CountOutcome("PlayerWin") },
                    { "firstKillUtc", new BsonDocument("$min", new BsonDocument("$cond", new BsonArray
                        { IsOutcome("PlayerWin"), "$finishedUtc", new BsonDateTime(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)) })) }
                })
            };
        }

        private static BsonDocument IsOutcome(string outcome) =>
            new BsonDocument("$and", new BsonArray
            {
                new BsonDocument("$eq", new BsonArray { "$counted", true }),
                new BsonDocument("$eq", new BsonArray { "$outcome", outcome })
            });

        private static BsonDocument CountOutcome(string outcome) =>
            new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray { IsOutcome(outcome), 1, 0 }));

        // Each MongoDB aggregate row represents an AI/account pair. Resolve the most
        // recent nickname across the requested pool, including unsuccessful matches.
        internal static IReadOnlyList<AisAiStats> SummarizeParticipants(IEnumerable<BsonDocument> rows)
        {
            var participants = rows.Select(row => new
            {
                AiId = row["_id"]["aiId"].AsString,
                UserName = row["_id"]["playerUserName"].AsString,
                PlayerName = row["playerName"].AsString,
                LatestEndedUtc = row["latestEndedUtc"].AsBsonDateTime.ToUniversalTime(),
                LatestMatchId = row["latestMatchId"].AsString,
                Wins = row["wins"].ToInt64(), Draws = row["draws"].ToInt64(), Losses = row["losses"].ToInt64(),
                FirstKillUtc = row["firstKillUtc"].AsBsonDateTime.ToUniversalTime()
            }).ToList();

            var latestNames = participants.GroupBy(row => row.UserName, StringComparer.Ordinal).ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(row => row.LatestEndedUtc)
                    .ThenByDescending(row => row.LatestMatchId, StringComparer.Ordinal).First().PlayerName,
                StringComparer.Ordinal);

            return participants.GroupBy(row => row.AiId, StringComparer.Ordinal).Select(ai => new AisAiStats
            {
                AiId = ai.Key,
                Wins = ai.Sum(row => row.Wins),
                Draws = ai.Sum(row => row.Draws),
                Losses = ai.Sum(row => row.Losses),
                PlayerNames = ai.Select(row => latestNames[row.UserName]).OrderBy(name => name, StringComparer.Ordinal).ToArray(),
                Defeaters = ai.Where(row => row.Losses > 0).OrderBy(row => row.FirstKillUtc)
                    .ThenBy(row => row.UserName, StringComparer.Ordinal).Select((row, index) => new AisDefeater
                    {
                        PlayerName = latestNames[row.UserName],
                        IsFirstDefeater = index == 0,
                        FirstKillUtc = row.FirstKillUtc,
                        Wins = row.Losses
                    }).ToArray()
            }).OrderBy(stats => stats.AiId, StringComparer.Ordinal).ToArray();
        }

        public async Task<IReadOnlyList<AisMatchSummary>> GetMatchesAsync(string poolVersion, string aiId,
            int skip = 0, int limit = 25, CancellationToken cancellationToken = default)
        {
            if (_roster.Find(poolVersion, aiId) == null) return Array.Empty<AisMatchSummary>();
            var filter = Builders<BsonDocument>.Filter.Eq("poolVersion", poolVersion) &
                         Builders<BsonDocument>.Filter.Eq("aiId", aiId);
            var sort = Builders<BsonDocument>.Sort.Descending("finishedUtc").Descending("matchId");
            var projection = Builders<BsonDocument>.Projection.Exclude("_id").Include("matchId").Include("playerName")
                .Include("outcome").Include("startedUtc").Include("finishedUtc").Include("counted");
            var documents = await _database.AisMatches.Find(filter).Sort(sort).Skip(Math.Max(0, skip))
                .Limit(Math.Clamp(limit, 1, 100)).Project(projection).ToListAsync(cancellationToken);

            return documents.Select(document => new AisMatchSummary
            {
                MatchId = document["matchId"].AsString,
                PlayerName = document["playerName"].AsString,
                AiOutcome = document["outcome"].AsString switch
                {
                    "AiWin" => "win",
                    "PlayerWin" => "loss",
                    "Draw" => "draw",
                    _ => throw new InvalidOperationException("Unknown AIS outcome.")
                },
                StartedUtc = document["startedUtc"].AsBsonDateTime.ToUniversalTime(),
                EndedUtc = document["finishedUtc"].AsBsonDateTime.ToUniversalTime(),
                Counted = document.GetValue("counted", false).AsBoolean
            }).ToArray();
        }
    }
}
