using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public sealed class AisRosterCatalogTests
    {
        [Fact]
        public void PackagedCatalogKeepsRetiredOpponentsAndActiveRosterSeparate()
        {
            var pool = new AisPool();
            var catalog = new AisRosterCatalog(pool);

            Assert.Equal("v2", catalog.CurrentVersion);
            Assert.Equal(new[] { "v2", "v1" }, catalog.Versions);
            Assert.True(catalog.TryGetEntries("v2", out var current));
            Assert.Equal(pool.Decks.Select(AisRosterEntry.FromDeck), current);
            Assert.True(catalog.TryGetEntries("v1", out var history));
            Assert.Equal(105, history.Count);
            Assert.Equal(21, history.Count(entry => entry.Faction == "Monsters"));
            Assert.Equal(20, history.Count(entry => entry.Faction == "Nilfgaard"));
            Assert.Equal(21, history.Count(entry => entry.Faction == "NorthernRealms"));
            Assert.Equal(21, history.Count(entry => entry.Faction == "ScoiaTael"));
            Assert.Equal(22, history.Count(entry => entry.Faction == "Skellige"));
            Assert.All(history, entry =>
            {
                Assert.Equal("v1", entry.PoolVersion);
                Assert.StartsWith("v1-", entry.AiId);
                Assert.EndsWith("号v1", entry.DisplayName);
                Assert.Equal(entry, catalog.Find("v1", entry.AiId));
                Assert.Null(catalog.Find("v2", entry.AiId));
            });
            Assert.Equal("群岛二十二号v1", catalog.Find("v1", "v1-sk-22").DisplayName);
            Assert.Null(catalog.Find("v1", "v2-sk-01"));
            Assert.False(catalog.TryGetEntries("v3", out var unknown));
            Assert.Empty(unknown);

            using var json = JsonDocument.Parse(File.ReadAllText(AisPool.Asset(Path.Combine("history", "v1.json"))));
            Assert.Equal(new[] { "poolVersion", "decks" }, json.RootElement.EnumerateObject().Select(property => property.Name));
            Assert.Equal(105, json.RootElement.GetProperty("decks").GetArrayLength());
            foreach (var entry in json.RootElement.GetProperty("decks").EnumerateArray())
            {
                Assert.Equal(new[] { "poolVersion", "aiId", "displayName", "englishName", "faction", "rank", "elo", "leader", "style" },
                    entry.EnumerateObject().Select(property => property.Name));
            }
        }

        [Fact]
        public void RetiredMetadataDoesNotNeedPlayableCardsAndRejectsPrivateDeckFields()
        {
            var pool = new AisPool();
            var entry = new AisRosterEntry("v1", "v1-mo-01", "旧 AI", "Old AI", "Monsters", 1, 1000,
                "retired-leader", "retired-style");
            var json = JsonSerializer.Serialize(new { PoolVersion = "v1", Decks = new[] { entry } }, JsonSerializerOptions.Web);
            var catalog = new AisRosterCatalog(pool, new[] { ("v1", json) });
            Assert.Equal(entry, catalog.Find("v1", "v1-mo-01"));

            string leakedDeck = json.Replace("\"style\":\"retired-style\"", "\"style\":\"retired-style\",\"deck\":[\"private-card\"]");
            Assert.Throws<JsonException>(() => new AisRosterCatalog(pool, new[] { ("v1", leakedDeck) }));
            Assert.Throws<InvalidDataException>(() => new AisRosterCatalog(pool, new[] { ("v3", json) }));
        }

        [Fact]
        public void FutureReleaseCanDisplayMultipleHistoricalVersions()
        {
            string activeJson = File.ReadAllText(AisPool.Asset("ai-deck-pool.json"));
            var active = new AisPool(activeJson);
            var future = new AisPool(activeJson.Replace("v2", "v3"));
            string oldV1 = File.ReadAllText(AisPool.Asset(Path.Combine("history", "v1.json")));
            string oldV2 = JsonSerializer.Serialize(new { PoolVersion = "v2", Decks = active.Decks.Select(AisRosterEntry.FromDeck) },
                JsonSerializerOptions.Web);

            var catalog = new AisRosterCatalog(future, new[] { ("v1", oldV1), ("v2", oldV2) });
            Assert.Equal(new[] { "v3", "v2", "v1" }, catalog.Versions);
            Assert.Equal("v3", catalog.Find("v3", "v3-mo-01").PoolVersion);
            Assert.Equal("v2", catalog.Find("v2", "v2-mo-01").PoolVersion);
            Assert.Equal("v1", catalog.Find("v1", "v1-mo-01").PoolVersion);
        }

        [Fact]
        public async Task QueriesRejectUnknownRosterScopesBeforeAccessingTheDatabase()
        {
            var pool = new AisPool();
            var catalog = new AisRosterCatalog(pool);
            using var archive = new AisArchive(null, pool, NullLogger<AisArchive>.Instance, catalog);

            Assert.Empty(await archive.GetStatsAsync("v3"));
            Assert.Empty(await archive.GetStatsAsync(null));
            Assert.Empty(await archive.GetMatchesAsync("v1", "v2-sk-01"));
            Assert.Empty(await archive.GetMatchesAsync("v2", "v1-sk-01"));
            Assert.Empty(await archive.GetMatchesAsync("v1", "v1-unknown"));
            Assert.False(archive.IsCurrentAi("v1", "v1-sk-01"));
            Assert.True(archive.IsCurrentAi("v2", "v2-sk-01"));
        }
    }
}
