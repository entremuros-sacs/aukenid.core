#!/usr/bin/env python3
"""Thin stdio driver around Aukenid.CLI --machine mode for promptfoo's exec provider.

Launches the CLI as a long-lived subprocess, sends each prompt on stdin,
and reads the assistant reply from stdout until __TURN_END__.
ConversationStore lives inside the CLI process, so history persists across turns.

Usage:
    python test-cli.py --gguf <path>        # model auto-discovered if omitted
    python test-cli.py                      # picks model from Aukenid Desktop app-data

Models are auto-discovered from the Aukenid Desktop app-data Models folder:
    ~/Library/Application Support/Aukenid/Models   (macOS)
If multiple .gguf files are present, the user is prompted to pick one.
"""
import os
import subprocess
import sys


def _models_dir() -> str:
    """Return the Aukenid Desktop app-data Models directory."""
    home = os.path.expanduser("~")
    if sys.platform == "darwin":
        return os.path.join(home, "Library", "Application Support", "Aukenid", "Models")
    if sys.platform.startswith("win"):
        return os.path.join(home, "AppData", "Local", "Aukenid", "Models")
    # Linux fallback: same relative layout under ~/.local/share
    return os.path.join(home, ".local", "share", "Aukenid", "Models")


def _discover_models() -> list[str]:
    """Return sorted list of .gguf files in the Models directory, or empty list."""
    models_dir = _models_dir()
    if not os.path.isdir(models_dir):
        return []
    models = sorted(
        os.path.join(models_dir, f)
        for f in os.listdir(models_dir)
        if f.endswith(".gguf") and os.path.isfile(os.path.join(models_dir, f))
    )
    return models


def _pick_model(models: list[str]) -> str:
    """If one model, return it. If multiple, prompt user to choose by number."""
    if len(models) == 0:
        print(
            f"No .gguf models found in {_models_dir()}. "
            "Install a model via Aukenid Desktop first.",
            file=sys.stderr,
        )
        sys.exit(1)
    if len(models) == 1:
        return models[0]

    print("Multiple GGUF models found in Aukenid Desktop app-data:")
    for i, path in enumerate(models, start=1):
        print(f"  {i}. {os.path.basename(path)}")
    print()

    while True:
        try:
            choice = input(f"Choose a model [1-{len(models)}]: ").strip()
            idx = int(choice)
            if 1 <= idx <= len(models):
                return models[idx - 1]
        except (ValueError, EOFError, KeyboardInterrupt):
            pass
        print(f"Please enter a number between 1 and {len(models)}.", file=sys.stderr)


def _core_dir() -> str:
    """Return the aukenid.core directory (grandparent of this file)."""
    return os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def _parse_args(argv):
    """Extract --gguf value from argv, else None."""
    gguf = None
    i = 0
    while i < len(argv):
        if argv[i] == "--gguf" and i + 1 < len(argv):
            gguf = argv[i + 1]
            i += 2
        else:
            i += 1
    return gguf


class AukenidCLI:
    def __init__(self, gguf_path: str):
        self.gguf_path = gguf_path
        core_dir = _core_dir()
        dll_path = os.path.join(
            core_dir, "cli", "bin", "Release", "net10.0", "Aukenid.CLI.dll"
        )
        if not os.path.exists(dll_path):
            print(
                f"Built CLI assembly not found at {dll_path}. "
                "Build first with: dotnet build cli/Aukenid.CLI.csproj -c Release",
                file=sys.stderr,
            )
            sys.exit(1)

        self.proc = subprocess.Popen(
            ["dotnet", dll_path, "--gguf", gguf_path, "--machine"],
            cwd=core_dir,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            bufsize=1,
        )
        self._wait_ready()

    def _wait_ready(self):
        """Consume startup output on stderr until 'Ready' appears."""
        assert self.proc.stderr is not None
        while True:
            line = self.proc.stderr.readline()
            if not line:
                break
            if "Ready" in line:
                return


    def send(self, prompt: str) -> str:
        """Send one prompt, read assistant reply until __TURN_END__."""
        assert self.proc.stdin is not None
        assert self.proc.stdout is not None
        self.proc.stdin.write(prompt + "\n")
        self.proc.stdin.flush()

        chunks = []
        while True:
            line = self.proc.stdout.readline()
            if not line:
                break
            if line.strip() == "__TURN_END__":
                break
            chunks.append(line)
        return "".join(chunks)

    def close(self):
        try:
            if self.proc.stdin:
                self.proc.stdin.write("exit\n")
                self.proc.stdin.flush()
        except BrokenPipeError:
            pass
        self.proc.wait()


def main() -> int:
    gguf = _parse_args(sys.argv[1:])
    if gguf is None:
        models = _discover_models()
        gguf = _pick_model(models)

    cli = AukenidCLI(gguf)
    try:
        for line in sys.stdin:
            prompt = line.rstrip("\n")
            if not prompt:
                continue
            reply = cli.send(prompt)
            sys.stdout.write(reply + "\n")
            sys.stdout.write("__TURN_END__\n")
            sys.stdout.flush()
        return 0
    finally:
        cli.close()


if __name__ == "__main__":
    sys.exit(main())