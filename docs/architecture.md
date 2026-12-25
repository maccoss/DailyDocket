# Architecture

DailyDocket is a .NET 10 WPF app. It reads only from a local database and writes only to a local
outbox or a local git clone, so nothing you do waits on the network. Short, headless Claude Code
runs move data between that local copy and Gmail, Calendar and Slack.

```mermaid
flowchart LR
    subgraph PC["One computer"]
        App["DailyDocket.App<br/>(WPF window)"]
        Core["DailyDocket.Core<br/>rules, jobs, outbox"]
        DB[("Local cache<br/>SQLite + SQLCipher")]
        Git[("Data repository<br/>git clone")]
        Hook["DailyDocket.Hook.exe<br/>capture and send guard"]
        Claude["claude -p<br/>(one run per job)"]
    end
    Connectors["claude.ai connectors<br/>Gmail, Calendar, Slack, Drive"]
    GitHub[("GitHub<br/>DailyDocket-Data")]

    App --> Core
    Core <--> DB
    Core <--> Git
    Core -- starts --> Claude
    Claude <--> Connectors
    Claude -- connector results<br/>(not meeting prep's) --> Hook
    Hook -- saved verbatim --> DB
    Git <-- push and pull --> GitHub
```

The computers never talk to each other. Each one pulls from Gmail, Calendar and Slack on its own,
and they share only through the data repository on GitHub (see [computers.md](computers.md)).

## The projects

| Project | Target | What it holds |
| --- | --- | --- |
| `DailyDocket.App` | net10.0-windows, WPF | The window, view models, tray icon, notifications, Setup, updates. Kept thin |
| `DailyDocket.Core` | net10.0 | All logic: the connector parsers, the rules, job plans, the job runner, the outbox, to-dos and git sync, nightly jobs, meeting prep |
| `DailyDocket.Data` | net10.0 | The SQLite cache (SQLCipher), capture ingestion, the queries behind each tab |
| `DailyDocket.Hook` | net10.0, Native AOT | The small exe Claude Code calls as a hook: `capture` saves results, `guard` controls sends. No reference to Core |
| `DailyDocket.Tests` | net10.0-windows | xUnit v3 and Shouldly; parsers tested against synthetic captures in the real shapes |

Both `win-x64` and `win-arm64` are built natively; nothing depends on x64 emulation.

## Claude Code as the transport

Every fetch and every send is one `claude -p` run, started by `JobRunner` with the owner's own
Claude Code sign-in. Each run is fenced in:

- **An empty folder of its own** under `%LOCALAPPDATA%\DailyDocket\runs`, outside any repository,
  so Claude Code finds no `CLAUDE.md`. Folders more than two hours old are removed when the next
  run starts, so after the app closes, or while Claude is paused, the last runs' captures stay on
  disk until then.
- **`--setting-sources local`**, so the owner's own Claude settings and hooks do not apply; the
  run's hooks come only from its own settings file.
- **`--permission-mode dontAsk`** with an explicit allowlist: anything not listed is refused
  without asking. Every built-in tool that touches files, the shell or the web is disallowed. The
  one exception is the send tool in a send run: it is deliberately left off the allowlist and runs
  only because the send guard explicitly allows it. A hook that crashes or times out does not block
  a call in Claude Code, so an allowlisted send tool would go through unchecked if the guard
  failed; off the allowlist, it is refused.
- **No inherited `CLAUDE*` or `ANTHROPIC*` variables**, and `--no-session-persistence`, so no
  transcript of the mail it read is kept.

### The model decides what to fetch; it never retypes what it fetched

A `PostToolUse` hook (`DailyDocket.Hook.exe capture`) receives every connector result of a pull,
triage or send run and saves it verbatim. For pulls, it then replaces the result with a short receipt (ids, counts, the next page
token) before Claude sees it, so a sweep of 200 threads costs paging decisions, not 200 email
bodies. C# parsers turn the saved captures into rows. No output tokens are spent copying mail, and
no message is ever paraphrased.

Meeting prep is the exception: capture is off for its runs. Claude has to read what it finds in
order to summarize it, and old threads it reads for a brief must not turn up on the Email tab.

What the model does write goes through the app's own MCP server (`AppToolServer`: 127.0.0.1, a
random port, a fresh token per run), whose tools are typed and validated: record a verdict, hand
out the next conversation to judge, save a meeting brief.

## The jobs

