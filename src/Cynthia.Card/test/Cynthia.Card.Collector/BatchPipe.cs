using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Cynthia.Card.AI.Neural;

internal readonly record struct Reply(int Action, float LogProb, float Value);

// A slot belongs to the sender until its message is published, then belongs to
// the receiver until every reply has been validated. The other slot can be
// packed and published in the meantime.
internal sealed class BatchPipe : IDisposable
{
    private const int Magic = 0x47575431;
    private const int Schema = 1;
    private const int SlotSize = 16 * 1024 * 1024;
    private const int SlotPrefix = 64;
    private const int IdentitySize = 32;
    private const int ReplySize = 40;
    private const int MessageSize = 32;
    private static readonly TimeSpan InferenceTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BarrierTimeout = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Queue<Request> _queue = new();
    private readonly Batch?[] _slots = new Batch?[2];
    private readonly int _batchSize;
    private readonly int _waitMs;
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _view;
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Thread _sender;
    private readonly Thread _receiver;
    private Exception? _failure;
    private WaveBarrier? _barrier;
    private int _sequence;
    private int _disposed;

    internal BatchPipe(string name, int batchSize, int waitMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        ArgumentOutOfRangeException.ThrowIfNegative(waitMs);
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("The inference wire requires little-endian floats.");

        _batchSize = batchSize;
        _waitMs = waitMs;
        _map = MemoryMappedFile.CreateNew(name, 2L * SlotSize);
        MemoryMappedViewAccessor? view = null;
        NamedPipeServerStream? pipe = null;
        try
        {
            _view = view = _map.CreateViewAccessor();
            _pipe = pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(InferenceTimeout);
            try
            {
                _pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException("Inference client did not connect within 60 seconds.", ex);
            }

            _sender = new Thread(SendLoop) { IsBackground = true, Name = "Inference sender" };
            _receiver = new Thread(ReceiveLoop) { IsBackground = true, Name = "Inference receiver" };
            _sender.Start();
            try
            {
                _receiver.Start();
            }
            catch (Exception ex)
            {
                Fail(ex);
                _sender.Join();
                throw;
            }
        }
        catch
        {
            pipe?.Dispose();
            view?.Dispose();
            _map.Dispose();
            _shutdown.Dispose();
            throw;
        }
    }

    internal Task<Reply> Infer(PublicObservation obs, int table, int game, int step, int seat, int policy, int version)
    {
        ArgumentNullException.ThrowIfNull(obs);
        if (obs.Count <= 0 || obs.Choices <= 0 ||
            obs.Entities.Length % PublicObservation.EntityWidth != 0 ||
            obs.Actions.Length % PublicObservation.ActionWidth != 0 ||
            !Fits(1, obs.Count, obs.Choices))
        {
            var ex = new InvalidDataException("Invalid observation size for the inference wire.");
            Fail(ex);
            return Task.FromException<Reply>(ex);
        }

        lock (_gate)
        {
            if (_failure is not null) return Task.FromException<Reply>(_failure);
            if (_barrier is not null)
                return Task.FromException<Reply>(new InvalidOperationException("Inference submitted during a wave barrier."));
            var request = new Request(obs, table, game, step, seat, policy, version);
            _queue.Enqueue(request);
            Monitor.PulseAll(_gate);
            return request.Completion.Task;
        }
    }

    internal Task Barrier(int wave, int games)
    {
        lock (_gate)
        {
            if (_failure is not null) return Task.FromException(_failure);
            if (_barrier is not null || _queue.Count != 0 || _slots[0] is not null || _slots[1] is not null)
                return Task.FromException(new InvalidOperationException("Wave barrier requires all inference requests to have completed."));
            _barrier = new WaveBarrier(wave, games);
            Monitor.PulseAll(_gate);
            return _barrier.Completion.Task;
        }
    }

