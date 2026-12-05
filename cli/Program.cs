using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Aukenid.Core.Attachments;
using Aukenid.Core.Contracts;
using Aukenid.Core.Data;
using Aukenid.Core.Engine;
using Aukenid.Core.Services;

namespace Aukenid.CLI;

internal sealed class Program
{
    public static async Task<int> Main(string[] args)
    {
        CliOptions options;
        try
        {
            options = ParseOptions(args);
        }
        catch (Exception ex)
        {
            PrintUsage(ex.Message);
            return 1;
        }

        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        if (string.IsNullOrWhiteSpace(options.GgufPath))
        {
            PrintUsage("Missing required option: --gguf <path>");
            return 1;
        }

        var app = new CliApp();
        return await app.RunAsync(options);
    }

    private static void PrintUsage(string? error = null)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine();
        }

        Console.Error.WriteLine(
            """
            Aukenid.CLI

            Usage:
              dotnet run --project cli/Aukenid.CLI.csproj -- --gguf <path.gguf> [--template <name>] [--machine] [--deterministic]

            Options:
              --gguf <path>          Required path to local .gguf model file
              --template <name>      Optional chat template name (passed to LlamaSharpChatEngine.UseTemplate)
              --machine              Machine mode: suppress UI chrome, status on stderr, emits __TURN_END__ after each reply
              --deterministic        Use greedy model decoding and a fixed reference date for repeatable test runs
              --inhibit-document-creation  Keep document requests in regular chat without creating documents
              --inhibit-retrieval    Disable web, Wikipedia, and scholar retrieval for this CLI session
              --host-log             Print routing diagnostics (intents, search query, plan) to stderr
              --route-probe <file>   Diagnostic: route each probe in a JSON file ([{"id","history":[{"role","content"}],"prompt"}])
                                     through intent detection and the tooling stage, print one JSON line per probe, and exit.
                                     No answers are generated and no searches are run.
              --check-probe <file>   Diagnostic: with --check-prompt <file>, run that system prompt over stored draft answers
                                     ([{"id","expect","history","prompt","answer"}]), print one JSON line per probe, and exit.
              -h | --help            Show help

            See:
              wiki/Aukenid.CLI.md
            """);
    }

    private static CliOptions ParseOptions(string[] args)
    {
        string? gguf = null;
        string? template = null;
        bool machine = false;
        bool inhibitDocumentCreation = false;
        bool inhibitRetrieval = false;
        string? routeProbe = null;
        string? checkProbe = null;
        string? checkPrompt = null;
        bool deterministic = false;
        var showHelp = false;

        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            switch (arg)
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    break;

                case "--gguf":
                case "-g":
                    gguf = NextValue(args, ref index, "--gguf");
                    break;

                case "--template":
                case "-t":
                    template = NextValue(args, ref index, "--template");
                    break;

                case "--machine":
                    machine = true;
                    break;

                case "--deterministic":
                    deterministic = true;
                    break;

                case "--inhibit-document-creation":
                    inhibitDocumentCreation = true;
                    break;

                case "--inhibit-retrieval":
                    inhibitRetrieval = true;
                    break;

                case "--route-probe":
                    routeProbe = NextValue(args, ref index, "--route-probe");
                    break;

                case "--check-probe":
                    checkProbe = NextValue(args, ref index, "--check-probe");
                    break;

                case "--check-prompt":
                    checkPrompt = NextValue(args, ref index, "--check-prompt");
                    break;

                case "--host-log":
                    // Diagnostic: print routing decisions (intents, search query, plan) to stderr.
                    Aukenid.Core.Engine.HostLog.SetEnabled(true);
                    break;

                default:
                    if (arg.StartsWith("-", StringComparison.Ordinal))
                    {
                        throw new ArgumentException($"Unknown option: {arg}");
                    }
                    break;
            }
        }

        return new CliOptions(gguf, template, showHelp, machine, inhibitDocumentCreation, inhibitRetrieval, deterministic, routeProbe, checkProbe, checkPrompt);
    }

    private static string NextValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value for {option}");
        }

        index++;
        return args[index];
    }
}

