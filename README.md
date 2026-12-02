# Aukenid.Core

Source code of the core component of [Aukenid AI](https://aukenid.com):  local GGUF chat, conversation storage, attachments, and web/wiki/scholar tools.

License: PolyForm Strict License 1.0.0 (see `LICENSE`).

Not for commercial or any other unauthorized usage.

## Layout

- `src/` — packable library (`dotnet pack`)
- `cli/` — C# interactive console app (`Aukenid.CLI`) used to run the core
- `tests/` — unit tests
- `tests/functional/` — promptfoo multi-turn functional suite (`test-cli.py` stdio driver + `promptfooconfig.yaml`)

## Build and test

```bash
dotnet build Aukenid.Core.slnx
dotnet test tests/Aukenid.Core.Tests.csproj
```

## Chat CLI

Requires .NET 10 and a local `.gguf` file.

See the CLI user manual: [wiki/Aukenid.CLI.md](./wiki/Aukenid.CLI.md)

```bash
dotnet run --project cli/Aukenid.CLI.csproj -- --gguf /path/to/model.gguf
```

The app loads the model, prints a short help, then keeps the conversation until you type `exit`, `quit`, or `end`.

## Functional testing

The multi-turn functional suite lives in `tests/functional/` and uses [promptfoo](https://promptfoo.dev/) with the `aukenid.CLI` in `--machine` mode driven through a long-lived stdio subprocess.

- `tests/functional/test-cli.py` — stdio driver. Launches the CLI once, sends each user prompt on stdin, and reads the assistant reply from stdout until `__TURN_END__`. `ConversationStore` lives inside the CLI process, so conversation history persists across turns naturally (no `--batch`, no JSON replay, no env vars).
- `tests/functional/promptfooconfig.yaml` — 12 multi-turn test scenarios across 5 categories (constraint persistence, mid-stream pivot, ambiguity resolution, error correction, long-context state tracking), graded with LLM-as-a-Judge `llm-rubric` assertions over the full transcript.

Models are auto-discovered from the Aukenid Desktop app-data `Models` folder (`~/Library/Application Support/Aukenid/Models` on macOS); if multiple `.gguf` files are present you're prompted to pick one. No environment variables are required.

```bash
# Build the CLI
dotnet build cli/Aukenid.CLI.csproj -c Release

# Run the promptfoo suite (requires Node.js 18+ and an OpenAI key for the simulated user + judge)
cd tests/functional
npm install -g promptfoo
promptfoo eval
```

## Optional GPU backends

On Windows, `Aukenid.Core` can auto-enable a Vulkan backend at runtime when a Vulkan runtime is present **and** the host has bundled the Vulkan-capable llama.cpp natives (via `LLamaSharp.Backend.Vulkan.Windows`) next to the executable.

Concretely, the Desktop Windows MSI bundles `LLamaSharpRuntimes/win-x64/native/vulkan/*` under the install directory. `Aukenid.Core` detects that folder and prepends it to LLamaSharp's native search path so the Vulkan DLLs win over the CPU-only natives.
