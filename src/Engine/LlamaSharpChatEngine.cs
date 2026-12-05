namespace Aukenid.Core.Engine;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LLama;
using LLama.Common;
using LLama.Exceptions;
using LLama.Native;
using LLama.Sampling;
using LLama.Transformers;

public sealed class LlamaSharpChatEngine : IChatEngine, IDisposable
{
    private string _weightsPath;
    private LLamaWeights? _weights;
    private StatelessExecutor? _executor;
    private StatelessExecutor? _rerankingExecutor;
    private readonly SemaphoreSlim _rerankingGate = new(1, 1);
    private string? _templateName;
    private readonly CoreRuntimeOptions _runtimeOptions;

    public string? ActiveModelName { get; private set; }

    public bool IsGpuEnabled { get; private set; }

    public string? StreamNoticeKey { get; private set; }

    public const string ContextIssueKey = "error.context";

    /// <summary>
    /// Point llama.cpp at natives shipped with this assembly and hush its load dump.
    /// Safe to call more than once. <see cref="LoadModelAsync"/> calls it.
    /// </summary>
    public static void PrepareRuntime() => NativeRuntime.Prepare();

    public LlamaSharpChatEngine(string weightsPath, CoreRuntimeOptions? runtimeOptions = null)
    {
        _weightsPath = weightsPath;
        _runtimeOptions = runtimeOptions ?? CoreRuntimeOptions.Interactive;
    }

    public void UseTemplate(string? templateName) => _templateName = templateName;

    // ------------------------------------------------------------------
    // GGUF memory & performance tuning helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Builds <see cref="ModelParams"/> with the base context size plus the engine's
    /// memory/performance settings. When <paramref name="optimized"/> is true this enables
    /// Flash Attention, larger batches, physical-core thread count, and Q8_0 KV-cache
    /// quantization. When false it falls back to FP16 KV cache and no Flash Attention.
    /// </summary>
    private static ModelParams CreateModelParams(string path, bool optimized)
    {
        var p = new ModelParams(path)
        {
            // Gallery usable ctx (ADR-14). Size of the KV cache, not a product quota.
            ContextSize = 8192,
        };
        ApplyOptimizationSettings(p, optimized);
        return p;
    }

    /// <summary>
    /// Applies the optional performance settings to <see cref="ModelParams"/>.
    /// LLamaSharp 0.30 no longer exposes mmap/mlock options, so model loading uses
    /// the backend defaults for those settings.
    /// </summary>
    private static void ApplyOptimizationSettings(ModelParams p, bool optimized)
    {
        if (!optimized)
        {
            return;
        }

        // --- Performance ---
        p.FlashAttention = true;          // faster prompt ingest, lower peak memory spikes
        p.BatchSize = 1024;               // n_batch: larger chunks vectorize better (~zero RAM cost)
        p.UBatchSize = 1024;
        p.Threads = GetPhysicalCoreCount(); // physical cores, not logical SMT threads
        p.TypeK = GGMLType.GGML_TYPE_Q8_0; // KV cache quant: ~50% RAM vs FP16
        p.TypeV = GGMLType.GGML_TYPE_Q8_0;
    }