internal sealed class CliApp
{
    private readonly HashSet<string> _exitWords = new(StringComparer.OrdinalIgnoreCase) { "exit", "quit", "end" };
    private readonly List<string> _stickyAttachmentNames = [];
    private readonly AttachmentReaderRegistry _attachmentReaders = new();
    private ConversationStore? _conversationStore;
    private TurnOrchestrator? _turnOrchestrator;
    private ThreadDto? _activeThread;
    private CancellationTokenSource? _activeTurnCts;
    private bool _machineMode = false;
    private bool _inhibitDocumentCreation = false;
    private bool _inhibitRetrieval = false;

    public CliApp() { }

    public async Task<int> RunAsync(CliOptions options)
    {
        Console.OutputEncoding = Encoding.UTF8;
        ConsoleStyling.Initialize();

        _machineMode = options.Machine;
        _inhibitDocumentCreation = options.InhibitDocumentCreation;
        _inhibitRetrieval = options.InhibitRetrieval;

        if (!TryValidateGguf(options.GgufPath!, out var ggufPath, out var error))
        {
            PrintUsage(error);
            return 1;
        }

        var runtimeOptions = new CoreRuntimeOptions(options.Deterministic);
        using var engine = new LlamaSharpChatEngine(ggufPath, runtimeOptions);
        if (!string.IsNullOrWhiteSpace(options.Template))
        {
            engine.UseTemplate(options.Template);
        }

        var storeRoot = Path.Combine(Path.GetTempPath(), "Aukenid", "cli");
        _conversationStore = new ConversationStore(storeRoot);
        _activeThread = _conversationStore.CreateThread("CLI", ConversationStore.TemporalFolder);

        var webEnricher = new WebEnricher(new StartpageSearchProvider(), new WebFetchService());
        var scholarEnricher = new ScholarEnricher(new SemanticScholarProvider());
        var wikiEnricher = new WikiEnricher(new WikipediaProvider());
        var documentTool = new DocumentTool(_conversationStore);
        _turnOrchestrator = new TurnOrchestrator(engine, _conversationStore, _attachmentReaders, webEnricher, scholarEnricher, wikiEnricher, documentTool, runtimeOptions);

        var statusWriter = _machineMode ? Console.Error : Console.Out;

        statusWriter.WriteLine($"Loading {Path.GetFileName(ggufPath)} ...");
        await engine.LoadModelAsync(ggufPath, CancellationToken.None);

        var modelName = engine.ActiveModelName ?? Path.GetFileNameWithoutExtension(ggufPath);
        statusWriter.WriteLine($"Ready ({modelName}).");

        if (options.CheckProbePath is not null && options.CheckPromptPath is not null)
        {
            return await RunCheckProbesAsync(engine, options.CheckProbePath, options.CheckPromptPath);
        }

        if (options.RouteProbePath is not null)
        {
            return await RunRouteProbesAsync(engine, options.RouteProbePath);
        }

        if (!_machineMode)
        {
            statusWriter.WriteLine(" Type /help for commands. Type exit/quit/end to stop.");
            statusWriter.WriteLine();
            PrintHelp();
        }

        using var shutdownCts = new CancellationTokenSource();
        using var cancel = new CtrlCCancellation(shutdownCts, () => _activeTurnCts);

        while (!shutdownCts.IsCancellationRequested)
        {
            if (!_machineMode)
                Console.Write("you> ");

            var line = Console.ReadLine();
            if (line is null)
            {
                Console.WriteLine();
                break;
            }

            var text = line.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (_exitWords.Contains(text))
            {
                break;
            }

            if (text.StartsWith("/", StringComparison.Ordinal))
            {
                HandleCommand(text);
                continue;
            }

            await HandleUserMessageAsync(text, shutdownCts.Token);
        }

        return 0;
    }

