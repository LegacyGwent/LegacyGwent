using System;
using System.Collections.Generic;

namespace Cynthia.Card.AI.Neural
{
    public enum DecisionKind { Mulligan, Turn, Row, Place, Menu }
    public enum PointerKind { Card, Row, Menu, Pass, EndMulligan, Confirm }

    public sealed class DecisionOption
    {
        public PointerKind Kind { get; }
        public CardLocation Location { get; }
        public int Index { get; }
        private DecisionOption(PointerKind kind, CardLocation location = null, int index = -1)
        {
            Kind = kind;
            Location = location;
            Index = index;
        }
        public static DecisionOption At(CardLocation location) => new DecisionOption(PointerKind.Card, location);
        public static DecisionOption Row(RowPosition row, int index = -1) =>
            new DecisionOption(PointerKind.Row, new CardLocation(row, index), index);
        public static DecisionOption Menu(int index) => new DecisionOption(PointerKind.Menu, null, index);
        public static DecisionOption Pass { get; } = new DecisionOption(PointerKind.Pass);
        public static DecisionOption EndMulligan { get; } = new DecisionOption(PointerKind.EndMulligan);
        public static DecisionOption Confirm { get; } = new DecisionOption(PointerKind.Confirm);
    }

    // All locations are relative to Seat. The sampler receives only PublicObservation.
    public sealed class Decision
    {
        public int Seat { get; set; }
        public DecisionKind Kind { get; set; }
        public bool First { get; set; }
        public bool IsBid { get; set; }
        public int Remaining { get; set; } = 1;
        public DecisionOption[] Options { get; set; } = Array.Empty<DecisionOption>();
        public DecisionOption[] Selected { get; set; } = Array.Empty<DecisionOption>();
        public MenuSelectCardInfo Menu { get; set; }
        public PlaceSelectCardsInfo PlaceInfo { get; set; }
        public CardLocation Source { get; set; }
        public IReadOnlyList<string> MulliganPool { get; set; } = Array.Empty<string>();
    }
}