    /// <summary>
    /// Returns the number of physical performance cores. On macOS queries sysctl;
    /// elsewhere falls back to half the logical count (rough SMT estimate), minimum 1.
    /// </summary>
    private static int GetPhysicalCoreCount()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var output = RunCommand("sysctl", "-n hw.perflevel.physicalcpu");
                if (int.TryParse(output?.Trim(), out var pc) && pc > 0)
                {
                    return pc;
                }
                output = RunCommand("sysctl", "-n hw.physicalcpu");
                if (int.TryParse(output?.Trim(), out pc) && pc > 0)
                {
                    return pc;
                }
            }
        }
        catch
        {
            // fall through to fallback
        }

        // Fallback: assume SMT / hyper-threading, use half of logical threads (min 1).
        return Math.Max(1, Environment.ProcessorCount / 2);
    }

    private static string? RunCommand(string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2000);
            return output;
        }
        catch
        {
            return null;
        }
    }

    public Task LoadModelAsync(string profileId, CancellationToken cancellationToken)
    {
        // Photino's web-message callback runs on the UI thread; LLamaWeights.LoadFromFile is a
        // long, synchronous, CPU-bound call, so it must run off-thread or the WebView freezes and
        // can't paint the loading overlay until this returns.
        return Task.Run(() =>
        {
            IsGpuEnabled = false;
            PrepareRuntime();
            var path = File.Exists(profileId) ? profileId : _weightsPath;
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("GGUF model file not found.", path);
            }

            var cpuParams = CreateModelParams(path, optimized: true);

            // Prefer GPU backends when available, but fall back silently if it fails.
            var gpuParams = TryCreateGpuParams(path);
            if (gpuParams is not null)
            {
                ApplyOptimizationSettings(gpuParams, optimized: true);
                gpuParams.NoKqvOffload = false; // keep KQV tensors on the GPU backend
            }

            LLamaWeights newWeights;
            StatelessExecutor newExecutor;
            try
            {
                if (gpuParams is not null)
                {
                    (newWeights, newExecutor) = TryLoadWithFallback(gpuParams, cpuParams);
                }
                else
                {
                    newWeights = LLamaWeights.LoadFromFile(cpuParams);
                    newExecutor = new StatelessExecutor(newWeights, cpuParams);
                    IsGpuEnabled = false;
                }
            }
            catch (Exception ex)
            {
                HostLog.Line("model", "Optimized GGUF load failed (KV quant / Flash Attention); retrying with safe FP16 params. " + HostLog.Describe(ex));

                var safeCpu = CreateModelParams(path, optimized: false);
                ModelParams? safeGpu = null;
                if (gpuParams is not null)
                {
                    safeGpu = new ModelParams(path)
                    {
                        ContextSize = 8192,
                        GpuLayerCount = 999,
                        MainGpu = 0,
                        NoKqvOffload = false,
                    };
                    ApplyOptimizationSettings(safeGpu, optimized: false);
                }

                if (safeGpu is not null)
                {
                    (newWeights, newExecutor) = TryLoadWithFallback(safeGpu, safeCpu);
                    IsGpuEnabled = true;
                }
                else
                {
                    newWeights = LLamaWeights.LoadFromFile(safeCpu);
                    newExecutor = new StatelessExecutor(newWeights, safeCpu);
                    IsGpuEnabled = false;
                }
            }

            var previous = _weights;
            DisposeExecutor(_executor);
            DisposeExecutor(_rerankingExecutor);
            _weights = newWeights;
            _executor = newExecutor;
            _rerankingExecutor = TryCreateRerankingExecutor(path, newWeights, IsGpuEnabled);
            _weightsPath = path;
            previous?.Dispose();
            _templateName ??= GalleryTemplate.FamilyFromMetadata(newWeights.Metadata);
            ActiveModelName = BuildShortName(_weights.Metadata);
            if (_rerankingExecutor is not null)
            {
                WriteRerankingConsole($"dedicated context ready for {ActiveModelName}");
            }
        }, cancellationToken);
    }

    private static StatelessExecutor? TryCreateRerankingExecutor(string path, LLamaWeights weights, bool useGpu)
    {
        WriteRerankingConsole("creating dedicated 2048-token context from the loaded chat model");
        try
        {
            var parameters = new ModelParams(path)
            {
                ContextSize = 2048,
                GpuLayerCount = useGpu ? 999 : 0,
                MainGpu = 0,
                NoKqvOffload = false,
                TypeK = GGMLType.GGML_TYPE_Q8_0,
                TypeV = GGMLType.GGML_TYPE_Q8_0,
            };
            ApplyOptimizationSettings(parameters, optimized: true);
            parameters.ContextSize = 2048;
            return new StatelessExecutor(weights, parameters);
        }
        catch (Exception ex)
        {
            WriteRerankingConsole("dedicated context unavailable; web search will keep provider order. " + HostLog.Describe(ex));
            return null;
        }
    }

    private static void WriteRerankingConsole(string message) =>
        Console.Error.WriteLine($"[web.rerank] {HostLog.Sanitize(message)}");

    private static void DisposeExecutor(StatelessExecutor? executor)
    {
        if (executor is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static ModelParams? TryCreateGpuParams(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Only enable GPU params if Vulkan is actually present + backend natives were prepared.
                if (VulkanBackendBootstrapper.TryPrepareNativeDirectory() is null)
                {
                    return null;
                }
            }
            else
            {
                // On macOS we can attempt to enable Metal by setting GPU layers.
                // If the Metal native library isn't present or fails to load, we fall back to CPU.
                if (!OperatingSystem.IsMacOS())
                {
                    return null;
                }
            }

            return new ModelParams(path)
            {
                ContextSize = 8192,
                GpuLayerCount = 999,
                MainGpu = 0,
            };
        }
        catch
        {
            return null;
        }
    }

    private (LLamaWeights Weights, StatelessExecutor Executor) TryLoadWithFallback(ModelParams gpuParams, ModelParams cpuParams)
    {
        try
        {
            var weights = LLamaWeights.LoadFromFile(gpuParams);
            var executor = new StatelessExecutor(weights, gpuParams);
            IsGpuEnabled = gpuParams.GpuLayerCount > 0;
            HostLog.Line("gpu", $"GPU backend enabled. n_gpu_layers={gpuParams.GpuLayerCount}");
            return (weights, executor);
        }
        catch (Exception ex)
        {
            HostLog.Line("gpu", "GPU backend failed; falling back to CPU. " + HostLog.Describe(ex));

            var weights = LLamaWeights.LoadFromFile(cpuParams);
            var executor = new StatelessExecutor(weights, cpuParams);
            IsGpuEnabled = false;
            return (weights, executor);
        }
    }

    // GGUF's general.basename ("Llama-3.2") + general.size_label ("3B") gives a short, human name
    // (e.g. "Llama 3.2 3B") without the finetune suffix that general.name usually carries ("... Instruct").
    private string BuildShortName(IReadOnlyDictionary<string, string> metadata)
    {
        if (metadata.TryGetValue("general.basename", out var basename) && metadata.TryGetValue("general.size_label", out var sizeLabel))
        {
            return $"{basename.Replace('-', ' ')} {sizeLabel}";
        }

        return metadata.TryGetValue("general.name", out var name) ? name : Path.GetFileNameWithoutExtension(_weightsPath);
    }

    public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatTurn> turns, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_executor is null || _weights is null)
        {
            throw new InvalidOperationException("Model not loaded.");
        }

        StreamNoticeKey = null;
        var prompt = FormatTurns(turns);
        var inferenceParams = new InferenceParams
        {
            // Local engine: no token cost. Run until EOS. The KV window is the only ceiling.
            MaxTokens = -1,
            // Some GGUFs don't register their chat template's own turn-end token as an EOS the
            // executor recognizes, so without this it can keep going past the real answer and
            // hallucinate (and re-answer) further turns. See ChatTemplate.StopSequences.
            AntiPrompts = GalleryTemplate.StopSequences(_templateName),
            // Without this, a small model can degenerate into repeating/expanding the same phrase
            // (e.g. "...-Instruct-Instruct-Instruct...") forever instead of reaching EOS - a
            // different failure from the turn-boundary one above, since it never emits a stop
            // sequence at all. 1.1 is llama.cpp's own long-standing default for this reason.
            SamplingPipeline = _runtimeOptions.IsDeterministic
                ? new DefaultSamplingPipeline { Temperature = 0f, RepeatPenalty = 1.1f }
                : new DefaultSamplingPipeline { RepeatPenalty = 1.1f },
        };

        await foreach (var token in InferTokensAsync(_executor, prompt, inferenceParams, cancellationToken))
        {
            yield return token;
        }
    }

    public async Task<string> CompleteAsync(IReadOnlyList<ChatTurn> turns, CancellationToken cancellationToken)
    {
        var reply = new System.Text.StringBuilder();
        await foreach (var token in StreamAsync(turns, cancellationToken))
        {
            reply.Append(token);
        }

        return reply.ToString();
    }

    public async Task<string?> CompleteRerankingAsync(IReadOnlyList<ChatTurn> turns, CancellationToken cancellationToken)
    {
        if (_rerankingExecutor is null || _weights is null)
        {
            return null;
        }

        await _rerankingGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var prompt = FormatTurns(turns);
            var inferenceParams = new InferenceParams
            {
                MaxTokens = 48,
                AntiPrompts = GalleryTemplate.StopSequences(_templateName),
                SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0f, RepeatPenalty = 1.1f },
            };
            var reply = new System.Text.StringBuilder();
            var enumerator = _rerankingExecutor.InferAsync(prompt, inferenceParams, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            try
            {
                while (await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    reply.Append(enumerator.Current);
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            return reply.ToString();
        }
        finally
        {
            _rerankingGate.Release();
        }
    }

    // Yield each token as llama.cpp produces it. The local WebView paints that stream.
    // A context overflow keeps the tokens already produced and records StreamNoticeKey.
    private async IAsyncEnumerable<string> InferTokensAsync(
        StatelessExecutor executor,
        string prompt,
        InferenceParams inferenceParams,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var enumerator = executor.InferAsync(prompt, inferenceParams, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await enumerator.MoveNextAsync();
                }
                catch (ContextOverflowException ex)
                {
                    HostLog.Line("model", HostLog.Describe(ex));
                    StreamNoticeKey = ContextIssueKey;
                    more = false;
                }

                if (!more)
                {
                    yield break;
                }

                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    // StatelessExecutor has no KV memory across calls, so every turn is a fresh completion.
    // Use llama.cpp's named template from ChatTemplate.All, not the GGUF jinja blob
    // (those often fail llama_chat_apply_template).
    private string FormatTurns(IReadOnlyList<ChatTurn> turns)
    {
        var cppName = GalleryTemplate.LlamaCppName(_templateName);
        var template = cppName is not null
            ? new LLamaTemplate(cppName) { AddAssistant = true }
            : new LLamaTemplate(_weights!.NativeHandle) { AddAssistant = true };
        foreach (var turn in turns)
        {
            template.Add(turn.Role, turn.Content);
        }

        return PromptTemplateTransformer.ToModelPrompt(template);
    }

    public void Dispose()
    {
        DisposeExecutor(_executor);
        DisposeExecutor(_rerankingExecutor);
        _weights?.Dispose();
        _rerankingGate.Dispose();
    }

    // Asks the same local model for a short topic title instead of just truncating the raw prompt.
    // StatelessExecutor builds a fresh completion per call (no shared conversation state), but it's not
    // safe to run concurrently with the main response, so this must be awaited before that starts.
    public Task<ToolRouter.IntentDetection> DetectIntentsAsync(IReadOnlyList<ChatTurn> recentTurns, string prompt, CancellationToken cancellationToken)
    {
        if (_executor is null)
        {
            return Task.FromResult(ToolRouter.IntentDetection.Default);
        }

        return Task.Run(async () =>
        {
            try
            {
                // Recent history is folded into the single user turn as plain text, not as real
                // chat turns: a realistic user/assistant exchange right above the instruction made
                // the model continue the conversation instead of emitting strict JSON, which broke
                // parsing (and silently dropped folder/newTopic to their fallback defaults).
                var routePrompt = FormatTurns(
                [
                    new ChatTurn("system", PromptLibrary.Get(PromptKey.ChatStyleSystem)),
                    PromptLibrary.RuntimeContextTurn(_runtimeOptions.CurrentTime),
                    new ChatTurn("system", PromptLibrary.Get(PromptKey.ToolRouterSystem)),
                    new ChatTurn("user", BuildRouteUserTurn(recentTurns, prompt)),
                ]);
                var inferenceParams = new InferenceParams
                {
                    // The schema is 7 fields now (document, folder, newTopic added); too tight a budget
                    // lets generation get cut off before the closing brace, which fails the whole parse.
                    MaxTokens = 112,
                    SamplingPipeline = _runtimeOptions.IsDeterministic
                        ? new DefaultSamplingPipeline { Temperature = 0f }
                        : new DefaultSamplingPipeline { Temperature = 0.1f },
                };

                var raw = string.Empty;
                await foreach (var token in _executor.InferAsync(routePrompt, inferenceParams, cancellationToken))
                {
                    raw += token;
                }

                var detection = ToolRouter.ParseIntentDetection(raw);
                HostLog.Line("tools", $"intent intents={detection.Intents} q=\"{detection.Query}\" folder={detection.Folder} newTopic={detection.NewTopic} documentVerbatim={detection.DocumentVerbatim} needClarification={detection.HasIntent(ToolRouter.IntentKind.NeedClarification)}");
                return detection;
            }
            catch (Exception ex)
            {
                HostLog.Line("tools", "classifier failed " + HostLog.Describe(ex));
                return ToolRouter.IntentDetection.Default;
            }
        }, cancellationToken);
    }

    // Tooling stage. Intent detection decides everything at once and, on follow-up turns, a small
    // model tends to propose searches for the whole conversation. This asks one narrow question
    // about the newest message only, so the search decision does not depend on that big prompt.
    public Task<string?> DecideSearchQueryAsync(IReadOnlyList<ChatTurn> recentTurns, string prompt, CancellationToken cancellationToken)
    {
        if (_executor is null)
        {
            return Task.FromResult<string?>(null);
        }

        return Task.Run(async () =>
        {
            try
            {
                var toolingPrompt = FormatTurns(
                [
                    PromptLibrary.RuntimeContextTurn(_runtimeOptions.CurrentTime),
                    new ChatTurn("system", PromptLibrary.Get(PromptKey.ToolQueryRewriteSystem)),
                    new ChatTurn("user", BuildToolingUserTurn(recentTurns, prompt)),
                ]);
                var inferenceParams = new InferenceParams
                {
                    MaxTokens = 24,
                    AntiPrompts = GalleryTemplate.StopSequences(_templateName),
                    // A routing decision must be stable in every mode, not only in deterministic runs.
                    SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0f },
                };

                var raw = string.Empty;
                await foreach (var token in _executor.InferAsync(toolingPrompt, inferenceParams, cancellationToken))
                {
                    raw += token;
                }

                var query = ToolRouter.ParseToolingQuery(raw);
                HostLog.Line("tools", $"tooling query=\"{query}\"");
                return (string?)query;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                HostLog.Line("tools", "tooling stage failed " + HostLog.Describe(ex));
                return null;
            }
        }, cancellationToken);
    }

    private static string BuildToolingUserTurn(IReadOnlyList<ChatTurn> recentTurns, string prompt)
    {
        if (recentTurns.Count == 0)
        {
            return "Newest message: " + prompt;
        }

        var lines = recentTurns.TakeLast(4).Select(turn =>
        {
            var role = turn.Role == "user" ? "User" : "Assistant";
            return $"{role}: {CollapseAndCap(turn.Content, 300)}";
        });

        return "Recent conversation:\n" + string.Join('\n', lines) + "\n\nNewest message: " + prompt;
    }

    private static string BuildRouteUserTurn(IReadOnlyList<ChatTurn> recentTurns, string prompt)
    {
        if (recentTurns.Count == 0)
        {
            return prompt;
        }

        var lines = recentTurns.TakeLast(4).Select(turn =>
        {
            var role = turn.Role == "user" ? "User" : "Assistant";
            return $"{role}: {CollapseAndCap(turn.Content, 300)}";
        });

        // The closing reminder matters for small models: without it they route the whole folded
        // conversation (earlier requests, long assistant answers) instead of the newest message,
        // which produced spurious "document" and "search.web" intents on plain follow-ups.
        return "Recent conversation:\n" + string.Join('\n', lines) + "\n\nNewest message: " + prompt
            + "\n\nRoute ONLY the newest message. The recent conversation is background: use it only to understand what the newest message refers to and to set newTopic. Earlier requests are already handled; do not route them again.";
    }

    private static string CollapseAndCap(string text, int maxChars)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= maxChars ? collapsed : collapsed[..maxChars] + "\u2026";
    }

    public Task<string?> TryGenerateTitleAsync(string prompt, CancellationToken cancellationToken)
    {
        if (_executor is null)
        {
            return Task.FromResult<string?>(null);
        }

        return Task.Run(async () =>
        {
            try
            {
                var titlePrompt = FormatTurns(
                [
                    new ChatTurn("system", PromptLibrary.Get(PromptKey.ChatStyleSystem)),
                    PromptLibrary.RuntimeContextTurn(_runtimeOptions.CurrentTime),
                    new ChatTurn("user", "Reply with only a short 3 to 6 word topic title (no quotes, no trailing punctuation). "
                        + "Use the SAME language as the message. Do not translate.\n\nMessage:\n" + prompt),
                ]);
                var inferenceParams = new InferenceParams { MaxTokens = 16 };
                if (_runtimeOptions.IsDeterministic)
                {
                    inferenceParams.SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0f };
                }

                var raw = string.Empty;
                await foreach (var token in _executor.InferAsync(titlePrompt, inferenceParams, cancellationToken))
                {
                    raw += token;
                }

                var title = CleanTitle(raw);
                return title.Length == 0 ? null : title;
            }
            catch
            {
                // Best-effort: the caller falls back to a truncated-prompt title on null.
                return null;
            }
        }, cancellationToken);
    }

    private static string CleanTitle(string raw)
    {
        var normalized = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        normalized = normalized.Trim('"', '\'', ' ', '.', '\n', '\r');

        const int maxLength = 60;
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength].TrimEnd() + "\u2026";
    }
}
