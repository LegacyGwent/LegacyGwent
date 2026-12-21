using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Alsein.Extensions;

namespace Cynthia.Card
{
    [CardEffectId("34025")]//帝国魔像
    public class ImperialGolem : CardEffect, IHandlesEvent<AfterCardReveal>
    {//每当己方揭示1张对方手牌，便从牌组召唤1张同名牌。
        public ImperialGolem(GameCard card) : base(card) { }
        // Keep the live rule (last revealed target), but never share it between simulations.
        private sealed class LastReveal { public GameCard Target; }
        private static readonly LastReveal Live = new LastReveal();
        private static readonly ConditionalWeakTable<IGwentServerGame, LastReveal> Simulations =
            new ConditionalWeakTable<IGwentServerGame, LastReveal>();

        public async Task HandleEvent(AfterCardReveal @event)
        {
            var last = Game is IGameExecutionOptions { HeadlessFastMode: true }
                ? Simulations.GetOrCreateValue(Game) : Live;
            if (Card.Status.CardRow != RowPosition.MyDeck || last.Target == @event.Target || @event.Target.PlayerIndex == Card.PlayerIndex || @event.Source == null || @event.Source.PlayerIndex != Card.PlayerIndex) return;
            last.Target = @event.Target;
            await Card.Effect.Summon(Game.GetRandomCanPlayLocation(Card.PlayerIndex, true), @event.Target);//(Game.GetRandomCanPlayLocation(Card.PlayerIndex));
        }
    }
}