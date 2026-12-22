using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cynthia.Card.Server.Pages;
using Cynthia.Card.Server.Services;
using Xunit;

namespace Cynthia.Card.Server.Tests
{
    public class AisPageTests
    {
        private static AisRosterEntry Deck(string id, int rank = 1, string faction = "Skellige", string version = "v1") =>
            new AisRosterEntry(version, id, id, id, faction, rank, 1000, "leader", "style");

        [Theory]
        [InlineData("v1", "v2")]
        [InlineData("v2", "v1")]
        public void EmptyArchiveStillShowsEverySelectedOpponentWithZeroMatches(string version, string otherVersion)
        {
            var decks = Enumerable.Range(1, 105).Select(number => Deck($"{version}-{number}", number, version: version))
                .Append(Deck($"{otherVersion}-1", version: otherVersion));
            var rows = AisBoard.CreateRows(version, decks, Array.Empty<AisAiStats>());

            Assert.Equal(105, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.NotNull(row.Stats);
                Assert.Equal(0L, row.Matches);
                Assert.Null(row.WinRate);
                Assert.False(row.IsConquered);
                Assert.Equal("AisUnplayed", AisBoard.StatusKey(row));
            });
            Assert.DoesNotContain(rows, row => row.Deck.PoolVersion == otherVersion);
        }

        [Fact]
        public void BoardRowsApplyOnlyStatisticsForSelectedRosterEntries()
        {
            var decks = new[] { Deck("v1-sk-01"), Deck("v2-sk-01", version: "v2") };
            var stats = new[] {
                new AisAiStats { AiId = "v1-sk-01", Losses = 2, PlayerNames = new[] { "historical-player" } },
                new AisAiStats { AiId = "v2-sk-01", Wins = 4, PlayerNames = new[] { "current-player" } }
            };
            var archive = Assert.Single(AisBoard.CreateRows("v1", decks, stats));
            var active = Assert.Single(AisBoard.CreateRows("v2", decks, stats));
            Assert.True(archive.IsConquered);
            Assert.Equal(2L, archive.Matches);
            Assert.False(active.IsConquered);
            Assert.Equal(4L, active.Matches);
            Assert.Empty(AisBoard.Filter(new[] { archive }, "", "", "current-player", "number"));
            Assert.Empty(AisBoard.Filter(new[] { active }, "", "", "historical-player", "number"));
        }

        [Fact]
        public void ArchiveFailureLeavesStatisticsUnknownInsteadOfCountingZeroMatches()
        {
            var rows = AisBoard.CreateRows("v1", new[] { Deck("v1-sk-01") }, null);

            Assert.Null(Assert.Single(rows).Matches);
            Assert.Equal("DataUnavailableTitle", AisBoard.StatusKey(rows[0]));
            Assert.Empty(AisBoard.Filter(rows, "", "unplayed", "", "number"));
            Assert.Empty(AisBoard.Filter(rows, "", "unconquered", "", "number"));
        }

        private static IReadOnlyList<AisBoardRow> SampleRows()
        {
            var decks = new[]
            {
                Deck("sk-01"),
                Deck("sk-02", 2),
                Deck("mo-01", 1, "Monsters"),
                Deck("ng-01", 1, "Nilfgaard")
            };
            var stats = new[]
            {
                new AisAiStats { AiId = "sk-01", Wins = 3, Draws = 1, Losses = 2, PlayerNames = new[] { "Freyja", "Berserker" } },
                new AisAiStats { AiId = "sk-02", Wins = 1, Draws = 1, PlayerNames = new[] { "Freyja" } },
                new AisAiStats { AiId = "mo-01", Wins = 1, Losses = 3, PlayerNames = new[] { "Dandelion" } },
                new AisAiStats { AiId = "ng-01", PlayerNames = new[] { "UnstartedPlayer" } }
            };
            return AisBoard.CreateRows("v1", decks, stats);
        }

        [Fact]
        public void FiltersCombineFactionConquestAndAllParticipantNicknames()
        {
            var rows = SampleRows();

            Assert.Equal("sk-01", Assert.Single(AisBoard.Filter(rows, "Skellige", "conquered", " berserK ", "number")).Deck.AiId);
            Assert.Equal("sk-02", Assert.Single(AisBoard.Filter(rows, "Skellige", "unconquered", "Freyja", "number")).Deck.AiId);
            Assert.Equal("ng-01", Assert.Single(AisBoard.Filter(rows, "", "unplayed", "", "number")).Deck.AiId);
            Assert.Equal("ng-01", Assert.Single(AisBoard.Filter(rows, "", "unplayed", "UnstartedPlayer", "number")).Deck.AiId);
            Assert.Equal(2, AisBoard.Filter(rows, "", "unconquered", "", "number").Count);
            Assert.Empty(AisBoard.Filter(rows, "Monsters", "", "Fred", "number"));
        }

        [Theory]
        [InlineData("rate-desc", "sk-01,sk-02,mo-01,ng-01")]
        [InlineData("rate-asc", "mo-01,sk-01,sk-02,ng-01")]
        [InlineData("matches-desc", "sk-01,mo-01,sk-02,ng-01")]
        [InlineData("matches-asc", "ng-01,sk-02,mo-01,sk-01")]
        [InlineData("number", "mo-01,ng-01,sk-01,sk-02")]
        [InlineData("number-desc", "sk-02,mo-01,ng-01,sk-01")]
        public void SortingIsDeterministicAndUnplayedHasNoWinRate(string sort, string expected)
        {
            var rows = SampleRows();
            Assert.Equal(0.5, rows[0].WinRate);
            Assert.Null(rows[3].WinRate);
            Assert.Equal(expected, string.Join(",", AisBoard.Filter(rows, "", "", "", sort).Select(row => row.Deck.AiId)));
        }

        [Fact]
        public void LinksUseVersionAndEscapePathSegments()
        {
            Assert.Equal("ais/v1", AisBoard.BoardLink("v1"));
            Assert.Equal("ais/v2", AisBoard.BoardLink("v2"));
            Assert.Equal("ais/v2/v2-sk-01", AisBoard.HistoryLink(Deck("v2-sk-01", version: "v2")));
            Assert.Equal("ais/v1/v1-sk-01", AisBoard.HistoryLink(Deck("v1-sk-01")));
        }

        [Theory]
        [InlineData("zh-CN", "已退役", "当前版本 v2")]
        [InlineData("en-US", "retired", "active version v2")]
        public void ActiveAndArchiveNoticesAreLocalized(string culture, string retired, string currentVersion)
        {
            var original = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = new CultureInfo(culture);
                var text = new SiteTextService();
                Assert.Contains("5:1", text["AisActiveWeight"]);
                var notice = text.Format("AisArchiveNotice", "v2");
                Assert.Contains(retired, notice);
                Assert.Contains(currentVersion, notice);
            }
            finally
            {
                CultureInfo.CurrentUICulture = original;
            }
        }
    }
}
