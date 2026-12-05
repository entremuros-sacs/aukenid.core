# Aukenid.CLI — User Manual

`Aukenid.CLI` is a small interactive console app used to run **Aukenid.Core** the same way Aukenid AI Desktop does, but in a terminal.

Its purpose is functional evaluation by developers (accuracy, performance, privacy, reproducibility), not experimentation with unusual configurations.

## Requirements

- PowerShell is **not** required.
- .NET 10 runtime/SDK installed.
- A local `.gguf` model file.

## Start the application

Run the CLI and point it to your local model:

```bash
dotnet run --project cli/Aukenid.CLI.csproj -- --gguf /path/to/model.gguf
```

After loading the model, the app opens an interactive prompt.

Optional workflow flags:

- `--inhibit-document-creation` keeps document requests in regular chat without creating or updating a document.
- `--inhibit-retrieval` disables web, Wikipedia, and scholarly retrieval for the CLI session. This is useful when evaluating direct chat responses independently of search routing.
- `--deterministic` uses greedy decoding and a fixed reference date (2025-01-01 00:00 UTC) for repeatable test runs. It is intended for evaluations; normal interactive behavior is unchanged.
- `--machine` suppresses prompts and banners on stdout and prints `__TURN_END__` after each reply, for use by the functional test runner.
- `--host-log` prints the engine's diagnostic lines on stderr: the intent detected for each turn, the tooling-stage query, web search and reranker activity. They are off by default.

## Diagnostic modes

These modes load the model, process a JSON file, print one JSON line per entry on stdout, and exit. They never run a search and are meant for measuring a routing or prompt change before a full functional run.

### `--route-probe <file>`

Replays stored turns through the two routing stages (intent stage, then tooling stage) without generating an answer.

Input: `[{"id": "...", "history": [{"role": "user|assistant", "content": "..."}], "prompt": "..."}]`

Output per entry: `id`, `stage1Intents`, `stage1Search`, `stage1Query` (what the intent stage proposed), `finalSearch`, `finalQuery` (after the tooling stage), and `toolingAlone` (what the tooling stage answers when asked directly: a query, or an empty string for "no lookup needed").

### `--check-probe <file> --check-prompt <file>`

Runs a system prompt read from a text file over stored draft answers, to try out a review or checking prompt without rebuilding.

Input: `[{"id": "...", "expect": "...", "history": [...], "prompt": "...", "answer": "..."}]`

Output per entry: `id`, `expect` (copied from the input), and `verdict` (the model's reply).

Example:

```bash
dotnet cli/bin/Release/net10.0/Aukenid.CLI.dll --gguf /path/to/model.gguf --machine --deterministic --route-probe ./probes.json > ./probes.jsonl
```

## Normal chat

Type a message and press Enter.

- Grounding (web / wiki / scholar) runs automatically when needed. The model first detects the intent of the message; if that proposes a lookup, a second short model call confirms it and writes the search query. A pasted URL or DOI is always retrieved.
- When grounding runs, the CLI prints a `Sources` section **at the end** of the assistant response.
- Press `Ctrl+C` to cancel the current generation (the session stays open).

## Interactive commands

Interactive commands begin with `/`.

### `/help`

Prints the short help (also printed automatically on startup).

### `/attach <path>`

Attach a local file as source material for subsequent turns.

- Attachments are **sticky** within the current thread.
- Attachments are cleared when you start a new thread.
- The CLI never prints the attachment contents to the terminal.

Supported file types depend on the core library build. Common examples include text/markdown files and PDFs.

Examples:

```text
/attach ./spec.md
/attach ./paper.pdf
```

### `/save-doc <path.md>`

Save the current in-memory document (the "document panel" artifact) to a Markdown file.

Notes:

- The document is maintained in-memory during the session.
- The document is not printed to the terminal.

Example:

```text
/save-doc ./notes.md
```

### `/save-thread <path.md>`

Export the current thread (chat transcript) to a Markdown file.

Example:

```text
/save-thread ./transcript.md
```

### `/new-thread` (alias: `/new`)

Start a new thread.

- The CLI prompts for confirmation: `Are you sure?`
- If a document exists and has not been saved since the last change, the CLI prompts to save it.
- The new thread starts with an empty chat transcript and no attachments.

Examples:

```text
/new
/new-thread
```

## Exit

Type any of the following to end the application:

- `exit`
- `quit`
- `end`

## Privacy notes

Grounding may send network requests depending on the prompt:

- web search + fetch
- Wikipedia queries
- Semantic Scholar queries

If you are evaluating privacy or running in an offline environment, start the CLI with `--inhibit-retrieval`.

## Performance notes

For performance measurement, prefer:

- multiple runs with the same model
- the same prompts across runs
- disabling background system load

Use standard .NET tooling (`dotnet-trace`, `dotnet-counters`, etc.) when profiling.

