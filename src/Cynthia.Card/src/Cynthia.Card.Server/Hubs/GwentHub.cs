using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using System.Linq;
using Cynthia.Card.Common.Models;
using Cynthia.Card.AI;
namespace Cynthia.Card.Server
{
    public class GwentHub : Hub
    {
        public GwentServerService _gwentServerService;

        public GwentHub(GwentServerService gwentServerService) => _gwentServerService = gwentServerService;

        //注册
        public Task<bool> Register(string username, string password, string playername) => _gwentServerService.Register(username, password, playername);

        //登录
        public Task<UserInfo> Login(string username, string password)
        {
            var peer = Context.GetHttpContext()?.Connection.RemoteIpAddress;
            var user = new User(username, Context.ConnectionId)
            {
                LoginIp = peer?.IsIPv4MappedToIPv6 == true ? peer.MapToIPv4().ToString() : peer?.ToString()
            };
            return _gwentServerService.Login(user, password, Context.ConnectionAborted);
        }
        public Task<PremiumCollectionResult> GetPremiumCollection() => _gwentServerService.GetPremiumCollection(Context.ConnectionId);
        public Task<DailyQuestResult> GetDailyQuests() => _gwentServerService.GetDailyQuests(Context.ConnectionId);
        public Task<PremiumCollectionResult> CraftPremium(string cardId) => _gwentServerService.CraftPremium(Context.ConnectionId, cardId);

        public Task<PremiumCollectionResult> CraftPremiumCopy(string cardId, string requestId) =>
            _gwentServerService.CraftPremiumCopy(Context.ConnectionId, cardId, requestId);
        // Legacy Unity serializes bool arguments as strings. Use an explicit 0/1 wire value.
        public Task<PremiumCollectionResult> SelectPremium(string cardId, int premium) => premium == 0 || premium == 1
            ? _gwentServerService.SelectPremium(Context.ConnectionId, cardId, premium == 1)
            : Task.FromResult(new PremiumCollectionResult { Status = "invalid_selection" });

        // update the userinfo when loading GameScene to update the avatars/borders/titles
        public async Task<UserInfo> QueryUserInfo(string username, string password) => await _gwentServerService.QueryUserInfo(username, password);
        
        //上传卡组码
        public bool AddDeckCode(string deckCode) => _gwentServerService.AddDeck(Context.ConnectionId, deckCode.DeCompressToDeck());

        //上传卡组码
        public bool AddDeckCodeWithName(string deckCode, string deckName)
        {
            var deck = deckCode.DeCompressToDeck();
            if (deckName != null)
            {
                deck.Name = deckName;
            }
            return _gwentServerService.AddDeck(Context.ConnectionId, deckCode.DeCompressToDeck());
        }

        //上传卡组
        public bool AddDeck(DeckModel deck) => _gwentServerService.AddDeck(Context.ConnectionId, deck);

        //删除卡组
        public bool RemoveDeck(string id) => _gwentServerService.RemoveDeck(Context.ConnectionId, id);
        public bool SwapDecks(string firstDeckId, string secondDeckId) => _gwentServerService.SwapDecks(Context.ConnectionId, firstDeckId, secondDeckId);
        

        //修改卡组
        public bool ModifyDeck(string id, DeckModel deck) => _gwentServerService.ModifyDeck(Context.ConnectionId, id, deck);
        public bool ModifyBlacklist(BlacklistModel blacklist) => _gwentServerService.ModifyBlacklist(Context.ConnectionId, blacklist);


        //开始匹配(老api),算作空密码匹配
        public bool Match(string deckId) => NewMatch(deckId, 0);
        public bool NewMatch(string deckId, int usingBlacklist) => NewMatchOfPassword(deckId, string.Empty, usingBlacklist);

        //使用密码匹配
        public bool MatchOfPassword(string deckId, string password) => NewMatchOfPassword(deckId, password, 0);

        public bool NewMatchOfPassword(string deckId, string password, int usingBlacklist) => _gwentServerService.Match(Context.ConnectionId, deckId, password, usingBlacklist);
        public Task<bool> SendGG(string MyName, string EnemyName) => _gwentServerService.SendGG(Context.ConnectionId, MyName, EnemyName);

        public Task<bool> SendTaunt(string EnemyName, string tauntID)  => _gwentServerService.SendTaunt(EnemyName, tauntID);
        
        public Task<bool> UpdateAvatar(string playername, string AvatarID) // set Current Avatar
        {           
            return _gwentServerService.UpdateAvatar(playername, AvatarID);
        }
        public Task<bool> UpdateBorder(string playername, string BorderID) // set Current Border
        {           
            return _gwentServerService.UpdateBorder(playername, BorderID);
        }
        public Task<bool> UpdateTitle(string playername, string TitleID) // Set Current Title
        {           
            return _gwentServerService.UpdateTitle(playername, TitleID);
        }
        //
        //停止匹配
        public async Task<bool> StopMatch() => await _gwentServerService.StopMatch(Context.ConnectionId);
        public bool Surrender() => _gwentServerService.Surrender(Context.ConnectionId); // 投降

        public bool JoinViewList(string roomId) => _gwentServerService.JoinViewList(Context.ConnectionId, roomId);

        public bool LeaveViewList(string roomId) => _gwentServerService.LeaveViewList(Context.ConnectionId, roomId);

        public string GetCardMapVersion()
        {
            return GwentMap.CardMapVersion.ToString();
        }
        public string GetTrinketMapVersion() // get the version of the Trinket Map to decide if it needs an update
        {
            return TrinketMap.TrinketMapVersion.ToString();
        }

