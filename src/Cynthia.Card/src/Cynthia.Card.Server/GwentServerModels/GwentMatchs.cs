using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Cynthia.Card.AI;

namespace Cynthia.Card.Server
{
    public class GwentMatchs
    {
        // Readers (including the lobby) may enumerate while other tables finish.
        // Preserve insertion order for password matchmaking and iterate immutable snapshots.
        public sealed class RoomList : IReadOnlyCollection<GwentRoom>
        {
            private System.Collections.Immutable.ImmutableList<GwentRoom> _rooms =
                System.Collections.Immutable.ImmutableList<GwentRoom>.Empty;
            public int Count => System.Threading.Volatile.Read(ref _rooms).Count;
            public void Add(GwentRoom room) =>
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _rooms, list => list.Add(room));
            public void Remove(GwentRoom room) =>
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _rooms, list => list.Remove(room));
            public void Clear() =>
                System.Collections.Immutable.ImmutableInterlocked.Update(ref _rooms, list => list.Clear());
            public IEnumerator<GwentRoom> GetEnumerator() => System.Threading.Volatile.Read(ref _rooms).GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
        public RoomList GwentRooms { get; } = new RoomList();
        private Func<IHubContext<GwentHub>> _hub;
        private GwentCardDataService _gwentCardTypeServic;
        private GwentServerService _gwentService;
        private readonly AisPool _ais;
        private readonly NeuralInferenceService _inference;
        private readonly AisArchive _archive;
        public GwentMatchs(Func<IHubContext<GwentHub>> hub, GwentCardDataService gwentCardTypeService, GwentServerService gwentService,
            AisPool ais = null, NeuralInferenceService inference = null, AisArchive archive = null)
        {
            _hub = hub;
            _gwentCardTypeServic = gwentCardTypeService;
            _gwentService = gwentService;
            _ais = ais;
            _inference = inference;
            _archive = archive;
        }
        public void StartGame(GwentRoom room, bool isSpecial = false, bool isCountMMR = false)
            => _ = StartGameCore(room, isSpecial, isCountMMR);

