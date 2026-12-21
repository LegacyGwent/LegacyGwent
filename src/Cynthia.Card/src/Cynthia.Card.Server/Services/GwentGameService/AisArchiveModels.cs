using System;
using System.Collections.Generic;

namespace Cynthia.Card.Server
{
    public sealed class AisAiStats
    {
        public string AiId { get; init; }
        public long Wins { get; init; }
        public long Draws { get; init; }
        public long Losses { get; init; }
        public IReadOnlyList<AisDefeater> Defeaters { get; init; } = Array.Empty<AisDefeater>();
        public IReadOnlyList<string> PlayerNames { get; init; } = Array.Empty<string>();
    }

    public sealed class AisDefeater
    {
        public string PlayerName { get; init; }
        public bool IsFirstDefeater { get; init; }
        public DateTime FirstKillUtc { get; init; }
        public long Wins { get; init; }
    }

    public sealed class AisMatchSummary
    {
        public string MatchId { get; init; }
        public string PlayerName { get; init; }
        public string AiOutcome { get; init; }
        public DateTime StartedUtc { get; init; }
        public DateTime EndedUtc { get; init; }
        public bool Counted { get; init; }
    }
}