| Job | When | Model | Can read | Can write |
| --- | --- | --- | --- | --- |
| Calendar, mail and Slack pulls | Every 15 minutes and on **Refresh**, the three together | Haiku | Read-only connector tools | Nothing; results are captured |
| Triage | After each pull, one run per new or changed conversation (at most 10 a sync) | Sonnet | The one conversation, from the local cache; no connector tools | `record_verdicts` |
| Send pre-check | Before each email or Slack reply | Haiku | That one conversation, fresh | Nothing |
| Send | Once the undo window passes (RSVPs at once) | Haiku | Nothing | The one claimed send, through the guard |
| Need-reply label | After a sync whose mail pull worked, when owed threads changed | Haiku | Nothing | `label_thread` and `unlabel_thread` with the one label, each claimed call once, through the guard |
| Draft with Claude | When you press it, online and under the usage limit | Sonnet | The conversation and a few of your sent emails, in the prompt; no tools | Text for the reply box |
| Deep sweep | Nightly, on one computer | Haiku, then Sonnet for triage | 90 days of older mail | Verdicts, shared through git |
| Meeting prep | Nightly, a midday catch-up, and **Prep now** | Sonnet | Calendar, Gmail and Drive read tools | `write_brief`, shared through git |

What each pull asks for:

- **Calendar** reads the whole schedule range (today through the configured number of days) every
  time.
- **Mail and Slack** normally search from two days before today. Every six hours a full sweep
  searches the whole configured window instead; a watermark records when the last sweep started,
  to decide when the next is due. It is not a "changed since" cursor.
- **Gmail search returns at most 50 threads,** ranked by relevance, so mail is searched one day at
  a time.

## Sending

Everything you write goes to the outbox first, and moves through these states:

```mermaid
stateDiagram-v2
    [*] --> Draft: you type
    Draft --> Queued: Send
    Queued --> Draft: Undo (within 60 s)
    Queued --> Sending: undo window passed
    Sending --> Sent: the connector confirmed it
    Sending --> Held: someone wrote since you started, or it could not be confirmed
    Sending --> Failed: refused before reaching Gmail or Slack
    Sending --> Queued: Claude's usage limit, or the check could not read the conversation
    Held --> Queued: Send again
    Failed --> Queued: Send again
    Held --> Draft: Edit
    Failed --> Draft: Edit
```

An email or Slack reply is two runs. A **reading run** fetches that one conversation fresh; if
anything is newer than the message you were answering, the reply is **Held** with the new messages
shown. Then a **sending run**, allowed only the one send tool, makes the call. Accept, Maybe and
Decline skip the undo window and the pre-check, and have their own lane in the outbox worker so they
never wait behind a reply. Marking a thread read in Gmail is housekeeping: it goes the same way, and
a failed one is dropped rather than shown.

Three rules make this safe to automate:

- **Exact text, enforced by the guard.** A `PreToolUse` hook (`DailyDocket.Hook.exe guard`) allows
  only the claimed tool, once, and replaces the call's input with the outbox item's own: recipients,
  thread and body, byte for byte. Claude cannot reword, add a recipient, or send twice. A guard
  that fails or cannot start blocks the call.
- **Readers cannot send; senders cannot read.** Pull, triage, sweep and prep runs have no send
  tools. The send run is given only the call to make (your own reply, with its recipients and
  thread id) and has no read tools, so it never sees the conversation or anything anyone else
  wrote. An email written to steer Claude has nothing to steer.
- **No double sends.** An item found in Sending at startup (the computer slept mid-send) is held
  for you to check, never resent blindly.

## Claude's usage limit

Every run reports the account's limit on its output stream (`rate_limit_event`: allowed or
rejected, when it resets, and whether it is the five-hour or the weekly limit). When a run is
refused, `UsageLimit` records the reset time and `JobRunner` starts no other run until then:
syncs and triage wait, outbox items stay queued, meeting briefs wait without using up their
retries. The window shows one banner and starts a sync at the reset.

## Inside the app

- **Logic lives in Core;** the WPF layer only binds and forwards. Everything with a rule has a
  test.
- **The view model never blocks on the network.** Syncs, sends and git run on background tasks and
  raise events; the window reloads from the cache.
- **A refresh never empties a list.** New rows are built aside and swapped in by key, and a field
  being typed in is never replaced.
- **Logs** (Serilog, `%LOCALAPPDATA%\DailyDocket\logs`) never record message bodies at the normal
  level.

[data-and-sync.md](data-and-sync.md) covers what is stored where. [design.md](design.md) has the
reasoning and the live checks behind each of these choices.