        private async Task StartGameCore(GwentRoom room, bool isSpecial, bool isCountMMR,
            AisArchive.MatchReservation reservation = null)
        {
            try
            {
                async Task NotifyMatched()
                {
                    if (room.Player1 is ClientPlayer firstPlayer)
                        await _hub().Clients.Client(firstPlayer.CurrentUser.ConnectionId).SendAsync("MatchResult", true);
                    if (room.Player2 is ClientPlayer secondPlayer)
                        await _hub().Clients.Client(secondPlayer.CurrentUser.ConnectionId).SendAsync("MatchResult", true);
                }
                if (reservation == null) await NotifyMatched();
                //初始化房间
                var player1 = room.Player1;
                var player2 = room.Player2;
                var isAiMatch = player1 is AIPlayer || player2 is AIPlayer;
                Action<GameResult> gameOver = result => _gwentService.InvokeGameOver(result, isAiMatch, isCountMMR);
                GwentServerGame gwentGame;
                if (reservation != null && player1 is ClientPlayer human && player2 is NeuralAIPlayer bot)
                {
                    var id = Guid.NewGuid().ToString("N");
                    var started = DateTime.UtcNow;
                    var account = human.CurrentUser.UserName;
                    var nickname = human.PlayerName;
                    gwentGame = new GwentServerGame(human, bot, _gwentCardTypeServic, null, false, id);
                    var deck = gwentGame.PlayerBaseDeck[0].ToDeckModel();
                    var recorder = gwentGame.AisRecorder = new AisRecorder(gwentGame);
                    gwentGame.GameResultEvent = result =>
                    {
                        result.Id = id;
                        result.isRanked = false;
                        var queued = _archive.Enqueue(reservation, id, started, bot.Identity, account, nickname, deck,
                            result, recorder, gwentGame.RedCoin[0]);
                        _gwentService.InvokeGameOver(result, isAiMatch, false, summaryQueued: queued);
                    };
                }
                else if (player1 is ClientPlayer first && player2 is ClientPlayer second && first.CurrentUser.UserName != second.CurrentUser.UserName)
                {
                    var firstUser = first.CurrentUser;
                    var secondUser = second.CurrentUser;
                    var matchId = Guid.NewGuid().ToString("N");
                    // Register the finished human match before the result reaches either client, so the
                    // postgame GG button is authorized by a server receipt rather than by client names.
                    gameOver = result =>
                    {
                        // Use the same server id for the persisted GameResult and the GG receipt.
                        // This lets delayed GG settlement exclude its own match from prior-match checks.
                        result.Id = matchId;
                        _gwentService.RecordFinishedMatch(matchId, firstUser, secondUser, result.Time);
                        _gwentService.InvokeGameOver(result, isAiMatch, isCountMMR);
                    };
                    gwentGame = new GwentServerGame(player1, player2, _gwentCardTypeServic, gameOver, isSpecial, matchId);
                    // Rewards stay on the AI branch's fire-and-forget queue so round progression is never
                    // blocked; the queue now carries the match id and both display names for the
                    // authoritative same-opponent check performed at settlement time.
                    gwentGame.RoundWon = (winner, roundId, settledUtc) => _gwentService.QueueDailyCrown(
                        winner == 0 ? firstUser : secondUser,
                        winner == 0 ? secondUser : firstUser,
                        matchId, roundId, settledUtc);
                }
                else
                {
                    gwentGame = new GwentServerGame(player1, player2, _gwentCardTypeServic, gameOver, isSpecial);
                }
                // Publish a fully initialized AIS settlement target before notifying the client.
                room.CurrentGame = gwentGame;
                if (reservation != null) GwentRooms.Add(room);
                //开始游戏改变玩家状态
                if (room.Player1 is ClientPlayer)
                {
                    (room.Player1 as ClientPlayer).CurrentUser.UserState = room.Player2 is AIPlayer ? UserState.PlayWithAI : UserState.Play;
                }
                if (room.Player2 is ClientPlayer)
                {
                    (room.Player2 as ClientPlayer).CurrentUser.UserState = room.Player1 is AIPlayer ? UserState.PlayWithAI : UserState.Play;
                }
                if (reservation != null)
                {
                    // Publish room and owner synchronously. No SignalR I/O in the admission lock.
                    await Task.Yield();
                    await NotifyMatched();
                }
                await gwentGame.Play();
            }
            catch (Exception e)
            {
                // A match task failure must not leak the room or leave both users stuck in Play.
                NLog.LogManager.GetCurrentClassLogger().Error(e,
                    "Match task failed; releasing the room. Room={0}", room.RoomId);
            }
            finally
            {
                reservation?.Dispose();
                try { GameEnd(room); }
                catch (Exception error) { NLog.LogManager.GetCurrentClassLogger().Error(error, "Room cleanup failed. Room={0}", room.RoomId); }
                try { _gwentService.InovkeUserChanged(); }
                catch (Exception error) { NLog.LogManager.GetCurrentClassLogger().Warn(error, "User list notification failed after room cleanup. Room={0}", room.RoomId); }
            }
        }

        internal sealed record AisChallenge(string Faction, int Rank)
        {
            internal bool IsRandom => Faction == null;
            internal AisDeck Find(AisPool pool) =>
                pool?.Decks.FirstOrDefault(d => d.Faction == Faction && d.Rank == Rank);
        }

        // Match the longer codes before "aiss", which also starts "aisst" and "aissk".
        private static readonly (string Prefix, string Faction)[] AisPrefixes = {
            ("aismo", "Monsters"), ("aisng", "Nilfgaard"), ("aisnr", "NorthernRealms"),
            ("aisst", "ScoiaTael"), ("aissk", "Skellige"),
            ("aisg", "Monsters"), ("aisd", "Nilfgaard"), ("aisb", "NorthernRealms"),
            ("aiss", "ScoiaTael"), ("aisq", "Skellige")
        };

