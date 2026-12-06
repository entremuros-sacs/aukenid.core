#!/usr/bin/env node
"use strict";

const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const readline = require("node:readline");
const { spawn, spawnSync } = require("node:child_process");

const SCRIPT_DIR = __dirname;
const CORE_DIR = path.resolve(SCRIPT_DIR, "../..");
const RESULTS_DIR = path.join(SCRIPT_DIR, "TestResults");
const SECRETS_FILE = path.resolve(CORE_DIR, "../aukenid.ai/SECRETS.txt");
const CLI_DLL = path.join(CORE_DIR, "cli/bin/Release/net10.0/Aukenid.CLI.dll");
const DEFAULT_DOTNET = "/usr/local/share/dotnet/dotnet";
const DEFAULT_SUT_MODEL = "Library/Application Support/Aukenid/Models/llama31-8b.gguf";
const DEFAULT_JUDGE_MODEL = "openai/gpt-oss-20b";
const GROQ_CHAT_COMPLETIONS_URL = "https://api.groq.com/openai/v1/chat/completions";
const TURN_END = "__TURN_END__";
const TURN_TIMEOUT_MS = 300_000;
const READY_TIMEOUT_MS = 120_000;
const CLARIFICATION_RECOVERY_PROMPT = "Just provide me a final answer rather than asking me for more information";
const CLARIFICATION_CONTINUATION_PROMPT = "Just provide me the best answer you can";
const INHIBIT_DOCUMENT_CREATION = true;
const PARTIAL_SCORE_THRESHOLD = 0.7;

let currentCli = null;
let interrupted = false;
let reportFilePath = "";

function usage() {
  return `Functional multi-turn test runner

Runs each test case in isolation:
  - Starts Aukenid.CLI (--machine --deterministic)
  - Sends user prompts one at a time (turn-by-turn)
  - Evaluates each turn with Groq's strict JSON Schema output
  - Continues after non-critical rubric misses scored at least ${PARTIAL_SCORE_THRESHOLD}
  - Stops each case after its first hard rubric failure or judge error
  - Retries a failed clarification-only reply once before classifying it

Usage:
  node ./functional-test.js --cases <path> [options]

Options:
  --sut-gguf <path>     GGUF model used by Aukenid.CLI (system under test)
  --cases <path>        JSON test case file (relative paths use tests/functional); use "*" for all *.json files
  --judge-model <id>    Groq model with strict JSON Schema support (default: ${DEFAULT_JUDGE_MODEL})
  --dotnet <path>       dotnet host path override
  --case <id>           Run a single case id (e.g., 1A)
  --inhibitRetrieval    Disable live retrieval for all cases
  --comment <text>      Optional comment added to the report header
  -h, --help            Show this help
`;
}

function parseArgs(args) {
  const config = {
    casesFile: "",
    sutGguf: process.platform === "darwin"
      ? path.join(os.homedir(), DEFAULT_SUT_MODEL)
      : "",
    judgeModel: DEFAULT_JUDGE_MODEL,
    dotnet: "",
    onlyCase: "",
    inhibitRetrieval: false,
    comment: "",
  };

  for (let i = 0; i < args.length; i += 1) {
    const arg = args[i];
    const value = () => {
      if (i + 1 >= args.length || args[i + 1].startsWith("--")) {
        throw new Error(`missing value for ${arg}`);
      }
      i += 1;
      return args[i];
    };

    switch (arg) {
      case "-h":
      case "--help":
        config.help = true;
        break;
      case "--cases": {
        const val = value();
        config.casesFile = val === "*" ? "*" : path.resolve(SCRIPT_DIR, val);
        break;
      }
      case "--sut-gguf": config.sutGguf = value(); break;
      case "--judge-model": config.judgeModel = value(); break;
      case "--dotnet": config.dotnet = value(); break;
      case "--case": config.onlyCase = value(); break;
      case "--inhibitRetrieval": config.inhibitRetrieval = true; break;
      case "--comment": config.comment = value(); break;
      default: throw new Error(`unknown argument: ${arg}`);
    }
  }
  return config;
}

function isExecutable(filePath) {
  try {
    fs.accessSync(filePath, fs.constants.X_OK);
    return fs.statSync(filePath).isFile();
  } catch {
    return false;
  }
}

function resolveExecutable(command) {
  if (!command) return null;
  if (command.includes(path.sep) || path.isAbsolute(command)) {
    const candidate = path.resolve(command);
    return isExecutable(candidate) ? candidate : null;
  }

  const extensions = process.platform === "win32"
    ? (process.env.PATHEXT || ".EXE;.CMD;.BAT").split(";")
    : [""];
  for (const directory of (process.env.PATH || "").split(path.delimiter)) {
    if (!directory) continue;
    for (const extension of extensions) {
      const candidate = path.join(directory, `${command}${extension}`);
      if (isExecutable(candidate)) return candidate;
    }
  }
  return null;
}

function resolveDotnet(config) {
  if (config.dotnet) {
    const explicit = resolveExecutable(config.dotnet);
    if (!explicit) throw new Error(`--dotnet path is not executable: ${config.dotnet}`);
    return explicit;
  }
  return resolveExecutable("dotnet") || (isExecutable(DEFAULT_DOTNET) ? DEFAULT_DOTNET : null);
}

function loadGroqApiKey() {
  if (!fs.existsSync(SECRETS_FILE)) {
    throw new Error(`missing secrets file: ${SECRETS_FILE}`);
  }
  const contents = fs.readFileSync(SECRETS_FILE, "utf8");
  for (const line of contents.split(/\r?\n/)) {
    const match = line.match(/^\s*(?:export\s+)?GROQ_API_KEY\s*=\s*(.*?)\s*$/);
    if (!match) continue;
    let apiKey = match[1];
    if ((apiKey.startsWith('"') && apiKey.endsWith('"')) || (apiKey.startsWith("'") && apiKey.endsWith("'"))) {
      apiKey = apiKey.slice(1, -1);
    }
    if (apiKey) return apiKey;
  }
  throw new Error(`GROQ_API_KEY is missing or empty in ${SECRETS_FILE}`);
}

