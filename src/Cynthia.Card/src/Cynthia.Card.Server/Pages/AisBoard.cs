using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cynthia.Card.Server.Services;
using Cynthia.Card.Server.Services.GwentGameService;

namespace Cynthia.Card.Server.Pages
{
    public sealed record AisBoardRow(AisRosterEntry Deck, AisAiStats Stats)
    {
        public long? Matches => Stats == null ? null : Stats.Wins + Stats.Draws + Stats.Losses;

        public double? WinRate => Matches > 0 ? (double)Stats.Wins / Matches.Value : null;

        public bool IsConquered => Stats?.Losses > 0;
    }

    public static class AisBoard
    {
        public static IReadOnlyList<AisBoardRow> CreateRows(
            string poolVersion,
            IEnumerable<AisRosterEntry> decks,
            IEnumerable<AisAiStats> stats)
        {
            var statsById = stats?.ToDictionary(item => item.AiId, StringComparer.Ordinal);
            return decks
                .Where(deck => string.Equals(deck.PoolVersion, poolVersion, StringComparison.Ordinal))
                .Select(deck => new AisBoardRow(deck, statsById == null
                    ? null
                    : statsById.GetValueOrDefault(deck.AiId) ?? new AisAiStats { AiId = deck.AiId }))
                .ToArray();
        }

        public static IReadOnlyList<AisBoardRow> Filter(
            IEnumerable<AisBoardRow> rows,
            string faction,
            string status,
            string playerName,
            string sort)
        {
            if (!string.IsNullOrEmpty(faction))
            {
                rows = rows.Where(row => string.Equals(row.Deck.Faction, faction, StringComparison.Ordinal));
            }

            rows = status switch
            {
                "conquered" => rows.Where(row => row.IsConquered),
                "unconquered" => rows.Where(row => row.Stats != null && !row.IsConquered),
                "unplayed" => rows.Where(row => row.Matches == 0),
                _ => rows
            };

            if (!string.IsNullOrWhiteSpace(playerName))
            {
                var query = playerName.Trim();
                rows = rows.Where(row => row.Stats?.PlayerNames.Any(name =>
                    name != null && name.Contains(query, StringComparison.OrdinalIgnoreCase)) == true);
            }

            var ordered = sort switch
            {
                "number-desc" => rows.OrderByDescending(row => row.Deck.Rank),
                "rate-desc" => rows.OrderBy(row => row.WinRate == null).ThenByDescending(row => row.WinRate),
                "rate-asc" => rows.OrderBy(row => row.WinRate == null).ThenBy(row => row.WinRate),
                "matches-desc" => rows.OrderBy(row => row.Matches == null).ThenByDescending(row => row.Matches),
                "matches-asc" => rows.OrderBy(row => row.Matches == null).ThenBy(row => row.Matches),
                _ => rows.OrderBy(row => row.Deck.Rank)
            };

            return ordered.ThenBy(row => row.Deck.Rank)
                .ThenBy(row => row.Deck.Faction, StringComparer.Ordinal)
                .ThenBy(row => row.Deck.AiId, StringComparer.Ordinal)
                .ToArray();
        }

        public static string DisplayName(AisRosterEntry deck, SiteTextService text) =>
            text.IsEnglish ? deck.EnglishName : deck.DisplayName;

        public static string LeaderName(AisRosterEntry deck, SiteTextService text, GwentLocalizationService localization) =>
            localization.GetCardName(text.IsEnglish ? "en" : "cn", deck.Leader)
            ?? (GwentMap.CardMap.TryGetValue(deck.Leader, out var leader) ? leader.Name : text["UnknownLeader"]);

        public static string FactionEmblem(string faction) => faction switch
        {
            "Monsters" => "img/factions/monsters.png",
            "Nilfgaard" => "img/factions/nilfgaard.png",
            "NorthernRealms" => "img/factions/northern-realms.png",
            "ScoiaTael" => "img/factions/scoiatael.png",
            "Skellige" => "img/factions/skellige.png",
            _ => null
        };

        public static string StatusKey(AisBoardRow row) => row.Stats == null ? "DataUnavailableTitle"
            : row.IsConquered ? "AisConquered"
            : row.Matches == 0 ? "AisUnplayed"
            : "AisUnconquered";

        public static string StatusClass(AisBoardRow row) => row.IsConquered ? "is-conquered" : "";

        public static string FormatTime(DateTime time) => time.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

        public static string BoardLink(string poolVersion) => $"ais/{Uri.EscapeDataString(poolVersion)}";

        public static string HistoryLink(AisRosterEntry deck) => $"{BoardLink(deck.PoolVersion)}/{Uri.EscapeDataString(deck.AiId)}";
    }
}