    private void SendLoop()
    {
        try
        {
            while (true)
            {
                Batch? batch = null;
                WaveBarrier? barrier = null;
                lock (_gate)
                {
                    while (_failure is null)
                    {
                        if (_barrier is { SentAt: null } pendingBarrier)
                        {
                            barrier = pendingBarrier;
                            break;
                        }
                        int slot = _slots[0] is null ? 0 : _slots[1] is null ? 1 : -1;
                        if (slot >= 0 && _queue.TryPeek(out var first))
                        {
                            batch = new Batch(slot, checked(++_sequence), first.Version, first.EnqueuedAt);
                            _slots[slot] = batch;
                            break;
                        }
                        Monitor.Wait(_gate);
                    }
                    if (_failure is not null) return;
                }

                if (batch is not null)
                {
                    if (!Collect(batch)) return;
                    Pack(batch);
                    // Publish the entire mapped payload before notifying the client.
                    Thread.MemoryBarrier();
                    lock (_gate)
                    {
                        if (_failure is not null) return;
                        batch.SentAt = Stopwatch.GetTimestamp();
                        Monitor.PulseAll(_gate);
                    }
                    Write(batch.Message, InferenceTimeout);
                }
                else if (barrier is not null)
                {
                    lock (_gate)
                    {
                        if (_failure is not null) return;
                        barrier.SentAt = Stopwatch.GetTimestamp();
                        Monitor.PulseAll(_gate);
                    }
                    Write(barrier.Message, BarrierTimeout);
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private bool Collect(Batch batch)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_failure is not null) return false;
                while (_queue.TryPeek(out var next))
                {
                    int entities = Math.Max(batch.Entities, next.Observation.Count);
                    int actions = Math.Max(batch.Actions, next.Observation.Choices);
                    if (next.Version != batch.Version || !Fits(batch.Requests.Count + 1, entities, actions))
                        return true;
                    batch.Requests.Add(_queue.Dequeue());
                    batch.Entities = entities;
                    batch.Actions = actions;
                    if (batch.Requests.Count == _batchSize) return true;
                }
                if (Stopwatch.GetElapsedTime(batch.FirstEnqueuedAt).TotalMilliseconds >= _waitMs)
                    return true;
            }
            // A timed Monitor.Wait can overshoot this 1–2 ms coalescing window
            // on Windows. Yield on the dedicated sender until the deadline.
            Thread.Yield();
        }
    }

    private static bool Fits(int count, int entities, int actions) =>
        SlotPrefix + (long)count * (IdentitySize + ReplySize +
            (long)entities * PublicObservation.EntityWidth * sizeof(float) +
            (long)actions * PublicObservation.ActionWidth * sizeof(float)) <= SlotSize;