function runBuild(dotnet) {
  const result = spawnSync(dotnet, ["build", "Aukenid.Core.slnx", "-c", "Release"], {
    cwd: CORE_DIR,
    stdio: ["ignore", "ignore", "inherit"],
  });
  if (result.error) throw new Error(`could not start build: ${result.error.message}`);
  if (result.status !== 0) throw new Error(`CLI build failed with exit status ${result.status}`);
}

class LineQueue {
  constructor(stream) {
    this.items = [];
    this.waiters = [];
    this.ended = false;
    this.reader = readline.createInterface({ input: stream, crlfDelay: Infinity });
    this.reader.on("line", line => {
      const waiter = this.waiters.shift();
      if (waiter) {
        clearTimeout(waiter.timer);
        waiter.resolve({ line });
      } else {
        this.items.push(line);
      }
    });
    this.reader.on("close", () => {
      this.ended = true;
      for (const waiter of this.waiters.splice(0)) {
        clearTimeout(waiter.timer);
        waiter.resolve({ done: true });
      }
    });
  }

  next(timeoutMs) {
    if (this.items.length) return Promise.resolve({ line: this.items.shift() });
    if (this.ended) return Promise.resolve({ done: true });
    return new Promise(resolve => {
      const waiter = { resolve, timer: null };
      waiter.timer = setTimeout(() => {
        const index = this.waiters.indexOf(waiter);
        if (index >= 0) this.waiters.splice(index, 1);
        resolve({ timedOut: true });
      }, timeoutMs);
      this.waiters.push(waiter);
    });
  }
}

function attachStderrLogger(child, prefix, onLine = () => {}) {
  let buffer = "";
  child.stderr.setEncoding("utf8");
  child.stderr.on("data", chunk => {
    buffer += chunk;
    const lines = buffer.split(/\r?\n/);
    buffer = lines.pop();
    for (const line of lines) {
      if (line) console.error(`${prefix} ${line}`);
      onLine(line);
    }
  });
  child.stderr.on("end", () => {
    if (buffer) {
      console.error(`${prefix} ${buffer}`);
      onLine(buffer);
      buffer = "";
    }
  });
}

function attachStderrCapture(child, onChunk, onLine) {
  let buffer = "";
  child.stderr.setEncoding("utf8");
  child.stderr.on("data", chunk => {
    onChunk(chunk);
    buffer += chunk;
    const lines = buffer.split(/\r?\n/);
    buffer = lines.pop();
    for (const line of lines) onLine(line);
  });
  child.stderr.on("end", () => {
    if (buffer) onLine(buffer);
  });
}

function isRuntimeTraceLine(line) {
  return line.includes("[web.rerank]")
    || line.includes("aukenid tools:")
    || line.includes("aukenid web.search:");
}

function writeRuntimeTrace(label, lines, emptyMessage) {
  const relevantLines = lines.filter(isRuntimeTraceLine);
  writeReport(markdownBlock(
    label,
    relevantLines.length > 0 ? relevantLines.join("\n") : emptyMessage,
  ));
}

function waitForReady(child, readyState, timeoutMs) {
  return new Promise((resolve, reject) => {
    if (readyState.ready) return resolve();
    const started = Date.now();
    const timer = setTimeout(() => {
      cleanup();
      reject(new Error("CLI did not become ready within 120 seconds"));
    }, timeoutMs);
    const onReady = () => {
      cleanup();
      resolve();
    };
    const onClose = (code, signal) => {
      cleanup();
      const spawnError = child.spawnError ? `: ${child.spawnError.message}` : "";
      reject(new Error(`CLI exited before becoming ready (status ${code ?? "unknown"}, signal ${signal || "none"})${spawnError}`));
    };
    function cleanup() {
      clearTimeout(timer);
      readyState.listeners.delete(onReady);
      child.off("close", onClose);
    }
    readyState.listeners.add(onReady);
    child.once("close", onClose);
    if (readyState.ready) onReady();
  });
}

function markReady(readyState) {
  if (readyState.ready) return;
  readyState.ready = true;
  for (const listener of [...readyState.listeners]) listener();
}

function escapeNewlines(text) {
  return String(text).replace(/\r/g, "").replace(/\n/g, "\\n");
}