        internal static AisChallenge ParseAis(string password)
        {
            var code = password.AsSpan();
            if (!code.StartsWith("ais", StringComparison.OrdinalIgnoreCase)) return null;
            if (code.EndsWith("#f", StringComparison.OrdinalIgnoreCase)) code = code[..^2];
            else if (code[^1] == '#') code = code[..^1];
            if (code.Length == 3) return new AisChallenge(null, 0);
            foreach (var (prefix, faction) in AisPrefixes)
            {
                if (!code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var digits = code[prefix.Length..];
                // Rank zero reserves malformed challenges without entering a legacy room.
                return new AisChallenge(faction, digits.IndexOfAnyExceptInRange('0', '9') < 0 &&
                    int.TryParse(digits, out int rank) ? rank : 0);
            }
            return null;
        }

        internal static bool IsAis(string password) => ParseAis(password) != null;

        internal bool AisAvailable => _ais != null && _archive != null && _inference?.IsReady() == true;

        public bool PlayerJoin(ClientPlayer player, string password)
        {
            // Handle both forced suffixes before the legacy ai* wildcard can select a human.
            var challenge = ParseAis(password);
            if (challenge != null)
            {
                var opponent = challenge.IsRandom ? null : challenge.Find(_ais);
                if (!challenge.IsRandom && opponent == null) return false;
                if (!AisAvailable || !player.Deck.IsBasicDeck()) return false;
                var reservation = _archive?.TryReserveMatch();
                if (reservation == null) return false;
                try
                {
                    var room = new GwentRoom(player, password);
                    room.AddPlayer(new NeuralAIPlayer(opponent ?? _archive.DrawOpponent(), _inference));
                    _ = StartGameCore(room, false, false, reservation);
                    return true;
                }
                catch
                {
                    reservation.Dispose();
                    player.CurrentUser.UserState = UserState.Standby;
                    throw;
                }
            }
            JoinLegacyRoom(player, password);
            return true;
        }

        private void JoinLegacyRoom(ClientPlayer player, string password)
        {
            //判断是否是特殊密码
            if (password.ToLower().EndsWith("#f") || password.ToLower().EndsWith("#"))
            {
                switch (password.ToLower().Replace("#f", "").TrimEnd('#').Replace("special", ""))
                {
                    case "ai":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new GeraltNovaAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "aild":
                    case "ldai":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new GeraltNovaAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai1":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new SoldierTrainAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai1ld":
                    case "ldai1":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new SoldierTrainAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai2":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new MillAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai2ld":
                    case "ldai2":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new MillAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai3":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new AuberonKingAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai3ld":
                    case "ldai3":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new AuberonKingAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai4":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new IronFalconAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai4ld":
                    case "ldai4":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new IronFalconAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai5":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new ReaverHunterAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai5ld":
                    case "ldai5":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new ReaverHunterAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    default:
                        break;
                }
            }

            foreach (var room in GwentRooms)
            {
                //如果这个房间正在等待玩家加入,并且密匙成功配对
                if (!room.IsReady && ((room.Password.ToLower() == password.ToLower() && !room.InBlacklist(player)) || (room.Password == string.Empty && password.ToLower().StartsWith("ai"))))
                {
                    room.AddPlayer(player);
                    if (room.IsReady)
                    {
                        StartGame(room, password.ToLower() == "ld", room.Password == "rank");
                        return;
                    }
                }
            }
            if (password == string.Empty)
            {
                //普通匹配(其实是以空白为密匙进行匹配)
                player.CurrentUser.UserState = UserState.Match;
            }

            else
            {
                switch (password.ToLower().Replace("#f", "").TrimEnd('#').Replace("special", ""))
                {
                    case "ai":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new GeraltNovaAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "aild":
                    case "ldai":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new GeraltNovaAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai1":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new SoldierTrainAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai1ld":
                    case "ldai1":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new SoldierTrainAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai2":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new MillAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai2ld":
                    case "ldai2":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new MillAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai3":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new AuberonKingAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai3ld":
                    case "ldai3":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new AuberonKingAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai4":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new IronFalconAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai4ld":
                    case "ldai4":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new IronFalconAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    case "ai5":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new ReaverHunterAI());
                            GwentRooms.Add(room);
                            StartGame(room);
                            return;
                        }
                    case "ai5ld":
                    case "ldai5":
                        {
                            var room = new GwentRoom(player, password);
                            room.AddPlayer(new ReaverHunterAI());
                            GwentRooms.Add(room);
                            StartGame(room, true);
                            return;
                        }
                    default:
                        break;
                }
                //以密匙模式进行匹配
                player.CurrentUser.UserState = UserState.PasswordMatch;
            }
            GwentRooms.Add(new GwentRoom(player, password));
            return;
        }
        public async Task<bool> StopMatch(string ConnectionId)
        {   //停止匹配,如果玩家没有正在匹配,返回false
            foreach (var room in GwentRooms)
            {
                //遍历所有的房间
                //上下两个if效果等同,判断在未准备的房间中是否存在取消准备的玩家,如果有
                if (!room.IsReady && room.Player1 != null && room.Player1 is ClientPlayer && (room.Player1 as ClientPlayer).CurrentUser.ConnectionId == ConnectionId)
                {
                    //将这个玩家的状态设置为 "闲置"
                    (room.Player1 as ClientPlayer).CurrentUser.UserState = UserState.Standby;
                    //删除掉这个房间
                    GwentRooms.Remove(room);
                    //发送匹配结果,false
                    await _hub().Clients.Client((room.Player1 as ClientPlayer).CurrentUser.ConnectionId).SendAsync("MatchResult", false);
                    //将用户中的"当前玩家"设置为空
                    (room.Player1 as ClientPlayer).CurrentUser.CurrentPlayer = null;
                    //成功停止了匹配所以返回true
                    return true;
                }
                else if (!room.IsReady && room.Player2 != null && room.Player2 is ClientPlayer && (room.Player2 as ClientPlayer).CurrentUser.ConnectionId == ConnectionId)
                {
                    (room.Player2 as ClientPlayer).CurrentUser.UserState = UserState.Standby;
                    GwentRooms.Remove(room);
                    await _hub().Clients.Client((room.Player2 as ClientPlayer).CurrentUser.ConnectionId).SendAsync("MatchResult", false);
                    (room.Player2 as ClientPlayer).CurrentUser.CurrentPlayer = null;
                    return true;
                }
            }
            //没能停止匹配返回false
            return false;
        }
        public void GameEnd(GwentRoom room)
        {
            //结束游戏恢复玩家状态
            if (room.Player1 is ClientPlayer)
            {
                (room.Player1 as ClientPlayer).CurrentUser.UserState = UserState.Standby;
                (room.Player1 as ClientPlayer).CurrentUser.CurrentPlayer = null;
            }
            if (room.Player2 is ClientPlayer)
            {
                (room.Player2 as ClientPlayer).CurrentUser.UserState = UserState.Standby;
                (room.Player2 as ClientPlayer).CurrentUser.CurrentPlayer = null;
            }
            //删除房间
            GwentRooms.Remove(room);
        }
        public bool PlayerLeave(string connectionId, Exception exception = null, bool isSurrender = false)
        {   //对局中离开, 如果玩家没有正在对局,返回false
            foreach (var room in GwentRooms)
            {
                if (room.IsReady && room.Player1 is ClientPlayer && (room.Player1 as ClientPlayer).CurrentUser.ConnectionId == connectionId)
                {
                    //强制结束游戏,将获胜方设定为玩家2(待补充)
                    _ = room.CurrentGame.GameEnd(room.CurrentGame.Player2Index, exception, isSurrender);
                    return true;
                }
                if (room.IsReady && room.Player2 is ClientPlayer && (room.Player2 as ClientPlayer).CurrentUser.ConnectionId == connectionId)
                {
                    //强制结束游戏,将获胜方设定为玩家2(待补充)
                    _ = room.CurrentGame.GameEnd(room.CurrentGame.Player1Index, exception, isSurrender);
                    return true;
                }
            }
            return false;
        }
        // Find the running game of a player, with the player's index in that game
        private (GwentServerGame Game, int PlayerIndex)? FindGame(ClientPlayer player)
        {
            foreach (var room in GwentRooms.ToList())
            {
                if (!room.IsReady || room.CurrentGame == null || room.CurrentGame.IsFinished)
                    continue;
                if (room.Player1 == player)
                    return (room.CurrentGame, room.CurrentGame.Player1Index);
                if (room.Player2 == player)
                    return (room.CurrentGame, room.CurrentGame.Player2Index);
            }
            return null;
        }

        public bool IsInGame(ClientPlayer player) => FindGame(player) != null;
        public Task PlayerOperation(ClientPlayer player, User owner, Operation<UserOperationType> operation)
        {
            var found = FindGame(player);
            return found?.Game.AcceptInput(player, owner, operation) ?? Task.CompletedTask;
        }

        // The player lost the connection; the game waits for a reconnect instead of ending
        public async Task PlayerDisconnected(ClientPlayer player, int waitSeconds, User disconnectedOwner = null)
        {
            var found = FindGame(player);
            if (found == null)
                return;
            var (game, playerIndex) = found.Value;
            await game.RunGameAction(async () =>
            {
            if (game.IsFinished || (disconnectedOwner != null && player.CurrentUser != disconnectedOwner)) return;
            var enemyIndex = game.AnotherPlayer(playerIndex);
            // a locale key, translated by the client; shown without an OK button and with a timer bar
            await game.SendMessageBoxAutoClose(enemyIndex, "PopupWindow_OpponentDisconnected", waitSeconds, showTimer: true);
            if (game.Players[enemyIndex] is ClientPlayer enemy)
                await enemy.SendOperactionList();
            });
        }

        // The player is back on a new connection; send the current game state again
        public async Task<bool> PlayerReconnected(ClientPlayer player, Func<bool> claimOwnership = null)
        {
            var found = FindGame(player);
            if (found == null)
                return false;
            var (game, playerIndex) = found.Value;
            if (!await game.ResendGameState(playerIndex, claimOwnership)) return false;
            await game.RunGameAction(async () =>
            {
            if (game.IsFinished) return;
            var enemyIndex = game.AnotherPlayer(playerIndex);
            await game.SendMessageBoxAutoClose(enemyIndex, "PopupWindow_OpponentReconnected", 3);
            if (game.Players[enemyIndex] is ClientPlayer enemy)
                await enemy.SendOperactionList();
            });
            return true;
        }

        // JoinViewList
        public bool JoinViewList(User user, string roomId)
        {
            foreach (var room in GwentRooms)
            {
                if (room.RoomId == roomId && room.IsReady)
                {
                    return room.CurrentGame.JoinViewList(new Viewer(user, _hub));
                }
            }
            return false;
        }

        public bool LeaveViewList(User user, string roomId)
        {
            if (roomId == "")
            {
                foreach (var room in GwentRooms)
                {
                    if (room.IsReady && room.CurrentGame.ViewList.Any(x => x.CurrentUser.ConnectionId == user.ConnectionId))
                    {
                        return room.CurrentGame.LeaveViewList(user);
                    }
                }
                return true;
            }

            foreach (var room in GwentRooms)
            {
                if (room.RoomId == roomId && room.IsReady)
                {
                    return room.CurrentGame.LeaveViewList(user);
                }
            }
            return true;
        }
    }
}
