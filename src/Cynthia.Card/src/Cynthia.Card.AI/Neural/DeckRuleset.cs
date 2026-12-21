using System;

namespace Cynthia.Card.AI.Neural
{
    public sealed class DeckRuleset
    {
        public static DeckRuleset Standard { get; } = new DeckRuleset(
            "standard", 25, 40, 4, 6, 1, 1, 3, false, GwentDeck.IsBasicDeck);

        public string Id { get; }
        public int MinSize { get; }
        public int MaxSize { get; }
        public int Gold { get; }
        public int Silver { get; }
        public int GoldCopies { get; }
        public int SilverCopies { get; }
        public int CopperCopies { get; }
        public bool CrossFaction { get; }
        private readonly Func<DeckModel, bool> _validate;

        private DeckRuleset(string id, int minSize, int maxSize, int gold, int silver, int goldCopies,
            int silverCopies, int copperCopies, bool crossFaction, Func<DeckModel, bool> validate)
        {
            Id = id;
            MinSize = minSize;
            MaxSize = maxSize;
            Gold = gold;
            Silver = silver;
            GoldCopies = goldCopies;
            SilverCopies = silverCopies;
            CopperCopies = copperCopies;
            CrossFaction = crossFaction;
            _validate = validate;
        }

        public bool Accepts(DeckModel deck) => _validate(deck);
    }
}