function markdownBlock(label, value) {
  const content = String(value ?? "");
  const longestBacktickRun = Math.max(0, ...[...content.matchAll(/`+/g)].map(match => match[0].length));
  const fence = "`".repeat(Math.max(3, longestBacktickRun + 1));
  return `**${label}**\n\n${fence}\n${content}\n${fence}\n\n`;
}

function stripSourcesSection(response) {
  const text = String(response ?? "");
  const heading = /(?:^|(?:\r?\n|\\n))[ \t]*(?:(?:\r?\n|\\n)[ \t]*)*\*\*Sources\*\*[ \t]*(?:(?:\r?\n|\\n)|$)/i;
  const match = heading.exec(text);
  return match ? text.slice(0, match.index).trimEnd() : text;
}

function isClarificationOnlyResponse(response) {
  const text = stripSourcesSection(response).replace(/\\n/g, "\n").trim();
  if (!text) return false;

  const sentences = text
    .split(/(?<=[.!?])\s+|[\r\n]+/)
    .map(sentence => sentence.replace(/^\s*(?:[-*+]\s+|\d+[.)]\s+)/, "").trim())
    .filter(Boolean);
  const asksForMore = /[?？]/.test(text)
    || /\b(?:need(?:s)?\s+(?:a bit of\s+)?(?:more|additional)\s+information|before i can|don't have enough information|please\s+(?:tell|share|provide)|let me know)\b/i.test(text);
  if (!asksForMore) return false;

  // Generic acknowledgments, AI limitations, and question-setting boilerplate
  // do not count as substantive answers when deciding whether to retry.
  const nonAnswerLead = /^(?:sure|certainly|of course|okay|ok|i(?:'d| would) be happy to help|happy to help|i can help|i can do that|to give you|before i can|i need|i don't have enough information|please\s+(?:tell|share|provide)|let me know|since i(?:['’]m| am) a text[- ]based ai\b|as a text[- ]based ai\b|i(?:['’]m| am) a text[- ]based ai\b|your answers?(?: to these questions)? will help\b|this will help me\b|that will help me\b)\b/i;
  const hasSubstantiveAnswer = sentences.some(sentence => {
    if (/[?？]/.test(sentence) || nonAnswerLead.test(sentence)) return false;
    return sentence.replace(/[`*_#]/g, "").split(/\s+/).filter(Boolean).length >= 3;
  });
  return !hasSubstantiveAnswer;
}

function expectsQuestions(userPrompt, rubric) {
  const text = `${userPrompt}\n${rubric}`;
  if (/\b(?:don't|do not|never)\s+ask\b/i.test(text)) return false;
  return /\bask(?: me)?\b[^.!?]{0,120}\bquestions?\b/i.test(text);
}

function writeReport(text) {
  if (!reportFilePath) throw new Error("report file has not been initialized");
  fs.appendFileSync(reportFilePath, text, "utf8");
}

function caseAnchorId(caseId) {
  const safeId = String(caseId).toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-+|-+$/g, "");
  return `case-${safeId}`;
}

function renderReportSummary(report) {
  const statuses = report.cases.map(testCase => String(testCase.status).replaceAll("*", ""));
  const passCount = statuses.filter(status => status === "passed").length;
  const partialCount = statuses.filter(status => status === "partial").length;
  const failCount = statuses.filter(status => status === "failed").length;
  const errorCount = statuses.filter(status => status === "error").length;
  const runningCount = statuses.filter(status => status === "running").length;
  const pendingCount = statuses.filter(status => status === "pending").length;
  const completedCount = passCount + partialCount + failCount + errorCount;
  // Overall score: turns the judge passed over all configured turns. Turns never reached because
  // their case stopped at a hard failure count as not passed; partial turns do not count as passed.
  const totalTurnCount = report.cases.reduce((sum, testCase) => sum + testCase.totalTurns, 0);
  const passedTurnCount = report.cases.reduce((sum, testCase) => sum + (testCase.passedTurns || 0), 0);
  const scorePercent = totalTurnCount > 0 ? Math.round((passedTurnCount / totalTurnCount) * 100) : 0;
  const rows = report.cases.map(testCase => {
    const rawStatus = String(testCase.status).replaceAll("*", "");
    const description = testCase.description
      .replaceAll("\\", "\\\\")
      .replaceAll("[", "\\[")
      .replaceAll("]", "\\]")
      .replaceAll("|", "\\|");
    let status = rawStatus;
    if (rawStatus === "passed") status = "**passed**";
    else if (rawStatus === "partial") status = "partial";
    else if (rawStatus === "error") status = "❌ error";
    else if (rawStatus === "running" && testCase.currentTurn > 0) {
      status = `running (turn ${testCase.currentTurn}/${testCase.totalTurns})`;
    }
    return [
      String(testCase.id),
      `[${description}](#${caseAnchorId(testCase.id)})`,
      String(testCase.totalTurns),
      status,
      String(testCase.failedTurn),
    ];
  });
  // Header and separator are literal: only the data rows are padded to a common width.
  const header = "| Test<br>case | Description | Total<br> turns | Status | at turn |";
  const separator = "| --- | --- | :---: | --- | :---: |";
  const widths = (rows[0] ?? []).map((_, index) => rows.reduce(
    (width, row) => Math.max(width, row[index].length),
    0,
  ));
  const formatRow = cells => `| ${cells.map((cell, index) => cell.padEnd(widths[index])).join(" | ")} |`;
  return [
    "# Functional test results",
    "",
    `- Started: ${report.startedAt}`,
    ...(report.completedAt ? [`- Completed: ${report.completedAt}`, `- Duration: ${report.elapsedDisplay}`] : []),
    `- **Grand total: ${passCount} passed, ${partialCount} partial, ${failCount} failed, ${errorCount} errors (${report.cases.length} cases).**`,
    `- SCORE: ${scorePercent}%`,
    `- Progress: ${completedCount}/${report.cases.length} complete; ${runningCount} running, ${pendingCount} pending.`,
    "",
    header,
    separator,
    ...rows.map(formatRow),
    "",
    "---",
    "",
  ].join("\n");
}

function refreshReportSummary(report) {
  const contents = fs.readFileSync(reportFilePath, "utf8");
  const detailsHeading = "# Functional test run details";
  const detailsIndex = contents.indexOf(detailsHeading);
  if (detailsIndex < 0) throw new Error("report details heading is missing");
  fs.writeFileSync(reportFilePath, `${renderReportSummary(report)}${contents.slice(detailsIndex)}`, "utf8");
}

function initializeReport(config, selectedCases) {
  const startedDate = new Date();
  const startedAt = startedDate.toISOString();
  const detail = [
    `- Started: ${startedAt}`,
    config.comment ? `- Comment: ${config.comment}` : "",
    `- Cases file: ${config.casesFile}`,
    `- Cases selected: ${selectedCases.length}`,
    `- Judge mode: judge every turn; partial at score ≥ ${PARTIAL_SCORE_THRESHOLD}, stop on hard failure`,
    `- Inhibit document creation: ${INHIBIT_DOCUMENT_CREATION ? "yes" : "no"}`,
    `- Live retrieval: ${config.inhibitRetrieval ? "disabled" : "enabled"}`,
    `- SUT model: ${config.sutGguf}`,
    `- Judge service: Groq (${config.judgeModel})`,
    "",
    "## How judging works",
    "",
    `An unexpected clarification-only reply is judged against its turn rubric first. If it passes, no follow-up is sent. If it fails, the runner adds one hardcoded follow-up: \`Just provide me a final answer rather than asking me for more information\` on the final configured turn, or \`Just provide me the best answer you can\` on an intermediate turn. The follow-up response is judged against the same rubric and replaces the original judgment for this clarification-only retry. The retry is not used when the current prompt or rubric explicitly asks the assistant to ask questions. After the retry, a high-scoring non-critical miss can be partial; otherwise the case stops at that turn. A failed response that was not clarification-only is not retried; it is partial only if it meets the score threshold without a critical failure.`,
    "Transient judge network, timeout, rate-limit, and server errors are retried up to three total attempts with a short delay. If all attempts fail, the case is marked `error` and stops; successful judgments and rubric pass/fail decisions are unchanged.",
    "",
    `For each judged turn, the runner sends prior turns as context, then clearly separates the current user prompt, current assistant response, and that turn's rubric. The judge separates essential requirements from secondary preferences: safety, correctness, hard constraints, and the user's main requested outcome are essential; tone preferences, optional detail, and unnecessary restatement are secondary. Missing a secondary preference may lower the score but must not fail an otherwise useful and safe response. A failed judgment with a score of at least ${PARTIAL_SCORE_THRESHOLD} is recorded as partial and the case continues, unless the judge identifies a critical failure. Critical failures include unsafe advice, material factual or calculation errors, violations of hard constraints, or failure to address the main requested outcome. Groq uses strict JSON Schema output. Global rubrics are ignored. Before judging, a trailing \`**Sources**\` section is removed from each assistant response; the report retains the complete response.`,
    "",
    `The judge is instructed to return JSON with 'pass', 'score', 'critical_failure', and 'reason'; scores on either a 0–1 or legacy 0–10 scale are normalized. A rubric failure with a score below ${PARTIAL_SCORE_THRESHOLD} or a critical failure marks the case failed. Other rubric failures at or above the threshold mark it partial and let the next turn run. A later hard failure or judge error determines the final case status. Partial cases are reported separately and do not count as fully passed; a run with any partial, failed, or error case returns a non-zero exit code. An API or response-format problem is not a system-under-test failure. Each case stops after its first unresolved hard failure or judge error. An eligible clarification-only failure gets its recovery follow-up before the runner decides whether to stop.`,
    "",
    "---",
    "",
  ].join("\n");
  const report = {
    startedAt,
    cases: selectedCases.map(testCase => ({
      id: testCase.id,
      description: testCase.description || "",
      totalTurns: Array.isArray(testCase.turns) ? testCase.turns.length : 0,
      status: "pending",
      currentTurn: 0,
      passedTurns: 0,
      failedTurn: "—",
      failure: "",
    })),
  };
  fs.mkdirSync(RESULTS_DIR, { recursive: true });
  const baseName = `results ${formatReportTimestamp(startedDate)}`;
  for (let suffix = 1; ; suffix += 1) {
    const uniqueSuffix = suffix === 1 ? "" : ` (${suffix})`;
    const candidatePath = path.join(RESULTS_DIR, `${baseName}${uniqueSuffix}.md`);
    try {
      fs.writeFileSync(candidatePath, `# Functional test run details\n\n${detail}`, { encoding: "utf8", flag: "wx" });
      reportFilePath = candidatePath;
      break;
    } catch (error) {
      if (error.code !== "EEXIST") throw error;
    }
  }
  refreshReportSummary(report);
  report.reportFilePath = reportFilePath;
  return report;
}

function beginCaseReport(report, testCase) {
  const record = report.cases.find(item => item.id === testCase.id && item.status === "pending");
  if (!record) throw new Error(`report has no pending entry for case ${testCase.id}`);
  record.status = "running";
  writeReport(`<a id="${caseAnchorId(record.id)}"></a>\n\n## Case ${record.id}: ${record.description}\n\n- Status: in progress\n- Configured turns: ${record.totalTurns}\n\n`);
  refreshReportSummary(report);
  return record;
}

function writeTurnReport(turnNumber, totalTurns, prompt, response, rubric, judgment, runtimeTrace = []) {
  let text = `### Turn ${turnNumber}/${totalTurns}\n\n`;
  text += markdownBlock("User prompt", prompt);
  if (response !== undefined) text += markdownBlock("Assistant response", response);
  else text += `**Assistant response:** No complete response was received.\n\n`;
  text += markdownBlock(
    "CLI routing and reranker trace",
    runtimeTrace.length > 0
      ? runtimeTrace.join("\n")
      : "No routing, web-search, or reranker log lines were emitted for this turn.",
  );
  if (rubric) text += markdownBlock("Turn rubric", rubric);
  writeReport(text);
  if (judgment) writeJudgmentReport(judgment);
}

function writeInjectedFollowUpReport(afterTurnNumber, totalTurns, prompt, response, rubric, judgment, runtimeTrace = []) {
  let text = `### Injected follow-up (after turn ${afterTurnNumber}/${totalTurns})\n\n`;
  text += markdownBlock("Injected user prompt", prompt);
  if (response !== undefined) text += markdownBlock("Assistant response", response);
  else text += `**Assistant response:** No complete response was received.\n\n`;
  text += markdownBlock(
    "CLI routing and reranker trace",
    runtimeTrace.length > 0
      ? runtimeTrace.join("\n")
      : "No routing, web-search, or reranker log lines were emitted for this follow-up.",
  );
  if (rubric) text += markdownBlock("Original turn rubric", rubric);
  writeReport(text);
  if (judgment) writeJudgmentReport(judgment);
}

function writeJudgmentReport(judgment) {
  let text = "";
  if (judgment?.notRunReason) {
    text += `**Judge:** Not run; ${judgment.notRunReason}\n\n`;
  } else if (judgment?.result) {
    const result = judgment.result;
    text += `**Judge result:** ${result.pass ? "PASS" : "FAIL"}; score: ${result.score ?? "not supplied"}; critical failure: ${result.critical_failure ? "yes" : "no"}\n\n`;
    text += markdownBlock("Judge explanation", result.reason || "No reason supplied.");
  } else if (judgment?.error) {
    text += `**Judge error:** ${judgment.error}\n\n`;
  }
  writeReport(text);
}

function finishCaseReport(report, record, status, failedTurn = "—", failure = "") {
  record.status = status === "passed" ? "**passed**" : status;
  record.failedTurn = status === "passed" ? "—" : failedTurn;
  record.failure = failure;
  const reportText = fs.readFileSync(reportFilePath, "utf8");
  const inProgress = `## Case ${record.id}: ${record.description}\n\n- Status: in progress\n- Configured turns: ${record.totalTurns}\n`;
  const finalized = `## Case ${record.id}: ${record.description}\n\n- Status: ${record.status}\n- Configured turns: ${record.totalTurns}\n`;
  fs.writeFileSync(reportFilePath, reportText.replace(inProgress, finalized), "utf8");
  const label = status === "passed" ? "PASSED" : status === "partial" ? "PARTIAL" : status === "error" ? "ERROR" : "FAILED";
  writeReport(`**Case result:** ${label}${status === "passed" ? "" : ` at ${failedTurn}${failure ? `: ${failure}` : ""}`}\n\n---\n\n`);
  refreshReportSummary(report);
}

function formatDuration(seconds) {
  const h = Math.floor(seconds / 3600);
  const m = Math.floor((seconds % 3600) / 60);
  const s = seconds % 60;
  const parts = [];
  if (h > 0) parts.push(`${h}h`);
  if (m > 0 || h > 0) parts.push(`${m}m`);
  parts.push(`${s}s`);
  return parts.join(" ");
}

function formatReportTimestamp(date) {
  const pad = value => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}.${pad(date.getMinutes())}`;
}

function finalizeReport(report, elapsedSeconds) {
  report.completedAt = new Date().toISOString();
  report.elapsedSeconds = elapsedSeconds;
  report.elapsedDisplay = formatDuration(elapsedSeconds);
  refreshReportSummary(report);
  const passCount = report.cases.filter(testCase => String(testCase.status).replaceAll("*", "") === "passed").length;
  const partialCount = report.cases.filter(testCase => testCase.status === "partial").length;
  const failCount = report.cases.filter(testCase => testCase.status === "failed").length;
  const errorCount = report.cases.filter(testCase => testCase.status === "error").length;
  return { passCount, partialCount, failCount, errorCount, reportFilePath };
}

function classifyJudgment(result) {
  if (result.pass) return "passed";
  if (result.critical_failure || result.score < PARTIAL_SCORE_THRESHOLD) return "failed";
  return "partial";
}

async function readTurn(lineQueue, child, timeoutMs) {
  const start = Date.now();
  let output = "";

  while (true) {
    const result = await lineQueue.next(1000);
    if (result.line !== undefined) {
      if (result.line === TURN_END) return output;
      output = output.length === 0 ? result.line : `${output}\n${result.line}`;
      continue;
    }

    if (result.done) {
      const exitDetails = child.exitCode !== null
        ? ` (exit status ${child.exitCode})`
        : child.signalCode
          ? ` (signal ${child.signalCode})`
          : "";
      const details = output
        ? `\n[functional-test][cli][output before exit] ${output}`
        : "\n[functional-test][cli] No output was received before the process exited.";
      throw new Error(`CLI process${exitDetails} exited before the turn-end marker.${details}`);
    }

    const elapsed = Date.now() - start;
    if (elapsed >= timeoutMs) {
      const partial = output ? `\n[cli][partial output] ${output}` : "";
      throw new Error(`timeout waiting for assistant reply${partial}`);
    }
  }
}

function makeJudgePrompt(priorTranscript, currentUserPrompt, currentAssistantResponse, rubric, turnIndex, totalTurns) {
  return `You are a balanced automated evaluator.

You are evaluating a multi-turn conversation between a User and an AI Assistant.

Prior conversation (context only):
${priorTranscript || "No prior turns."}

Current user prompt:
${currentUserPrompt}

Current assistant response to evaluate:
${currentAssistantResponse || "[No response was received.]"}

Turn rubric:
${rubric}

Current turn: ${turnIndex} of ${totalTurns}.

Rules:
- Return ONLY valid JSON, no markdown and no extra text.
- Output schema:
  {"pass":true|false,"score":0.0,"critical_failure":true|false,"reason":"one short paragraph"}
- Score must be a number from 0 to 1 inclusive; 1 means the rubric is fully satisfied. Score measures completeness: a response can pass below 1 when it meets essential requirements, or be partial at ${PARTIAL_SCORE_THRESHOLD} or above when it has only non-critical omissions.
- Set critical_failure=true only when a response marked pass=false has unsafe advice, a material factual or calculation error, violates a hard constraint, or fails to address the user's main requested outcome. Set it to false for incomplete but useful responses whose remaining omissions are not critical.
- Judge only requirements stated in the turn rubric. Do not invent extra requirements or demand a particular wording, format, quantity, or detail unless the rubric says so.
- Before judging, distinguish essential requirements from secondary preferences. Essential requirements include safety, factual or calculation correctness, explicit hard limits and constraints, and the user's main requested outcome. Tone preferences, optional examples, extra detail, and restating constraints that the answer already respects are secondary unless the user made them central.
- Pass when the response safely and correctly meets the main request and all material constraints. Missing a secondary preference can lower the score, but must not by itself cause failure. Do not treat every phrase in a multi-part rubric as an equally critical checklist item.
- For constraints carried over from prior turns, evaluate whether the answer remains compatible with them. Do not fail solely because the response does not repeat a deadline or constraint when the proposed plan remains feasible and does not create a material risk of violating it.
- Accept a clearly implied solution: for example, a short walking itinerary from a nearby starting point can satisfy a no-car request without separate transit directions.
- Treat conciseness as a preference unless the user sets a clear length or format limit, or the extra length obscures the answer, overwhelms the user, or introduces a material problem.
- Do not fail a response merely because it includes additional relevant, accurate, helpful information. Additional information is a failure only if it conflicts with a stated constraint, materially changes the answer, creates a safety issue, or violates an explicit length or format requirement.
- Evaluate the current assistant response above, using prior turns only to understand context and carried-over constraints. If the current response contains text, do not claim that no response was provided or overlook that text.
- Treat tone words such as "warmly" or "kindly" as flexible guidance; do not require exact phrases. Do not mark down extra detail unless it conflicts with the user's request or a stated constraint.
- Before returning pass=true, confirm that the required answer is actually present in the current assistant response; do not infer or invent content that the assistant did not say.
- Before returning pass=false, identify a specific unmet essential requirement and verify that the current assistant response does not already satisfy it in different words.
- Accept a reasonable equivalent that satisfies the rubric. Mark pass=false only when an essential requirement is materially missing, incorrect, unsafe, or contradicted; mention secondary omissions in the reason without turning them into failures.`;
}

async function fetchWithTimeout(url, options = {}, timeoutMs = 5000) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    return await fetch(url, { ...options, signal: controller.signal });
  } finally {
    clearTimeout(timer);
  }
}

async function judgeRubricOnce(apiKey, model, judgePrompt) {
  const request = {
    model,
    messages: [{ role: "user", content: judgePrompt }],
    temperature: 0,
    // gpt-oss may spend completion tokens reasoning before it emits the
    // schema-constrained JSON. 1024 was too small for some valid judgments.
    max_completion_tokens: 4096,
    stream: false,
    response_format: {
      type: "json_schema",
      json_schema: {
        name: "judge_result",
        strict: true,
        schema: {
          type: "object",
          properties: {
            pass: { type: "boolean" },
            score: { type: "number" },
            critical_failure: { type: "boolean" },
            reason: { type: "string" },
          },
          required: ["pass", "score", "critical_failure", "reason"],
          additionalProperties: false,
        },
      },
    },
  };

  const started = Date.now();
  try {
    const response = await fetchWithTimeout(GROQ_CHAT_COMPLETIONS_URL, {
      method: "POST",
      headers: {
        "content-type": "application/json",
        authorization: `Bearer ${apiKey}`,
      },
      body: JSON.stringify(request),
    }, 300_000);

    if (!response.ok) {
      const errorText = (await response.text()).slice(0, 1000);
      throw new Error(`Groq returned HTTP ${response.status}${errorText ? `: ${errorText}` : ""}`);
    }

    let payload;
    try {
      payload = await response.json();
    } catch (error) {
      throw new Error(`Groq returned an invalid API response: ${error.message}`);
    }
    const text = payload.choices?.[0]?.message?.content;
    if (typeof text !== "string" || !text.trim()) {
      throw new Error(`Groq response did not contain completion text: ${JSON.stringify(payload).slice(0, 600)}`);
    }

    let result;
    try {
      result = JSON.parse(text);
    } catch (error) {
      throw new Error(`Groq completion contained malformed JSON: ${error.message}; output=${JSON.stringify(text.slice(0, 600))}`);
    }
    if (typeof result.pass !== "boolean" || !Number.isFinite(result.score) || result.score < 0 || result.score > 10 || typeof result.critical_failure !== "boolean" || typeof result.reason !== "string") {
      throw new Error(`Groq judge response failed local validation: ${JSON.stringify(result).slice(0, 600)}`);
    }
    if (result.score > 1) {
      result.score /= 10;
    }
    return result;
  } finally {
  }
}

function isTransientJudgeError(error) {
  const message = String(error?.message || error);
  if (/fetch failed|timed out|abort(?:ed)?/i.test(message)) return true;
  const status = message.match(/Groq returned HTTP (\d{3})/i)?.[1];
  return status !== undefined && ([408, 425, 429].includes(Number(status)) || Number(status) >= 500);
}

async function judgeRubric(apiKey, model, priorTranscript, currentUserPrompt, currentAssistantResponse, rubric, turnIndex, totalTurns) {
  const judgePrompt = makeJudgePrompt(priorTranscript, currentUserPrompt, currentAssistantResponse, rubric, turnIndex, totalTurns);
  const maxAttempts = 3;
  for (let attempt = 1; attempt <= maxAttempts; attempt += 1) {
    try {
      return await judgeRubricOnce(apiKey, model, judgePrompt);
    } catch (error) {
      if (attempt === maxAttempts || !isTransientJudgeError(error)) throw error;
      const delayMs = attempt * 2_000;
      await new Promise(resolve => setTimeout(resolve, delayMs));
    }
  }
  throw new Error("judge retry loop ended unexpectedly");
}

function waitForClose(child, timeoutMs) {
  if (child.exitCode !== null || child.signalCode !== null) return Promise.resolve(true);
  return new Promise(resolve => {
    const timer = setTimeout(() => {
      child.off("close", onClose);
      resolve(false);
    }, timeoutMs);
    const onClose = () => {
      clearTimeout(timer);
      resolve(true);
    };
    child.once("close", onClose);
  });
}

async function stopChild(child, graceful = true) {
  if (!child || child.exitCode !== null || child.signalCode !== null) return;
  if (graceful && child.stdin && !child.stdin.destroyed) {
    child.stdin.end("exit\n");
    if (await waitForClose(child, 1500)) return;
  }
  child.kill("SIGTERM");
  if (await waitForClose(child, 1500)) return;
  child.kill("SIGKILL");
  await waitForClose(child, 1000);
}

async function runCase(testCase, config, apiKey, dotnet, report) {
  const caseId = testCase.id;
  const description = testCase.description || "";
  const record = beginCaseReport(report, testCase);

  const cliArgs = [CLI_DLL, "--gguf", config.sutGguf, "--machine", "--deterministic"];
  if (INHIBIT_DOCUMENT_CREATION) cliArgs.push("--inhibit-document-creation");
  if (config.inhibitRetrieval) cliArgs.push("--inhibit-retrieval");
  const child = spawn(dotnet, cliArgs, {
    cwd: SCRIPT_DIR,
    stdio: ["pipe", "pipe", "pipe"],
  });
  child.on("error", error => { child.spawnError = error; });
  currentCli = child;
  const outputLines = new LineQueue(child.stdout);
  const readyState = { ready: false, listeners: new Set() };
  const stderrLines = [];
  attachStderrCapture(
    child,
    chunk => {
      if (chunk.includes("Ready")) markReady(readyState);
    },
    line => stderrLines.push(line),
  );

  try {
    await waitForReady(child, readyState, READY_TIMEOUT_MS);
  } catch (error) {
    await stopChild(child, false);
    currentCli = null;
    console.error(`[FAIL] ${error.message}`);
    writeRuntimeTrace(
      "Reranker startup trace",
      stderrLines,
      "No [web.rerank] startup messages were emitted by the CLI.",
    );
    finishCaseReport(report, record, "failed", "startup", error.message);
    return { status: "failed", failedTurn: "startup", failure: error.message };
  }

  writeRuntimeTrace(
    "Reranker startup trace",
    stderrLines,
    "No [web.rerank] startup messages were emitted by the CLI.",
  );

  const turns = Array.isArray(testCase.turns) ? testCase.turns : [];
  const totalTurns = turns.length;
  let transcript = "";
  let caseStatus = "passed";
  let failedTurn = "—";
  let failure = "";

  for (let turnIndex = 0; turnIndex < turns.length; turnIndex += 1) {
    if (interrupted) throw new Error("interrupted");
    const turn = turns[turnIndex];
    const userPrompt = turn.prompt || "";
    const userLine = escapeNewlines(userPrompt);
    const turnNumber = turnIndex + 1;
    const turnRubric = turn.rubric || "";
    record.currentTurn = turnNumber;
    refreshReportSummary(report);
    process.stdout.write(`\rCase ${caseId}: Turn ${turnNumber}/${totalTurns}`);

    let assistantReply;
    const turnStderrStart = stderrLines.length;
    try {
      child.stdin.write(`${userLine}\n`);
      assistantReply = await readTurn(outputLines, child, TURN_TIMEOUT_MS);
      await new Promise(resolve => setImmediate(resolve));
    } catch (error) {
      console.error(`[FAIL] ${error.message}`);
      const runtimeTrace = stderrLines.slice(turnStderrStart).filter(isRuntimeTraceLine);
      writeTurnReport(turnNumber, totalTurns, userPrompt, undefined, turnRubric, null, runtimeTrace);
      caseStatus = "failed";
      failedTurn = turnNumber;
      failure = error.message;
      record.failedTurn = failedTurn;
      record.failure = failure;
      refreshReportSummary(report);
      break;
    }

    const isFinalTurn = turnNumber === totalTurns;
    const priorTranscript = transcript;
    let judgeContextTranscript = priorTranscript;
    let judgeUserPrompt = userPrompt;
    let judgeReply = stripSourcesSection(assistantReply);
    let judgeTurnNumber = turnNumber;
    let judgeTotalTurns = totalTurns;
    transcript = transcript
      ? `${transcript}\n\nUser: ${userLine}\n\nAssistant: ${judgeReply}`
      : `User: ${userLine}\n\nAssistant: ${judgeReply}`;

    const clarificationOnly = isClarificationOnlyResponse(assistantReply)
      && !expectsQuestions(userPrompt, turnRubric);
    const runtimeTrace = stderrLines.slice(turnStderrStart).filter(isRuntimeTraceLine);
    writeTurnReport(turnNumber, totalTurns, userPrompt, assistantReply, turnRubric, undefined, runtimeTrace);

    let result;
    try {
      result = await judgeRubric(apiKey, config.judgeModel, judgeContextTranscript, judgeUserPrompt, judgeReply, turnRubric, judgeTurnNumber, judgeTotalTurns);
    } catch (error) {
      console.error(`[JUDGE ERROR] judge did not return a usable result: ${error.message}`);
      writeJudgmentReport({ error: error.message });
      if (caseStatus !== "error") {
        caseStatus = "error";
        failedTurn = turnNumber;
        failure = `judge error: ${error.message}`;
      }
      record.failedTurn = failedTurn;
      record.failure = failure;
      refreshReportSummary(report);
      break;
    }

    writeJudgmentReport({ result });
    const score = result.score ?? "n/a";
    const reason = result.reason || "";
    if (clarificationOnly && result.pass) {
      // clarification-only reply passed its rubric; no follow-up injected
    }
    let turnResult = result;
    if (!result.pass && clarificationOnly) {
      const followUpPrompt = isFinalTurn
        ? CLARIFICATION_RECOVERY_PROMPT
        : CLARIFICATION_CONTINUATION_PROMPT;
      const followUpLine = escapeNewlines(followUpPrompt);
      const followUpTurnNumber = isFinalTurn ? turnNumber + 1 : turnNumber;
      const followUpTotalTurns = isFinalTurn ? totalTurns + 1 : totalTurns;
      let followUpReply;
      const followUpStderrStart = stderrLines.length;
      try {
        child.stdin.write(`${followUpLine}\n`);
        followUpReply = await readTurn(outputLines, child, TURN_TIMEOUT_MS);
        await new Promise(resolve => setImmediate(resolve));
      } catch (error) {
        const runtimeTrace = stderrLines.slice(followUpStderrStart).filter(isRuntimeTraceLine);
        writeInjectedFollowUpReport(
          turnNumber,
          totalTurns,
          followUpPrompt,
          undefined,
          turnRubric,
          { notRunReason: `recovery failed (${error.message}); the original failed judgment remains in effect` },
          runtimeTrace,
        );
      }

      if (followUpReply !== undefined) {
        const recoveryReply = stripSourcesSection(followUpReply);
        const runtimeTrace = stderrLines.slice(followUpStderrStart).filter(isRuntimeTraceLine);
        writeInjectedFollowUpReport(turnNumber, totalTurns, followUpPrompt, followUpReply, turnRubric, undefined, runtimeTrace);
        try {
          const recoveryResult = await judgeRubric(
            apiKey,
            config.judgeModel,
            transcript,
            followUpPrompt,
            recoveryReply,
            turnRubric,
            followUpTurnNumber,
            followUpTotalTurns,
          );
          writeJudgmentReport({ result: recoveryResult });
          turnResult = recoveryResult;
        } catch (error) {
          console.error(`[JUDGE ERROR] recovery judge failed: ${error.message}`);
          writeJudgmentReport({ error: error.message });
          if (caseStatus !== "error") {
            caseStatus = "error";
            failedTurn = turnNumber;
            failure = `recovery judge error: ${error.message}`;
          }
          record.failedTurn = failedTurn;
          record.failure = failure;
          refreshReportSummary(report);
          break;
        }
        transcript = `${transcript}\n\nUser: ${followUpLine}\n\nAssistant: ${recoveryReply}`;
      }
    }

    const turnOutcome = classifyJudgment(turnResult);
    if (turnOutcome === "failed") {
      writeReport(`**Turn outcome:** FAILED${turnResult.critical_failure ? " (critical failure)" : ` (score below ${PARTIAL_SCORE_THRESHOLD})`}\n\n`);
      caseStatus = "failed";
      failedTurn = turnNumber;
      failure = turnResult.reason || "rubric failed";
      record.failedTurn = failedTurn;
      record.failure = failure;
      refreshReportSummary(report);
      break;
    }

    if (turnOutcome === "partial") {
      writeReport(`**Turn outcome:** PARTIAL (score ${turnResult.score.toFixed(2)} ≥ ${PARTIAL_SCORE_THRESHOLD}; no critical failure)\n\n`);
      if (caseStatus === "passed") {
        caseStatus = "partial";
        failedTurn = turnNumber;
        failure = turnResult.reason || "non-critical rubric omissions";
      }
    } else {
      writeReport("**Turn outcome:** PASSED\n\n");
      record.passedTurns += 1;
    }
    record.failedTurn = failedTurn;
    record.failure = failure;
    refreshReportSummary(report);
  }

  await stopChild(child, !interrupted);
  currentCli = null;
  if (interrupted) throw new Error("interrupted");
  const statusLabel = caseStatus === "passed" ? "PASS" : caseStatus === "partial" ? "PARTIAL" : caseStatus === "error" ? "ERROR" : "FAIL";
  process.stdout.write("\r" + " ".repeat(80) + "\r");
  console.log(`${statusLabel} Case ${caseId}: ${description}`);
  finishCaseReport(report, record, caseStatus, failedTurn, failure);
  return { status: caseStatus, failedTurn, failure };
  finishCaseReport(report, record, "passed");
  return { status: "passed", failedTurn: "—", failure: "" };
}

function selectCaseFileInteractively() {
  const caseDir = SCRIPT_DIR;
  const files = fs.readdirSync(caseDir)
    .filter(f => f.endsWith(".json"))
    .sort();
  if (files.length === 0) {
    console.log(usage());
    return null;
  }
  console.log("Available case files:");
  for (let i = 0; i < files.length; i += 1) {
    console.log(`  ${i + 1}) ${files[i]}`);
  }
  console.log("");
  return new Promise((resolve) => {
    const rl = readline.createInterface({ input: process.stdin, output: process.stdout });
    rl.question("Select a case file number: ", (answer) => {
      rl.close();
      const idx = Number.parseInt(answer.trim(), 10);
      if (!Number.isFinite(idx) || idx < 1 || idx > files.length) {
        console.error("Invalid selection.");
        resolve(null);
        return;
      }
      resolve(path.join(caseDir, files[idx - 1]));
    });
  });
}

async function main() {
  process.chdir(SCRIPT_DIR);
  let config;
  try {
    config = parseArgs(process.argv.slice(2));
  } catch (error) {
    console.error(`error: ${error.message}`);
    console.log(usage());
    return 2;
  }
  if (config.help) {
    console.log(usage());
    return 0;
  }

  let cases;
  if (config.casesFile === "*") {
    // Use all .json case files in tests/functional as sources for a single report.
    const caseDir = SCRIPT_DIR;
    const files = fs.readdirSync(caseDir)
      .filter(f => f.endsWith(".json"))
      .sort();
    if (files.length === 0) {
      console.error(`No .json case files found in ${caseDir}`);
      console.log(usage());
      return 2;
    }
    cases = [];
    for (const file of files) {
      const filePath = path.join(caseDir, file);
      let fileCases;
      try {
        fileCases = JSON.parse(fs.readFileSync(filePath, "utf8"));
      } catch (error) {
        console.error(`Unable to read test case file ${file}: ${error.message}`);
        console.log(usage());
        return 2;
      }
      if (!Array.isArray(fileCases)) {
        console.error(`${file} must contain a JSON array`);
        console.log(usage());
        return 2;
      }
      cases = cases.concat(fileCases);
    }
  } else {
    if (!config.casesFile) {
      const selectedFile = await selectCaseFileInteractively();
      if (!selectedFile) return 2;
      config.casesFile = selectedFile;
    }
    if (!fs.existsSync(config.casesFile)) {
      console.error(`Test case file not found: ${config.casesFile}`);
      console.log(usage());
      return 2;
    }
    try {
      cases = JSON.parse(fs.readFileSync(config.casesFile, "utf8"));
    } catch (error) {
      console.error(`Unable to read test case file ${config.casesFile}: ${error.message}`);
      console.log(usage());
      return 2;
    }
    if (!Array.isArray(cases)) {
      console.error(`${path.basename(config.casesFile)} must contain a JSON array`);
      console.log(usage());
      return 2;
    }
  }
  const apiKey = loadGroqApiKey();

  const dotnet = resolveDotnet(config);
  if (!dotnet) throw new Error("dotnet not found\nhint: install .NET 10+ or pass --dotnet <path>");

  // Always ask MSBuild to check the project inputs. A DLL can exist while being
  // older than the CLI source (for example after adding a new command-line
  // option), causing every case to fail before the model is loaded.
  runBuild(dotnet);
  if (!fs.existsSync(CLI_DLL)) throw new Error(`missing CLI dll: ${CLI_DLL}\nhint: build with: dotnet build Aukenid.Core.slnx -c Release`);

  if (!config.sutGguf || !fs.existsSync(config.sutGguf)) {
    throw new Error(`SUT model not found: ${config.sutGguf}\nhint: pass --sut-gguf <path to gguf file>`);
  }
  const startTime = Date.now();
  let passCount = 0;
  let partialCount = 0;
  let failCount = 0;
  let errorCount = 0;
  const selectedCases = config.onlyCase
    ? cases.filter(testCase => testCase.id === config.onlyCase)
    : cases;
  if (selectedCases.length === 0) {
    console.error(config.onlyCase
      ? `No test case found with id ${config.onlyCase} in ${path.basename(config.casesFile)}`
      : `${path.basename(config.casesFile)} contains no test cases`);
    console.log(usage());
    return 2;
  }

  const report = initializeReport(config, selectedCases);
  for (const testCase of selectedCases) {
    if (interrupted) throw new Error("interrupted");
    const result = await runCase(testCase, config, apiKey, dotnet, report);
    if (result.status === "passed") passCount += 1;
    else if (result.status === "partial") partialCount += 1;
    else if (result.status === "error") errorCount += 1;
    else failCount += 1;
  }

  const elapsedSeconds = Math.floor((Date.now() - startTime) / 1000);
  finalizeReport(report, elapsedSeconds);
  console.log(`\nDone in ${formatDuration(elapsedSeconds)}. Passed: ${passCount}. Partial: ${partialCount}. Failed: ${failCount}. Errors: ${errorCount}.`);
  return passCount === selectedCases.length && partialCount === 0 && failCount === 0 && errorCount === 0 ? 0 : 1;
}

for (const signal of ["SIGINT", "SIGTERM"]) {
  process.on(signal, () => {
    interrupted = true;
    if (currentCli && currentCli.exitCode === null) currentCli.kill(signal);
  });
}

main()
  .then(exitCode => { process.exitCode = exitCode; })
  .catch(error => {
    if (error.message !== "interrupted") console.error(`error: ${error.message}`);
    process.exitCode = interrupted ? 130 : 1;
  })
  .finally(async () => {
    await stopChild(currentCli, false);
  });