    private bool TryValidateGguf(string ggufPathInput, out string ggufPath, out string error)
    {
        ggufPath = Path.GetFullPath(ggufPathInput);
        if (!File.Exists(ggufPath))
        {
            error = $"GGUF file not found: {ggufPath}";
            return false;
        }

        if (!ggufPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Not a .gguf file: {ggufPath}";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private async Task HandleUserMessageAsync(string text, CancellationToken shutdownToken)
    {
        _activeTurnCts?.Dispose();
        _activeTurnCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);

        if (_conversationStore is null || _turnOrchestrator is null || _activeThread is null)
        {
            Console.WriteLine();
            Console.WriteLine("[not initialized]");
            Console.WriteLine();
            return;
        }

        try
        {
            if (!_machineMode)
                Console.Write("aukenid> ");

            var existing = _conversationStore.ListMessages(_activeThread.Id);
            var isFirstMessage = existing.Count == 0;
            var parentId = existing.LastOrDefault()?.Id;

            var userMessageId = Guid.CreateVersion7().ToString();
            var assistantMessageId = Guid.CreateVersion7().ToString();
            var storedAttachments = _stickyAttachmentNames.Count > 0
                ? _stickyAttachmentNames.ToArray()
                : Array.Empty<string>();

            _conversationStore.SaveMessage(new MessageDto(
                userMessageId,
                _activeThread.Id,
                parentId,
                "user",
                text,
                DateTimeOffset.UtcNow,
                storedAttachments.Length == 0 ? null : storedAttachments));

            var result = await _turnOrchestrator.ExecuteAsync(
                new TurnOrchestrator.TurnRequest(
                    _activeThread.Id,
                    userMessageId,
                    assistantMessageId,
                    parentId,
                    text,
                    isFirstMessage,
                    AlreadyHaveUserMessage: false,
                    DocumentPanelOpen: false,
                    ExistingMessages: existing,
                    StoredAttachmentNames: storedAttachments,
                    InhibitDocumentCreation: _inhibitDocumentCreation,
                    InhibitRetrieval: _inhibitRetrieval),
                new CliTurnEventSink(_machineMode),
                tryBuildKnowledgeTurnAsync: null,
                _activeTurnCts.Token);

            if (!_machineMode)
                PrintPlan(result.Plan);

            var assistantContent = result.Content;
            if (result.ToolWarning is not null)
            {
                assistantContent = string.IsNullOrWhiteSpace(assistantContent)
                    ? $"%%auk:{result.ToolWarning}%%"
                    : $"%%auk:{result.ToolWarning}%%\n\n" + assistantContent;
            }

            if (!string.IsNullOrWhiteSpace(assistantContent))
            {
                _conversationStore.SaveMessage(new MessageDto(
                    assistantMessageId,
                    _activeThread.Id,
                    userMessageId,
                    "Aukenid",
                    assistantContent,
                    DateTimeOffset.UtcNow));
            }

            WriteAssistantReply(assistantContent);

            if (_machineMode)
                Console.WriteLine("__TURN_END__");
            else
                Console.WriteLine();
        }
        catch (OperationCanceledException)
        {
            if (!shutdownToken.IsCancellationRequested)
            {
                Console.WriteLine();
                Console.WriteLine("[canceled]");
                Console.WriteLine();
            }
        }
    }

    private void WriteAssistantReply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            Console.WriteLine(text);
            return;
        }

