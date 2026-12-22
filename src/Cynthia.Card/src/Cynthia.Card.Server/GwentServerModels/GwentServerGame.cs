using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alsein.Extensions;
using Alsein.Extensions.Extensions;
using Cynthia.Card.AI;
using Cynthia.Card.AI.Neural;
using Cynthia.Card.Common.GwentGame;

namespace Cynthia.Card.Server
{
    public partial class GwentServerGame : IGwentServerGame, IGameExecutionOptions
    {
        public Action<GameResult> GameResultEvent { get; set; }
        internal AisRecorder AisRecorder { get; set; }
        public Action<int, string, DateTimeOffset> RoundWon { get; set; }
        private readonly string dailyMatchId;
        private static bool UsesPremium(Player player, string cardId) => player is AIPlayer || player.PremiumCards.Contains(cardId);
        public GameResult TempGameResult { get; set; } = new GameResult();
        public int[] RedCoin { get; private set; } = new int[3];
        public Pipeline OperactionList { get; private set; } = new Pipeline();
        private readonly GwentCardDataService _gwentCardTypeService;
        public int _randomSeed;
        public Random RNG { get; private set; }
        public int RowMaxCount { get; set; } = GwentGlobalSetting.RowMaxCount;
        public int balancePoint { get; set; }
        public bool isSpecialGame { get; set; }
        public IList<(int PlayerIndex, GameCard CardId)> HistoryList { get; set; } = new List<(int, GameCard)>();
        public GameDeck[] PlayerBaseDeck { get; set; } = new GameDeck[2];
        public Player[] Players { get; set; } = new Player[2]; //玩家数据传输/
        public bool[] IsPlayersLeader { get; set; } = { true, true };//玩家领袖是否可用/
        public IList<GameCard>[] PlayersLeader { get; set; } = new IList<GameCard>[2];//玩家领袖是?/
        public TwoPlayer GameRound { get; set; }//谁的的回合----
        public int RoundCount { get; set; } = 0;//有效比分的回合数
        public int CurrentRoundCount { get; set; } = 0;//当前小局
        public int[] PlayersWinCount { get; set; } = new int[2] { 0, 0 };//玩家胜利场数/
        public int[][] PlayersRoundResult { get; set; } = new int[3][];//三局r1 r2 r3
        public IList<GameCard>[] PlayersDeck { get; set; } = new IList<GameCard>[2];//玩家卡组/
        public IList<GameCard>[] PlayersHandCard { get; set; } = new IList<GameCard>[2];//玩家手牌/
        public IList<GameCard>[][] PlayersPlace { get; set; } = new IList<GameCard>[2][];//玩家场地/
        // public RowStatus[][] GameRowStatus { get; set; } = new RowStatus[2][];//玩家天气
        public GameRow[][] GameRowEffect { get; set; } = new GameRow[2][];//玩家天气效果
        public IList<GameCard>[] PlayersCemetery { get; set; } = new IList<GameCard>[2];//玩家墓地/
        public IList<GameCard>[] PlayersStay { get; set; } = new IList<GameCard>[2];//玩家悬牌
        public Faction[] PlayersFaction { get; set; } = new Faction[2];//玩家们的势力
        public bool[] IsPlayersPass { get; set; } = new bool[2] { false, false };
        public bool[] IsPlayersMulligan { get; set; } = new bool[2] { false, false };
        public int Player1Index { get; } = 0;
        public int Player2Index { get; } = 1;
        public int BalancePoint;
        public IList<Viewer> ViewList { get; set; } = new List<Viewer>();
        public IList<Operation<ServerOperationType>>[] PlayerToResendToViewerInfo { get; set; } = new IList<Operation<ServerOperationType>>[2]
        {
            new List<Operation<ServerOperationType>>(), new List<Operation<ServerOperationType>>()
        };
        public (int? PlayerIndex, int HPoint) WhoHeight
        {
            get
            {
                var player1Row1Point = PlayersPlace[Player1Index][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player1Row2Point = PlayersPlace[Player1Index][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player1Row3Point = PlayersPlace[Player1Index][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player2Row1Point = PlayersPlace[Player2Index][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player2Row2Point = PlayersPlace[Player2Index][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player2Row3Point = PlayersPlace[Player2Index][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player1PlacePoint = (player1Row1Point + player1Row2Point + player1Row3Point);
                var player2PlacePoint = (player2Row1Point + player2Row2Point + player2Row3Point);
                if (player1PlacePoint > player2PlacePoint)
                    return (Player1Index, player1PlacePoint - player2PlacePoint);
                else if (player1PlacePoint < player2PlacePoint)
                    return (Player2Index, player2PlacePoint - player1PlacePoint);
                else
                    return (null, 0);
            }
        }
        public int TurnCardPlayedNum { get; set; } = 0;//本回合打出牌的数量

        private readonly TaskCompletionSource<int> _setGameEnd = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed class CrownEvent
        {
            public string Key;
            public DateTimeOffset SettledUtc;
            public bool Delivered;
        }
        // One gate serializes round scoring, the round index, reward-event allocation and the
        // single terminal snapshot. The AI reward callback stays fire-and-forget (Action), so a
        // callback that returns without throwing is treated as accepted for the in-process queue;
        // durable idempotency and retries continue in RewardSettlementService.
        private readonly SemaphoreSlim _settlementGate = new SemaphoreSlim(1, 1);
        private readonly List<CrownEvent>[] _crownEvents = { new List<CrownEvent>(), new List<CrownEvent>() };
        private int _settlementStarted;
        private bool IsSettled => Volatile.Read(ref _settlementStarted) != 0;
        private static readonly NLog.Logger SettlementLog = NLog.LogManager.GetCurrentClassLogger();
        // Requests the player has not answered yet; resent when the player reconnects
        private readonly IList<Operation<ServerOperationType>>[] _pendingRequests = new IList<Operation<ServerOperationType>>[2]
        {
            new List<Operation<ServerOperationType>>(), new List<Operation<ServerOperationType>>()
        };

        private readonly GameExecutionContext _execution = new GameExecutionContext();
        public bool IsFinished => IsSettled;
        internal Task RunGameAction(Func<Task> action) => _execution.Run(action);
        internal Task AcceptInput(ClientPlayer player, User owner, Operation<UserOperationType> operation)
            => _execution.Run(async () =>
            {
                if (IsSettled || player.CurrentUser != owner) return;
                var index = Array.IndexOf(Players, player);
                if (index < 0 || _pendingRequests[index].Count == 0) return;
                // Consume the request in the same segment as input delivery, so
                // a queued reconnect cannot replay an already accepted answer.
                SetPendingRequest(index);
                await player.SendAsync(operation);
            });


        public async Task PlayGame()
        {
            if (IsSettled) return;
            //###游戏开始###
            //双方抽牌10张
            await SendEvent(new OnGameStart());
            if (IsSettled) return;
            await LogicDrawCard(Player1Index, 10);//不会展示动画的,抽牌
            if (IsSettled) return;
            await LogicDrawCard(Player2Index, 10);
            if (IsSettled) return;
            await SetAllInfo();
            if (IsSettled) return;
            await DecideRedCoin();
            if (IsSettled) return;
            //----------------------------------------------------------------------------------------
            await PlayerBigRound(3, 3); // 双方轮流执行回合 | 第一小局 (传入双方可进行的调度次数) Both players take turns executing rounds | First small round (passes in the number of available actions for both players)
            if (IsSettled) return;

            await DrawCard(2, 2);      // 同时抽牌的动画, 双方都看到自己先抽牌Simultaneous card draw animation, both players see themselves draw first
            if (IsSettled) return;

            await PlayerBigRound(2, 2); // 双方轮流执行回合 | 第二小局 Both players take turns executing rounds | Second small round
            if (IsSettled) return;

            if (PlayersWinCount[Player1Index] < 2 && PlayersWinCount[Player2Index] < 2)//如果前两局没有分出结果
            {
                await DrawCard(1, 1);
                if (IsSettled) return;
                await PlayerBigRound(1, 1);//双方轮流执行回合|第三小局
                if (IsSettled) return;
            }
            //-----------------------------------------------------------------------------------------
            await GameOverExecute();//发送游戏结束信息
        }

        private async Task DecideRedCoin()
        {
            // send game start event to inform client to start timing for deciding coin
            if (!HeadlessFastMode)
            {
                await SendRecordedOperation(Player1Index, ServerOperationType.GameStart);
                await SendRecordedOperation(Player2Index, ServerOperationType.GameStart);
            }
            var selectList = new List<CardStatus>();
            var cardId = Balance.ShowCardId;
            var playerIndex = RedCoin[0];
            for (int i = Balance.ComparePointMin; i <= Balance.ComparePointMax; i++)
            {
                // System-owned opening bid artwork is always premium, independent of either wallet.
                selectList.Add(new CardStatus(cardId) { Name = i.ToString(), Strength = i, IsPremium = true });
            }
            int result1, result2;
            if (_collectorChoose != null)
            {
                // No bid is settled until both seats answer; the two requests are
                // serialized so a table never needs two simultaneous model decisions.
                var info = new MenuSelectCardInfo { SelectList = selectList, SelectCount = 1,
                    IsCanOver = false, Title = "请选择你认为后手价值的点数" };
                result1 = (await GetSelectMenuCards(Player1Index, info, isBid: true))[0] + Balance.ComparePointMin;
                result2 = (await GetSelectMenuCards(Player2Index, info, isBid: true))[0] + Balance.ComparePointMin;
            }
            else
            {
                var task1 = GetSelectMenuCards(Player1Index, selectList, isCanOver: false, title: "请选择你认为后手价值的点数");
                var task2 = GetSelectMenuCards(Player2Index, selectList, isCanOver: false, title: "请选择你认为后手价值的点数");
                await Task.WhenAll(task1, task2);
                result1 = task1.Result[0] + Balance.ComparePointMin;
                result2 = task2.Result[0] + Balance.ComparePointMin;
            }
            if (result1 > result2)
            {
                GameRound = TwoPlayer.Player2;
            }
            else if (result1 < result2)
            {
                GameRound = TwoPlayer.Player1;
            }

            if (_collectorFirstMover.HasValue)
            {
                // Paired evaluations use the same original bid from both seats and
                // override only the tie-break so each deck can play both directions.
                if (result1 != 1 || result2 != 1)
                    throw new InvalidOperationException("Paired collector evaluations require both bids to equal 1.");
                GameRound = _collectorFirstMover.Value == Player1Index ? TwoPlayer.Player1 : TwoPlayer.Player2;
            }
            playerIndex = GameRound.ToPlayerIndex(this);
            RedCoin[0] = playerIndex;
            balancePoint = Math.Max(result2, result1);
            AisRecorder?.RecordFirstSeat(playerIndex, balancePoint);
            if (balancePoint != 0)
            {
                // Console.WriteLine("land set to" + balancePoint);
                var newCard = await CreateCard(cardId, playerIndex, new CardLocation(RowPosition.MyRow1, 0), false);
                newCard.Status.Strength = balancePoint;
                // 这里移走了佚亡，是因为需要卡牌在墓地触发效果。效果触发完后，再加上佚亡。
                newCard.Status.IsImmue = true;
                await ShowCardNumberChange(newCard, balancePoint, NumberType.White);
                await ClientDelay(50);
                await ShowSetCard(newCard);
                await SetPointInfo();
            }
            await ClientDelay(1000);
        }

        public Task<GameResult> Play() => HeadlessFastMode ? _execution.Run(PlayHeadless) : _execution.Run(PlayCore);

        private async Task<GameResult> PlayCore()
        {
            if (!IsSettled)
            {
                var gameplay = PlayGame();
                var completed = await Task.WhenAny(gameplay, _setGameEnd.Task);
                if (completed == gameplay)
                {
                    try { await gameplay; }
                    catch (Exception) when (IsSettled) { await _setGameEnd.Task; }
                }
                else
                {
                    // The abandoned gameplay loop exits through the IsSettled guards; observe its
                    // fault so it never becomes an unobserved task exception.
                    _ = gameplay.ContinueWith(t => SettlementLog.Warn(t.Exception,
                        "Gameplay stopped after settlement. Match={0}", dailyMatchId),
                        TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            await _setGameEnd.Task;
            await FlushFinalOperations();
            return TempGameResult;
        }

        public Task GameEnd(int winPlayerIndex, Exception exception, bool isSurrender = false)
        {
            if (winPlayerIndex != Player1Index && winPlayerIndex != Player2Index)
                throw new ArgumentOutOfRangeException(nameof(winPlayerIndex));
            return _execution.Run(() => SettleGame(winPlayerIndex, exception, isSurrender));
        }


        private async Task SettleGame(int? forfeitWinner, Exception exception, bool isSurrender)
        {
            bool ownsSettlement = false;
            try
            {
                await _settlementGate.WaitAsync();
                try
                {
                    if (!IsSettled)
                    {
                        ownsSettlement = true;
                        Volatile.Write(ref _settlementStarted, 1);
                        // The last normal round takes precedence over a late leave, even before its
                        // client animation finishes and PlayGame reaches GameOverExecute.
                        if (PlayersWinCount[0] >= 2 || PlayersWinCount[1] >= 2)
                            forfeitWinner = null;
                        if (forfeitWinner.HasValue && RoundWon != null)
                        {
                            var events = _crownEvents[forfeitWinner.Value];
                            // Count allocated reward events, not acknowledgements. The AI queue is
                            // fire-and-forget, so a stable key that was already allocated must be
                            // re-sent with the same id instead of minting a third crown.
                            while (events.Count < 2)
                                events.Add(new CrownEvent { Key = dailyMatchId + ":forfeit:" + forfeitWinner.Value + ":" + events.Count,
                                    SettledUtc = DateTimeOffset.UtcNow });
                            foreach (var award in events.Where(x => !x.Delivered))
                                award.Delivered = await TryAwardDailyRound(forfeitWinner.Value, award.Key, award.SettledUtc);
                        }
                        TempGameResult = CreateGameResult(forfeitWinner, isSurrender && forfeitWinner.HasValue);
                        AisRecorder?.Seal(TempGameResult, forfeitWinner);
                    }
                }
                finally { _settlementGate.Release(); }
                if (!ownsSettlement)
                {
                    // Only the owner signals completion, after rewards and the result are ready.
                    await _setGameEnd.Task;
                    return;
                }
            if (HeadlessFastMode) return;
                try { GameResultEvent?.Invoke(TempGameResult); }
                catch (Exception e) { SettlementLog.Error(e, "Publishing game result failed. Match={0}", dailyMatchId); }
                if (forfeitWinner.HasValue)
                {
                    string message = exception?.Message ?? "对方已断开连接,比赛结束!";
                    for (int player = 0; player < 2; player++)
                    {
                        try { await SendRecordedOperation(player, ServerOperationType.MessageBox, message); }
                        catch (Exception e) { SettlementLog.Warn(e, "End message failed. Player={0}, Match={1}", player, dailyMatchId); }
                    }
                }
                for (int player = 0; player < 2; player++)
                {
                    try
                    {
                        await SendGameResult(player, forfeitWinner.HasValue
                            ? (player == forfeitWinner.Value ? GameStatus.Win : GameStatus.Lose) : GameStatus.None);
                    }
                    catch (Exception e) { SettlementLog.Warn(e, "End result notification failed. Player={0}, Match={1}", player, dailyMatchId); }
                }
            }
            finally
            {
                if (ownsSettlement) _setGameEnd.TrySetResult(forfeitWinner ?? -1);
            }
        }

        private GameResult CreateGameResult(int? forfeitWinner, bool isSurrender)
        {
            var redIndex = RedCoin[0];
            var blueIndex = AnotherPlayer(redIndex);
            return new GameResult
            {
                RedPlayerName = Players[redIndex].PlayerName,
                BluePlayerName = Players[blueIndex].PlayerName,
                RedLeaderId = PlayerBaseDeck[redIndex].Leader.CardId,
                BlueLeaderId = PlayerBaseDeck[blueIndex].Leader.CardId,
                RedDeckName = PlayerBaseDeck[redIndex].Name,
                BlueDeckName = PlayerBaseDeck[blueIndex].Name,
                Time = DateTime.UtcNow,
                RedWinCount = PlayersWinCount[redIndex],
                BlueWinCount = PlayersWinCount[blueIndex],
                ValidCount = RoundCount,
                RedPlayerGameResultStatus = forfeitWinner.HasValue
                    ? (redIndex == forfeitWinner.Value ? GameStatus.Win : GameStatus.Lose)
                    : (PlayersWinCount[redIndex] > PlayersWinCount[blueIndex] ? GameStatus.Win
                        : (PlayersWinCount[redIndex] == PlayersWinCount[blueIndex] ? GameStatus.Draw : GameStatus.Lose)),
                RedScore = new[] { PlayersRoundResult[0][redIndex], PlayersRoundResult[1][redIndex], PlayersRoundResult[2][redIndex] },
                BlueScore = new[] { PlayersRoundResult[0][blueIndex], PlayersRoundResult[1][blueIndex], PlayersRoundResult[2][blueIndex] },
                RedDeckCode = PlayerBaseDeck[redIndex].CompressDeck(),
                BlueDeckCode = PlayerBaseDeck[blueIndex].CompressDeck(),
                isSurrender = isSurrender,
                BalancePoint = balancePoint,
                isSpecial = isSpecialGame,
                RedBlacklistCode = Players[redIndex].Blacklist?.ToDeckModel().CompressDeck() ?? "",
                BlueBlacklistCode = Players[blueIndex].Blacklist?.ToDeckModel().CompressDeck() ?? ""
            };

        }

        private async Task FlushFinalOperations()
        {
            foreach (var player in Players.OfType<ClientPlayer>())
            {
                try { await player.SendOperactionList(); }
                catch (Exception e) { SettlementLog.Warn(e, "Final packet failed. Player={0}, Match={1}", player.PlayerName, dailyMatchId); }
            }
        }

        private async Task<bool> TryAwardDailyRound(int winner, string roundId, DateTimeOffset settledUtc)
        {
            var award = RoundWon;
            if (award == null) return false;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try { award(winner, roundId, settledUtc); return true; }
                catch (Exception e)
                {
                    if (attempt == 3)
                        SettlementLog.Error(e, "Daily reward retries exhausted; game continues. Player={0}, Round={1}, SettledUtc={2:O}",
                            Players[winner].PlayerName, roundId, settledUtc);
                    else await Task.Delay(100 * attempt);
                }
            }
            return false;
        }

        public async Task BigRoundEnd()//小局结束,进行收场
        {
            if (IsSettled) return;
            var expectedRound = CurrentRoundCount;
            await ClientDelay(500);
            int player1PlacePoint, player2PlacePoint;
            await _settlementGate.WaitAsync();
            try
            {
                // A concession may have settled while the score animation was playing, and a second
                // BigRoundEnd for the same round must not score the same round twice.
                if (IsSettled || CurrentRoundCount != expectedRound || CurrentRoundCount >= PlayersRoundResult.Length) return;
                var player1Row1Point = PlayersPlace[Player1Index][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player1Row2Point = PlayersPlace[Player1Index][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player1Row3Point = PlayersPlace[Player1Index][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player2Row1Point = PlayersPlace[Player2Index][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player2Row2Point = PlayersPlace[Player2Index][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                var player2Row3Point = PlayersPlace[Player2Index][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus);
                player1PlacePoint = (player1Row1Point + player1Row2Point + player1Row3Point);
                player2PlacePoint = (player2Row1Point + player2Row2Point + player2Row3Point);
                PlayersRoundResult[CurrentRoundCount][Player1Index] = player1PlacePoint;
                PlayersRoundResult[CurrentRoundCount][Player2Index] = player2PlacePoint;
                if (player1PlacePoint > player2PlacePoint)
                {
                    GameRound = TwoPlayer.Player1;
                    PlayersWinCount[Player1Index]++;
                }
                else if (player2PlacePoint > player1PlacePoint)
                {
                    GameRound = TwoPlayer.Player2;
                    PlayersWinCount[Player2Index]++;
                }
                else
                {
                    GameRound = AnotherPlayer(RedCoin[CurrentRoundCount]) == Player1Index ? TwoPlayer.Player1 : TwoPlayer.Player2;
                    PlayersWinCount[Player1Index]++;
                    PlayersWinCount[Player2Index]++;
                }
                if (RoundWon != null && player1PlacePoint != player2PlacePoint)
                {
                    var winner = player1PlacePoint > player2PlacePoint ? Player1Index : Player2Index;
                    // Record the allocated event before attempting the enqueue. A concession later
                    // counts allocated events, so a lost acknowledgement retries this exact key
                    // instead of adding a second crown for the same won round.
                    var award = new CrownEvent { Key = dailyMatchId + ":" + CurrentRoundCount, SettledUtc = DateTimeOffset.UtcNow };
                    _crownEvents[winner].Add(award);
                    award.Delivered = await TryAwardDailyRound(winner, award.Key, award.SettledUtc);
                }
                RoundCount++;//有效回合的总数
                AisRecorder?.RecordRoundResult(CurrentRoundCount, player1PlacePoint, player2PlacePoint);
                CurrentRoundCount++;//当前回合
                if (CurrentRoundCount <= 2)
                {
                    RedCoin[CurrentRoundCount] = GameRound.ToPlayerIndex(this);
                }
            }
            finally { _settlementGate.Release(); }
            if (IsSettled) return;
            IsPlayersPass[Player1Index] = false;
            IsPlayersPass[Player2Index] = false;
            await SetWinCountInfo();//设置小皇冠图标
            await SetPassInfo();//重置pass标记
            //首先应该先表示信息
            //-+/*/展示点数
            if (!HeadlessFastMode)
            {
                await Task.WhenAll
                (
                    SendRecordedOperation(Player1Index, ServerOperationType.BigRoundShowPoint, new BigRoundInfomation()
                    {
                        MyPoint = player1PlacePoint,
                        EnemyPoint = player2PlacePoint,
                        MyWinCount = PlayersWinCount[Player1Index],
                        EnemyWinCount = PlayersWinCount[Player2Index],
                        GameStatus = player2PlacePoint == player1PlacePoint ? GameStatus.Draw :
                        (player2PlacePoint > player1PlacePoint ? GameStatus.Lose : GameStatus.Win),
                        Title = player2PlacePoint == player1PlacePoint ? "本局平局" :
                        (player2PlacePoint > player1PlacePoint ? "本局失败!" : "本局胜利!")
                    }),
                    SendRecordedOperation(Player2Index, ServerOperationType.BigRoundShowPoint, new BigRoundInfomation()
                    {
                        MyPoint = player2PlacePoint,
                        EnemyPoint = player1PlacePoint,
                        MyWinCount = PlayersWinCount[Player2Index],
                        EnemyWinCount = PlayersWinCount[Player1Index],
                        GameStatus = player2PlacePoint == player1PlacePoint ? GameStatus.Draw :
                        (player2PlacePoint < player1PlacePoint ? GameStatus.Lose : GameStatus.Win),
                        Title = player2PlacePoint == player1PlacePoint ? "本局平局" :
                        (player2PlacePoint < player1PlacePoint ? "本局失败!" : "本局胜利!"),
                    })
                );
            }
            await ClientDelay(1500);
            if (PlayersWinCount[Player1Index] >= 2 || PlayersWinCount[Player2Index] >= 2)//如果前两局没有分出结果
            {
                if (!HeadlessFastMode)
                {
                    await Task.WhenAll(SendRecordedOperation(Player1Index, ServerOperationType.BigRoundShowClose)
                                , SendRecordedOperation(Player2Index, ServerOperationType.BigRoundShowClose));
                }
                return;
            }
            //清理天气
            foreach (var row in GameRowEffect.SelectMany(x => x))
            {
                await row.SetStatus<NoneStatus>();
            }
            //-+/*/展示信息
            if (!HeadlessFastMode)
            {
                await Task.WhenAll(SendRecordedOperation(Player1Index, ServerOperationType.BigRoundSetMessage, RoundCount <= 1 ? "第 2 小局开始!" : "决胜局开始!")
                                , SendRecordedOperation(Player2Index, ServerOperationType.BigRoundSetMessage, RoundCount <= 1 ? "第 2 小局开始!" : "决胜局开始!"));
                await ClientDelay(1500);
                await Task.WhenAll(SendRecordedOperation(Player1Index, ServerOperationType.BigRoundShowClose)
                                , SendRecordedOperation(Player2Index, ServerOperationType.BigRoundShowClose));
                await ClientDelay(100);
            }
            //888888888888888888888888888888888888888888888888888888888888888888888888
            await SendEvent(new AfterRoundOver(RoundCount, player1PlacePoint, player2PlacePoint, player1PlacePoint == player2PlacePoint ? (int?)null : (player1PlacePoint > player2PlacePoint ? Player1Index : Player2Index)));
            //888888888888888888888888888888888888888888888888888888888888888888888888
            await SendBigRoundEndToCemetery();//将所有牌移到墓地
            // if not round 1 do not display coin points
            // Console.WriteLine("reset coin to 0");
            //清空所有场上的牌
        }
        //进行一轮回合
        public async Task<bool> PlayerRound()
        {
            //判断这是谁的回合
            TurnCardPlayedNum = 0;
            var playerIndex = GameRound == TwoPlayer.Player1 ? Player1Index : Player2Index;
            // await Debug($"玩家{playerIndex}的回合开始!");
            //切换回合
            //----------------------------------------------------
            //这里是回合开始的事件
            //888888888888888888888888888888888888888888888888888888888888888888888888
            await SendEvent(new AfterTurnStart(playerIndex));
            //888888888888888888888888888888888888888888888888888888888888888888888888
            //----------------------------------------------------
            //这是硬币动画
            if (!HeadlessFastMode)
            {
                await SendRecordedOperation(playerIndex, ServerOperationType.SetCoinInfo, true);
                await SendRecordedOperation(AnotherPlayer(playerIndex), ServerOperationType.SetCoinInfo, false);
                if (!IsPlayersPass[playerIndex])
                    await SendRecordedOperation(playerIndex, ServerOperationType.RemindYouRoundStart);
                await ClientDelay(500);
            }

            //判断当前是否已经处于pass状态
            if (IsPlayersPass[playerIndex])
            {
                //如果双方都pass...小局结束
                if (IsPlayersPass[AnotherPlayer(playerIndex)] == true)
                    return false;
                return true;
            }
            else if (PlayersHandCard[playerIndex].Count + (IsPlayersLeader[playerIndex] ? 1 : 0) == 0)
            {//如果没有手牌,强制pass
                IsPlayersPass[playerIndex] = true;
                await SetPassInfo();
                //888888888888888888888888888888888888888888888888888888888888888888888888
                await SendEvent(new AfterPlayerPass(playerIndex));
                //888888888888888888888888888888888888888888888888888888888888888888888888
                if (IsPlayersPass[AnotherPlayer(playerIndex)] == true)
                {
                    //如果对方也pass,结束游戏
                    return false;
                }
                return true;
            }
            //让玩家选择拖拽,或者Pass
            RoundInfo roundInfo;
            if (!HeadlessFastMode)
            {
                await SendRequestAsync(playerIndex, Operation.Create(ServerOperationType.GetDragOrPass));
                //获取信息
                roundInfo = (await ReceiveAsync(playerIndex)).Arguments.ToArray()[0].ToType<RoundInfo>();//接收玩家的选择,提取结果
            }
            else if (_collectorChoose != null) roundInfo = await PickCollectorTurn(playerIndex);
            else roundInfo = PickTurn(playerIndex);

            if (roundInfo.IsPass)
            {//Pass时候执行
                AisRecorder?.RecordPassDecision(playerIndex);
                IsPlayersPass[playerIndex] = true;
                await SetPassInfo();
                //判断对手是否pass
                //888888888888888888888888888888888888888888888888888888888888888888888888
                await SendEvent(new AfterPlayerPass(playerIndex));
                //888888888888888888888888888888888888888888888888888888888888888888888888
                if (IsPlayersPass[AnotherPlayer(playerIndex)] == true)
                {
                    return false;
                }
            }
            else
            {//放置卡牌(单位和法术都是)时执行
             //以上应该不需要改变,至少不是大改动(动画,pass判断之类的)
                await RoundPlayCard(playerIndex, roundInfo);
                await ClientDelay(400);
            }
            // send round end to ask client to restart timing
            if (!HeadlessFastMode)
            {
                await SendRecordedOperation(playerIndex, ServerOperationType.RoundEnd);
                await SendRecordedOperation(AnotherPlayer(playerIndex), ServerOperationType.RoundEnd);
            }
            return true;
        }

        //一小局的流程
        public async Task PlayerBigRound(int player1Mulligan = 0, int player2Mulligan = 0)
        {
            if (IsSettled) return;
            // Both players still mulligan concurrently. The AIS view must not depend on
            // the temporary removal of all copies of a card during the human's exchange.
            if (Players[Player2Index] is NeuralAIPlayer)
                _aisOpponent = PublicEncoder.View(this, new Decision { Seat = Player2Index });
            //双方调度指定次数
            if (_collectorChoose != null)
            {
                await MulliganCard(Player1Index, player1Mulligan);
                await MulliganCard(Player2Index, player2Mulligan);
            }
            else
                await Task.WhenAll(MulliganCard(Player1Index, player1Mulligan), MulliganCard(Player2Index, player2Mulligan));
            _aisOpponent = null;
            //双方轮流进行游戏
            //1.根据GamRound进行一次流程
            await SendEvent(new BeforeRoundStart(RoundCount));
            if (player1Mulligan == 3 & player2Mulligan == 3)
            {
                var redIndex = RedCoin[0];
                var blueIndex = AnotherPlayer(redIndex);
            }

            while (!IsSettled && await PlayerRound())
            {
                //2.处理回合结束
                await SendEvent(new AfterTurnOver(TwoPlayerToPlayerIndex(GameRound)));
                //3.切换回合
                GameRound = ((GameRound == TwoPlayer.Player1) ? TwoPlayer.Player2 : TwoPlayer.Player1);
            }

            //处理小局结束
            if (!IsSettled) await BigRoundEnd();
        }

        public Task RoundPlayCard(int playerIndex, RoundInfo cardInfo, bool autoUpdateCemetery = true, bool autoUpdateDeck = true)
            => HeadlessFastMode
                ? ResolvePlay(playerIndex, cardInfo, autoUpdateCemetery, autoUpdateDeck)
                : PlayWithZoneUpdates(playerIndex, cardInfo, autoUpdateCemetery, autoUpdateDeck);

        private async Task ResolvePlay(int playerIndex, RoundInfo cardInfo, bool autoUpdateCemetery, bool autoUpdateDeck)
        {   //获取卡牌,手牌或者领袖,将那个GameCard存起来
            var card = cardInfo.HandCardIndex == -1 ? PlayersLeader[playerIndex][0] : PlayersHandCard[playerIndex][cardInfo.HandCardIndex];
            AisRecorder?.RecordPlay(playerIndex, card, cardInfo.CardLocation);
            //如果打出的是领袖,那么设定领袖已经被打出
            if (cardInfo.HandCardIndex == -1)
                IsPlayersLeader[playerIndex] = false;
            //如果是直接丢墓地,触发丢墓地方法
            if (cardInfo.CardLocation.RowPosition == RowPosition.MyCemetery)
                await card.Effect.Discard(card);
            else
            {   //如果是法术,使用,如果是单位,打出
                if (cardInfo.CardLocation.RowPosition == RowPosition.SpecialPlace)
                    await card.Effect.CardUse();
                else
                    await card.Effect.Play(cardInfo.CardLocation);
                await ClearPendingCards(playerIndex);
                if (autoUpdateCemetery)
                    await SetCemeteryInfo();
                if (autoUpdateDeck)
                    await SetDeckInfo();
            }
        }


        public async Task<int> ClearPendingCards(int playerIndex)
        {
            await SendEvent(new AfterRoundPlay(playerIndex));
            int _ = 3;
            while (_-- > 0 & PlayersStay[playerIndex].Count > 0)
            {
                    var stayPlayer = playerIndex;
                    var count = PlayersStay[stayPlayer].Count;
                    for (var i = count - 1; i >= 0; i--)
                    {
                        if (PlayersStay[stayPlayer][i].CardInfo().CardType == CardType.Special)
                        {
                            await AddTask(async () =>
                            {
                                if (PlayersStay[stayPlayer][i] != null)
                                    await PlayersStay[stayPlayer][i].Effect.CardUse();
                            });
                        }
                        else
                        {
                            var location = await GetPlayCard(PlayersStay[stayPlayer][i]);
                            if (location.RowPosition.IsInCemetery())
                                await PlayersStay[stayPlayer][i].Effect.ToCemetery();
                            else
                                await PlayersStay[stayPlayer][i].Effect.Play(location, false, false);
                        }
                    }
            }
            return _;
        }

        //玩家抽卡
        public async Task<IList<GameCard>> LogicDrawCard(int playerIndex, int count, Func<GameCard, bool> filter = null)
        {
            filter ??= (x => true);//或许应该播放抽卡动画和更新数值
            if (count > PlayersDeck[playerIndex].Where(filter).Count()) count = PlayersDeck[playerIndex].Where(filter).Count();
            var list = new List<GameCard>();
            for (var i = 0; i < count; i++)
            {
                //将卡组顶端的卡牌抽到手牌
                (await LogicCardMove(PlayersDeck[playerIndex].First(filter), PlayersHandCard[playerIndex], 0, autoUpdateDeck: false)).To(list.Add);
            }
            await SetDeckInfo(playerIndex);
            return list;
        }

        //封装的抽卡
        public async Task<(List<GameCard>, List<GameCard>)> DrawCard(int player1Count, int player2Count, Func<GameCard, bool> filter = null)
        {
            //过滤器
            filter ??= (x => true);
            //抽卡限制,不至于抽空卡组
            if (player1Count > PlayersDeck[Player1Index].Where(filter).Count()) player1Count = PlayersDeck[Player1Index].Where(filter).Count();
            if (player2Count > PlayersDeck[Player2Index].Where(filter).Count()) player2Count = PlayersDeck[Player2Index].Where(filter).Count();
            
            // current round player draws first
            if (GameRound == TwoPlayer.Player1)
            {
                var player1Result = await DrawCardAnimation(Player1Index, player1Count, Player2Index, player2Count, filter);
                var player2Result = await DrawCardAnimation(Player2Index, player2Count, Player1Index, player1Count, filter);
                await SetCountInfo();
                return (player1Result, player2Result);
            }
            else
            {
                var player2Result = await DrawCardAnimation(Player2Index, player2Count, Player1Index, player1Count, filter);
                var player1Result = await DrawCardAnimation(Player1Index, player1Count, Player2Index, player2Count, filter);
                await SetCountInfo();
                return (player1Result, player2Result);
            }
        }
        //只有一个玩家抽卡
        public async Task<List<GameCard>> PlayerDrawCard(int playerIndex, int count = 1, Func<GameCard, bool> filter = null)
        {
            filter ??= (x => true);
            var result = default(List<GameCard>);
            if (playerIndex == Player1Index)
                (result, _) = await DrawCard(count, 0, filter);
            else
                (_, result) = await DrawCard(0, count, filter);
            return result;
        }
        public async Task<List<GameCard>> DrawCardAnimation(int myPlayerIndex, int myPlayerCount, int enemyPlayerIndex, int enemyPlayerCount, Func<GameCard, bool> filter = null)
        {
            filter ??= (x => true);
            var list = new List<GameCard>();

            // tell opponent client I am going to draw cards
            // it is necessary to tell opponent client first
            // because AfterPlayerDraw must be call after all client update
            if (!HeadlessFastMode)
            {
                for (var i = 0; i < myPlayerCount; i++)
                {
                    await SendCardMove(enemyPlayerIndex, new MoveCardInfo()
                    {
                        Source = new CardLocation() { RowPosition = RowPosition.EnemyDeck },
                        Target = new CardLocation() { RowPosition = RowPosition.EnemyStay, CardIndex = 0 },
                        Card = new CardStatus(PlayersFaction[myPlayerIndex])// { IsCardBack = true, DeckFaction = PlayersFaction[enemyPlayerIndex] }
                    });
                    await ClientDelay(400, enemyPlayerIndex);
                    await SendCardMove(enemyPlayerIndex, new MoveCardInfo()
                    {
                        Source = new CardLocation() { RowPosition = RowPosition.EnemyStay, CardIndex = 0 },
                        Target = new CardLocation() { RowPosition = RowPosition.EnemyHand, CardIndex = 0 },
                    });
                    await ClientDelay(300, enemyPlayerIndex);
                }
            }

            // tell my client I am going to draw cards
            for (var i = 0; i < myPlayerCount; i++)
            {
                if (!HeadlessFastMode)
                {
                    await SendCardMove(myPlayerIndex, new MoveCardInfo()
                    {
                        Source = new CardLocation() { RowPosition = RowPosition.MyDeck },
                        Target = new CardLocation() { RowPosition = RowPosition.MyStay, CardIndex = 0 },
                        Card = PlayersDeck[myPlayerIndex].First(filter).Status
                    });
                }
                //真实抽的卡只有自己的
                var drawcard = (await LogicDrawCard(myPlayerIndex, 1, filter)).Single();
                list.Add(drawcard);
                if (!HeadlessFastMode)
                {
                    await ClientDelay(800, myPlayerIndex);
                    await SendCardMove(myPlayerIndex, new MoveCardInfo()
                    {
                        Source = new CardLocation() { RowPosition = RowPosition.MyStay, CardIndex = 0 },
                        Target = new CardLocation() { RowPosition = RowPosition.MyHand, CardIndex = 0 },
                    });
                    await ClientDelay(300, myPlayerIndex);
                }
                //88888888888888888888888888888888888888888888888888888
                await SendEvent(new AfterPlayerDraw(myPlayerIndex, drawcard, null));
                await SendOperactionList();
                await SendSpectatorSetCard(drawcard);
                //88888888888888888888888888888888888888888888888888888
            }
            return list;
        }

        //封装的调度
        public async Task MulliganCard(int playerIndex, int count)
        {
            if (PlayersDeck[playerIndex].Count <= 0)
                return;
            if (!HeadlessFastMode)
            {
                var mulliganStartOperation = Operation.Create(ServerOperationType.MulliganStart, PlayersHandCard[playerIndex].Select(x => x.Status), count);
                IsPlayersMulligan[playerIndex] = true;
                if (count > 0)
                    await SendRequestAsync(playerIndex, mulliganStartOperation,
                        mulliganStartOperation, Operation.Create(ServerOperationType.GetMulliganInfo));
                else
                    await SendRecordedOperation(playerIndex, mulliganStartOperation);
                PlayerToResendToViewerInfo[playerIndex].Add(mulliganStartOperation);
            }
            else IsPlayersMulligan[playerIndex] = true;
            await SetMulliganInfo();
            var backList = new List<string>();
            var blackCardPool = new List<GameCard>();
            for (var i = 0; i < count; i++)
            {
                // Register the complete resumable request before transport can flush/suspend.
                // A reconnect during that await needs the screen, current hand and remaining count.
                int mulliganCardIndex;
                if (!HeadlessFastMode)
                {
                    if (Players[playerIndex] is NeuralAIPlayer)
                        _aisMulligan = (count - i, blackCardPool);
                    var request = Operation.Create(ServerOperationType.GetMulliganInfo);
                    if (i > 0)
                        await SendRequestAsync(playerIndex, request,
                            Operation.Create(ServerOperationType.MulliganStart, PlayersHandCard[playerIndex].Select(x => x.Status).ToList(), count - i), request);
                    else if (_pendingRequests[playerIndex].Count > 0)
                        // The first request was published with the opening screen. A reconnect
                        // may have already answered it while that screen's transport was pending.
                        await SendRecordedOperation(playerIndex, request);
                    PlayerToResendToViewerInfo[playerIndex].Add(request);
                    var result = await ReceiveAsync(playerIndex);
                    mulliganCardIndex = result.Arguments.ToArray()[0].ToType<int>();
                }
                else
                {
                    int handSize = PlayersHandCard[playerIndex].Count;
                    mulliganCardIndex = _collectorChoose != null
                        ? await PickCollectorMulligan(playerIndex, count - i, blackCardPool)
                        : Pick(playerIndex, HeadlessChoice.Mulligan, handSize + 1);
                    if (mulliganCardIndex == handSize) break;
                }
                if (mulliganCardIndex == -1)
                    break;
                //逻辑处理
                var mulliganCard = PlayersHandCard[playerIndex][mulliganCardIndex];
                mulliganCard.Status.IsReveal = false;
                //先关掉揭示
                //当然调度走揭示单位,要给对手说一声啦
                if (!HeadlessFastMode)
                {
                    await SendRecordedOperation
                    (AnotherPlayer(playerIndex),
                        ServerOperationType.SetCard,
                        new CardLocation()
                        {
                            RowPosition = RowPosition.EnemyHand,
                            CardIndex = mulliganCardIndex
                        },
                        new CardStatus(mulliganCard.Status.DeckFaction)// { IsCardBack = true, DeckFaction = PlayersHandCard[playerIndex][mulliganCardIndex].Status.DeckFaction }
                    );
                }
                //----------------------------------------------------------------------
                //记录本次黑名单的卡牌Id
                var bId = mulliganCard.CardInfo().CardId;
                backList.Add(bId);
                //将手牌中需要调度的牌,移动到卡组最后(因为下一步就会被抽出,所以暂时加入卡组没问题)
                await LogicCardMove(mulliganCard, PlayersDeck[playerIndex], PlayersDeck[playerIndex].Count, autoUpdateDeck: false);
                await SendEvent(new AfterMulliganDraw(mulliganCard));

                //将调度走的卡牌加入卡池,并且从手牌移除这张卡
                foreach (var deckCard in PlayersDeck[playerIndex].ToList())
                {
                    if (deckCard.CardInfo().CardId == bId)
                    {
                        blackCardPool.Add(deckCard);
                        PlayersDeck[playerIndex].Remove(deckCard);
                    }
                }
                //如果卡组为空,随机选择黑名单卡池中一张卡进入卡组
                if (PlayersDeck[playerIndex].Count == 0)
                {
                    var rCard = default(GameCard);
                    lock (RNG)
                    {
                        rCard = blackCardPool[RNG.Next(blackCardPool.Count())];
                    }
                    PlayersDeck[playerIndex].Add(rCard);
                    blackCardPool.Remove(rCard);
                }


                //将卡组中第一张牌抽到手牌调度走的位置
                var card = (await LogicCardMove(PlayersDeck[playerIndex][0], PlayersHandCard[playerIndex], mulliganCardIndex, autoUpdateDeck: false));
                await SendEvent(new AfterMulliganDraw(card));
                //----------------------------------------------------------------------
                if (!HeadlessFastMode)
                {
                    var mulliganDataOperation = Operation.Create(ServerOperationType.MulliganData, mulliganCardIndex, card.Status);
                    await SendRecordedOperation(playerIndex, mulliganDataOperation);
                    PlayerToResendToViewerInfo[playerIndex].Add(mulliganDataOperation);
                }
                //每次调度
                //立刻推送消息
                await SendOperactionList();
                await SendSpectatorSetCard(card);
            }
            //++++++++++++++++++++++++++++++++++++++++
            //将黑名单卡池中所有卡牌随机插入到卡组中
            foreach (var card in blackCardPool)
            {
                lock (RNG)
                {
                    PlayersDeck[playerIndex].Insert(RNG.Next(PlayersDeck[playerIndex].Count() + 1), card);
                }
            }
            AisRecorder?.RecordMulliganEnd(playerIndex);
            //++++++++++++++++++++++++++++++++++++++++
            await ClientDelay(500, playerIndex);
            if (!HeadlessFastMode)
            {
                await SendRecordedOperation(playerIndex, ServerOperationType.MulliganEnd);
                PlayerToResendToViewerInfo[playerIndex].Add(Operation.Create(ServerOperationType.MulliganEnd));
            }
            IsPlayersMulligan[playerIndex] = false;
            await SetMulliganInfo();
            await SetDeckInfo(playerIndex);
            //调度结束立刻推送消息
            await SendOperactionList();
            PlayerToResendToViewerInfo[playerIndex].Clear();
        }
        //----------------------------------------------------------------------------------------------------------------------
        //<><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><>
        //几个从用户那里获得信息的途径
        public Task<IList<int>> GetSelectMenuCards(int playerIndex, IList<CardStatus> selectList, int selectCount = 1, bool isCanOver = false, string title = "选择一张卡牌")//返回点击列表卡牌的顺序
        {
            return GetSelectMenuCards(playerIndex, new MenuSelectCardInfo() { SelectList = selectList, SelectCount = selectCount, IsCanOver = isCanOver, Title = title });
        }
        public async Task<IList<GameCard>> GetSelectMenuCards(int playerIndex, IList<GameCard> selectList, int selectCount = 1, string title = "选择一张卡牌", bool isEnemyBack = true, bool isCanOver = true)//返回点击列表卡牌的顺序
        {
            if (selectList.Count == 0)
                return new List<GameCard>();
            selectCount = selectCount > selectList.Count() ? selectList.Count() : selectCount;
            return
            (
                await GetSelectMenuCards
                (
                    playerIndex,
                    new MenuSelectCardInfo()
                    {
                        SelectList = selectList.Select(card =>
                        {
                            return (!isEnemyBack || card.PlayerIndex == playerIndex) ? card.Status : new CardStatus(card.Status.DeckFaction);// { DeckFaction = card.Status.DeckFaction, IsCardBack = true };
                        }).ToList(),
                        SelectCount = selectCount,
                        IsCanOver = isCanOver,
                        Title = title
                    }
                )
            ).Select(x => selectList[x]).ToList();
        }
        public Task<IList<int>> GetSelectMenuCards(int playerIndex, MenuSelectCardInfo info)
            => GetSelectMenuCards(playerIndex, info, isBid: false);

        private async Task<IList<int>> GetSelectMenuCards(int playerIndex, MenuSelectCardInfo info, bool isBid)
        {
            foreach (var card in info.SelectList)
                if (!card.IsCardBack && !card.Conceal && card.IsPremium == null)
                    card.IsPremium = UsesPremium(Players[playerIndex],card.CardId);
            if (info.SelectList.Count == 0)
            {
                return new List<int>();
            }
            if (_collectorChoose != null)
                return await PickCollectorMany(playerIndex, DecisionKind.Menu, Enumerable.Range(0, info.SelectList.Count).ToList(),
                    info.SelectCount, info.IsCanOver, DecisionOption.Menu, menu: info, isBid: isBid);
            if (HeadlessFastMode)
                return PickMany(playerIndex, HeadlessChoice.Menu, Enumerable.Range(0, info.SelectList.Count).ToList(),
                    info.SelectCount, info.IsCanOver);
            await SendRequestAsync(playerIndex, Operation.Create(ServerOperationType.SelectMenuCards, info));
            PlayerToResendToViewerInfo[playerIndex].Add(Operation.Create(ServerOperationType.SelectMenuCards, info));
            var selected = (await ReceiveAsync(playerIndex)).Arguments.ToArray()[0].ToType<IList<int>>();
            PlayerToResendToViewerInfo[playerIndex].Clear();
            return selected;
        }
        public async Task<IList<CardLocation>> GetSelectPlaceCards(int playerIndex, PlaceSelectCardsInfo info)//指示器向边缘扩展格数
        {
            if (_collectorChoose != null)
                return await PickCollectorMany(playerIndex, DecisionKind.Place, info.CanSelect.CardsPartToLocation().ToList(),
                    info.SelectCount, false, DecisionOption.At, placeInfo: info);
            if (HeadlessFastMode)
                return PickMany(playerIndex, HeadlessChoice.Place, info.CanSelect.CardsPartToLocation().ToList(),
                    info.SelectCount, false);
            if (info.CanSelect.CardsPartToLocation().Count() == 0)
            {
                return new List<CardLocation>();
            }
            await SendRequestAsync(playerIndex, Operation.Create(ServerOperationType.SelectPlaceCards, info));
            return (await ReceiveAsync(playerIndex)).Arguments.ToArray()[0].ToType<IList<CardLocation>>();
        }
        public async Task<RowPosition> GetSelectRow(int playerIndex, GameCard card, IList<RowPosition> rowPart)//选择排
        {
            if (rowPart.Count == 0) return RowPosition.Banish;
            if (_collectorChoose != null)
            {
                var options = rowPart.Select(row => DecisionOption.Row(row)).ToArray();
                int index = await PickDecision(playerIndex, DecisionKind.Row, options, source: GetCardLocation(playerIndex, card));
                return rowPart[index];
            }
            if (HeadlessFastMode) return rowPart[Pick(playerIndex, HeadlessChoice.Row, rowPart.Count)];
            await SendRequestAsync(playerIndex, Operation.Create(ServerOperationType.SelectRow, GetCardLocation(playerIndex, card), rowPart));
            return (await ReceiveAsync(playerIndex)).Arguments.ToArray()[0].ToType<RowPosition>();
        }
        public async Task<CardLocation> GetPlayCard(GameCard card, bool isAnother = false)//选择放置一张牌
        {
            var playerIndex = isAnother ? AnotherPlayer(card.PlayerIndex) : card.PlayerIndex;
            if (_collectorChoose != null) return await PickCollectorLocation(playerIndex, card);
            if (HeadlessFastMode) return PickLocation(playerIndex, card);
            await SendRequestAsync(playerIndex, Operation.Create(ServerOperationType.PlayCard, GetCardLocation(playerIndex, card)));
            return (await ReceiveAsync(playerIndex)).Arguments.ToArray()[0].ToType<CardLocation>();
        }
        //<><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><><>
        //------------------------------------------------------------------------------------------------------------------------
        //下面是发送数据包,或者进行一些初始化信息
        //根据当前信息,处理游戏结果

        public async Task<IList<GameCard>> GetSelectPlaceCards(GameCard card, int count = 1, bool isEnemySwitch = false, Func<GameCard, bool> filter = null, SelectModeType SelectMode = SelectModeType.AllRow, CardType selectType = CardType.Unit, int range = 0, bool isHasConceal = false)
        {
            //自定义规则, 是否过滤特殊卡, 过滤自身
            var canSelect = GetGameCardsPart(isEnemySwitch ? AnotherPlayer(card.PlayerIndex) : card.PlayerIndex,
            (
                x => (filter == null ? (true) : filter(x)) &&
                (!x.IsDead) &&//如果不是僵尸
                (!x.Status.IsImmue) &&//如果没有免疫
                (selectType == CardType.Unit ? (GwentMap.CardMap[x.Status.CardId].CardType == CardType.Unit) :
                (selectType == CardType.Special ? (GwentMap.CardMap[x.Status.CardId].CardType == CardType.Special) : true)) &&
                (x != card) &&
                (isHasConceal ? true : !x.Status.Conceal)
            ), isEnemySwitch ? SelectMode.Mirror() : SelectMode);
            if (GameCardsPartCount(canSelect) < count) count = GameCardsPartCount(canSelect);
            if (count <= 0)
                return new List<GameCard>();
            var target = await GetSelectPlaceCards
            (
                isEnemySwitch ? AnotherPlayer(card.PlayerIndex) : card.PlayerIndex,
                new PlaceSelectCardsInfo()
                {
                    CanSelect = canSelect,
                    SelectCard = isEnemySwitch ? GetCardLocation(card.PlayerIndex, card).Mirror() : GetCardLocation(card.PlayerIndex, card),
                    SelectCount = count,
                    Range = range
                }
            );
            var result = (isEnemySwitch ? target.Select(x => x.Mirror()).ToList() : target);
            return result.Select(x => GetCard(card.PlayerIndex, x)).ToList();
        }
        //将某个列表中的元素,移动到另一个列表的某个位置,然后返回被移动的元素     
        public async Task<GameCard> LogicCardMove(GameCard source, IList<GameCard> target, int targetIndex, bool autoUpdateCemetery = true, bool autoUpdateDeck = true)
        {
            var player1SoureRow = (source.PlayerIndex == Player1Index ? source.Status.CardRow : source.Status.CardRow.Mirror());
            var player1TagetRow = ListToRow(Player1Index, target);
            var sourceRowBeforeMove = source.Status.CardRow;
            var sourceSeatBeforeMove = source.PlayerIndex;
            var sourceIndexBeforeMove = -1;
            if (!source.Status.CardRow.IsNone())
            {
                var sourceRow = RowToList(source.PlayerIndex, source.Status.CardRow);
                sourceIndexBeforeMove = sourceRow.IndexOf(source);
                sourceRow.RemoveAt(sourceIndexBeforeMove);
            }
            if (targetIndex < 0)
            {
                targetIndex = 0;
            }
            if (targetIndex >= target.Count)
            {
                targetIndex = target.Count;
                // await Debug($"指定目标大于等于最长长度,重指定目标为末尾,重定向到的位置是:{target.Count}");
            }
            target.Insert(targetIndex, source);
            source.Status.CardRow = ListToRow(WhoRow(target), target);
            source.PlayerIndex = WhoRow(target);
            AisRecorder?.RecordMove(source, sourceSeatBeforeMove, sourceRowBeforeMove, sourceIndexBeforeMove, targetIndex);

            if (!HeadlessFastMode)
            {
                if (autoUpdateCemetery && (player1SoureRow.IsInCemetery() || player1TagetRow.IsInCemetery()))
                    await RequestZoneUpdate(Zones.Cemeteries);
                if (autoUpdateDeck && (player1SoureRow.IsInDeck() || player1TagetRow.IsInDeck()))
                    await RequestZoneUpdate(Zones.Decks);
            }
            if (!sourceRowBeforeMove.IsNone() &&
                !sourceRowBeforeMove.IsInDeck() &&
                source.Status.CardRow.IsInDeck())
            {
                await SendEvent(new AfterCardToDeck(source));
            }
            return source;

        }
        public Task GameOverExecute() => _execution.Run(() => SettleGame(null, null, false));
        public IList<GameCard> RowToList(int myPlayerIndex, RowPosition row, bool isHasDead = false, bool isHasConceal = false)
        {
            var enemyPlayerIndex = (AnotherPlayer(myPlayerIndex));
            switch (row)
            {
                case RowPosition.MyHand:
                    return PlayersHandCard[myPlayerIndex];
                case RowPosition.EnemyHand:
                    return PlayersHandCard[enemyPlayerIndex];
                case RowPosition.MyDeck:
                    return PlayersDeck[myPlayerIndex];
                case RowPosition.EnemyDeck:
                    return PlayersDeck[enemyPlayerIndex];
                case RowPosition.MyCemetery:
                    return PlayersCemetery[myPlayerIndex];
                case RowPosition.EnemyCemetery:
                    return PlayersCemetery[enemyPlayerIndex];
                case RowPosition.MyRow1:
                    return PlayersPlace[myPlayerIndex][0];
                case RowPosition.EnemyRow1:
                    return PlayersPlace[enemyPlayerIndex][0];
                case RowPosition.MyRow2:
                    return PlayersPlace[myPlayerIndex][1];
                case RowPosition.EnemyRow2:
                    return PlayersPlace[enemyPlayerIndex][1];
                case RowPosition.MyRow3:
                    return PlayersPlace[myPlayerIndex][2];
                case RowPosition.EnemyRow3:
                    return PlayersPlace[enemyPlayerIndex][2];
                case RowPosition.MyStay:
                    return PlayersStay[myPlayerIndex];
                case RowPosition.EnemyStay:
                    return PlayersStay[enemyPlayerIndex];
                case RowPosition.MyLeader:
                    return PlayersLeader[myPlayerIndex];
                case RowPosition.EnemyLeader:
                    return PlayersLeader[enemyPlayerIndex];
                default:
                    return null;
            }
        }
        public RowPosition ListToRow(int myPlayerIndex, IList<GameCard> list)
        {//这一行对于这个玩家是哪一行
            var enemyPlayerIndex = AnotherPlayer(myPlayerIndex);
            if (list == PlayersHandCard[myPlayerIndex])
                return RowPosition.MyHand;
            if (list == PlayersHandCard[enemyPlayerIndex])
                return RowPosition.EnemyHand;
            //
            if (list == PlayersDeck[myPlayerIndex])
                return RowPosition.MyDeck;
            if (list == PlayersDeck[enemyPlayerIndex])
                return RowPosition.EnemyDeck;
            //
            if (list == PlayersCemetery[myPlayerIndex])
                return RowPosition.MyCemetery;
            if (list == PlayersCemetery[enemyPlayerIndex])
                return RowPosition.EnemyCemetery;
            //
            if (list == PlayersPlace[myPlayerIndex][0])//||(!list.Any(x=>x.Status.CardRow!=RowPosition.MyRow1)&&!list.Any(x=>x.PlayerIndex!=myPlayerIndex)))
                return RowPosition.MyRow1;
            if (list == PlayersPlace[enemyPlayerIndex][0])//||(!list.Any(x => x.Status.CardRow != RowPosition.MyRow1)&& !list.Any(x => x.PlayerIndex != enemyPlayerIndex)))
                return RowPosition.EnemyRow1;
            //
            if (list == PlayersPlace[myPlayerIndex][1])//|| (!list.Any(x => x.Status.CardRow != RowPosition.MyRow2)&& !list.Any(x => x.PlayerIndex != myPlayerIndex)))
                return RowPosition.MyRow2;
            if (list == PlayersPlace[enemyPlayerIndex][1])//|| (!list.Any(x => x.Status.CardRow != RowPosition.MyRow2)&& !list.Any(x => x.PlayerIndex != enemyPlayerIndex)))
                return RowPosition.EnemyRow2;
            //
            if (list == PlayersPlace[myPlayerIndex][2])//|| (!list.Any(x => x.Status.CardRow != RowPosition.MyRow3)&& !list.Any(x => x.PlayerIndex != myPlayerIndex)))
                return RowPosition.MyRow3;
            if (list == PlayersPlace[enemyPlayerIndex][2])//|| (!list.Any(x => x.Status.CardRow != RowPosition.MyRow3)&& !list.Any(x => x.PlayerIndex != enemyPlayerIndex)))
                return RowPosition.EnemyRow3;
            //
            if (list == PlayersStay[myPlayerIndex])
                return RowPosition.MyStay;
            if (list == PlayersStay[enemyPlayerIndex])
                return RowPosition.EnemyStay;
            //
            //
            if (list == PlayersLeader[myPlayerIndex])
                return RowPosition.MyLeader;
            if (list == PlayersLeader[enemyPlayerIndex])
                return RowPosition.EnemyLeader;
            //
            return RowPosition.SpecialPlace;
        }
        public int WhoRow(IList<GameCard> list)
        {
            if (ListToRow(Player1Index, list).IsMyRow())
                return Player1Index;
            else
                return Player2Index;
        }
        //另一个玩家
        public CardLocation GetCardLocation(int playerIndex, GameCard card)
        {
            var row = (playerIndex == card.PlayerIndex ? card.Status.CardRow : card.Status.CardRow.Mirror());
            var list = RowToList(playerIndex, row);
            return new CardLocation()
            {
                RowPosition = row,
                CardIndex = list.IndexOf(card)
            };
        }
        public CardLocation GetCardLocation(GameCard card) => GetCardLocation(card.PlayerIndex, card);
        public int AnotherPlayer(int playerIndex) => playerIndex == Player1Index ? Player2Index : Player1Index;
        public int GetPlayersPoint(int playerIndex)
        {
            var allcard = GetAllCard(playerIndex);
            return allcard.Where(x => (x.PlayerIndex == playerIndex && x.Status.CardRow.IsOnPlace())).SelectToHealth().Sum(x => x.health);
        }
        public async Task Debug(string msg)
        {
            if (HeadlessFastMode) return;
            await SendRecordedOperation(Player1Index, ServerOperationType.Debug, msg);
            await SendRecordedOperation(Player2Index, ServerOperationType.Debug, msg);
        }
        public async Task MessageBox(string msg)
        {
            if (HeadlessFastMode) return;
            await SendRecordedOperation(Player1Index, ServerOperationType.MessageBox, msg);
            await SendRecordedOperation(Player2Index, ServerOperationType.MessageBox, msg);
        }
        public async Task ClientDelay(int millisecondsDelay, int? playerIndex = null)
        {
            if (HeadlessFastMode) return;
            if (playerIndex == null || playerIndex == Player1Index)
                await SendRecordedOperation(Player1Index, ServerOperationType.ClientDelay, millisecondsDelay);
            if (playerIndex == null || playerIndex == Player2Index)
                await SendRecordedOperation(Player2Index, ServerOperationType.ClientDelay, millisecondsDelay);
            // await ClientDelay(millisecondsDelay);
        }
        public GameCardsPart GetGameCardsPart(int playerIndex, Func<GameCard, bool> filter, SelectModeType selectMode = SelectModeType.All)
        {   //根据游戏与条件,筛选出符合条件的选择对象
            var cardsPart = new GameCardsPart();
            if (selectMode.IsHaveMy())
            {
                if (selectMode.IsHaveHand())
                    PlayersHandCard[playerIndex].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.MyHandCards.Add(item.i));
                if (selectMode.IsHaveRow())
                {
                    PlayersPlace[playerIndex][0].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.MyRow1Cards.Add(item.i));
                    PlayersPlace[playerIndex][1].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.MyRow2Cards.Add(item.i));
                    PlayersPlace[playerIndex][2].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.MyRow3Cards.Add(item.i));
                }
            }
            if (selectMode.IsHaveEnemy())
            {
                if (selectMode.IsHaveHand())
                    PlayersHandCard[AnotherPlayer(playerIndex)].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.EnemyHandCards.Add(item.i));
                if (selectMode.IsHaveRow())
                {
                    PlayersPlace[AnotherPlayer(playerIndex)][0].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.EnemyRow1Cards.Add(item.i));
                    PlayersPlace[AnotherPlayer(playerIndex)][1].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.EnemyRow2Cards.Add(item.i));
                    PlayersPlace[AnotherPlayer(playerIndex)][2].Select((x, i) => (x, i)).Where(x => filter(x.x)).ForAll(item => cardsPart.EnemyRow3Cards.Add(item.i));
                }
            }
            return cardsPart;
        }
        public int GameCardsPartCount(GameCardsPart part)
        {
            var count = 0;
            if (part.IsSelectEnemyLeader) count++;
            if (part.IsSelectMyLeader) count++;
            count += part.MyHandCards.Count();
            count += part.MyRow1Cards.Count();
            count += part.MyRow2Cards.Count();
            count += part.MyRow3Cards.Count();
            count += part.MyStayCards.Count();
            count += part.EnemyHandCards.Count();
            count += part.EnemyRow1Cards.Count();
            count += part.EnemyRow2Cards.Count();
            count += part.EnemyRow3Cards.Count();
            count += part.EnemyStayCards.Count();
            return count;
        }
        public GameCardsPart MirrorGameCardsPart(GameCardsPart part)
        {
            var cardsPart = new GameCardsPart
            {
                IsSelectMyLeader = part.IsSelectEnemyLeader,
                IsSelectEnemyLeader = part.IsSelectMyLeader
            };
            part.MyHandCards.ForAll(cardsPart.EnemyHandCards.Add);
            part.MyRow1Cards.ForAll(cardsPart.EnemyRow1Cards.Add);
            part.MyRow2Cards.ForAll(cardsPart.EnemyRow2Cards.Add);
            part.MyRow3Cards.ForAll(cardsPart.EnemyRow3Cards.Add);
            part.MyStayCards.ForAll(cardsPart.EnemyStayCards.Add);
            part.EnemyHandCards.ForAll(cardsPart.MyHandCards.Add);
            part.EnemyRow1Cards.ForAll(cardsPart.MyRow1Cards.Add);
            part.EnemyRow2Cards.ForAll(cardsPart.MyRow2Cards.Add);
            part.EnemyRow3Cards.ForAll(cardsPart.MyRow3Cards.Add);
            part.EnemyStayCards.ForAll(cardsPart.MyStayCards.Add);
            return cardsPart;
        }
        public GameCard GetCard(int playerIndex, CardLocation location)
        {
            return RowToList(playerIndex, location.RowPosition)[location.CardIndex];
        }

        public IList<GameCard> GetAllCard(int playerIndex, bool isContainDead = false, bool isHasConceal = false)
        {
            var anotherPlayer = AnotherPlayer(playerIndex);
            return PlayersHandCard[playerIndex]
            .Concat(PlayersHandCard[anotherPlayer])
            .Concat(PlayersLeader[playerIndex])
            .Concat(PlayersLeader[anotherPlayer])
            .Concat(PlayersStay[playerIndex])
            .Concat(PlayersStay[anotherPlayer])
            .Concat(PlayersCemetery[playerIndex])
            .Concat(PlayersCemetery[anotherPlayer])
            .Concat(PlayersDeck[playerIndex])
            .Concat(PlayersDeck[anotherPlayer])
            .Concat(PlayersPlace[playerIndex][0])
            .Concat(PlayersPlace[playerIndex][1])
            .Concat(PlayersPlace[playerIndex][2])
            .Concat(PlayersPlace[anotherPlayer][0])
            .Concat(PlayersPlace[anotherPlayer][1])
            .Concat(PlayersPlace[anotherPlayer][2])
            .Where(x => isContainDead ? true : !x.IsDead)
            .Where(x => isHasConceal ? true : !x.Status.Conceal)
            .ToList();
        }
        //----------------------------------------------------------------------------------------------
        public async Task SetAllInfo()
        {
            if (HeadlessFastMode) return;
            // Unity keeps its cemetery browser separate. The deck views follow SetAllInfo.
            await FlushZoneUpdates(Zones.Cemeteries);
            var task1 = SendRecordedOperation(Player1Index, ServerOperationType.SetAllInfo, GetAllInfo(TwoPlayer.Player1));
            var task2 = SendRecordedOperation(Player2Index, ServerOperationType.SetAllInfo, GetAllInfo(TwoPlayer.Player2));
            // Send spectator-specific info to all viewers (shows both players' hands)
            var spectatorTasks = ViewList.Select(viewer => viewer.SendAsync(ServerOperationType.SetAllInfo, GetAllInfoForSpectator()));
            await Task.WhenAll(new[] { task1, task2 }.Concat(spectatorTasks));
            await SetDeckInfo();
            // await SendOperactionList();
        }
        private IList<CardStatus> GetDeckInfo(int playerIndex) => PlayersDeck[playerIndex]
            .Select(x => x.Status).OrderBy(x => x.CardId).OrderByDescending(x => x.Group)
            .ThenByDescending(x => x.Strength).ToList();

        public Task SetDeckInfo(int playerIndex)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            _pendingZones &= ~DeckZone(playerIndex);
            _deckMembershipChanges &= ~DeckZone(playerIndex);
            var deck = GetDeckInfo(playerIndex);
            var operation = playerIndex == Player1Index ? ServerOperationType.SetMyDeck : ServerOperationType.SetEnemyDeck;
            return Task.WhenAll(new[] { SendRecordedOperation(playerIndex, ServerOperationType.SetMyDeck, deck) }
                .Concat(ViewList.Select(viewer => viewer.SendAsync(operation, deck))));
        }
        public Task SetDeckInfo() => HeadlessFastMode ? Task.CompletedTask : Task.WhenAll(SetDeckInfo(Player1Index), SetDeckInfo(Player2Index));
        public Task SetCemeteryInfo(int playerIndex)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            RememberCemeteryDisplay(playerIndex);
            var player1Task = SendRecordedOperation(playerIndex, ServerOperationType.SetMyCemetery, PlayersCemetery[playerIndex].Select(x => x.Status));
            var player2Task = SendRecordedOperation(AnotherPlayer(playerIndex), ServerOperationType.SetEnemyCemetery, PlayersCemetery[playerIndex].Select(x => x.Status));
            return Task.WhenAll(player1Task, player2Task);
        }
        public async Task SetCemeteryInfo()
        {
            if (HeadlessFastMode) return;
            var player1Task = SetCemeteryInfo(Player1Index);
            var player2Task = SetCemeteryInfo(Player2Index);
            // Send cemetery info to all spectators
            var spectatorTasks = ViewList.SelectMany(viewer => new[]
            {
                viewer.SendAsync(ServerOperationType.SetMyCemetery, PlayersCemetery[Player1Index].Select(x => x.Status).ToList()),
                viewer.SendAsync(ServerOperationType.SetEnemyCemetery, PlayersCemetery[Player2Index].Select(x => x.Status).ToList())
            });
            await Task.WhenAll(new[] { player1Task, player2Task }.Concat(spectatorTasks));
        }
        public Task SetGameInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetGameInfo, GetGameInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetGameInfo, GetGameInfo(TwoPlayer.Player2));
            return Task.WhenAll(player1Task, player2Task);
        }
        public Task SetCardsInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetCardsInfo, GetCardsInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetCardsInfo, GetCardsInfo(TwoPlayer.Player2));
            // Send spectator-specific info to all viewers (shows both players' hands)
            var spectatorTasks = ViewList.Select(viewer => viewer.SendAsync(ServerOperationType.SetCardsInfo, GetCardsInfoForSpectator()));
            return Task.WhenAll(new[] { player1Task, player2Task }.Concat(spectatorTasks));
        }
        public Task SetPointInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetPointInfo, GetPointInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetPointInfo, GetPointInfo(TwoPlayer.Player2));
            return Task.WhenAll(player1Task, player2Task);
        }
        public Task SetCountInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetCountInfo, GetCountInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetCountInfo, GetCountInfo(TwoPlayer.Player2));
            return Task.WhenAll(player1Task, player2Task);
        }
        public Task SetPassInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetPassInfo, GetPassInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetPassInfo, GetPassInfo(TwoPlayer.Player2));
            return Task.WhenAll(player1Task, player2Task);
        }
        public Task SetMulliganInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetMulliganInfo, GetMulliganInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetMulliganInfo, GetMulliganInfo(TwoPlayer.Player2));
            return Task.WhenAll(player1Task, player2Task);
        }
        public Task SetWinCountInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetWinCountInfo, GetWinCountInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetWinCountInfo, GetWinCountInfo(TwoPlayer.Player2));
            return Task.WhenAll(player1Task, player2Task);
        }
        public Task SetNameInfo()
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var player1Task = SendRecordedOperation(Player1Index, ServerOperationType.SetNameInfo, GetNameInfo(TwoPlayer.Player1));
            var player2Task = SendRecordedOperation(Player2Index, ServerOperationType.SetNameInfo, GetNameInfo(TwoPlayer.Player2));
            return Task.WhenAll(player1Task, player2Task);
        }
        //---------------------------------------------------------
        public GameInfomation GetGameInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {
                MyRow1Point = PlayersPlace[myPlayerIndex][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow2Point = PlayersPlace[myPlayerIndex][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow3Point = PlayersPlace[myPlayerIndex][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow1Point = PlayersPlace[enemyPlayerIndex][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow2Point = PlayersPlace[enemyPlayerIndex][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow3Point = PlayersPlace[enemyPlayerIndex][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                IsMyPlayerPass = IsPlayersPass[myPlayerIndex],
                IsEnemyPlayerPass = IsPlayersPass[enemyPlayerIndex],
                MyWinCount = PlayersWinCount[myPlayerIndex],
                EnemyWinCount = PlayersWinCount[enemyPlayerIndex],
                EnemyName = Players[enemyPlayerIndex].PlayerName,
                MyName = Players[myPlayerIndex].PlayerName,
                MyAvatar = Players[myPlayerIndex].CurrentAvatar,
                EnemyAvatar = Players[enemyPlayerIndex].CurrentAvatar,
                MyBorder = Players[myPlayerIndex].CurrentBorder,
                EnemyBorder = Players[enemyPlayerIndex].CurrentBorder,
                MyTitle = Players[myPlayerIndex].CurrentTitle,
                EnemyTitle = Players[enemyPlayerIndex].CurrentTitle,
                MyDeckCount = PlayersDeck[myPlayerIndex].Count(),
                EnemyDeckCount = PlayersDeck[enemyPlayerIndex].Count(),
                MyHandCount = PlayersHandCard[myPlayerIndex].Count() + (IsPlayersLeader[myPlayerIndex] ? 1 : 0),
                EnemyHandCount = PlayersHandCard[enemyPlayerIndex].Count() + (IsPlayersLeader[enemyPlayerIndex] ? 1 : 0),
                MyCemeteryCount = PlayersCemetery[myPlayerIndex].Count(),
                EnemyCemeteryCount = PlayersCemetery[enemyPlayerIndex].Count(),
            };
        }
        // A spent leader has left the slot. Unity still reads the leader's faction
        // from a non-null status when restoring the board, even when unavailable.
        private CardStatus LeaderView(int seat)
        {
            var leader = PlayersLeader[seat].FirstOrDefault();
            if (leader != null) return leader.Status;
            var id = PlayerBaseDeck[seat].Leader.CardId;
            return new CardStatus(id, PlayersFaction[seat], RowPosition.MyLeader)
            {
                IsPremium = UsesPremiumLeader(Players[seat], id)
            };
        }

        public GameInfomation GetCardsInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {
                IsMyLeader = IsPlayersLeader[myPlayerIndex],
                IsEnemyLeader = IsPlayersLeader[enemyPlayerIndex],
                MyLeader = LeaderView(myPlayerIndex),
                EnemyLeader = LeaderView(enemyPlayerIndex),
                MyHandCard = PlayersHandCard[myPlayerIndex].Select(x => x.Status),
                MyStay = PlayersStay[myPlayerIndex].Select(x => x.Status),
                EnemyStay = PlayersStay[enemyPlayerIndex].Select(x => x.Status),
                EnemyHandCard = PlayersHandCard[enemyPlayerIndex].Select(x => x.Status).Select(x => x.IsReveal ? x : new CardStatus(PlayersFaction[enemyPlayerIndex])),// { IsCardBack = true, DeckFaction = PlayersFaction[enemyPlayerIndex] }),
                MyPlace = PlayersPlace[myPlayerIndex].Select(x => x.Select(c => c.Status)).ToArray(),
                EnemyPlace = PlayersPlace[enemyPlayerIndex].Select
                (
                    x => x.Select(c => c.Status).Select(item => item.Conceal ? new CardStatus(PlayersFaction[enemyPlayerIndex]) /* { IsCardBack = true, DeckFaction = PlayersFaction[enemyPlayerIndex] } */: item)
                ).ToArray(),
                MyCemetery = PlayersCemetery[myPlayerIndex].Select(x => x.Status),
                EnemyCemetery = PlayersCemetery[enemyPlayerIndex].Select(x => x.Status),
            };
        }
        public GameInfomation GetPointInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {
                MyRow1Point = PlayersPlace[myPlayerIndex][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow2Point = PlayersPlace[myPlayerIndex][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow3Point = PlayersPlace[myPlayerIndex][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow1Point = PlayersPlace[enemyPlayerIndex][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow2Point = PlayersPlace[enemyPlayerIndex][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow3Point = PlayersPlace[enemyPlayerIndex][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus)
            };
        }
        public GameInfomation GetCountInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {//手牌/ 卡组/ 墓地/
                MyDeckCount = PlayersDeck[myPlayerIndex].Count(),
                EnemyDeckCount = PlayersDeck[enemyPlayerIndex].Count(),
                MyHandCount = PlayersHandCard[myPlayerIndex].Count() + (IsPlayersLeader[myPlayerIndex] ? 1 : 0),
                EnemyHandCount = PlayersHandCard[enemyPlayerIndex].Count() + (IsPlayersLeader[enemyPlayerIndex] ? 1 : 0),
                MyCemeteryCount = PlayersCemetery[myPlayerIndex].Count(),
                EnemyCemeteryCount = PlayersCemetery[enemyPlayerIndex].Count()
            };
        }
        public GameInfomation GetPassInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {
                IsMyPlayerPass = IsPlayersPass[myPlayerIndex],
                IsEnemyPlayerPass = IsPlayersPass[enemyPlayerIndex]
            };
        }
        public GameInfomation GetMulliganInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {
                IsMyPlayerMulligan = IsPlayersMulligan[myPlayerIndex],
                IsEnemyPlayerMulligan = IsPlayersMulligan[enemyPlayerIndex]
            };
        }
        public GameInfomation GetWinCountInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {
                MyWinCount = PlayersWinCount[myPlayerIndex],
                EnemyWinCount = PlayersWinCount[enemyPlayerIndex]
            };
        }
        public GameInfomation GetNameInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            return new GameInfomation()
            {
                EnemyName = Players[enemyPlayerIndex].PlayerName,
                MyName = Players[myPlayerIndex].PlayerName,
                EnemyAvatar = Players[enemyPlayerIndex].CurrentAvatar,
                MyAvatar = Players[myPlayerIndex].CurrentAvatar,
                EnemyBorder = Players[enemyPlayerIndex].CurrentBorder,
                MyBorder = Players[myPlayerIndex].CurrentBorder,
                EnemyTitle = Players[enemyPlayerIndex].CurrentTitle,
                MyTitle = Players[myPlayerIndex].CurrentTitle,
            };
        }

        //更新所有信息
        public GameInfomation GetAllInfo(TwoPlayer player)
        {
            var myPlayerIndex = (player == TwoPlayer.Player1 ? Player1Index : Player2Index);
            var enemyPlayerIndex = (player == TwoPlayer.Player1 ? Player2Index : Player1Index);
            Console.WriteLine("Getallinfo");
            // if a player has no avatar, title or border, display the default ones to avoid errors
            if (Players[enemyPlayerIndex].CurrentAvatar == null) { Players[enemyPlayerIndex].CurrentAvatar = "NoAvatar"; }
            if (Players[myPlayerIndex].CurrentAvatar == null) { Players[myPlayerIndex].CurrentAvatar = "NoAvatar"; }
            if (Players[myPlayerIndex].CurrentBorder == null) { Players[myPlayerIndex].CurrentBorder = "NoBorder"; }
            if (Players[enemyPlayerIndex].CurrentBorder == null) { Players[enemyPlayerIndex].CurrentBorder = "NoBorder"; }
            if (Players[myPlayerIndex].CurrentTitle == null) { Players[myPlayerIndex].CurrentTitle = "CARDSMITH"; }
            if (Players[enemyPlayerIndex].CurrentTitle == null) { Players[enemyPlayerIndex].CurrentTitle = "CARDSMITH"; }
            var result = new GameInfomation()
            {
                MyRow1Point = PlayersPlace[myPlayerIndex][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow2Point = PlayersPlace[myPlayerIndex][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow3Point = PlayersPlace[myPlayerIndex][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow1Point = PlayersPlace[enemyPlayerIndex][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow2Point = PlayersPlace[enemyPlayerIndex][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow3Point = PlayersPlace[enemyPlayerIndex][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                IsMyPlayerPass = IsPlayersPass[myPlayerIndex],
                IsEnemyPlayerPass = IsPlayersPass[enemyPlayerIndex],
                MyWinCount = PlayersWinCount[myPlayerIndex],
                EnemyWinCount = PlayersWinCount[enemyPlayerIndex],
                IsMyLeader = IsPlayersLeader[myPlayerIndex],
                IsEnemyLeader = IsPlayersLeader[enemyPlayerIndex],
                MyLeader = LeaderView(myPlayerIndex),
                EnemyLeader = LeaderView(enemyPlayerIndex),
                EnemyName = Players[enemyPlayerIndex].PlayerName,
                MyName = Players[myPlayerIndex].PlayerName,
                EnemyAvatar = Players[enemyPlayerIndex].CurrentAvatar,
                MyAvatar = Players[myPlayerIndex].CurrentAvatar,
                MyBorder = Players[myPlayerIndex].CurrentBorder,
                EnemyBorder = Players[enemyPlayerIndex].CurrentBorder,
                MyTitle = Players[myPlayerIndex].CurrentTitle,
                EnemyTitle = Players[enemyPlayerIndex].CurrentTitle,
                MyDeckCount = PlayersDeck[myPlayerIndex].Count(),
                EnemyDeckCount = PlayersDeck[enemyPlayerIndex].Count(),
                MyHandCount = PlayersHandCard[myPlayerIndex].Count() + (IsPlayersLeader[myPlayerIndex] ? 1 : 0),
                EnemyHandCount = PlayersHandCard[enemyPlayerIndex].Count() + (IsPlayersLeader[enemyPlayerIndex] ? 1 : 0),
                MyCemeteryCount = PlayersCemetery[myPlayerIndex].Count(),
                EnemyCemeteryCount = PlayersCemetery[enemyPlayerIndex].Count(),
                MyHandCard = PlayersHandCard[myPlayerIndex].Select(x => x.Status).ToList(),
                EnemyHandCard = PlayersHandCard[enemyPlayerIndex].Select(x => x.Status).Select(x => x.IsReveal ? x : new CardStatus(PlayersFaction[enemyPlayerIndex])/* { IsCardBack = true, DeckFaction = PlayersFaction[enemyPlayerIndex] }*/).ToList(),
                MyPlace = PlayersPlace[myPlayerIndex].Select(x => x.Select(c => c.Status).ToList()).ToArray(),
                EnemyPlace = PlayersPlace[enemyPlayerIndex].Select
                (
                    x => x.Select(c => c.Status).Select(item => item.Conceal ? new CardStatus(PlayersFaction[enemyPlayerIndex])/*  { IsCardBack = true, DeckFaction = PlayersFaction[enemyPlayerIndex] } */: item).ToList()
                ).ToArray(),
                MyCemetery = PlayersCemetery[myPlayerIndex].Select(x => x.Status).ToList(),
                EnemyCemetery = PlayersCemetery[enemyPlayerIndex].Select(x => x.Status).ToList(),
                MyStay = PlayersStay[myPlayerIndex].Select(x => x.Status).ToList(),
                EnemyStay = PlayersStay[enemyPlayerIndex].Select(x => x.Status).ToList()
            };
            return result;
        }
        // Get game info for spectators - shows both players' hands fully visible
        public GameInfomation GetAllInfoForSpectator()
        {
            Console.WriteLine("GetAllInfoForSpectator");
            // if a player has no avatar, title or border, display the default ones to avoid errors
            if (Players[Player2Index].CurrentAvatar == null) { Players[Player2Index].CurrentAvatar = "NoAvatar"; }
            if (Players[Player1Index].CurrentAvatar == null) { Players[Player1Index].CurrentAvatar = "NoAvatar"; }
            if (Players[Player1Index].CurrentBorder == null) { Players[Player1Index].CurrentBorder = "NoBorder"; }
            if (Players[Player2Index].CurrentBorder == null) { Players[Player2Index].CurrentBorder = "NoBorder"; }
            if (Players[Player1Index].CurrentTitle == null) { Players[Player1Index].CurrentTitle = "CARDSMITH"; }
            if (Players[Player2Index].CurrentTitle == null) { Players[Player2Index].CurrentTitle = "CARDSMITH"; }
            var result = new GameInfomation()
            {
                MyRow1Point = PlayersPlace[Player1Index][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow2Point = PlayersPlace[Player1Index][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                MyRow3Point = PlayersPlace[Player1Index][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow1Point = PlayersPlace[Player2Index][0].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow2Point = PlayersPlace[Player2Index][1].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                EnemyRow3Point = PlayersPlace[Player2Index][2].Where(x => !x.Status.Conceal).Select(x => x.Status).Sum(x => x.Strength + x.HealthStatus),
                IsMyPlayerPass = IsPlayersPass[Player1Index],
                IsEnemyPlayerPass = IsPlayersPass[Player2Index],
                MyWinCount = PlayersWinCount[Player1Index],
                EnemyWinCount = PlayersWinCount[Player2Index],
                IsMyLeader = IsPlayersLeader[Player1Index],
                IsEnemyLeader = IsPlayersLeader[Player2Index],
                MyLeader = LeaderView(Player1Index),
                EnemyLeader = LeaderView(Player2Index),
                EnemyName = Players[Player2Index].PlayerName,
                MyName = Players[Player1Index].PlayerName,
                EnemyAvatar = Players[Player2Index].CurrentAvatar,
                MyAvatar = Players[Player1Index].CurrentAvatar,
                MyBorder = Players[Player1Index].CurrentBorder,
                EnemyBorder = Players[Player2Index].CurrentBorder,
                MyTitle = Players[Player1Index].CurrentTitle,
                EnemyTitle = Players[Player2Index].CurrentTitle,
                MyDeckCount = PlayersDeck[Player1Index].Count(),
                EnemyDeckCount = PlayersDeck[Player2Index].Count(),
                MyHandCount = PlayersHandCard[Player1Index].Count() + (IsPlayersLeader[Player1Index] ? 1 : 0),
                EnemyHandCount = PlayersHandCard[Player2Index].Count() + (IsPlayersLeader[Player2Index] ? 1 : 0),
                MyCemeteryCount = PlayersCemetery[Player1Index].Count(),
                EnemyCemeteryCount = PlayersCemetery[Player2Index].Count(),
                // For spectators, show both players' hands fully visible
                MyHandCard = PlayersHandCard[Player1Index].Select(x => x.Status).ToList(),
                EnemyHandCard = PlayersHandCard[Player2Index].Select(x => x.Status).ToList(),
                MyPlace = PlayersPlace[Player1Index].Select(x => x.Select(c => c.Status).ToList()).ToArray(),
                EnemyPlace = PlayersPlace[Player2Index].Select
                (
                    x => x.Select(c => c.Status).Select(item => item.Conceal ? new CardStatus(PlayersFaction[Player2Index]) : item).ToList()
                ).ToArray(),
                MyCemetery = PlayersCemetery[Player1Index].Select(x => x.Status).ToList(),
                EnemyCemetery = PlayersCemetery[Player2Index].Select(x => x.Status).ToList(),
                MyStay = PlayersStay[Player1Index].Select(x => x.Status).ToList(),
                EnemyStay = PlayersStay[Player2Index].Select(x => x.Status).ToList()
            };
            return result;
        }
        // Get cards info for spectators - shows both players' hands fully visible
        public GameInfomation GetCardsInfoForSpectator()
        {
            return new GameInfomation()
            {
                IsMyLeader = IsPlayersLeader[Player1Index],
                IsEnemyLeader = IsPlayersLeader[Player2Index],
                MyLeader = LeaderView(Player1Index),
                EnemyLeader = LeaderView(Player2Index),
                // For spectators, show both players' hands fully visible
                MyHandCard = PlayersHandCard[Player1Index].Select(x => x.Status),
                EnemyHandCard = PlayersHandCard[Player2Index].Select(x => x.Status),
                MyStay = PlayersStay[Player1Index].Select(x => x.Status),
                EnemyStay = PlayersStay[Player2Index].Select(x => x.Status),
                MyPlace = PlayersPlace[Player1Index].Select(x => x.Select(c => c.Status)).ToArray(),
                EnemyPlace = PlayersPlace[Player2Index].Select
                (
                    x => x.Select(c => c.Status).Select(item => item.Conceal ? new CardStatus(PlayersFaction[Player2Index]) : item)
                ).ToArray(),
                MyCemetery = PlayersCemetery[Player1Index].Select(x => x.Status),
                EnemyCemetery = PlayersCemetery[Player2Index].Select(x => x.Status),
            };
        }
        //--------------------------------------
        public Task ShowWeatherApply(int playerIndex, RowPosition row, RowStatus type)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return Task.WhenAll(SendRecordedOperation(playerIndex, ServerOperationType.ShowWeatherApply, row, type),
                                SendRecordedOperation(AnotherPlayer(playerIndex), ServerOperationType.ShowWeatherApply, row.Mirror(), type));
        }
        public Task SendCardOn(int playerIndex, CardLocation location)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            if (!location.RowPosition.IsOnRow()) return Task.CompletedTask;
            return SendRecordedOperation
            (playerIndex,
                ServerOperationType.CardOn,
                location
            );
        }
        public Task SendCardDown(int playerIndex, CardLocation location)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            if (!location.RowPosition.IsOnRow()) return Task.CompletedTask;
            return SendRecordedOperation
            (playerIndex,
                ServerOperationType.CardDown,
                location
            );
        }
        public Task SendCardMove(int playerIndex, MoveCardInfo info)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return SendRecordedOperation
            (playerIndex,
                ServerOperationType.CardMove,
                info
            );
        }
        public async Task SendSetCard(int playerIndex, GameCard card)//更新某个玩家的一个卡牌
        {
            if (HeadlessFastMode) return;
            // await Debug("刷新了卡牌设置");
            // await Debug($"卡牌名称是:{card.Status.Name},生命状态是:{card.Status.HealthStatus}");
            //如果处于敌方场地
            var isBack = (card.Status.CardRow.IsOnPlace() && card.Status.Conceal) || (card.PlayerIndex != playerIndex && card.Status.CardRow.IsOnStay() && card.Status.IsConcealCard);
            if (card.PlayerIndex != playerIndex) isBack |= (card.Status.CardRow.IsInHand() && (!card.Status.IsReveal));
            await SendRecordedOperation
            (playerIndex,
                ServerOperationType.SetCard,
                GetCardLocation(playerIndex, card),
                isBack ?
                new CardStatus(card.Status.DeckFaction)
                : card.Status
            );
        }

        private Task SendSpectatorSetCard(GameCard card)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            // SetCard is indexed into board/hand/stay/leader rows, never deck or banish.
            if (!card.Status.CardRow.IsOnRow()) return Task.CompletedTask;
            var location = GetCardLocation(Player1Index, card);
            return Task.WhenAll(ViewList.Select(viewer => viewer.SendAsync(
                ServerOperationType.SetCard, location, card.Status)));
        }

        private async Task SynchronizeSpectatorHand(GameCard card)
        {
            if (HeadlessFastMode) return;
            if (!card.Status.CardRow.IsInHand()) return;
            // The forwarded move/create must reach viewers before replacing its hidden payload.
            await SendOperactionList();
            await SendSpectatorSetCard(card);
        }

        public async Task ShowCardMove(CardLocation location, GameCard card, bool refresh = true, bool refreshPoint = false, bool isShowEnemyBack = false, bool autoUpdateCemetery = true, bool autoUpdateDeck = true)
        {
            if (!HeadlessFastMode)
            {
                var isFromHide = card.Status.CardRow.IsInBack();
                var isShowPlayerIndexBack = (!location.RowPosition.IsMyRow() && isShowEnemyBack) || card.Status.Conceal;
                var isShowAnotherPlayerBack = (location.RowPosition.IsMyRow() && isShowEnemyBack) || card.Status.Conceal || (card.Status.IsConcealCard && !location.RowPosition.IsOnPlace());
                await SendCardMove(card.PlayerIndex, new MoveCardInfo()
                {
                    Source = GetCardLocation(card.PlayerIndex, card),
                    Target = location,
                    Card = isShowPlayerIndexBack ? card.Status.CreateBackCard() : (refresh ? ((card.TagetIsShowBack(location, card.PlayerIndex, card.PlayerIndex)) ? card.Status.CreateBackCard() : card.Status) : (isFromHide ? card.Status.CreateBackCard() : null))
                });
                await SendCardMove(AnotherPlayer(card.PlayerIndex), new MoveCardInfo()
                {
                    Source = GetCardLocation(AnotherPlayer(card.PlayerIndex), card),
                    Target = new CardLocation() { RowPosition = location.RowPosition.Mirror(), CardIndex = location.CardIndex },
                    Card = isShowAnotherPlayerBack ? card.Status.CreateBackCard() : (refresh ? (card.TagetIsShowBack(location, card.PlayerIndex, AnotherPlayer(card.PlayerIndex)) ? card.Status.CreateBackCard() : card.Status) : (isFromHide ? card.Status.CreateBackCard() : null))
                });
            }
            //var row = RowToList(card.PlayerIndex, card.Status.CardRow);
            var target = RowToList(card.PlayerIndex, location.RowPosition);
            await LogicCardMove(card, target, location.CardIndex, autoUpdateCemetery, autoUpdateDeck);
            await SetCountInfo();
            if (refreshPoint)
                await SetPointInfo();
            await SynchronizeSpectatorHand(card);
        }

        public async Task ShowSetCard(GameCard card)//更新敌我的一个卡牌
        {
            if (HeadlessFastMode) return;
            // Off-board views cache complete zone snapshots, not SetCard updates.
            // Use their existing visibility-aware messages after status changes.
            if (card.Status.CardRow.IsInCemetery())
            {
                await RequestZoneUpdate(Zones.Cemeteries);
                return;
            }
            if (card.Status.CardRow.IsInDeck())
            {
                await RequestZoneUpdate(DeckZone(card.PlayerIndex), statusOnly: true);
                return;
            }
            if (card.Status.CardRow.IsOnRow())
                await Task.WhenAll(SendSetCard(Player1Index, card), SendSetCard(Player2Index, card));
            await SendSpectatorSetCard(card);
        }
        public async Task ShowCardDown(GameCard card)//落下
        {
            if (HeadlessFastMode) return;
            if (!card.Status.CardRow.IsOnRow()) return;
            var task1 = SendRecordedOperation(card.PlayerIndex, ServerOperationType.CardDown, GetCardLocation(card.PlayerIndex, card));
            var task2 = SendRecordedOperation(AnotherPlayer(card.PlayerIndex), ServerOperationType.CardDown,
                GetCardLocation(AnotherPlayer(card.PlayerIndex), card));
            await Task.WhenAll(task1, task2);
        }
        public async Task ShowCardOn(GameCard card)//抬起
        {
            if (HeadlessFastMode) return;
            if (!card.Status.CardRow.IsOnRow()) return;
            var task1 = SendRecordedOperation(card.PlayerIndex, ServerOperationType.CardOn, GetCardLocation(card.PlayerIndex, card));
            var task2 = SendRecordedOperation(AnotherPlayer(card.PlayerIndex), ServerOperationType.CardOn,
                GetCardLocation(AnotherPlayer(card.PlayerIndex), card));
            await Task.WhenAll(task1, task2);
        }
        //
        public Task ShowCardNumberChange(GameCard card, int num, NumberType type = NumberType.Normal)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return Task.WhenAll
            (
                SendCardNumberChange(Player1Index, card, num, type),
                SendCardNumberChange(Player2Index, card, num, type)
            );
        }
        public Task SendCardNumberChange(int playerIndex, GameCard card, int num, NumberType type = NumberType.Normal)
        {
            if (HeadlessFastMode) return Task.CompletedTask;

            if (card.IsShowBack(playerIndex) && !(type == NumberType.Countdown && playerIndex == card.PlayerIndex) && !card.Status.CardRow.IsInCemetery() && !(card.Status.CardRow.IsInDeck() && card.PlayerIndex == playerIndex))
                return Task.CompletedTask;
            return SendRecordedOperation
                (playerIndex,
                    ServerOperationType.ShowCardNumberChange,
                    GetCardLocation(playerIndex, card),
                    num,
                    type
                );
        }
        //--
        public Task SendBullet(int playerIndex, GameCard source, GameCard target, BulletType type)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            if (source.IsShowBack(playerIndex) || target.IsShowBack(playerIndex))
                return Task.CompletedTask;
            return SendRecordedOperation
            (playerIndex,
                ServerOperationType.ShowBullet,
                GetCardLocation(playerIndex, source),
                GetCardLocation(playerIndex, target),
                type
            );
        }
        public Task ShowBullet(GameCard source, GameCard target, BulletType type)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return Task.WhenAll
            (
                SendBullet(Player1Index, source, target, type),
                SendBullet(Player2Index, source, target, type)
            );
        }
        //
        public Task SendCardIconEffect(int playerIndex, GameCard card, CardIconEffectType type)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return SendRecordedOperation
            (playerIndex,
                ServerOperationType.ShowCardIconEffect,
                GetCardLocation(playerIndex, card),
                type
            );
        }
        public Task ShowCardIconEffect(GameCard card, CardIconEffectType type)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return Task.WhenAll
            (
                SendCardIconEffect(Player1Index, card, type),
                SendCardIconEffect(Player2Index, card, type)
            );
        }
        //
        public Task SendCardBreakEffect(int playerIndex, GameCard card, CardBreakEffectType type)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return SendRecordedOperation
            (playerIndex,
                ServerOperationType.ShowCardBreakEffect,
                GetCardLocation(playerIndex, card),
                type
            );
        }
        public Task ShowCardBreakEffect(GameCard card, CardBreakEffectType type)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return Task.WhenAll
            (
                SendCardBreakEffect(Player1Index, card, type),
                SendCardBreakEffect(Player2Index, card, type)
            );
        }
        //----------------------------------------------------------------------------------------------
        public Task SendGameResult(int playerIndex, GameStatus coerceResult = GameStatus.None)//是否强制指定比赛结果
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            var myPlayerIndex = playerIndex;
            var enemyPlayerIndex = AnotherPlayer(playerIndex);
            //---
            int result = 0;//0为平, 1为玩家1胜利, 2为玩家2胜利
            if (PlayersWinCount[myPlayerIndex] == PlayersWinCount[enemyPlayerIndex])
                result = 0;
            if (PlayersWinCount[myPlayerIndex] > PlayersWinCount[enemyPlayerIndex])
                result = 1;
            if (PlayersWinCount[myPlayerIndex] < PlayersWinCount[enemyPlayerIndex])
                result = 2;
            //---
            return SendRecordedOperation(myPlayerIndex, ServerOperationType.GameEnd, new GameResultInfomation
            (
                Players[myPlayerIndex].PlayerName,
                Players[enemyPlayerIndex].PlayerName,
                gameStatu:
                (
                    coerceResult == GameStatus.None ?
                    (result == 0 ? GameStatus.Draw :
                    (result == 1 ? GameStatus.Win : GameStatus.Lose)) :
                    coerceResult
                ),
                RoundCount,
                PlayersRoundResult[0][myPlayerIndex],
                PlayersRoundResult[0][enemyPlayerIndex],
                PlayersRoundResult[1][myPlayerIndex],
                PlayersRoundResult[1][enemyPlayerIndex],
                PlayersRoundResult[2][myPlayerIndex],
                PlayersRoundResult[2][enemyPlayerIndex]
            ));
        }

        public GwentServerGame(Player player1, Player player2, bool isSpecial = false) : this(player1, player2, new GwentCardDataService(), result => { }, isSpecial)
        {
        }

        public GwentServerGame(Player player1, Player player2, Action<GameResult> gameResultEvent, bool isSpecial = false) : this(player1, player2, new GwentCardDataService(), gameResultEvent, isSpecial)
        {
        }

        public GwentServerGame(Player player1, Player player2, GwentCardDataService gwentCardTypeService, Action<GameResult> gameResultEvent, bool isSpecial = false, string matchId = null)
            : this(player1, player2, gwentCardTypeService, gameResultEvent, isSpecial, matchId, null, null, 0)
        {
        }

        private GwentServerGame(Player player1, Player player2, GwentCardDataService gwentCardTypeService,
            Action<GameResult> gameResultEvent, bool isSpecial, string matchId, int? seed,
            Func<int, HeadlessChoice, int, int> choose, int maxSteps,
            Func<Decision, Task<int>> collectorChoose = null, int? collectorFirstMover = null)
        {
            _choose = choose;
            _collectorChoose = collectorChoose;
            _collectorFirstMover = collectorFirstMover;
            _maxSteps = maxSteps;
            dailyMatchId = string.IsNullOrWhiteSpace(matchId) ? Guid.NewGuid().ToString("N") : matchId;
            Random rnd = new Random();
            if (isSpecial && rnd.Next(0, 2) == 0)
            {
                isSpecialGame = isSpecial;
                DeckModel temp = player1.Deck;
                player1.Deck = player2.Deck;
                player2.Deck = temp;
            }
            GameResultEvent = gameResultEvent;
            _gwentCardTypeService = gwentCardTypeService;
            _randomSeed = seed ?? (int)DateTime.UtcNow.Ticks;
            RNG = new Random(_randomSeed);
            PlayerBaseDeck[Player1Index] = player1.Deck.ToGameDeck();
            PlayerBaseDeck[Player2Index] = player2.Deck.ToGameDeck();
            //初始化游戏信息
            GameRound = RNG.Next(2) == 1 ? TwoPlayer.Player1 : TwoPlayer.Player2;
            RedCoin[0] = GameRound.ToPlayerIndex(this);
            //随机个先后手
            PlayersRoundResult[0] = new int[2];
            PlayersRoundResult[1] = new int[2];
            PlayersRoundResult[2] = new int[2];
            Players[Player1Index] = player1;
            Players[Player2Index] = player2;
            PlayersPlace[Player1Index] = new List<GameCard>[3];
            PlayersPlace[Player2Index] = new List<GameCard>[3];
            PlayersFaction[Player1Index] = GwentMap.CardMap[player1.Deck.Leader].Faction;
            PlayersFaction[Player2Index] = GwentMap.CardMap[player2.Deck.Leader].Faction;
            //----------------------------------------------------
            PlayersPlace[Player1Index][0] = new List<GameCard>();
            PlayersPlace[Player2Index][0] = new List<GameCard>();
            PlayersPlace[Player1Index][1] = new List<GameCard>();
            PlayersPlace[Player2Index][1] = new List<GameCard>();
            PlayersPlace[Player1Index][2] = new List<GameCard>();
            PlayersPlace[Player2Index][2] = new List<GameCard>();
            //---------------------------------------------------
            GameRowEffect[Player1Index] = new GameRow[3]
            {
            new GameRow(this, PlayersPlace[Player1Index][0], Player1Index, 0.IndexToMyRow()),
            new GameRow(this, PlayersPlace[Player1Index][1], Player1Index, 1.IndexToMyRow()),
            new GameRow(this, PlayersPlace[Player1Index][2], Player1Index, 2.IndexToMyRow())
            };//玩家天气
            GameRowEffect[Player2Index] = new GameRow[3]
            {
            new GameRow(this, PlayersPlace[Player2Index][0], Player2Index, 0.IndexToMyRow()),
            new GameRow(this, PlayersPlace[Player2Index][1], Player2Index, 1.IndexToMyRow()),
            new GameRow(this, PlayersPlace[Player2Index][2], Player2Index, 2.IndexToMyRow())
            };//玩家天气
              //---------------------------------------------------
            PlayersCemetery[Player1Index] = new List<GameCard>();
            PlayersCemetery[Player2Index] = new List<GameCard>();
            PlayersHandCard[Player1Index] = new List<GameCard>();
            PlayersHandCard[Player2Index] = new List<GameCard>();
            PlayersStay[Player1Index] = new List<GameCard>();
            PlayersStay[Player2Index] = new List<GameCard>();
            IsPlayersLeader[Player1Index] = true;
            IsPlayersLeader[Player2Index] = true;
            PlayersLeader[Player1Index] = new List<GameCard>()
        {
            new GameCard(this,Player1Index,
                new CardStatus(
                    player1.Deck.Leader,
                    PlayersFaction[Player1Index],
                    RowPosition.MyLeader
                ),player1.Deck.Leader)
        }.ToList();
            PlayersLeader[Player2Index] = new List<GameCard>
        {
            new GameCard(this,Player2Index,
                new CardStatus(
                    player2.Deck.Leader,
                    PlayersFaction[Player2Index],
                    RowPosition.MyLeader
                ),player2.Deck.Leader)
        }.ToList();
            // Create copies, assign their saved versions, then shuffle in ApplyDeckVersions.
            PlayersDeck[Player1Index] = player1.Deck.Deck.Select(cardId =>
                new GameCard(this, Player1Index,
                    new CardStatus(
                        cardId,
                        PlayersFaction[Player1Index],
                        RowPosition.MyDeck
                    ), cardId))
            .ToList();
            //需要更改,将卡牌效果变成对应Id的卡牌效果
            PlayersDeck[Player2Index] = player2.Deck.Deck.Select(cardId =>
                new GameCard(this, Player2Index,
                    new CardStatus(
                        cardId,
                        PlayersFaction[Player2Index],
                        RowPosition.MyDeck
                    ), cardId)
            )
            .ToList();
            ApplyDeckVersions(player1, Player1Index);
            ApplyDeckVersions(player2, Player2Index);
            if (player2 is NeuralAIPlayer ai) ai.Choices = this;
        }

        private static bool UsesPremiumLeader(Player player, string id) =>
            player is AIPlayer || (player.Deck.PremiumLeader ?? UsesPremium(player, id));

        private void ApplyDeckVersions(Player player, int index)
        {
            foreach (var leader in PlayersLeader[index])
                leader.Status.IsPremium = UsesPremiumLeader(player, leader.Status.CardId);
            var remaining = player.Deck.PremiumCards == null ? null : new Dictionary<string, int>(player.Deck.PremiumCards);
            foreach (var card in PlayersDeck[index])
            {
                int count = remaining != null && remaining.TryGetValue(card.Status.CardId, out var value) ? value : 0;
                card.Status.IsPremium = player is AIPlayer || (remaining == null ? UsesPremium(player, card.Status.CardId) : count > 0);
                if (count > 0) remaining[card.Status.CardId] = count - 1;
            }
            // Version assignment is independent of the draw order.
            PlayersDeck[index] = PlayersDeck[index].Mess(RNG).ToList();
        }
        public async Task SendBigRoundEndToCemetery()
        {
            //#############################################
            //#                 需要优化                  
            //#############################################
            foreach (var place in PlayersPlace)
                foreach (var row in place)
                    foreach (var card in row.ToList())
                    {
                        await card.Effect.RoundEnd();
                        await ClientDelay(10);
                    }
            await SetCountInfo();
            await SetPointInfo();
            await SetCemeteryInfo();
        }
        public int TwoPlayerToPlayerIndex(TwoPlayer player)
        {
            return ((player == TwoPlayer.Player1) ? Player1Index : Player2Index);
        }
        public CardLocation GetRandomCanPlayLocation(int playerIndex, bool isAtEnd = false, RowPosition onlyRow = RowPosition.None)
        {
            if (!(onlyRow.IsOnPlace() && onlyRow.IsMyRow()))
            {
                onlyRow = RowPosition.None;
            }
            var blackIndex = onlyRow == RowPosition.None ? -1 : onlyRow.MyRowToIndex();
            var notBlack = onlyRow == RowPosition.None;
            var a = new List<int>();
            if (PlayersPlace[playerIndex][0].Count < RowMaxCount && (notBlack || blackIndex == 0)) a.Add(0);
            if (PlayersPlace[playerIndex][1].Count < RowMaxCount && (notBlack || blackIndex == 1)) a.Add(1);
            if (PlayersPlace[playerIndex][2].Count < RowMaxCount && (notBlack || blackIndex == 2)) a.Add(2);
            if (a.Count == 0) return null;
            var rowIndex = a[RNG.Next(0, a.Count)];
            var count = PlayersPlace[playerIndex][rowIndex].Count;
            if (isAtEnd)
            {
                return new CardLocation(rowIndex.IndexToMyRow(), count);
            }
            return new CardLocation(rowIndex.IndexToMyRow(), RNG.Next(0, count + 1));

        }
        //====================================================================================
        //====================================================================================
        //卡牌事件处理与转发
        public async Task<GameCard> CreateCard(string cardId, int playerIndex, CardLocation position, Action<CardStatus> setting = null, GameCard source = null)
        {
            return await CreateCard(cardId, playerIndex, position, true, setting, source);
        }
        public async Task<GameCard> CreateCard(string cardId, int playerIndex, CardLocation position, bool sendEvent, Action<CardStatus> setting = null, GameCard source = null)
        {
            // Random placement returns null when every row is full. Preserve the
            // same no-creation result as a direct attempt on a full row.
            if (position == null && SimulationPlacement.NoSpace(this, playerIndex, source?.Status.CardId ?? cardId))
                return null;
            //定位到这一排
            var row = RowToList(playerIndex, position.RowPosition);
            if (position.RowPosition.IsOnPlace() && row.Count >= RowMaxCount)
                return null;
            //创造对应的卡
            var creatCard = new GameCard(this, playerIndex, new CardStatus(cardId, PlayersFaction[playerIndex], RowPosition.None), cardId);
            setting?.Invoke(creatCard.Status);
            // A derivative inherits its premium appearance from the card that created it,
            // even when the receiving account separately owns the generated card as premium
            // (a nullable false from a standard source must win). Only system-owned creation
            // without a source falls back to the account's premium ownership.
            creatCard.Status.IsPremium = source?.Status.IsPremium ?? creatCard.Status.IsPremium ?? UsesPremium(Players[playerIndex],creatCard.Status.CardId);
            //将创造的卡以不显示的方式移动到目标位置!
            await LogicCardMove(creatCard, row, position.CardIndex);
            //发送信息,显示创造的卡
            if (!HeadlessFastMode)
            {
                if (position.RowPosition.IsMyRow())
                {
                    await SendRecordedOperation(playerIndex, ServerOperationType.CreateCard, creatCard.Status, creatCard.GetLocation());
                    await SendRecordedOperation(AnotherPlayer(playerIndex), ServerOperationType.CreateCard,
                    ((creatCard.IsShowBack(AnotherPlayer(playerIndex))) ? creatCard.Status.CreateBackCard() : creatCard.Status), creatCard.GetLocation().Mirror());
                }
                else
                {
                    await SendRecordedOperation(playerIndex, ServerOperationType.CreateCard, creatCard.Status, creatCard.GetLocation().Mirror());
                    await SendRecordedOperation(AnotherPlayer(playerIndex), ServerOperationType.CreateCard,
                    ((creatCard.IsShowBack(AnotherPlayer(playerIndex))) ? creatCard.Status.CreateBackCard() : creatCard.Status), creatCard.GetLocation());
                }
            }
            await AddTask(async () =>
            {
                if (creatCard.Status.CardRow.IsOnPlace())
                {
                    await AddTask(async () =>
                    {
                        if (creatCard.Status.CardRow.IsOnPlace())
                        {
                            if (position.RowPosition.IsMyRow())
                            {
                                await creatCard.Effect.CardDown(false, false, true, (false, false), sendEvent);
                                if (sendEvent)
                                {
                                    await creatCard.Effects.RaiseEvent(new CardDownEffect(false, false));
                                }
                            }
                            else
                            {
                                await creatCard.Effect.CardDown(true, false, true, (false, false), sendEvent);
                                if (sendEvent)
                                {
                                    await creatCard.Effects.RaiseEvent(new CardDownEffect(true, false));
                                }
                            }
                        }
                    });
                }
            });
            //在操作完毕后及时更新效果
            await SetCountInfo();
            await SetPointInfo();
            await SynchronizeSpectatorHand(creatCard);
            return creatCard;
        }
        public async Task<int> CreateAndMoveStay(int playerIndex, string[] cards, int createCount = 1, bool isCanOver = false, string title = "选择生成一张卡", GameCard source = null)
        {
            var selectList = cards.Select(x => new CardStatus(x)).ToList();
            // A generation preview must show the version the created card will actually use.
            // When a source exists it owns the version, so pin it here; without a source the
            // selection menu keeps its existing account-ownership fallback.
            if (source != null)
                foreach (var selectCard in selectList)
                    selectCard.IsPremium = source.Status.IsPremium;
            var result = (await GetSelectMenuCards(playerIndex, selectList, isCanOver: isCanOver, title: title)).Reverse().ToList();
            //先选的先打出
            if (result.Count() <= 0) return 0;
            foreach (var CardIndex in result)
            {
                await CreateCard(selectList[CardIndex].CardId, playerIndex, new CardLocation(RowPosition.MyStay, 0), source: source);
            }
            return result.Count();
        }

        //发送事件时
        public async Task<TEvent> SendEvent<TEvent>(TEvent @event) where TEvent : Event
        {
            if (HeadlessFastMode) ObserveHeadlessEvent(@event);
            else AisRecorder?.RecordEvent(@event);
            //卡牌
            async Task task()
            {
                var list = new List<GameCard>();
                foreach (var card in GetAllCard(Player1Index, true, true).ToList())
                {
                    if (card.Status.IsLock) continue;
                    await card.Effects.RaiseEvent(@event);
                }
            }
            //天气
            async Task task2()
            {
                foreach (var row in GameRowEffect.SelectMany(x => x))
                {
                    await row.Effects.RaiseEvent(@event);
                }
                AisRecorder?.RecordEventApplied(@event);
            }

            //如果事件列表处于执行中途
            if (OperactionList.IsRunning)
            {
                //直接执行事件
                await task();
            }
            else
            {
                //否则添加事件到准备区
                await AddTask((Func<Task>)task);
            }

            if (OperactionList.IsRunning)
            {
                await task2();
            }
            else
            {
                await AddTask((Func<Task>)task2);
            }
            return @event;
        }
        public async Task<Operation<UserOperationType>> ReceiveAsync(int playerIndex)
        {
            if (IsSettled) throw new OperationCanceledException("Game has ended.");
            await SendOperactionList();
            var input = Players[playerIndex].ReceiveAsync();
            if (await Task.WhenAny(input, _setGameEnd.Task) != input || IsSettled)
                throw new OperationCanceledException("Game has ended.");
            var result = await input;
            SetPendingRequest(playerIndex);
            AisRecorder?.RecordInput(playerIndex, result);
            return result;
        }

        private Task SendRecordedOperation(int seat, ServerOperationType type, params object[] arguments)
        {
            var sending = AisRecorder == null
                ? Players[seat].SendAsync(type, arguments)
                : SendRecordedOperation(seat, Operation.Create(type, arguments));
            // Never split a group in the middle or re-enter publication from its own views.
            if (_batchPlayZones && Players[seat] is ClientPlayer client &&
                type != ServerOperationType.SetMyDeck && type != ServerOperationType.SetMyCemetery &&
                type != ServerOperationType.SetEnemyCemetery && (!sending.IsCompletedSuccessfully || client.PacketReady))
                return CompletePacket(sending, seat, client);
            return sending;
        }

        private Task SendRecordedOperation(int seat, Operation<ServerOperationType> operation)
        {
            AisRecorder?.RecordOperation(seat, operation);
            return Players[seat].SendAsync(operation);
        }

        private void SetPendingRequest(int playerIndex, params Operation<ServerOperationType>[] operations)
        {
            lock (_pendingRequests[playerIndex])
            {
                _pendingRequests[playerIndex].Clear();
                foreach (var operation in operations)
                    _pendingRequests[playerIndex].Add(operation);
            }
        }

        // Send a request that waits for an answer, remembering it so it can be resent after a reconnect
        private async Task SendRequestAsync(int playerIndex, Operation<ServerOperationType> operation,
            params Operation<ServerOperationType>[] pending)
        {
            // A reaction can pause a batch for a decision by either player.
            await FlushZoneUpdates();
            SetPendingRequest(playerIndex, pending.Length == 0 ? new[] { operation } : pending);
            await SendRecordedOperation(playerIndex, operation);
        }

        // Bring a reconnected player's client back to the current game state
        public Task<bool> ResendGameState(int playerIndex, Func<bool> claimOwnership = null) => _execution.Run(async () =>
        {
            if (IsSettled || !(Players[playerIndex] is ClientPlayer player))
                return false;
            if (claimOwnership != null && !claimOwnership()) return false;
            // operations queued while the player was away are covered by the full state below
            var twoPlayer = playerIndex == Player1Index ? TwoPlayer.Player1 : TwoPlayer.Player2;
            // No await until state and pending requests have been frozen together.
            var snapshot = new List<Operation<ServerOperationType>>
            {
                Operation.Create(ServerOperationType.SetAllInfo, GetAllInfo(twoPlayer)),
                Operation.Create(ServerOperationType.SetMyDeck, PlayersDeck[playerIndex].Select(x => x.Status).OrderBy(x => x.CardId).OrderByDescending(x => x.Group).ThenByDescending(x => x.Strength).ToList()),
                Operation.Create(ServerOperationType.SetMyCemetery, PlayersCemetery[playerIndex].Select(x => x.Status).ToList()),
                Operation.Create(ServerOperationType.SetEnemyCemetery, PlayersCemetery[AnotherPlayer(playerIndex)].Select(x => x.Status).ToList()),
                Operation.Create(ServerOperationType.SetCoinInfo, GameRound.ToPlayerIndex(this) == playerIndex)
            };
            List<Operation<ServerOperationType>> pending;
            lock (_pendingRequests[playerIndex])
            {
                pending = _pendingRequests[playerIndex].ToList();
            }
            snapshot.AddRange(pending);
            if (AisRecorder != null)
                foreach (var operation in snapshot) AisRecorder.RecordOperation(playerIndex, operation);
            player.ReplaceOperationList(snapshot);
            await player.SendOperactionList();
            return true;
        });

        public Task SendMessageBox(int playerIndex, string msg)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return SendRecordedOperation(playerIndex, ServerOperationType.MessageBox, msg);
        }

        // A message without an OK button that closes itself after a few seconds, optionally with a timer bar
        public Task SendMessageBoxAutoClose(int playerIndex, string msg, int seconds, bool showTimer = false)
        {
            if (HeadlessFastMode) return Task.CompletedTask;
            return SendRecordedOperation(playerIndex, ServerOperationType.MessageBoxAutoClose, msg, seconds, showTimer);

        }
        public async Task SendOperactionList()
        {
            if (HeadlessFastMode) return;
            await FlushZoneUpdates();
            if (Players[Player1Index] is ClientPlayer)
            {
                await ((ClientPlayer)Players[Player1Index]).SendOperactionList();
            }
            if (Players[Player2Index] is ClientPlayer)
            {
                await ((ClientPlayer)Players[Player2Index]).SendOperactionList();
            }
        }

        public CardEffect CreateEffectInstance(string effectId, GameCard targetCard)
        {
            return _gwentCardTypeService.CreateInstance(effectId, targetCard);
        }

        public Task AddTask(params Func<Task>[] task)
        {
            if (HeadlessFastMode) CheckHeadlessBudget();
            return OperactionList.AddLast(task);
        }

        // Initialize a spectator with all current game state
        private async Task InitializeSpectator(Viewer viewer)
        {
            // Send all game information (includes hands, board, points, etc.)
            await viewer.SendAsync(ServerOperationType.SetAllInfo, GetAllInfoForSpectator());
            
            // Send deck information for both players
            await viewer.SendAsync(ServerOperationType.SetMyDeck, GetDeckInfo(Player1Index));
            await viewer.SendAsync(ServerOperationType.SetEnemyDeck, GetDeckInfo(Player2Index));
            
            // Send cemetery information for both players
            await viewer.SendAsync(ServerOperationType.SetMyCemetery, PlayersCemetery[Player1Index].Select(x => x.Status).ToList());
            await viewer.SendAsync(ServerOperationType.SetEnemyCemetery, PlayersCemetery[Player2Index].Select(x => x.Status).ToList());
            
            // Send coin information if the game has started
            // The coin shows who goes first in the current round
            // RedCoin array stores who has the coin for each round (index 0, 1, 2)
            if (CurrentRoundCount >= 0 && CurrentRoundCount < 3 && RedCoin[CurrentRoundCount] != 0)
            {
                // Determine who has the coin in the current round
                int coinPlayerIndex = RedCoin[CurrentRoundCount];
                bool player1HasCoin = (coinPlayerIndex == Player1Index);
                await viewer.SendAsync(ServerOperationType.SetCoinInfo, player1HasCoin);
            }
            else if (RedCoin[0] == Player1Index || RedCoin[0] == Player2Index)
            {
                // Fallback: use round 1 coin info if current round info not available
                bool player1HasCoin = (RedCoin[0] == Player1Index);
                await viewer.SendAsync(ServerOperationType.SetCoinInfo, player1HasCoin);
            }
            
            // Send any pending operations that need to be resent (like mulligan or select menu operations)
            foreach (var op in PlayerToResendToViewerInfo[0])
            {
                await viewer.SendAsync(op);
            }
        }

        public bool JoinViewList(Viewer viewer)
            => _execution.Run(() => Task.FromResult(JoinViewListCore(viewer))).GetAwaiter().GetResult();

        private bool JoinViewListCore(Viewer viewer)
        {
            if (HeadlessFastMode || Players[Player2Index] is NeuralAIPlayer) return false;
            if (ViewList.All(x => x.CurrentUser.UserName != viewer.CurrentUser.UserName))
            {
                ViewList.Add(viewer);
                var player = Players[0];
                if (player is ClientPlayer)
                {
                    ((ClientPlayer)player).Receive += viewer.AddOperation;
                }
                if (player is AIPlayer)
                {
                    ((AIPlayer)player).Receive += viewer.AddOperation;
                }

                // Initialize spectator with all current game state
                _ = InitializeSpectator(viewer);

                return true;
            }
            return false;
        }

        public bool LeaveViewList(User user)
            => _execution.Run(() => Task.FromResult(LeaveViewListCore(user))).GetAwaiter().GetResult();

        private bool LeaveViewListCore(User user)
        {
            var viewer = ViewList.FirstOrDefault(x => x.CurrentUser.UserName == user.UserName);
            if (viewer != null)
            {
                var player = Players[0];
                if (player is ClientPlayer)
                {
                    ((ClientPlayer)player).Receive -= viewer.AddOperation;
                }
                if (player is AIPlayer)
                {
                    ((AIPlayer)player).Receive -= viewer.AddOperation;
                }
                ViewList.Remove(viewer);
                return true;
            }
            return false;
        }
    }
}
