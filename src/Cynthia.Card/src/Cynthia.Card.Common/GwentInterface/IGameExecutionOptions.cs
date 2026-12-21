using System.Linq;

namespace Cynthia.Card
{
    public static class SimulationPlacement
    {
        // A null random location is a normal shortfall only if no row can receive a card.
        // A missing destination on a playable board still signals a caller error.
        public static bool NoSpace(IGwentServerGame game, int seat, string sourceId)
        {
            if (game is IGameExecutionOptions { HeadlessFastMode: true } simulation &&
                game.PlayersPlace[seat].All(row => row.Count >= game.RowMaxCount))
            {
                simulation.RecordUnfulfilledEffect(sourceId);
                return true;
            }
            return false;
        }
    }

    // Optional server capability. Legacy games and the client contract stay unchanged.
    public interface IGameExecutionOptions
    {
        bool HeadlessFastMode { get; }
        void RecordUnfulfilledEffect(string sourceId);
    }
}
