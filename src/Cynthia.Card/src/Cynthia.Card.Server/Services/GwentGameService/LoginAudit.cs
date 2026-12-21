using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Cynthia.Card.Server
{
    public interface ILoginAudit
    {
        void Enqueue(LoginAuditEntry entry);
    }

    // Snapshot only the fields needed for support. Never persist a User, a credential,
    // or the SignalR connection identifier.
    public sealed class LoginAuditEntry
    {
        public string Id { get; private set; } = Guid.NewGuid().ToString("N");
        public DateTime AtUtc { get; private set; } = DateTime.UtcNow;
        public string Event { get; private set; }
        public string UserName { get; private set; }
        public string SessionId { get; private set; }
        public string Ip { get; private set; }
        public string PreviousSessionId { get; private set; }
        public DateTime? PreviousLoginUtc { get; private set; }
        public string PreviousIp { get; private set; }
        public bool? SameConnection { get; private set; }

        internal LoginAuditEntry(string eventName, User current, User previous = null)
        {
            Event = eventName;
            UserName = current.UserName;
            SessionId = current.AuditSessionId;
            Ip = current.LoginIp;
            if (previous == null) return;
            PreviousSessionId = previous.AuditSessionId;
            PreviousLoginUtc = previous.LoginUtc;
            PreviousIp = previous.LoginIp;
            SameConnection = current.ConnectionId == previous.ConnectionId;
        }
    }

    // Never wait for audit storage under the login gate or the game ownership lock.
    internal sealed class LoginAuditWriter : ILoginAudit, IHostedService, IDisposable
    {
        private readonly IMongoCollection<LoginAuditEntry> _entries;
        private readonly ILogger<LoginAuditWriter> _logger;
        private readonly Channel<LoginAuditEntry> _queue = Channel.CreateBounded<LoginAuditEntry>(
            new BoundedChannelOptions(1024) { SingleReader = true });
        private readonly CancellationTokenSource _abort = new CancellationTokenSource();
        private Task _worker = Task.CompletedTask;
        private int _dropped;

        public LoginAuditWriter(IMongoClient client, ILogger<LoginAuditWriter> logger)
        {
            // Separate from the game databases that may be copied between realms.
            _entries = client.GetDatabase("gwent_audit").GetCollection<LoginAuditEntry>("logins");
            _logger = logger;
        }

        public void Enqueue(LoginAuditEntry entry)
        {
            if (!_queue.Writer.TryWrite(entry)) Interlocked.Increment(ref _dropped);
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _worker = WriteAsync(_abort.Token);
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _queue.Writer.TryComplete();
            using (cancellationToken.Register(_abort.Cancel))
                await _worker;
        }

        private async Task WriteAsync(CancellationToken token)
        {
            var keys = Builders<LoginAuditEntry>.IndexKeys;
            var indexes = new[]
            {
                new CreateIndexModel<LoginAuditEntry>(keys.Ascending(x => x.AtUtc),
                    new CreateIndexOptions { ExpireAfter = TimeSpan.FromDays(30) }),
                new CreateIndexModel<LoginAuditEntry>(keys.Ascending(x => x.UserName).Descending(x => x.AtUtc))
            };
            LoginAuditEntry pending = null;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await _entries.Indexes.CreateManyAsync(indexes, cancellationToken: token);
                        while (pending != null || await _queue.Reader.WaitToReadAsync(token))
                        {
                            if (pending == null && !_queue.Reader.TryRead(out pending)) continue;
                            // A retry after an ambiguous write must not duplicate the event.
                            await _entries.ReplaceOneAsync(x => x.Id == pending.Id, pending,
                                new ReplaceOptions { IsUpsert = true }, token);
                            pending = null;
                            var dropped = Interlocked.Exchange(ref _dropped, 0);
                            if (dropped > 0) _logger.LogWarning("Login audit queue dropped {Count} events.", dropped);
                        }
                        return;
                    }
                    catch (Exception error) when (!(error is OperationCanceledException && token.IsCancellationRequested))
                    {
                        _logger.LogWarning("Login audit write failed ({ErrorType}). Retrying.", error.GetType().Name);
                        await Task.Delay(TimeSpan.FromSeconds(5), token);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        public void Dispose() => _abort.Dispose();
    }
}
