using System;
using System.Globalization;

namespace Cynthia.Card.AI.Neural
{
    public static class NeuralActionPolicy
    {
        public const int MinBid = 0, MaxBid = 12;

        public static int Bid(Decision d, int optionIndex) =>
            int.Parse(d.Menu.SelectList[d.Options[optionIndex].Index].Name, CultureInfo.InvariantCulture);

        public static int BidOption(Decision d, int value)
        {
            for (int i = 0; i < d.Options.Length; i++)
                if (d.Options[i].Kind == PointerKind.Menu && Bid(d, i) == value) return i;
            return -1;
        }

        // Restrict the existing legal mask without changing pointer order.
        public static bool Apply(PublicObservation obs, Decision d, bool guardMatchPoint)
        {
            bool Legal(int i) => obs.Actions[i * PublicObservation.ActionWidth + PublicObservation.ActionMask] == 1;
            void Mask(int i) => obs.Actions[i * PublicObservation.ActionWidth + PublicObservation.ActionMask] = 0;
            bool AllowedBid(int i)
            {
                int option = obs.ToOption(i);
                if (d.Options[option].Kind != PointerKind.Menu) return false;
                int value = Bid(d, option);
                return value >= MinBid && value <= MaxBid;
            }

            if (d.IsBid)
            {
                // The opening menu always contains the entire bid range. Preserve the
                // input mask if a restricted menu cannot supply a bid in that range.
                bool hasAllowed = false;
                for (int i = 0; i < obs.Choices; i++)
                    if (Legal(i) && AllowedBid(i)) { hasAllowed = true; break; }
                if (hasAllowed)
                    for (int i = 0; i < obs.Choices; i++)
                        if (Legal(i) && !AllowedBid(i)) Mask(i);
                return false;
            }

            // PublicEncoder global token: enemy round wins at 7, own lead at 42.
            if (!guardMatchPoint || d.Kind != DecisionKind.Turn || obs.Entities[7] != 1 || obs.Entities[42] != 0)
                return false;

            bool canPlay = false;
            for (int i = 0; i < obs.Choices; i++)
                if (Legal(i) && d.Options[obs.ToOption(i)].Kind == PointerKind.Card) { canPlay = true; break; }
            if (!canPlay) return false;

            bool guarded = false;
            for (int i = 0; i < obs.Choices; i++)
                if (Legal(i) && d.Options[obs.ToOption(i)].Kind == PointerKind.Pass)
                {
                    Mask(i);
                    guarded = true;
                }
            return guarded;
        }
    }
}