        var marker = "\n\n**Sources**\n";
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            ConsoleStyling.WriteAssistantBody(text);
            return;
        }

        var body = text[..index];
        var sources = text[index..];
        ConsoleStyling.WriteAssistantBody(body);
        Console.WriteLine(sources);
    }

    private void HandleCommand(string input)
    {
        var parsed = CommandLine.Parse(input);
        switch (parsed.Command)
        {
            case "/help":
                PrintHelp();
                return;

            case "/attach":
                HandleAttach(parsed.Rest);
                return;

            case "/save-doc":
                HandleSaveDoc(parsed.Rest);
                return;

            case "/save-thread":
                HandleSaveThread(parsed.Rest);
                return;

            case "/new":
            case "/new-thread":
                HandleNewThread();
                return;

            default:
                if (!_machineMode)
                {
                    Console.WriteLine("Unknown command. Type /help.");
                    Console.WriteLine();
                }
                return;
        }
    }

    private void HandleAttach(string rest)
    {
        if (_conversationStore is null || _activeThread is null)
        {
            Console.WriteLine("[not initialized]");
            Console.WriteLine();
            return;
        }

        if (string.IsNullOrWhiteSpace(rest))
        {
            Console.WriteLine("Usage: /attach <path>");
            Console.WriteLine();
            return;
        }

        var storedName = _conversationStore.SaveAttachment(_activeThread.Id, rest);
        if (storedName is null)
        {
            Console.WriteLine("Attach failed.");
            Console.WriteLine();
            return;
        }

        _stickyAttachmentNames.Add(storedName);
        Console.WriteLine($"Attached: {storedName}");

        Console.WriteLine();
    }

    private void HandleSaveDoc(string rest)
    {
        if (_conversationStore is null || _activeThread is null)
        {
            Console.WriteLine("[not initialized]");
            Console.WriteLine();
            return;
        }

        if (string.IsNullOrWhiteSpace(rest))
        {
            Console.WriteLine("Usage: /save-doc <path.md>");
            Console.WriteLine();
            return;
        }

        var content = _conversationStore.ReadDocument(_activeThread.Id);
        if (content is null)
        {
            Console.WriteLine("No document exists yet.");
            Console.WriteLine();
            return;
        }

        var fullPath = Path.GetFullPath(rest);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
        Console.WriteLine($"Saved document ({content.Length} chars).");

        Console.WriteLine();
    }

    private void HandleSaveThread(string rest)
    {
        if (_conversationStore is null || _activeThread is null)
        {
            Console.WriteLine("[not initialized]");
            Console.WriteLine();
            return;
        }

        if (string.IsNullOrWhiteSpace(rest))
        {
            Console.WriteLine("Usage: /save-thread <path.md>");
            Console.WriteLine();
            return;
        }

        var thread = _conversationStore.ListThreads().FirstOrDefault(t => t.Id == _activeThread.Id);
        if (thread is null)
        {
            Console.WriteLine("Thread not found.");
            Console.WriteLine();
            return;
        }

        var messages = _conversationStore.ListMessages(_activeThread.Id);
        var markdown = ConversationMarkdown.BuildHeader(thread) + string.Concat(messages.Select(ConversationMarkdown.FormatMessageBlock));

        var fullPath = Path.GetFullPath(rest);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, markdown);
        Console.WriteLine($"Saved thread ({markdown.Length} chars).");

        Console.WriteLine();
    }

    private void HandleNewThread()
    {
        if (_conversationStore is null)
        {
            Console.WriteLine("[not initialized]");
            Console.WriteLine();
            return;
        }

        if (!Confirm("Start a new thread? This clears chat transcript and attachments. Are you sure? (y/N) "))
        {
            Console.WriteLine();
            return;
        }

        if (_activeThread is not null)
        {
            var doc = _conversationStore.ReadDocument(_activeThread.Id);
            if (!string.IsNullOrWhiteSpace(doc))
            {
                if (Confirm("Document exists. Save a copy before starting a new thread? (y/N) "))
                {
                    Console.Write("Path for document (.md): ");
                    var path = (Console.ReadLine() ?? string.Empty).Trim();

                    if (path.Length > 0)
                    {
                        var fullPath = Path.GetFullPath(path);
                        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                        File.WriteAllText(fullPath, doc);
                    }
                }
            }
        }

        _stickyAttachmentNames.Clear();
        _activeThread = _conversationStore.CreateThread("CLI", ConversationStore.TemporalFolder);
        Console.WriteLine("New thread started.");
        Console.WriteLine();
    }

    private sealed class CliTurnEventSink(bool machineMode) : ITurnEventSink
    {
        private readonly bool _machineMode = machineMode;

        public void Emit(ITurnEvent @event)
        {
            // Best-effort compatibility: the desktop consumes every event, the CLI only
            // prints a small subset (progress/status). Token streaming is intentionally
            // handled via the final aggregated assistant reply.
            if (@event is PendingEvent pending)
            {
                if (!_machineMode)
                {
                    if (pending.PageFrom is not null || pending.PageTo is not null)
                        Console.WriteLine($"[{pending.Key} {pending.PageFrom}-{pending.PageTo}]");
                    else
                        Console.WriteLine($"[{pending.Key}]");
                }
            }
        }
    }

    private bool Confirm(string prompt)
    {
        Console.Write(prompt);
        var answer = (Console.ReadLine() ?? string.Empty).Trim();
        return answer.Equals("y", StringComparison.OrdinalIgnoreCase)
            || answer.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private void PrintPlan(ToolRouter.Plan plan)
    {
        if (!plan.Any)
        {
            return;
        }

        var tools = new List<string>(3);
        if (plan.Web) tools.Add("web");
        if (plan.Wiki) tools.Add("wiki");
        if (plan.Scholar) tools.Add("scholar");
        Console.WriteLine($"[{string.Join(", ", tools)}]");
    }

    private void PrintHelp()
    {
        Console.WriteLine(
            """
            Commands:
              /help                 Show this help
              /attach <path>         Attach a local file (sticky)
              /save-doc <path.md>    Save the current thread document
              /save-thread <path.md> Save the current thread transcript
              /new or /new-thread    Start a new thread (clears attachments + transcript)

            Ctrl+C cancels the current generation.

            Exit: exit | quit | end
            """);

        Console.WriteLine();
    }

    // Diagnostic only: runs the same two routing stages as TurnOrchestrator (intent detection,
    // then the tooling stage) for each probe, without generating an answer or searching.
    private static async Task<int> RunRouteProbesAsync(IChatEngine engine, string path)
    {
        using var probes = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        foreach (var probe in probes.RootElement.EnumerateArray())
        {
            var id = probe.GetProperty("id").GetString() ?? string.Empty;
            var prompt = probe.GetProperty("prompt").GetString() ?? string.Empty;
            var history = new List<ChatTurn>();
            if (probe.TryGetProperty("history", out var historyElement))
            {
                foreach (var turn in historyElement.EnumerateArray())
                {
                    history.Add(new ChatTurn(turn.GetProperty("role").GetString() ?? "user", turn.GetProperty("content").GetString() ?? string.Empty));
                }
            }

            IReadOnlyList<ChatTurn> recentTurns = history.Count <= 6 ? history : history.GetRange(history.Count - 6, 6);
            var detection = await engine.DetectIntentsAsync(recentTurns, prompt, CancellationToken.None);
            var stage1 = ToolRouter.PlanForTurn(prompt, detection, hasAttachments: false, recentTurns);
            var final = stage1;
            string? toolingQuery = null;
            if (stage1.Any && !ToolRouter.HasHardRetrievalSignal(prompt))
            {
                toolingQuery = await engine.DecideSearchQueryAsync(recentTurns, prompt, CancellationToken.None);
                final = ToolRouter.ApplyToolingDecision(stage1, toolingQuery);
            }

            // Also ask the tooling stage when stage 1 proposed nothing, to see what it would say alone.
            var toolingAlone = toolingQuery ?? await engine.DecideSearchQueryAsync(recentTurns, prompt, CancellationToken.None);

            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                id,
                stage1Intents = detection.Intents.ToString(),
                stage1Search = stage1.Any,
                stage1Query = stage1.Query,
                finalSearch = final.Any,
                finalQuery = final.Query,
                toolingAlone,
            }));
        }

        return 0;
    }

    // Diagnostic: asks the model, with the system prompt read from a file, to review stored draft
    // answers. Input: [{"id","expect","history":[{"role","content"}],"prompt","answer"}]. One JSON
    // line per probe. No searches, no engine behaviour involved.
    private static async Task<int> RunCheckProbesAsync(IChatEngine engine, string path, string promptPath)
    {
        var system = (await File.ReadAllTextAsync(promptPath)).Trim();
        using var probes = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        foreach (var probe in probes.RootElement.EnumerateArray())
        {
            var id = probe.GetProperty("id").GetString() ?? string.Empty;
            var expect = probe.TryGetProperty("expect", out var expectElement) ? expectElement.GetString() : null;
            var text = new System.Text.StringBuilder();
            if (probe.TryGetProperty("history", out var historyElement) && historyElement.GetArrayLength() > 0)
            {
                text.Append("Earlier conversation:\n");
                foreach (var turn in historyElement.EnumerateArray())
                {
                    var role = turn.GetProperty("role").GetString() ?? "user";
                    var content = turn.GetProperty("content").GetString() ?? string.Empty;
                    if (role != "user" && content.Length > 600)
                    {
                        content = content[..600] + "...";
                    }

                    text.Append(role == "user" ? "User: " : "Assistant: ").Append(content).Append('\n');
                }

                text.Append('\n');
            }

            text.Append("Newest user message:\n").Append(probe.GetProperty("prompt").GetString()).Append("\n\n");
            text.Append("Draft answer:\n").Append(probe.GetProperty("answer").GetString());

            var turns = new List<ChatTurn> { new("system", system), new("user", text.ToString()) };
            var verdict = (await engine.CompleteAsync(turns, CancellationToken.None)).Trim();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { id, expect, verdict }));
        }

        return 0;
    }

    private void PrintUsage(string? error = null)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine();
        }

        Console.Error.WriteLine(
            """
            Aukenid.CLI

            Usage:
              dotnet run --project cli/Aukenid.CLI.csproj -- --gguf <path.gguf> [--template <name>] [--machine] [--deterministic]

            Options:
              --gguf <path>          Required path to local .gguf model file
              --template <name>      Optional chat template name (passed to LlamaSharpChatEngine.UseTemplate)
              --machine              Machine mode: suppress UI chrome, status on stderr, emits __TURN_END__ after each reply
              --deterministic        Use greedy model decoding and a fixed reference date for repeatable test runs
              -h | --help            Show help

            See:
              wiki/Aukenid.CLI.md
            """);
    }
}

