using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Cynthia.Card.AI.Neural;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Extensions.Logging;

namespace Cynthia.Card.Server
{
    // OrtValue, RunOptions and the returned tensors are owned by a single call.
    // The CPU session alone is shared across simultaneous rooms.
    public sealed class NeuralInferenceService : IDisposable
    {
        private static readonly string[] Inputs = { "entities", "actions" };
        private static readonly string[] Outputs = { "log_probs", "value" };
        private readonly Lazy<InferenceSession> _session;
        private readonly ILogger<NeuralInferenceService> _log;
        private readonly bool _useActionPolicy;
        private long _fallbacks;
        public long Fallbacks => Interlocked.Read(ref _fallbacks);

        public NeuralInferenceService(AisPool pool, ILogger<NeuralInferenceService> log)
            : this(pool, log, AisPool.Asset("model.onnx")) { }

        // The offline collector can load an independent package. The same digest
        // and model metadata checks apply to every session, including the live one.
        internal NeuralInferenceService(AisPool pool, ILogger<NeuralInferenceService> log, string modelFile)
        {
            _log = log;
            _useActionPolicy = pool.PoolVersion != "v1";
            _session = new Lazy<InferenceSession>(() => Load(pool, modelFile));
        }

        private static InferenceSession Load(AisPool pool, string file)
        {
            using (var input = File.OpenRead(file))
                if (Convert.ToHexStringLower(SHA256.HashData(input)) != pool.ModelSha256)
                    throw new InvalidDataException("AI model digest mismatch.");
            using var options = new SessionOptions {
                InterOpNumThreads = 1, IntraOpNumThreads = 1, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                EnableMemoryPattern = false
            };
            var session = new InferenceSession(file, options);
            try
            {
                var meta = session.ModelMetadata.CustomMetadataMap;
                using var sig = JsonDocument.Parse(meta["signature"]);
                var data = sig.RootElement;
                if (meta["checkpoint_sha256"] != pool.CheckpointSha256 || meta["actor_weights"] != "state" ||
                    data.GetProperty("schema").GetInt32() != PublicObservation.Version ||
                    !data.GetProperty("ids").EnumerateArray().Select(x => x.GetString()).SequenceEqual(GwentMap.CardIdIndexMap) ||
                    session.InputMetadata["entities"].Dimensions[2] != PublicObservation.EntityWidth ||
                    session.InputMetadata["actions"].Dimensions[2] != PublicObservation.ActionWidth)
                    throw new InvalidDataException("AI vocabulary or observation schema mismatch.");
                return session;
            }
            catch { session.Dispose(); throw; }
        }

        internal bool IsReady()
        {
            try { _ = _session.Value; return true; }
            catch (Exception error)
            {
                _log.LogError(error, "Cannot start AIS with an unavailable or incompatible CPU model.");
                return false;
            }
        }

        public (int Action, float[] LogProbs, float Value) Evaluate(PublicObservation obs)
        {
            using var x = OrtValue.CreateTensorValueFromMemory(obs.Entities, new long[] {1, obs.Count, PublicObservation.EntityWidth});
            using var y = OrtValue.CreateTensorValueFromMemory(obs.Actions, new long[] {1, obs.Choices, PublicObservation.ActionWidth});
            using var run = new RunOptions();
            using var result = _session.Value.Run(run, Inputs, new[] { x, y }, Outputs);
            var scores = result[0].GetTensorDataAsSpan<float>();
            float value = result[1].GetTensorDataAsSpan<float>()[0];
            if (scores.Length != obs.Choices || !float.IsFinite(value))
                throw new InvalidDataException("Invalid AI result shape or value.");
            int best = -1;
            for (int i = 0; i < scores.Length; ++i)
            {
                if (obs.Actions[i * PublicObservation.ActionWidth + PublicObservation.ActionMask] != 1) continue;
                if (!float.IsFinite(scores[i])) throw new InvalidDataException("Non-finite legal action.");
                if (best < 0 || scores[i] > scores[best]) best = i;
            }
            if (best < 0) throw new InvalidDataException("No legal AI action.");
            return (best, scores.ToArray(), value);
        }

        // Singletons bypass the network. v1 preserves the original fixed bid;
        // subsequent pools use the shared action policy.
        internal int Choose(Decision request, Func<PublicObservation> encode)
        {
            bool AllowedBid(int option)
            {
                if (request.Options[option].Kind != PointerKind.Menu) return false;
                int value = NeuralActionPolicy.Bid(request, option);
                return value >= NeuralActionPolicy.MinBid && value <= NeuralActionPolicy.MaxBid;
            }
            bool restrictedBid = _useActionPolicy && request.IsBid;
            if (request.Options.Length == 1 && (!restrictedBid || AllowedBid(0))) return 0;
            if (!_useActionPolicy && request.IsBid)
            {
                int one = Array.FindIndex(request.Options, op => request.Menu.SelectList[op.Index].Name == "1");
                if (one >= 0) return one;
            }
            PublicObservation obs = null;
            try
            {
                obs = encode();
                if (_useActionPolicy) NeuralActionPolicy.Apply(obs, request, guardMatchPoint: true);
                int option = obs.ToOption(Evaluate(obs).Action);
                if (restrictedBid && !AllowedBid(option)) throw new InvalidDataException("No permitted AI bid.");
                return option;
            }
            catch (Exception ex)
            {
                long count = Interlocked.Increment(ref _fallbacks);
                if (count <= 5 || count % 100 == 0)
                    _log.LogError(ex, "AI legal fallback at {Kind}, options={Choices}, cumulative={Count}",
                        request.Kind, request.Options.Length, count);
                if (obs != null)
                    for (int i = 0; i < obs.Choices; i++)
                        if (obs.Actions[i * PublicObservation.ActionWidth + PublicObservation.ActionMask] == 1 &&
                            (!restrictedBid || AllowedBid(obs.ToOption(i))))
                            return obs.ToOption(i);
                if (restrictedBid)
                {
                    var options = Enumerable.Range(0, request.Options.Length).Where(AllowedBid).ToArray();
                    if (options.Length == 0) throw new InvalidDataException("No permitted AI bid.", ex);
                    return options[Random.Shared.Next(options.Length)];
                }
                if (_useActionPolicy && request.Kind == DecisionKind.Turn)
                {
                    // No encoded score is available. Never fall back to a voluntary
                    // concession if a real legal play (including a leader) remains.
                    var cards = Enumerable.Range(0, request.Options.Length)
                        .Where(i => request.Options[i].Kind == PointerKind.Card).ToArray();
                    if (cards.Length != 0) return cards[Random.Shared.Next(cards.Length)];
                }
                // If encoding itself failed the server's original legal list is authoritative.
                // Draw uniformly to avoid selecting by the original hidden menu order.
                return Random.Shared.Next(request.Options.Length);
            }
        }

        public void Dispose()
        {
            if (_session.IsValueCreated) _session.Value.Dispose();
        }
    }
}
