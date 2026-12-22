using System.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;
using Alsein.Extensions.IO;
using Microsoft.AspNetCore.SignalR;

namespace Cynthia.Card.Server
{
    public class ClientPlayer : Player
    {
        public User CurrentUser { get; set; }
        // private (TaskCompletionSource<bool> Task, string Id) _nowOkTask;
        public Func<IHubContext<GwentHub>> _hub;
        public IList<object> OperactionList { get; set; } = new List<object>();
        private const int BufferedOperationLimit = 50;
        // During a play the game completes a packet with its pending views.
        // Explicit sends (including reconnect) always remain available.
        internal bool DeferAutoSend { get; set; }
        internal bool PacketReady
        {
            get { lock (OperactionList) return OperactionList.Count > BufferedOperationLimit; }
        }
        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        public ClientPlayer(User user, Func<IHubContext<GwentHub>> hub) : base()
        {
            PlayerName = user.PlayerName;
            CurrentAvatar = user.CurrentAvatar;
            CurrentBorder = user.CurrentBorder;
            CurrentTitle = user.CurrentTitle;
            CurrentUser = user;
            _hub = hub;
            Receive += async x =>
            {
                // await hub().Clients.Client(CurrentUser.ConnectionId).SendAsync("Test", "debug尝试");
                lock (OperactionList)
                {
                    OperactionList.Add(x.Result);
                }
                if (!DeferAutoSend && PacketReady)
                    await SendOperactionList();
                //await hub().Clients.Client(CurrentUser.ConnectionId).SendAsync("GameOperation", x.Result);
            };
        }
        public async Task SendOperactionList()
        {
            await _sendGate.WaitAsync();
            try
            {
            var tempList = default(IList<object>);
            lock (OperactionList)
            {
                if (OperactionList.Count == 0) return;
                tempList = OperactionList.ToList();
                OperactionList.Clear();
            }
            await _hub().Clients.Client(CurrentUser.ConnectionId).SendAsync("GameOperation", tempList);
            }
            finally { _sendGate.Release(); }
        }
        public void ClearOperactionList()
        {
            lock (OperactionList)
            {
                OperactionList.Clear();
            }
        }
        public void ReplaceOperationList(IEnumerable<Operation<ServerOperationType>> operations)
        {
            lock (OperactionList)
            {
                OperactionList.Clear();
                foreach (var operation in operations) OperactionList.Add(operation);
            }
        }
        public Task SendAsync(Operation<UserOperationType> operation) => _downstream.SendAsync(operation);
        public Task SendAsync(UserOperationType type, params object[] objs) => _downstream.SendAsync(Operation.Create(type, objs));
        public new Task<Operation<ServerOperationType>> ReceiveAsync() => _downstream.ReceiveAsync<Operation<ServerOperationType>>();
        public new event Func<TubeReceiveEventArgs, Task> Receive { add => _downstream.Receive += value; remove => _downstream.Receive -= value; }
    }
}