internal static class ConsoleStyling
{
    // SeaGreen-ish: readable on both light and dark terminals.
    private const string Green = "\x1b[38;2;46;139;87m";
    private const string Reset = "\x1b[0m";

    private const uint StdOutputHandle = 0xFFFFFFF5;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    private static bool _ansi;

    public static void Initialize()
    {
        if (Console.IsOutputRedirected)
        {
            _ansi = false;
            return;
        }

        _ansi = TryEnableVirtualTerminal();
    }

    public static void WriteAssistantBody(string text)
    {
        if (_ansi)
        {
            Console.WriteLine($"{Green}{text}{Reset}");
            return;
        }

        var previous = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.DarkGreen;
        Console.WriteLine(text);
        Console.ForegroundColor = previous;
    }

    private static bool TryEnableVirtualTerminal()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            var handle = NativeMethods.GetStdHandle(StdOutputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                return false;
            }

            if (!NativeMethods.GetConsoleMode(handle, out var mode))
            {
                return false;
            }

            mode |= EnableVirtualTerminalProcessing;
            return NativeMethods.SetConsoleMode(handle, mode);
        }
        catch
        {
            return false;
        }
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GetStdHandle(uint nStdHandle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
    }
}

internal readonly record struct CliOptions(string? GgufPath, string? Template, bool ShowHelp, bool Machine, bool InhibitDocumentCreation, bool InhibitRetrieval, bool Deterministic, string? RouteProbePath = null, string? CheckProbePath = null, string? CheckPromptPath = null);

internal readonly record struct CommandLine(string Command, string Rest)
{
    public static CommandLine Parse(string input)
    {
        var trimmed = input.Trim();
        var space = trimmed.IndexOf(' ');
        if (space < 0)
        {
            return new CommandLine(trimmed.ToLowerInvariant(), string.Empty);
        }

        var command = trimmed[..space].ToLowerInvariant();
        var rest = trimmed[(space + 1)..].Trim();
        return new CommandLine(command, rest);
    }
}

internal sealed class CtrlCCancellation : IDisposable
{
    private readonly CancellationTokenSource _shutdown;
    private readonly Func<CancellationTokenSource?> _getActiveTurn;

    public CtrlCCancellation(CancellationTokenSource shutdown, Func<CancellationTokenSource?> getActiveTurn)
    {
        _shutdown = shutdown;
        _getActiveTurn = getActiveTurn;
        Console.CancelKeyPress += OnCancelKeyPress;
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        var active = _getActiveTurn();
        if (active is { IsCancellationRequested: false })
        {
            e.Cancel = true;
            active.Cancel();
            return;
        }

        e.Cancel = true;
        _shutdown.Cancel();
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
    }
}