        public string GetCardMap() => _gwentServerService.GetCardMap();
        public string GetAvatarMap() => _gwentServerService.GetAvatarMap(); // retreive avatar info from server
        public string GetBorderMap() => _gwentServerService.GetBorderMap(); // retreive border info from server
        public string GetTitleMap() => _gwentServerService.GetTitleMap(); // retreive title info from server
        public string GetGameLocales() => _gwentServerService.GetGameLocales();
        public string GetGameLocalesVersion() => _gwentServerService.GetGameLocalesVersion();

        public async Task<string> GetLatestVersion() => await _gwentServerService.GetLatestVersion(Context.ConnectionId);

        public async Task<string> GetNotes() => await _gwentServerService.GetNotes(Context.ConnectionId);

        public async Task<string> GetNotesEN() => await _gwentServerService.GetNotesEN(Context.ConnectionId);

        public Task<string> GetLocalizedNotes(string language) => _gwentServerService.GetLocalizedNotes(Context.ConnectionId, language);

        public async Task<string> GetDownloadLink() => await _gwentServerService.GetDownloadLink(Context.ConnectionId);   


        public async Task<string> GetLatestClientVersion() => await _gwentServerService.GetLatestClientVersion(Context.ConnectionId); // unused function

        // Clear newly unlocked trinkets for the current user
        public async Task<bool> ClearNewlyUnlockedTrinkets(string username)
        {
            if (username != null)
            {
                await _gwentServerService.ClearNewlyUnlockedTrinkets(username);
            }
            return true;
        }

        //获取在线人数
        public async Task<int> GetUserCount()
        {
            await Task.CompletedTask;
            return _gwentServerService.GetUserCount();//(Context.ConnectionId);
        }
        public async Task<int> GetUsersInMatchCount()
        {
            await Task.CompletedTask;
            return _gwentServerService.GetUsersInMatchCount();
        }
        
        public async Task<int> GetUsersInRankedCount()
        {
            await Task.CompletedTask;
            return _gwentServerService.GetUsersInRankedCount();
        }
        public async Task<int> GetUsersInCasualCount()
        {
            await Task.CompletedTask;
            return _gwentServerService.GetUsersInCasualCount();
        }
        public async Task<int> GetUsersvsAICount()
        {
            await Task.CompletedTask;
            return _gwentServerService.GetUsersvsAICount();
        }
        public async Task<int> GetIsRankQueue()
        {
            await Task.CompletedTask;
            return _gwentServerService.GetIsRankQueue();
        }
        public async Task<int> GetIsCasualQueue()
        {
            await Task.CompletedTask;
            return _gwentServerService.GetIsCasualQueue();
        }

        public int GetPalyernameMMR(string Palyername) => _gwentServerService.GetPalyernameMMR(Palyername);

        public Tuple<int,int> GetPalyernameMMRandPeak(string Palyername) => _gwentServerService.GetPalyernameMMRandPeak(Palyername);


        public int[] GetPlayernameStreak(string Palyername) => _gwentServerService.GetPlayernameStreak(Palyername);

        public IList<SeasonInfo> GetSeasons() => _gwentServerService.GetSeasons();

        public async Task<SeasonInfo> GetSeasonData(bool active, int id) => await _gwentServerService.GetSeasonData(active, id);

        /*public Task<Tuple<string, DateTime, string, int, string>> GetSeasonData(bool active, int id)
        {
            try
            {
                var result = _gwentServerService.GetSeasonData(active, id);
                return Task.FromResult(result);
            }
            catch(Exception ex)
            {
                throw new HubException("Cant load season data.");
            }
        }*/


        public IList<string> GetUserMessages(string playername) => _gwentServerService.GetUserMessages(Context.ConnectionId);
        public Task<bool> RemoveUserMessage(string username, int messageId) => _gwentServerService.RemoveUserMessage(Context.ConnectionId, username, messageId);
        public IList<SeasonReward> GetSeasonRewards(int seasonID, string type) => _gwentServerService.GetSeasonRewards(seasonID, type);

        public IList<Tuple<string, int>> GetAllMMR(int offset, int limit) => _gwentServerService.GetAllMMR(offset, limit);
        public IList<Tuple<string, string, string, string, int, int, IList<int[]>>> GetAllMMRExtended(int offset, int limit) => _gwentServerService.GetAllMMRExtended(offset, limit);

        public Tuple<IList<Tuple<string, int>>, IList<Tuple<string, string, string>>, IList<Tuple<string, string, string>>> GetUsers()
        {
            var (notInGameUsers, vsHumanUsers, vsAiUsers) = _gwentServerService.GetUsersWithRoomId();
            var notInGameUsersList = notInGameUsers.SelectMany(x => x.Select(y => new Tuple<string, int>(y.PlayerName, (int)x.Key))).ToList();
            var vsHumanUsersList = vsHumanUsers.Select(x => new Tuple<string, string, string>(x.Item1, x.Item2, x.Item3)).ToList();
            var vsAiUsersList = vsAiUsers.Select(x => new Tuple<string, string, string>(x.Item1, x.Item2, x.Item3)).ToList();
            return new Tuple<IList<Tuple<string, int>>, IList<Tuple<string, string, string>>, IList<Tuple<string, string, string>>>(notInGameUsersList, vsHumanUsersList, vsAiUsersList);
        }

        //游戏内玩家操作
        public Task GameOperation(Operation<UserOperationType> operation)
        {
            var result = _gwentServerService.GameOperation(operation, Context.ConnectionId);
            return result;
        }

        //重新连接
        public Task<bool> Reconnect() => _gwentServerService.Reconnect(Context.ConnectionId);

        //连接中断
        public override Task OnDisconnectedAsync(Exception exception)
        {
            return _gwentServerService.Disconnect(Context.ConnectionId, exception);//, true);
        }
    }
}