    private unsafe void Pack(Batch batch)
    {
        int count = batch.Requests.Count;
        int entityStride = batch.Entities * PublicObservation.EntityWidth * sizeof(float);
        int actionStride = batch.Actions * PublicObservation.ActionWidth * sizeof(float);
        int entityBase = SlotPrefix + count * IdentitySize;
        int actionBase = entityBase + count * entityStride;
        int replyBase = actionBase + count * actionStride;

        byte* pointer = null;
        var handle = _view.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref pointer);
        try
        {
            var slot = new Span<byte>(pointer + _view.PointerOffset + batch.Slot * SlotSize, SlotSize);
            for (int i = 0; i < count; i++)
            {
                Request request = batch.Requests[i];
                var identity = slot.Slice(SlotPrefix + i * IdentitySize, IdentitySize);
                WriteIdentity(identity, request);
                WriteInt(identity, 6, request.Observation.Count);
                WriteInt(identity, 7, request.Observation.Choices);

                var entities = MemoryMarshal.AsBytes(request.Observation.Entities.AsSpan());
                var entityRow = slot.Slice(entityBase + i * entityStride, entityStride);
                entities.CopyTo(entityRow);
                entityRow[entities.Length..].Clear();

                var actions = MemoryMarshal.AsBytes(request.Observation.Actions.AsSpan());
                var actionRow = slot.Slice(actionBase + i * actionStride, actionStride);
                actions.CopyTo(actionRow);
                actionRow[actions.Length..].Clear();
            }

            // Poison the previous response region to reject an echo without fresh replies.
            slot.Slice(replyBase, count * ReplySize).Fill(0xff);
        }
        finally
        {
            handle.ReleasePointer();
        }
    }

    private void ReceiveLoop()
    {
        try
        {
            byte[] bytes = new byte[MessageSize];
            while (true)
            {
                TimeSpan? remaining;
                lock (_gate)
                {
                    while ((remaining = RemainingReadTime()) is null && _failure is null)
                        Monitor.Wait(_gate);
                    if (_failure is not null) return;
                }

                Read(bytes, remaining!.Value);
                Message message = Message.Decode(bytes);
                if (message.MagicNumber != Magic || message.SchemaVersion != Schema)
                    throw new InvalidDataException("Invalid inference response wire header.");

                if (message.Slot == -1)
                {
                    lock (_gate)
                    {
                        if (_failure is not null) return;
                        if (_barrier is not { SentAt: not null } barrier || message != barrier.Message)
                            throw new InvalidDataException("Unexpected wave barrier response.");
                        _barrier = null;
                        barrier.Completion.SetResult(true);
                        Monitor.PulseAll(_gate);
                    }
                    continue;
                }

                Batch batch;
                lock (_gate)
                {
                    if (_failure is not null) return;
                    if ((uint)message.Slot >= (uint)_slots.Length ||
                        _slots[message.Slot] is not { SentAt: not null } pending || message != pending.Message)
                        throw new InvalidDataException("Unexpected inference batch response.");
                    batch = pending;
                }

                Thread.MemoryBarrier();
                Reply[] replies = ReadReplies(batch);
                lock (_gate)
                {
                    if (_failure is not null) return;
                    _slots[batch.Slot] = null;
                    for (int i = 0; i < replies.Length; i++)
                        batch.Requests[i].Completion.SetResult(replies[i]);
                    Monitor.PulseAll(_gate);
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    // Use the earliest absolute deadline; another slot's echo must not extend it.
    private TimeSpan? RemainingReadTime()
    {
        TimeSpan? remaining = null;
        foreach (Batch? slot in _slots)
        {
            if (slot?.SentAt is not long sentAt) continue;
            TimeSpan candidate = InferenceTimeout - Stopwatch.GetElapsedTime(sentAt);
            if (remaining is null || candidate < remaining.Value) remaining = candidate;
        }
        if (_barrier?.SentAt is long barrierSentAt)
            return BarrierTimeout - Stopwatch.GetElapsedTime(barrierSentAt);
        return remaining;
    }

    private unsafe Reply[] ReadReplies(Batch batch)
    {
        int count = batch.Requests.Count;
        int replyBase = SlotPrefix + count * (IdentitySize +
            batch.Entities * PublicObservation.EntityWidth * sizeof(float) +
            batch.Actions * PublicObservation.ActionWidth * sizeof(float));
        var replies = new Reply[count];
        byte* pointer = null;
        var handle = _view.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref pointer);
        try
        {
            var slot = new ReadOnlySpan<byte>(pointer + _view.PointerOffset + batch.Slot * SlotSize, SlotSize);
            for (int i = 0; i < count; i++)
            {
                Request request = batch.Requests[i];
                var response = slot.Slice(replyBase + i * ReplySize, ReplySize);
                if (ReadInt(response, 0) != request.Table || ReadInt(response, 1) != request.Game ||
                    ReadInt(response, 2) != request.Step || ReadInt(response, 3) != request.Seat ||
                    ReadInt(response, 4) != request.Policy || ReadInt(response, 5) != request.Version)
                    throw new InvalidDataException($"Inference identity mismatch in slot {batch.Slot}, sequence {batch.Sequence}, row {i}.");

                int action = ReadInt(response, 6);
                float logProb = BitConverter.Int32BitsToSingle(ReadInt(response, 7));
                float value = BitConverter.Int32BitsToSingle(ReadInt(response, 8));
                if ((uint)action >= (uint)request.Observation.Choices ||
                    request.Observation.Actions[action * PublicObservation.ActionWidth + PublicObservation.ActionMask] != 1f ||
                    !float.IsFinite(logProb) || !float.IsFinite(value))
                    throw new InvalidDataException($"Invalid inference output in slot {batch.Slot}, sequence {batch.Sequence}, row {i}.");
                replies[i] = new Reply(action, logProb, value);
            }
        }
        finally
        {
            handle.ReleasePointer();
        }
        return replies;
    }

    private void Write(Message message, TimeSpan timeout)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        cancellation.CancelAfter(timeout);
        try
        {
            _pipe.WriteAsync(message.Encode().AsMemory(), cancellation.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex) when (!_shutdown.IsCancellationRequested && cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("Inference pipe write timed out.", ex);
        }
    }

    private void Read(byte[] bytes, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero) throw new TimeoutException("Inference response timed out.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        cancellation.CancelAfter(timeout);
        try
        {
            _pipe.ReadExactlyAsync(bytes.AsMemory(), cancellation.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex) when (!_shutdown.IsCancellationRequested && cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("Inference response timed out.", ex);
        }
    }

    private static void WriteIdentity(Span<byte> bytes, Request request)
    {
        WriteInt(bytes, 0, request.Table);
        WriteInt(bytes, 1, request.Game);
        WriteInt(bytes, 2, request.Step);
        WriteInt(bytes, 3, request.Seat);
        WriteInt(bytes, 4, request.Policy);
        WriteInt(bytes, 5, request.Version);
    }

    private static void WriteInt(Span<byte> bytes, int index, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(index * sizeof(int), sizeof(int)), value);

    private static int ReadInt(ReadOnlySpan<byte> bytes, int index) =>
        BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(index * sizeof(int), sizeof(int)));

    private void Fail(Exception exception)
    {
        lock (_gate)
        {
            if (_failure is not null) return;
            _failure = exception;
            foreach (Request request in _queue) request.Completion.TrySetException(exception);
            _queue.Clear();
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i] is not Batch batch) continue;
                foreach (Request request in batch.Requests) request.Completion.TrySetException(exception);
                _slots[i] = null;
            }
            _barrier?.Completion.TrySetException(exception);
            _barrier = null;
            // Cancel both overlapped operations before releasing terminal state.
            _shutdown.Cancel();
            _pipe.Dispose();
            Monitor.PulseAll(_gate);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Fail(new ObjectDisposedException(nameof(BatchPipe)));
        _sender.Join();
        _receiver.Join();
        _shutdown.Dispose();
        _view.Dispose();
        _map.Dispose();
    }

    private sealed record Request(PublicObservation Observation, int Table, int Game, int Step,
        int Seat, int Policy, int Version)
    {
        internal long EnqueuedAt { get; } = Stopwatch.GetTimestamp();
        internal TaskCompletionSource<Reply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Batch(int slot, int sequence, int version, long firstEnqueuedAt)
    {
        internal int Slot { get; } = slot;
        internal int Sequence { get; } = sequence;
        internal int Version { get; } = version;
        internal long FirstEnqueuedAt { get; } = firstEnqueuedAt;
        internal List<Request> Requests { get; } = new();
        internal int Entities { get; set; }
        internal int Actions { get; set; }
        internal long? SentAt { get; set; }
        internal Message Message => new(Magic, Schema, Slot, Sequence, Requests.Count, Entities, Actions, Version);
    }

    private sealed class WaveBarrier(int wave, int games)
    {
        internal long? SentAt { get; set; }
        internal Message Message { get; } = new(Magic, Schema, -1, wave, games, 0, 0, wave);
        internal TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct Message(int MagicNumber, int SchemaVersion, int Slot, int Sequence,
        int Count, int Entities, int Actions, int Version)
    {
        internal byte[] Encode()
        {
            byte[] bytes = new byte[MessageSize];
            WriteInt(bytes, 0, MagicNumber);
            WriteInt(bytes, 1, SchemaVersion);
            WriteInt(bytes, 2, Slot);
            WriteInt(bytes, 3, Sequence);
            WriteInt(bytes, 4, Count);
            WriteInt(bytes, 5, Entities);
            WriteInt(bytes, 6, Actions);
            WriteInt(bytes, 7, Version);
            return bytes;
        }

        internal static Message Decode(ReadOnlySpan<byte> bytes) => new(ReadInt(bytes, 0), ReadInt(bytes, 1),
            ReadInt(bytes, 2), ReadInt(bytes, 3), ReadInt(bytes, 4), ReadInt(bytes, 5), ReadInt(bytes, 6), ReadInt(bytes, 7));
    }
}
