namespace Cynthia.Card
{
    // Optional server capability. Legacy games and the client contract stay unchanged.
    public interface IGameExecutionOptions
    {
        bool HeadlessFastMode { get; }
        void RecordUnfulfilledEffect(string sourceId);
    }
}
