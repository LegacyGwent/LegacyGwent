using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cynthia.Card.AI;

namespace Cynthia.Card.Server
{
    // These are the same typed requests the collector builds. The online adapter
    // still replies through the ordinary operation tube (including replay capture).
    internal interface IAisChoices
    {
        int Mulligan();
        RoundInfo Turn();
        CardLocation Play(CardLocation card);
        RowPosition Row(CardLocation source, IList<RowPosition> rows);
        IList<int> Menu(MenuSelectCardInfo info);
        IList<CardLocation> Place(PlaceSelectCardsInfo info);
    }

    public sealed class NeuralAIPlayer : AIPlayer
    {
        public AisDeck Identity { get; }
        internal NeuralInferenceService Inference { get; }
        internal IAisChoices Choices { private get; set; }

        public NeuralAIPlayer(AisDeck identity, NeuralInferenceService inference)
        {
            Identity = identity;
            Inference = inference;
            SetDeckAndName();
        }

        public override void SetDeckAndName()
        {
            // AIPlayer calls this virtual method once before constructor injection.
            if (Identity == null) return;
            PlayerName = Identity.DisplayName;
            Deck = Identity.Create();
        }

        public override Task HandleServerOperation(Operation<ServerOperationType> operation)
        {
            // The shared encoder creates an authoritative public snapshot per decision.
            // A second mutable copy of the client animation state is unnecessary.
            return operation.OperationType is ServerOperationType.GetMulliganInfo or ServerOperationType.GetDragOrPass
                or ServerOperationType.PlayCard or ServerOperationType.SelectRow or ServerOperationType.SelectMenuCards
                or ServerOperationType.SelectPlaceCards ? base.HandleServerOperation(operation) : Task.CompletedTask;
        }

        public override void GetMulliganInfo(Action<Operation<UserOperationType>> send) =>
            send(Operation.Create(UserOperationType.MulliganInfo, Choices.Mulligan()));
        public override void GetPlayerDrag(Action<Operation<UserOperationType>> send) =>
            send(Operation.Create(UserOperationType.RoundOperate, Choices.Turn()));
        public override void PlayCard(CardLocation card, Action<Operation<UserOperationType>> send) =>
            send(Operation.Create(UserOperationType.PlayCardInfo, Choices.Play(card)));
        public override void SelectRow(CardLocation source, IList<RowPosition> rows, Action<Operation<UserOperationType>> send) =>
            send(Operation.Create(UserOperationType.SelectRowInfo, Choices.Row(source, rows)));
        public override void SelectMenuCards(MenuSelectCardInfo info, Action<Operation<UserOperationType>> send) =>
            send(Operation.Create(UserOperationType.SelectMenuCardsInfo, Choices.Menu(info)));
        public override void SelectPlaceCards(PlaceSelectCardsInfo info, Action<Operation<UserOperationType>> send) =>
            send(Operation.Create(UserOperationType.SelectPlaceCardsInfo, Choices.Place(info)));
    }
}
