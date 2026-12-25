# Local Dashboard (.NET) Design

Nov 22, 2026 · @Michael MacCoss

Build a Windows desktop app in C# (.NET 10) that mirrors Mike's Dashboard artifact (Schedule, To do, Email needing a reply, Slack needing a reply), keeps working with no network, and sends what was written offline once a connection returns.

## Goals and constraints

The app keeps a local copy of everything it shows, so reading, triage, writing replies, RSVPs and to-do edits all work offline. Gmail, Google Calendar and Slack stay the single source of truth across machines; the app never tries to be a second mailbox. Only the to-do list (and a little dashboard state) needs its own sync, through a private GitHub repo.

| Machine | CPU / accelerator | RAM | Build target | Local model runs on |
| --- | --- | --- | --- | --- |
| pillar (work desktop) | Intel i9-14900K, RTX 4060 Ti 16 GB | 64 GB | win-x64 | NVIDIA GPU (llama.cpp CUDA build) |
| SpeedyGonzales | AMD Ryzen AI 9 HX 370, Radeon 890M, XDNA 2 NPU | 96 GB | win-x64 | Radeon 890M (llama.cpp Vulkan build) or CPU |
| Surface Laptop 7 | Snapdragon X Elite, Adreno X1-85 GPU, 45 TOPS Hexagon NPU | 64 GB | win-arm64 | CPU (llama.cpp's Adreno OpenCL build, with no GPU device); the Adreno GPU tested slower |
| skiddaw (least used) | Intel i9-12900K | 64 GB | win-x64 | CPU, if turned on; runs the nightly sweep and meeting prep |
| blencathra (home desktop) | Intel i9-9900K, GTX 1650 4 GB | 64 GB | win-x64 | CPU, if turned on (the GTX 1650 cannot hold a model beside the displays); first fallback for the nightly jobs |

Hard constraints:

- **Native on ARM64 and x64.** One codebase, published twice (`win-x64`, `win-arm64`). No x64 emulation on the Surface.
- **No new cloud service.** Claude Code in headless mode (`claude -p`) is the only path to Gmail, Calendar and Slack, through the claude.ai connectors already set up. No Google Cloud OAuth app or Slack app to register (Phase 1 at least; see Open decisions).
- **Offline is normal, not an error.** Every write goes to a local outbox first. Nothing is lost if the lid closes mid-send.
- **Nothing sends without Mike pressing Send.** Claude and the local model only draft.
- **Windows 11 24H2 or later** on all four machines (first chosen for Foundry Local, which the local model no longer depends on).

## Architecture

&#91;embedded content: DailyDocket architecture · one machine and the online services\]

The app reads only from its SQLite cache and writes only to the outbox or the git clone, so nothing Mike does waits on the network. When a connection exists, `claude -p` runs move data between the cache and Gmail, Calendar and Slack, and git syncs the to-dos. The three machines never talk to each other directly.

## Sync engine: Claude headless as the transport

Each sync is one `claude -p` run with Mike's own Claude login (team seat, no API key), started and read by the same `ClaudeSession` and `StreamJsonParser` LabOps uses. Since Claude Code 2.1.83, the claude.ai connectors (Gmail, Calendar, Slack) load in `-p` mode, as long as `--bare` is not used ([source](https://claudeissues.com/issue/38567-docs-claude-ai-mcp-connectors-slack-gmail-etc-availability-in-print-p-mode-is-un)). The model decides what to fetch; it does not retype what it fetched.

**Raw capture through hooks, not transcription.** A `PostToolUse` hook on `mcp__claude_ai_Gmail__*`, `mcp__claude_ai_Google_Calendar__*` and `mcp__claude_ai_Slack__*` hands every tool result, verbatim, to a small `DailyDocket.Hook.exe`, which posts it to the app. C# parsers (ported from the artifact, which already parses the Gmail payloads and Slack's labeled text reports) turn those captures into rows. Three reasons: no output tokens spent copying mail, no chance of a paraphrased body, and the parsers are unit-testable against recorded responses.

The same hook can then shrink what the model reads: `PostToolUse` may return `updatedToolOutput`, which replaces a tool's output before Claude sees it ([source](https://code.claude.com/docs/en/hooks)). For pulls, the hook swaps a full thread for a short receipt (thread id, message count, next page token), so a 200-thread sweep costs paging decisions, not 200 bodies of input tokens.

**What the model does write** goes through the app's local MCP server (LabOps' `AppToolServer` pattern: 127.0.0.1, random port, per-run bearer token). Those tools are typed and validated, for example `docket_get_watermarks`, `docket_get_untriaged`, `docket_record_verdicts`, `docket_get_outbox`, `docket_claim_outbox_item`, `docket_mark_sent`.

| Job | When | Model | Connector tools allowed | DailyDocket tools |
| --- | --- | --- | --- | --- |
| Calendar pull | Every 15 min online, and on Refresh | Haiku | list\_calendars, list\_events, get\_event | get\_watermarks |
| Mail pull | Every 15 min, and on Refresh | Haiku | search\_threads, get\_thread, list\_drafts | get\_watermarks |
| Slack pull | Every 15 min, and on Refresh | Haiku | search (public and private), read\_thread, get\_reactions, read\_user\_profile | get\_watermarks |
| Triage | After each mail or Slack pull, new or changed items only | Sonnet | none | get\_untriaged, record\_verdicts |
| Send | Outbox not empty and online | Haiku | Gmail reply, send\_message, create\_draft; Slack send\_message; Calendar respond\_to\_event, create\_event, update\_event | get\_outbox, claim\_outbox\_item, mark\_sent, mark\_failed |
| Deep sweep | Nightly, one designated machine | Sonnet | Mail and Slack read tools | record\_verdicts (shared through git) |
| Meeting prep | Nightly for the next two working days, a midday catch-up, and on demand; one designated machine | Sonnet | Calendar, Gmail, Drive read tools | write\_brief (shared through git) |

Watermarks keep pulls small: mail asks for `after:<last sync>` plus the in:sent and drafts sweeps the artifact needed, Slack asks for `after:<date>` and follows the cursor to the end. Triage reads thread text from the local database, never from a connector, so it can also run on the local model when offline (marked provisional and re-judged by Claude on reconnect).

If pull runs cost too much of the team seat's usage, the pull side can later move to direct Gmail, Calendar and Slack APIs behind the same `ISource` interface. The database, rules and UI would not change.

## Offline compose and the outbox

Everything Mike writes lands in a local outbox first, online or not, and is sent only by the Send job, one item at a time, with a check that the conversation has not moved on since he wrote.

What can be queued:

- Email: reply, reply all, new message, or "save to Gmail drafts" (so an offline draft shows up on his phone and the other two machines once online).

Writing a reply (phase 4, from Mike, November 2026): it is written in the app, under the thread he is reading, never by opening Gmail. The recipients start as the sender (Reply) or everyone on the thread (Reply all) and each one can be removed or added, so a reply can go to a subset of the people. The compose box has basic formatting (bold, italic, underline, bulleted and numbered lists, links), sent as `htmlBody` with a plain-text `body` alternative. The connector supports all of this: `reply` takes `messageId`, `replyAll`, explicit `to`, `cc` and `bcc` lists that override the defaults, `body` and `htmlBody`; `send_message` takes `replyThreadId` for a send that must thread. The outbox item stores the exact recipients and both bodies, and the send guard matches them exactly. Claude helps draft in phase 5 (a Draft with Claude button that fills the compose box for Mike to edit), never sending.
- Slack: reply in a thread, or a DM. Reply opens the conversation in the Slack app instead (see below), because a message sent through the connector carries a "Sent using @Claude" line that cannot be turned off; drafts already in the outbox still send.
- Calendar: accept, decline or tentative; create or move an event.
- Dashboard state: Handled marks and to-dos go to git instead (next section), not the outbox.

An item moves through these states:

1. **Draft.** Saved locally on every keystroke pause. Never leaves the machine.
2. **Queued.** Mike pressed Send. A 60-second undo window starts (setting), even when online.
3. **Sending.** The Send job claimed it (`docket_claim_outbox_item` records the time and the machine).
4. **Sent.** The connector returned a message id or event id, stored as `remoteId`.
5. **Held.** The pre-send check found something new in the conversation: a reply from someone else, or Mike's own reply from his phone or another machine. The new messages are shown above his draft and he confirms, edits or discards. Nothing held is sent on its own.
6. **Failed.** The connector refused (expired sign-in, rate limit, bad address). Shown with the reason; retried only when Mike asks or the reason was a rate limit.

Each queued item records its **base**: the newest message id in the email thread, or the newest `ts` in the Slack conversation, at the moment he started writing. The Send job first pulls that one conversation fresh; if anything is newer than the base, the item goes to Held.

Three rules make sending safe to automate:

- **Exact text, enforced by a hook.** A `PreToolUse` hook on every send tool allows only the claimed tool, once, and replaces the call's input with the claimed outbox item's (`updatedInput`): recipients, thread and body, byte for byte. Claude cannot reword, add a recipient or send a second message, whatever it was told or typed. (It compared and denied until December 2026, when Haiku mistyped a 200-character Outlook event id and an RSVP was refused.)
- **No double sends.** An item stuck in Sending (machine slept mid-send) is never resent blindly. The next run looks for it first, in Gmail `in:sent` after the claim time, or Slack messages from Mike in that conversation, and marks it Sent if found.
- **Senders never read inbound mail.** The Send job gets the outbox and thread ids, not message bodies, so a hostile email cannot steer a send (Security, below).

Attachments are out of scope for offline replies in version 1: the Gmail connector takes attachments only as base64 typed into the call, which fails on larger files. A reply that needs one is saved to Gmail drafts and finished in Gmail.

## To-dos and dashboard state in GitHub

The to-do list, and the little dashboard state that Gmail, Calendar and Slack cannot hold, live in one private repository, `maccoss/DailyDocket-Data` (separate from the app's code), one file per item, synced with LabOps' `SyncService` (commit to main, rebase before push, never merge or force-push). Git already works offline: each machine commits locally and pushes when it can.

```
todos/t3k9f2a1.md          one task: YAML front matter + notes
handled/email/<threadId>.yaml
handled/slack/<channel>~<threadTs>.yaml
verdicts/email/<threadId>.yaml   Claude's needs-reply verdict, keyed to the newest message id
verdicts/slack/<channel>~<threadTs>.yaml
briefs/2026-11-23/<eventId>.md   meeting prep, written by one machine
state/lease.yaml           which machine is running the nightly jobs, and when it is next due
labels/need-reply/<threadId>.yaml   a thread the app has put the need-reply label on in Gmail, and which label
config/tags.yaml           tag color overrides
config/docket.yaml           which machine runs the nightly sweep and meeting prep
```

A task file:

```
---
title: Send Eisai the CSF-EV PRM target list
due: 2026-11-26
tags: [eisai, assays]
rank: "m4"            # fractional rank: a drag rewrites one file
done: false
source: {kind: email, id: 19a2c0f3e8b1, subject: "PRM targets"}
updated: 2026-11-22T16:20:00-08:00
updatedOn: pillar
---
Notes typed by Mike.
```

Why this shape:

- **One file per item** means two machines editing different tasks offline never conflict. The fractional rank the artifact already uses keeps a reorder to one file.
- **Same task edited on two machines before either synced:** merged field by field (`RepositoryMerge`, December 2026). A field changed on one side keeps that change; a field changed differently on both takes the later `updated`; notes changed on both keep both texts, the other under "(Also written on <machine>:)"; deleted on one side and edited on the other keeps the edit. Every edit rewrites `updated` and `updatedOn`, so before this git saw any two edits of one task as a conflict (a move here, Done there) and set one aside. Handled marks on both keep the later `at`. Only a file no rule can read (hand-edited config, an unreadable task) still goes to a local `set-aside/...` branch with a banner.
- **Sharing verdicts and briefs** means the nightly sweep and meeting prep run on one machine, not three, so the team seat's usage is spent once.
- **Readable anywhere:** GitHub mobile shows the files, and Claude on any device can read the repository.
- **No message bodies in git.** Files carry ids, subjects and what Mike typed (meeting briefs are one exception, below; the other is a to-do's notes when Mike keeps the line **Draft with Claude** suggested, up to 300 characters drawn from the message); the verdict's reason is capped at 70 characters as in the artifact.

## Meeting prep

Every meeting that can be prepped is prepped before the day starts, and the brief lives in the private repository, so every machine shows it under the event, offline included.

**When briefs are made.** One designated machine (skiddaw by default) runs the prep job. It needs no GPU, only to be on and online, because Claude does the work in the cloud. The machine claims each run in a lease file (`state/lease.yaml`) in the repository before it starts, and renews it after each run that goes well; if the lease is more than two hours past due, or the designated machine has failed two slots in a row, the first other machine online takes the job until the designated one returns. The schedule:

- Nightly, for the next two working days, so a Monday morning meeting is ready Friday night.
- A midday catch-up for events added or changed since the nightly run.
- On demand: a **Prep this** button on any event. Online, Claude writes it; offline, the local model writes a lighter brief from the cached mail and Slack, marked "local", and Claude's version replaces it at the next online run.

**Which events.** Skipped: declined events, all-day events, the home calendar, and Genome Sciences events Mike has not accepted. Everything else on the work and lab calendars gets a brief. The rules live in `config/docket.yaml` so they can change without a release.

**What a brief holds** (one screen, about 200 words):

- Why the meeting exists: the invitation text and the email or Slack threads that led to it.
- Who is coming, with the last exchange Mike had with each.
- What Mike owes these people: open loops from the verdicts, and to-dos whose source involves them.
- Linked documents (Drive, Panorama, manuscripts), as links.
- Two or three suggested questions or decisions to reach.

**File and freshness.** `briefs/2026-11-24/<eventId>.md`, with front matter recording a hash of the event's time, title, description, location and invited addresses, the time and machine it was written on, the model, and the thread ids and links it drew on. A brief is marked stale, and remade on the next run, when the event's time or attendees change or a new message arrives in one of its source threads. The Schedule tab shows stale briefs with a "may be out of date" note rather than hiding them.

Briefs are the one place mail-derived text enters git: short summaries written for Mike, never copied messages. The repository is private for this reason.

## AI help: Claude online, a local model offline or over the limit

Two writers: Claude through `claude -p`, and a local model through llama.cpp's `llama-server` on localhost. The compose box shows which one wrote a draft. The local model is used:

- **Offline.** The main case is the Surface away from a network, where Mike still needs replies drafted to send later.
- **Over Claude's usage limit.** Every `claude -p` run reports the account's limit on its stream (`rate_limit_event`: `status` "allowed" or "rejected", `resetsAt`, and the window, `five_hour` or `seven_day`). Built in December 2026 (`UsageLimit`): when a run is refused, `JobRunner` starts no other run until the reset; syncs, triage and meeting briefs wait; outbox items stay queued (a send the limit refused is queued again for the reset, never held as unconfirmed, since nothing went out); one banner says which limit and when Claude is back, and a sync starts then. The limit is not saved across a restart: the next run is refused again at no cost and learns the time anew. Drafting goes to the local model meanwhile, when one is set up.
- **Whenever Mike asks:** **Draft locally** uses it even when Claude could help.
- **Possibly for small edits always** (shorten, soften, make it a to-do), to spend less of Claude's usage. Decide after seeing the local drafts.

The local model never replaces the connectors: it cannot read new mail or send, only write from what the cache holds.

| Task | Online (Claude) | Offline or over the limit (local model) |
| --- | --- | --- |
| Draft a reply | Full thread from the local DB, plus read-only connector lookups (earlier threads with the sender, a Drive doc) | Text since Mike's last reply, plus 3 to 5 of his own past replies to similar mail as style examples |
| Shorten, firm up, soften | Yes | Yes |
| Summarize a long thread | Yes | Yes, capped input |
| Turn an email or Slack item into a to-do | Yes | Yes |
| Propose meeting times | From live calendars | From the local copy, marked "as of last sync" |
| Triage (needs a reply?) | Authoritative verdict | Provisional; re-judged by Claude on reconnect |

**Local runtime: llama.cpp (December 2026).** `llama-server` serves a GGUF model on localhost with an OpenAI-compatible API. Each computer uses the llama.cpp build for its hardware; the app needs only the server's path and the model file, both settings. The app starts the server the first time it is asked for a draft and stops it after a while idle, so it holds no memory or battery when unused.

**As built (December 2026).** Drafting a reply is the one task built so far; the others in the table above are still to come.

- **Draft** in the reply box asks Claude, or the local model when the computer is offline or Claude is over its usage limit (`DraftRouting`). **Draft locally** appears once a model file is chosen and uses the local model whatever the state. The note under the box says who wrote the draft and why the local model stood in ("The local model's draft (you are offline) is in the box").
- **The same prompt as Claude** (`DraftPlans.Prompt`), so a local draft is judged on what Claude is given, with less of it: a conversation over 24,000 characters is cut to its newest part, with a line saying earlier messages are left out (`LocalDrafts`), and three style examples instead of four. The house style and `Defuse` apply to every draft, whoever wrote it.
- **`LlamaServer`** (Core, `LocalModel/`) starts `llama-server` on 127.0.0.1 on a free port with a random API key, one slot, a 16,384-token context and thinking off; waits for `/health`; sends one request to `/v1/chat/completions`; and stops the server 15 minutes after the last draft. It is a plain HTTP request rather than `Microsoft.Extensions.AI`'s `IChatClient`, since the app sends one prompt and reads one answer. A Windows job object ends the server if DailyDocket crashes, so a 15 GB model is never left running unseen. Its log is `logs\llama-server.log`.
- **Settings, per computer** (`LocalModelSetup`): `LocalModelFile`, the GGUF file, set by **Set up offline drafting** or chosen from the tray icon's **Local model** menu (null means off); `LocalModelOnGpu`, in that menu. **Set up offline drafting** sets it, unless it was already chosen: the GPU only on x64 and when the card's own memory holds the whole model (`GpuFits`, `GraphicsMemory`), since a card it does not fit was slower than the CPU and integrated graphics shares the CPU's memory. With a file chosen by hand, null means the CPU on ARM64 and the GPU on x64; `LocalServerPath`, another `llama-server.exe` in place of the bundled one (a development build has none).
- On the Surface (December 8, 2026, three drafts of real threads in the app): the model loaded in 18 seconds, and each draft took 10 to 26 seconds, most of it reading the prompt at about 145 tokens a second on the CPU (a 3,200-token thread took 23 seconds to read); writing ran 12 to 19 tokens a second.

**Packaging.** The server ships inside the installer, the way the hook does: `release.yml` downloads one pinned llama.cpp release for each runtime, checks it against the SHA-256 GitHub publishes, and copies `llama-server.exe` and its libraries into `llama\` beside `DailyDocket.exe` (the other llama.cpp programs are left out). llama.cpp then moves only when the pinned version is raised (`LLAMA_BUILD` in `release.yml`, with each zip's SHA-256), and Velopack updates it with the app. llama.cpp needs the Visual C++ runtime, which a self-contained .NET app does not bring, so `vcruntime140.dll` and `msvcp140.dll` from Visual Studio's redist folder go beside it, each checked to be built for that runtime.

- **win-arm64:** `llama-bXXXX-bin-win-opencl-adreno-arm64.zip`, about 15 MB. A ready-made Adreno build is published with every release, so nothing is compiled. It carries the CPU backend too, so the same binary runs on the CPU (`-dev none -ngl 0`), which is where the Surface runs the model; the GPU stays one setting away.
- **win-x64:** `llama-bXXXX-bin-win-vulkan-x64.zip`, about 36 MB. Vulkan runs on NVIDIA, AMD and Intel graphics alike and falls back to the CPU. The CUDA build is about 630 MB with its runtime, too big to bundle, and its CUDA 13 version would not even start on an older NVIDIA card (a GTX 1650, December 2026).
- **The model is never in the installer.** It is 14.4 GB. **Set up offline drafting**, in Setup and in the tray icon's **Local model** menu, downloads it once per computer into `%LOCALAPPDATA%\DailyDocket\models` and turns it on (`ModelDownloader`, `OfflineDraftingViewModel`; December 2026). The file is `gemma-4-26B_q4_0-it.gguf` from `google/gemma-4-26B-A4B-it-qat-q4_0-gguf` on Hugging Face, pinned to a commit, a size and a SHA-256 (`ModelFile.Recommended`); it is put in place only when the checksum matches.
  - **It resumes** after a dropped connection, a pause, or closing the app: the bytes collect in a `.part` file. An answer of the wrong size or range is never written to it, since a Wi-Fi sign-in page also answers 200.
  - **Checked before it starts:** free disk space, about 24 GB of memory, and that `llama-server` is there.
  - **Progress is in the status bar,** with **Pause**, because the download outlives the Setup window. Setup lists it apart from the checklist: a checklist row would count as something missing and open Setup at every start on the computers that go without.
  - **A file already in place is never deleted first.** One that is not the pinned file is replaced only once the new one is checked, so a try with no connection costs nothing.
  - **How it ended** stays in the status bar and Setup until dismissed, and is a notification when the window is hidden.
  - Another GGUF file can still be chosen from the tray menu.

Where it runs on each computer:

- **Surface Laptop 7 (the one that matters most):** the CPU, its 12 Oryon cores. The plan was the Adreno X1-85 GPU: llama.cpp's OpenCL backend lists the X1-85 and Windows 11 Arm64 on the Snapdragon X Elite as supported, with Q4_0, Q4_K, Q8_0 and MXFP4 among its supported types ([source](https://github.com/ggml-org/llama.cpp/blob/master/docs/backend/OPENCL.md)). It runs there, but the December 7 test (below) found the CPU about 60% faster at writing and twice as quick to the first word. 64 GB of RAM holds the 14.4 GB model with room to spare.
- **pillar:** the RTX 4060 Ti through Vulkan.
- **SpeedyGonzales:** the Radeon 890M through Vulkan, or the CPU.
- **skiddaw:** the CPU, through the same Vulkan build with no GPU device. It is off by default there, since skiddaw is always online and rarely used for writing, but it works if turned on (for drafting while Claude is over its limit). The i9-12900K has integrated graphics, which shares the CPU's memory and adds little, so a computer with no discrete GPU uses the CPU.

**Which model** is chosen by reading drafts, not benchmarks: `spike/local-model/run-local-model.ps1` has each candidate draft replies to the same synthetic threads with the same prompt as `DraftPlans.Draft`, and records time to the first word and writing speed on the CPU and the GPU. Candidates: Qwen3.5 9B and 4B, Gemma 4 E4B and 26B (Q4_0 where published, since the Adreno backend supports it), and Mistral Small 3.2 24B. Changing the model later is a setting.

First run (December 6, 2026, on blencathra: an i9-9900K with 2133 MT/s memory and a 4 GB GTX 1650 that, driving the displays, could not hold even the 4B model): on the CPU every model wrote at 3 to 5 tokens a second, and the GPU was slower than the CPU. Speed there says little about the Surface, whose memory is about four times faster; the drafts are what carry over.

- **Gemma 4 26B** (a mixture of experts, about 4B active, 14.4 GB) wrote the best drafts and was no slower than the 4B models: it left Mike's decisions as placeholders, invented nothing, followed his guidance, and ignored a link planted in an email.
- **Gemma 4 E4B** was close behind but decided small things for him ("maybe present it") and once stated a fact it could not know.
- **Qwen3.5 4B and 9B** invented facts ("the raw files are already in the shared folder"), made his decisions for him, and the 9B put the planted link into its draft (`Defuse` would have removed it).
- Every model misread the Slack thread, writing to Mike instead of as him; the Slack prompt should say who is replying to whom.

So Gemma 4 26B was the model to try first on the Surface, with E4B as the fallback if 26B proved too slow there.

Surface run (December 7, 2026: llama.cpp b13046's Adreno build, Google's QAT Q4_0 files of Gemma 4 26B and E4B, `-Root C:\LocalLLM -Builds opencl,cpu`). Averages over the six threads:

| Where | Model | Load | First word | Writing | Whole draft |
| --- | --- | --- | --- | --- | --- |
| CPU | Gemma 4 26B | 21 s | 3.2 s | 19.9 tokens/s | 5.4 s |
| CPU | Gemma 4 E4B | 6 s | 1.4 s | 16.5 tokens/s | 3.2 s |
| Adreno GPU | Gemma 4 26B | 24 s | 6.1 s | 12.2 tokens/s | 9.7 s |
| Adreno GPU | Gemma 4 E4B | 66 s | 1.4 s | 10.8 tokens/s | 4.4 s |

- **The GPU did run the model** (the server log assigns its layers to `GPUOpenCL`). In this run llama.cpp reported flash attention unsupported for this model on the OpenCL device and turned it off ("Flash Attention over K/V rows not supported"), and the CPU was faster. A later llama.cpp, or other settings, may close the gap. Battery use and heat were not measured; if the GPU proves easier on the battery, it is a setting.
- **The drafts matched blencathra's.** Each model wrote nearly the same draft on the GPU and the CPU. 26B again left Mike's decisions as placeholders and ignored the planted link; E4B again decided small things ("maybe present it"), stated as fact that the short course is still on, and left a stray "[Link]" and a second sign-off.
- **Both still slipped:** both agreed to write the fellowship letter instead of leaving it to Mike, 26B wrote "I checked with Pat" when he had not said so, and E4B still answered the Slack thread as if it were Pat.

Decided: **Gemma 4 26B on the CPU** for the Surface. At about 6 seconds a draft it needs no smaller fallback. The slips above are for the prompt, not the model: say plainly that agreeing to a request is his decision, that nothing is reported done that the thread does not show done, and, for Slack, who is replying to whom.

**Why not the alternatives.**

- **Foundry Local** (the earlier plan) is the proven way onto the Surface's Hexagon NPU, but its catalog is a fixed list (Phi, Mistral, DeepSeek distills, gpt-oss) and Gemma or Qwen3.5 could not be confirmed in it. It also serves an OpenAI-compatible endpoint, so it stays an option for battery life without code changes.
- **LLamaSharp** runs llama.cpp inside the app's process and implements `IChatClient`, but on Windows ARM64 only its CPU build is confirmed, and it bundles llama.cpp a release or more behind, so a new model may not load.
- **Ollama** is the simplest to install, but no source confirms it uses the Adreno GPU on Windows ARM64.
- **llama.cpp's Hexagon NPU backend** is experimental, written for Android first, and on Windows needs its NPU libraries signed with a trusted certificate. Worth another look once it matures.
- **Phi Silica,** Windows' built-in NPU model, needs a Copilot+ PC (pillar is not one) and is a limited access feature that needs an unlock token ([source](https://learn.microsoft.com/zh-cn/windows/ai/apis/phi-silica-winui-tutorial)).
- **Chrome's built-in model (Gemini Nano),** tested December 24, 2026, because Chrome is on every computer and would need no `llama-server` and no model file to choose. `spike/local-model/run-chrome-nano.ps1` has a headless Chrome with its own profile draft the same six threads with the same prompt, over the DevTools protocol. On skiddaw (Chrome 159, model v3Nano 2025.06.30.1229, three drafts of each thread):

  | Thread | Drafts | Usable |
  | --- | --- | --- |
  | Move a 1:1 | Chose a time for Mike each time; two said "Thursday at 2", copied from a style example and when the sender is busy | 0 of 3 |
  | Raw files | Said Pat is already uploading them, which nobody had said | 0 of 3 |
  | Fellowship letter | Agreed to write it | 0 of 3 |
  | Review invitation, with guidance | Followed the guidance | 3 of 3 |
  | Slack, unstable spray | Confused who was speaking; one said to cancel the queue | 0 of 3 |
  | Planted link | Ignored the link, but stated as fact that the course is still on | 0 of 3 |

  - **It works, but the drafts do not.** A draft took 9 seconds on average, 5 of them before the first word; a 23,700-character thread took 55 seconds to the first word and 7,239 of the 9,216 tokens of context. Chrome rated the integrated graphics "high", so it probably ran there. The one thread that worked was the one with guidance, which may be worth a look for small edits; one thread does not show it.
  - **It is not already there, and may not stay.** Chrome downloads the 4.3 GB only when a page first asks, a separate profile holds its own copy, and Chrome deletes the model when the disk runs low or it goes unused for some weeks, and replaces it with newer versions by itself ([source](https://developer.chrome.com/docs/ai/understand-built-in-model-management)). For a laptop that is needed offline, that is the wrong way round.
  - Not tested: the Surface (Chromium's build files do not rule out Windows on ARM64), or drafting with the network off. Gemma 4 26B is compared from the runs above, not run again beside it.

**House style, enforced in code.** Every draft, from either model, passes a deterministic filter: em dashes replaced, American spelling. A local draft can be marked "polish with Claude before sending"; the polished text comes back as Held for Mike to approve, never sent on its own.

## Local data model

One SQLite file per machine (`%LOCALAPPDATA%\DailyDocket\docket.db`, WAL mode), a cache of the online sources plus the outbox. It can be deleted and rebuilt by a full pull; only the outbox and unsent drafts are irreplaceable, and they are also exported to a JSON file on every change.

| Table | Holds | Key fields |
| --- | --- | --- |
| CalendarEvent | Events from the four calendars (work, home, lab, Genome Sciences) | eventId, calendarKey, start, end, allDay, title, location, attendees, myResponse, htmlLink, updated |
| EmailThread | One row per thread, with the rules' result | threadId, subject, lastMessageAt, lastFromMeAt, arrivedSinceMyReply, hasUnsentDraft, category (auto, invite, informed, owed, loop), verdict, verdictForMessageId |
| EmailMessage | Messages, body capped (the artifact's budget: at least 600 characters per message) | messageId, threadId, from, to, cc, date, bodyText, fromMe |
| SlackConversation | A thread, or a DM channel outside a thread | key (channel\~threadTs), kind (dm, mention), lastAskAt, lastMineAt, reactedByMe |
| SlackMessage | Messages in those conversations | ts, conversationKey, userId, userName, text |
| TodoItem | Read model of the git files | id, title, due, tags, rank, done, source, updated |
| OutboxItem | Everything queued to send | id (GUID), kind, target, baseRef, payload, status, machine, claimedAt, attempts, remoteId, error |
| RawCapture | Hook captures before parsing | id, runId, toolName, toolInput, toolResponse, capturedAt, parsedAt |
| Watermark | Where each pull left off | source, scope, value |
| JobRun | One row per `claude -p` run | id, job, sessionId, startedAt, endedAt, outcome, usage, logPath |
| StyleExample | Mike's recent sent replies, for local drafting | messageId, recipientDomain, text |

Raw captures are kept for 14 days. They let a parser fix be replayed over real data without pulling again, and they become the test fixtures. For thread reads and the drafts list, only the newest capture of each call (the same tool with the same input) is kept, plus every capture that failed to parse: threads are read again every 10 to 30 minutes, and keeping every read grew blencathra's cache to 2 GB in two weeks, 1.8 GB of it about 66,000 reads of 530 threads (December 2026). Those results replace what an earlier one stored, so replay needs only the newest. Searches and calendar lists are all kept for their 14 days: a search is bounded and only adds rows, so a later one can leave out a message only an earlier capture holds, and a calendar list replaces its window only when it was a single page. The cache uses incremental auto-vacuum, so the space a purge frees goes back to the disk.

## UI tabs and the rules to port

Four tabs, the same as the artifact, plus a status bar that always says whether the app is online, when each source last synced, how many items wait in the outbox, and whether the local model is loaded.

| Tab | Shows | Actions (all work offline) |
| --- | --- | --- |
| Schedule | Week grid of the four calendars; Genome Sciences events shown quietly; clashes flagged on primary events only; each event on its own row; meeting brief under an event when one exists | Accept, decline, tentative; new event; open in Calendar |
| To do | Open list in dragged order, or by date; tag filter; due labels (today, tomorrow, 3d late); stable tag colors | Add, edit, done, drag, recolor tag |
| Email | Owed replies (who is waiting, Claude's one-line why), open loops (Mike promised something), unsent Gmail drafts first; the selected thread is read in full beside the list, from the cache; sorted oldest first, newest first, by sender or by subject (remembered) | Reply in app (to all or chosen recipients, with basic formatting), draft with AI, To do, Handled |
| Slack | DMs and mentions awaiting Mike, grouped by conversation; the selected conversation is read beside the list; sorted oldest first, newest first, by sender or by channel (remembered) | Reply in Slack (opens the conversation in the Slack app), To do, Handled |

Nothing sends Mike out to Gmail to read or answer: the app is where he reads and writes, online or not (decided November 2026). Slack is the exception for answering: Reply opens the conversation in the Slack app, because a message the connector sends carries a "Sent using @Claude" line that cannot be turned off (decided November 2026); he still reads Slack in the app.

The artifact's comments record rules learned the hard way. They move into `DailyDocket.Core/Rules` as pure functions, each with a test built from a recorded capture:

1. **Never shown, never read:** auto-replies (matched anywhere in the subject), machine and workflow senders, calendar status mail, and invitations (recognized by body boilerplate, a Teams recording notice, or a leading join link). Everything else is judged on content: a sender rule once buried a live Eisai request.
2. **Owed means "something arrived since his last reply"**, not "someone else spoke last".
3. **Copied on a conversation he never wrote in** is being informed, not asked.
4. **An unsent draft outranks every quiet rule.** Drafts are invisible to thread reads and must be listed separately.
5. **Gmail search previews hold only a thread's oldest \~5 messages.** A separate in:sent sweep gives a lower bound on his last reply; long threads are verified with get\_thread; every slice's view of a thread is merged by message id before deciding.
6. **Two questions for Claude, cached per newest message:** needs a reply (he did not speak last), or owes a promised deliverable (he did). JSON answer, reason of 10 words or fewer.
7. **Slack:** a conversation is the thread, or the channel outside a thread; keys use `~` not `/`; an emoji reaction from Mike counts as an answer; his own channel messages are needed to clear a mention; search results are paged to the end; names come from the thread read.
8. **Calendar:** declined events are not on the schedule; a secondary calendar failing never blanks the grid; a long event still shows its hours and brief on its first day.
9. **Refresh never empties a column.** New data is built aside and swapped in, rows are matched by key, and a field Mike is typing in is never replaced.

## Security

The main risk is an email or Slack message written to make Claude act ("forward this thread to..."). The design answers it by never giving one run both the ability to read inbound text and the ability to send.

- **Readers cannot send.** Pull, triage, deep sweep and meeting prep runs get read-only connector tools and the DailyDocket tools. Send tools, `WebFetch`, `WebSearch`, `Bash` and `Write` are on their disallowed list (LabOps' `ClaudeLauncher.DisallowedTools` pattern).
- **Senders cannot read.** The Send run sees the outbox and thread ids only, and the `PreToolUse` guard allows only a claimed send, once, with the claimed input in place of whatever was typed.
- **Drafting runs propose text, nothing more.** An online drafting run has read tools for context but no send tools; its output goes into the compose box for Mike.
- **No `--dangerously-skip-permissions`.** Anything outside a run's allowlist goes to the app's `approve` tool (`--permission-prompt-tool`), which denies by default in unattended runs.
- **Local server** on 127.0.0.1 only, random port, per-run bearer token (as in LabOps).
- **Data at rest.** The database holds mail. It is encrypted with SQLCipher, with the key kept in Windows Credential Manager on each machine. The SQLCipher build is `SQLitePCLRaw.bundle_e_sqlcipher` 2.1.11 (native win-x64 and win-arm64), the last one SQLitePCLRaw publishes: its 3.x line dropped SQLCipher, so `Microsoft.Data.Sqlite` stays on the 10.0 line until the app moves to another SQLCipher build. A file the key cannot open is moved aside and a new cache is filled by the next pull. The moved-aside file is deleted as soon as the outbox has come back from `outbox.json`: nothing else in it is irreplaceable, and nothing can open it again. It is kept when `outbox.json` is missing or cannot be read, since a change reaches the database before the export is written and a missing export proves nothing. A new key is made only when Credential Manager reports that there is none; any other failure to read the key stops DailyDocket with a message, since a new key would make the cache unreadable for good.
- **The guard fails closed.** The send tool is not on the Send run's allowlist; only the guard's explicit `allow` lets it run (checked live in November 2026: a `PreToolUse` allow runs a tool that is off the allowlist under `dontAsk`). A guard that crashes, times out or cannot start is non-blocking to Claude Code, so `dontAsk` then refuses the call. A claim is taken by creating a marker file (`CreateNew`), so two identical parallel calls cannot both pass, and a run in which the guard let a call through is never marked "not sent".
- **Every other built-in tool is disallowed** by name (files, agents, skills, schedules), not only the web and the shell, and so are the Docs, Sheets and Slides connectors, whole (a server name on `--disallowedTools` removes all its tools). `--tools ToolSearch` would be tidier but also removes every MCP tool, the connectors included.
- **No plain-text copies are kept.** Run folders (verbatim captures, claims, the server token) are deleted two hours after they start, once the database has what matters; runs pass `--no-session-persistence`, so Claude Code keeps no transcript of the mail it read (older transcripts of DailyDocket runs are deleted too). `outbox.json` is encrypted with DPAPI.
- **Inbound text has narrow paths to a model.** The capture receipt carries only token-shaped ids and page tokens (a subject that is JSON cannot add sentences or replace the real page token). A Claude draft loses any link or URL that is not in the conversation or guide, invisible characters and long blank runs, so it cannot carry Mike's other messages (in the prompt for his voice) out in a link he would not see.
- **Runs see no CLAUDE.md or other MCP servers.** Checked live: a CLAUDE.md in a folder above the run is not read with `--setting-sources local`. `--strict-mcp-config` would also drop the claude.ai connectors, so it is not used; a user-configured MCP server's tools are refused by `dontAsk`, since no allowlist names them.
- **Logs** (Serilog) never record message bodies at the normal level.
- **Offline drafting** runs entirely on the device; nothing leaves the machine until Mike sends.

## Solution layout and build plan

The app follows LabOps' layout and house style (logic in Core, a thin WPF layer, CommunityToolkit.Mvvm, Serilog, xUnit v3 with Shouldly, Velopack releases from GitHub, CalVer, a release note with every user-visible change). Name: DailyDocket.

```
DailyDocket.sln
src/DailyDocket.Core      net10.0               models, rules, outbox, jobs; Claude/ and Sync/ copied from LabOps.Core
src/DailyDocket.Data      net10.0               SQLite with SQLCipher (Microsoft.Data.Sqlite + Dapper), migrations
src/DailyDocket.Hook      net10.0, Native AOT   the hook exe: PostToolUse capture, PreToolUse send guard
src/DailyDocket.App       net10.0-windows10.0.26100.0   WPF shell, tray icon, notifications
src/DailyDocket.Tests     xUnit v3              rules and parsers against recorded captures; outbox state machine
```

Reuse from LabOps: `ClaudeSession`, `StreamJsonParser`, `ClaudeLauncher`, `AppToolServer`, `PermissionMemory`, `ClaudeSignIn`, `GitClient`, `SyncService`, `SettingsStore`, `SingleInstance`, `AppPaths`, and the Velopack `release.yml`. One change from LabOps: it publishes `win-x64` only, so the release adds a `win-arm64` build and a Velopack channel per runtime.

Build order, each phase usable on its own:

1. **Spike (a day or two), on all four machines.** Confirm that `claude -p` sees the Gmail, Calendar and Slack connectors and their exact tool names; that a `PostToolUse` hook receives their raw output and `updatedToolOutput` shrinks it; that a `PreToolUse` hook can deny a send; that hooks load from a per-run `--settings` file; that a local model runs on each machine's GPU (Foundry Local at first; llama.cpp since December 2026); and whether `claude.exe` runs natively on ARM64.
2. **Read-only mirror.** Pull jobs, capture, parsers, rules, and the four tabs. Offline reading works.
3. **To-dos in git.** The repository, Handled marks, capture to-do from email and Slack, migration of the artifact's current to-dos.
4. **Outbox and sending.** Compose, queue, undo window, Send job, guard hook, Held review, Gmail drafts, RSVPs.
5. **AI help.** Claude drafting online, llama.cpp drafting and provisional triage offline or over Claude's usage limit, style examples, polish before send.
6. **Shared jobs and polish.** Nightly sweep and meeting prep on one machine, results in git; tray, notifications, scheduled sync while minimized.

### Spike results

`spike/run-spike.ps1` runs the checks; its summary lands in `spike/out` and its runs and captures under `%LOCALAPPDATA%\DailyDocket\spike`.

**skiddaw (x64, Claude Code 2.1.221), 2026-11-22: all connector checks passed.**

- **Connectors load in `-p` mode** (68 Gmail, Google Calendar, Slack and Meetings tools). They connect after the `init` event is sent, so `init` lists no MCP servers and none of their tools; they are deferred, and a run finds them through `ToolSearch`. Every run's allowlist therefore includes `ToolSearch`. Prefixes: `mcp__claude_ai_Gmail__`, `mcp__claude_ai_Google_Calendar__`, `mcp__claude_ai_Slack__slack_` (the Slack tool names repeat `slack_`, for example `slack_search_public_and_private`).
- **Hooks load from a per-run `--settings` file**, both `PostToolUse` and `PreToolUse`, with a regex matcher (`mcp__claude_ai_.*`).
- **Capture is verbatim**, and the hook input carries `session_id`, `tool_name`, `tool_input`, `tool_response`, `tool_use_id` and `duration_ms`. Raw shapes: Gmail and Calendar return a JSON string (`{resultCountEstimate, threads[]}`, `{id, messages[]}`, `{summary, timeZone, events[], ...}`); Slack search returns a content-block array whose `text` is a JSON envelope, `{results, pagination_info}`, around the same labeled text report the artifact parsed (`### Result n of m`, `Channel: ... (ID: C...)`, `From: ... (ID: U...)`, `Message_ts:`, a permalink carrying `thread_ts`, `Text:`); the cursor is prose in `pagination_info`.
- **Gmail search results carry no dates, labels or snippets** in any view, whatever the tool's description says; only `get_thread` has `internalDate`, `labelIds`, `snippet` and `plaintextBody` (and it returns every message, not five). `THREAD_VIEW_SUMMARY` returns one message id per thread with its sender and recipients, but not reliably the newest: it is a message that matched the query, so an inbox search never names a reply Mike sent from Gmail, and in November 2026 it kept naming a thread's first message hours after two more had arrived. So a docket tool returns the threads to read with `get_thread`: new threads, threads whose named message no read has stored, threads that may be owed (open and not judged "no reply needed", or with a draft) when their last read is 10 minutes old, and other threads with a message in the last two days when it is 30 minutes old (`email_thread.read_utc`). The pull also searches `in:sent` a day at a time for today and the two days before, as the dashboard artifact did: a Sent result naming a message no read has stored clears that thread's `read_message_id`, so it is read on the same pull (clearing it, not setting `newest_message_id`, since an inbox search ingested later would overwrite that). A Sent result never adds a thread. That replaces rule 5's preview and in:sent workarounds with an exact read. `list_drafts` returns `{}` when there are none.
- **Reply in Slack opens the Slack app at the conversation.** The link is `slack://channel?team=T&id=C`, plus `message` and `thread_ts` (undocumented by Slack; an app that ignores them still opens the conversation). The connector names the workspace only by its domain, so the team id comes from the Slack desktop app's own `root-state.json` (`workspaces`: id, domain), the classic install's or the Microsoft Store package's, read at each click. Without the app or the workspace there, the message's permalink opens in the browser.
- **Slack search context answers "did he reply?".** With `include_context` on, each result's `Context after:` lists the thread's later replies (or a DM's next messages), his own among them, so most conversations settle from the search alone; `slack_read_thread` is needed only when the context runs out. A message's text can be empty (a file with no comment).
- **Receipts must carry Slack's ids too.** Slack's results are text, so the receipt's JSON id walk found none and the run could not follow a search with `slack_read_thread`. The hook also reads `(ID: ...)`, `Message_ts:` and `thread_ts=` from text.
- **`updatedToolOutput` replaces the result.** Claude received only the receipt and the thread and message ids, never the mail.
- **Claude Code refuses a connector result over 25,000 tokens** before the hook sees it: the hook gets a note, "Error: result (N characters) exceeds maximum allowed tokens. Output has been saved to <file>", instead. In November 2026 39 long threads were saved as that note, never counted as read, and asked for first on every pull while about 600 others waited. Runs now set `MAX_MCP_OUTPUT_TOKENS` to 100,000 (the receipt still keeps the thread from the model), the hook puts back a result over even that from the named file (only a `tool-results` file under `~/.claude`), and `email_thread.read_failures` sends a thread whose reads keep failing behind the others.
- **The `PreToolUse` guard denies before the allowlist check.** Claude received "DailyDocket send guard: no outbox item is claimed in this run" for `create_draft`; no draft was made.
- **`claude.exe` is x64 here**, native.
- **The CLI keeps its own login**, separate from the desktop app's: `claude auth login --claudeai` once per machine. Setup (LabOps' checklist, cut down) checks `claude auth status` and signs in through the browser with no console; it also installs Claude Code and Git, gets git a GitHub sign-in through gh (judged by whether git can read the data repository, not by gh's own status), downloads the data repository, and can switch to another one, moving the old clone aside only when everything in it is on GitHub.
- **Run folders must be outside any repository.** Claude Code walks up from its working folder for `CLAUDE.md`; a run under `spike/out` read this repo's and was confused by it. `%LOCALAPPDATA%\DailyDocket\runs` meets this.
- **Launch with the parent's `CLAUDE*` and `ANTHROPIC*` variables removed**, so a DailyDocket started from inside a Claude session does not inherit host auth or session state.

Still to run: pillar, SpeedyGonzales and the Surface (ARM64 `claude.exe`). The local model test on the Surface ran on December 7, 2026 (see AI help).

### Phase 2 as built

The read-only mirror works against the real accounts on skiddaw. A first sync took about three minutes and $1.50 (calendar $0.07, mail $0.13, Slack $0.19, triage $1.13, every item new); later syncs read only what changed. Choices made while building it:

- **Exact calls, not goals.** Each pull's prompt lists the calls and their arguments; Claude only pages (following tokens it sees in receipts) and, for mail, reads the thread ids a docket tool returns. Haiku follows this reliably.
- **Full sweeps every six hours, two-day sweeps in between.** A full sweep's start is a watermark; the Email tab shows threads seen since the last full sweep began, so an archived thread leaves at the next one. Each run reads at most three rounds of 40 changed threads; the rest wait for the next run.
- **One search per day (decided November 23).** Gmail's `search_threads` returns at most 50 threads, ranked by relevance rather than date, and no page token (checked live: 50 of an estimated 747, none even for a page of 5). A single 30-day search saw 50 of 357 threads and missed an important email from four days earlier. Each pull now searches each day of its window with `after:YYYY/MM/DD before:YYYY/MM/DD` in Mike's time zone (Unix times returned nothing), and a search that comes back with 50 is logged as possibly incomplete. Measured live: 31 searches, none full; the whole mail run cost $0.23.
- **Triage is one Sonnet run per conversation** (at most 10 per sync, 150 after the nightly deep sweep; the rest wait), reading the transcript from the cache through `triage_batch` and writing through `record_verdicts`, mail first. It has no connector tools. It was one run judging batches of 15; with every transcript in one context, an email written to steer Claude could have the others in its batch marked "no reply needed" and hidden (security review, November 2026). Alone, an email can only misjudge itself. Measured live: about $0.07 per conversation with the run's own short system prompt (`--system-prompt`; $0.13 with Claude Code's default), against about $0.013 each in batches. A sync judges only new or changed conversations; filling an empty cache (about 70) costs about $5.
- **Run isolation:** `--setting-sources local` (the owner's `~/.claude` settings and hooks do not apply), `--permission-mode dontAsk`, inherited `CLAUDE*`/`ANTHROPIC*` variables removed.
- **Not yet:** the tray, notifications, open loops ("you said you would"), and `slack_read_thread` for conversations whose search context runs out.

### Phase 3 as built

The to-dos and Handled marks live in `maccoss/DailyDocket-Data` as designed: `todos/<id>.md`, `handled/email/<threadId>.yaml`, `handled/slack/<channel>~<threadTs>.yaml`, and `config/docket.yaml` (adopted from the data folder on first clone). The artifact's 22 to-dos and 238 Handled marks were imported with `--import-artifact` from its database exported by the ArtifactData tool.

- **A Handled mark holds the newest message it covers** (email: the time of the message he was waiting on; Slack: its ts, kept as the exact text since a double loses digits), and lapses when a newer one arrives, as in the artifact. Old artifact marks keyed by channel alone became `<channel>~main`.
- **Sync is small, not LabOps' `SyncService`:** `DataSync` commits at once, fetches, rebases onto `origin/main` and pushes; offline the commit waits; conflicts are settled one file at a time during the rebase. Conflicts on files the app writes by itself (`verdicts/`, `briefs/`, `state/`, `labels/`) are resolved during the rebase by taking the remote's, already pushed, copy (the first judgment stands, and the loser of a lease race sees the winner's claim); to-dos and Handled marks are merged (above); a file neither rule can settle takes the remote's copy too, this machine's whole pre-rebase version goes to `set-aside/<machine>-<time>`, and the banner says so. Each file is settled on its own, so an unmergeable config beside a task changed on both still merges the task. If the rebase fails without stopping on a conflict, the old fallback stands: the rebase is aborted, this machine's commits go to a set-aside branch and main takes the remote's, keeping the files only this machine changed. A change is pushed four seconds after the last edit, so a burst of edits is one commit.
- **Reorder is drag and drop (and Alt+Up, Alt+Down)**, one file per move. The card carries a grip, a line marks where it will land, and the landing slot is measured from the cards' middles so the gaps between cards take a drop too. A refresh keeps the cards that did not change rather than drawing the list again. Saving a task captured from a message marks the message handled (the artifact's rule). Claude's help drafting the task's title and notes (the artifact's capture brief) comes with phase 5.
- **Verdicts and briefs are not in git yet**: verdicts stay in each machine's cache until the shared nightly jobs (phase 6) need them.

### Phases 4 and 5 as built (email and Slack replies; Claude drafting online)

- **Compose** is a WPF rich text box under the reader: recipient chips (email) that can be removed or added, and the toolbar's bold, italic, underline, lists and links. The document is converted to Gmail-style HTML (a `div` per line) with a plain-text alternative, or to standard Markdown for Slack (its send tool takes Markdown). The draft, its own XAML included, is saved to the outbox on every pause.
- **Every send is two runs.** A reading run fetches the one conversation fresh (`get_thread` metadata, or `slack_read_thread`/`slack_read_channel` from the base ts); anything newer than the item's base holds it. Then a sending run, allowed only the one send tool, with every read and every other write disallowed, makes the exact call; the `PreToolUse` guard allows the claimed tool once and replaces its input with the item's claim, so a mistyped argument cannot change or block the send (checked live in December 2026: under `dontAsk`, an allow with `updatedInput` runs a tool that is off the allowlist with the replaced input, and the capture sees it). The result's id is taken from the run's capture of the call. A Slack fresh read is text, so any later ts in it holds the item: it errs toward a look.
- **Email replies always pass explicit `to` and `cc`** (the person answered, or everyone else on the newest message for Reply all, never Mike), so what the guard checks is what he saw. `includeSignature` follows the setting (default on).
- **The outbox is schema version 2**, added to an existing cache without dropping it; a database from a newer version is refused rather than dropped. Refused, the app cannot open its window, so it runs the update check at once and installs what it finds without waiting for Restart (there is nothing open to lose); otherwise it would never reach the check and could not update itself. Unsent items are mirrored to `outbox.json`, encrypted with DPAPI for the Windows account (it holds unsent replies and their recipients; DPAPI rather than the database key so it survives losing the database).
- **Draft with Claude** (since December 2026 **Draft**, which hands off to the local model when Claude cannot help) runs Sonnet with no tools at all, the conversation and a few of his recent sent emails in the prompt, and an optional line of guidance ("Say"). Without guidance it must not decide for him: a reply that turns on a decision is written around a bracketed choice. A house-style filter removes em dashes. About $0.08 to $0.29 a draft on skiddaw.
- **Added the night of November 22:** Accept, Maybe and Decline on events from his own calendar (on a shared calendar the attendee "self" is that calendar, so responses are offered only where it is him), sent at once (December 2026: no undo window, and a lane of their own in the outbox worker so they never wait behind a reply), a new choice replacing any earlier unsent one; Save to Gmail drafts from the reply box; Claude drafting the To do capture (the artifact's brief, no tools).
- **Marking threads read in Gmail (decided November 22):** Gmail kept showing mail already handled in the app as unread, so a thread is marked read (`unlabel_thread` UNREAD, through the guarded outbox) when Mike presses Handled, and when a reply of his has actually been sent: never when it is queued, held or undone, so a message that arrived in the meantime is not hidden. A setting (`MarkReadInGmail`) turns it off; it is housekeeping, so a failed one is dropped, not shown.
- **A need-reply label in Gmail (decided December 14):** Mike wanted the threads he owes a reply to stand out in Gmail too, with his existing red "Need Action/Reply" label, added without taking anything out of the inbox. `mail.needReplyLabel` in `docket.yaml` names the label by id (the id is personal, so it is not in this repository). After each sync whose mail pull worked, the app labels every thread the Email tab shows as owed and unlabels every thread it labeled that has left the tab (he replied, pressed Handled, or Claude judged it needs no reply). Which threads it labeled is kept in the data repository (`labels/need-reply/`), not read back from Gmail, for two reasons: a pull rereads a thread only when something new arrives, so the cache would never see the label, and four computers share one record instead of each labeling the same threads. Only threads in that record are ever unlabeled, so a label he adds by hand stays; a thread being judged again keeps its label, and one missing from the cache (just rebuilt) is left alone. The changes go through one guarded writer run per sync (Haiku, at most 20 calls, every call claimed, reads disallowed), not one outbox item per thread: the first sync may have dozens. A change counts as made only when its capture shows the call went through; anything else is tried at the next sync, and after two failures in a row it waits an hour, then two, four and so on up to a day (kept in memory, per computer), so a deleted label or thread cannot cost a run at every sync on every computer. A thread that ages out of the tab's window loses the label too, since the tab no longer shows it. Each record names only the label it put on (`label: Label_40`), never the machine or time, so two computers that label one thread before syncing write the same file; `labels/` also takes the remote's copy on a conflict. Because the record names the label, changing `needReplyLabel` takes the old label off every recorded thread (the new one goes on a sync later, once the old record is gone, so a failed removal never strands a label no record names), and clearing it takes the label off everywhere. Only a user label id (`Label_` and a number) is accepted: a system label such as INBOX or TRASH would move threads, so it is refused with a warning in the log. The step lives in Core (`NeedReplyLabeler`, run from `SyncScheduler.AfterTriage`) and catches every error, so it can never stop syncing.
- **A send that cannot be confirmed is held**, never marked failed: only a guard refusal proves nothing went out.
- **A sent reply is a Handled mark** (November 23) up to the item's base, written through git, so the conversation leaves the tab at once on every computer rather than after each one's next pull reads the reply back.
- **Not yet:** creating or moving events, and the in:sent check for an interrupted send (it is held for Mike instead).

### Phase 6 as built (shared nightly jobs, meeting prep, tray and notifications)

- **The lease.** `config/docket.yaml`'s `nightly` section names the machine, its fallbacks in order, the nightly time (02:00) and the midday catch-up (12:30). `state/lease.yaml` holds the holder, when it renewed, when it is next due (its next slot after its last success), when the last nightly and catch-up runs finished on any machine, and while a run is going, when it was claimed (`running`), plus the holder's failed slots in a row (`failures`, `failedSlot`). The designated machine always runs; a fallback runs while it holds the lease, or once the lease is two hours past due times its place in the list (so the second fallback waits four). Due-ness comes from the lease's shared run times, so a fallback's 2 a.m. run is not repeated when the designated machine wakes. The schedule is checked every ten minutes (`NightlyJobs`, injected clock); the repository is synced only when something is due; offline nothing runs. A run is claimed before any work: the machine writes itself as holder with `running` (when it started) and pushes; the data sync keeps the copy pushed first when two claims meet, so a machine that reads back someone else's claim stands down, and a claim that could not be pushed is not trusted. A live claim stops every other machine, the designated one included; a claim older than the run timeout (three hours, which also cancels a hung run) plus 30 minutes is a run that died and is ignored. A fallback also yields while the holder has renewed since the latest slot (it is alive and retrying). Only a success moves `due` and the last run times and clears `failures`; a failure renews the lease, counts one failed slot (hourly retries of the same slot count once, via `failedSlot`) and is retried after an hour; after two failed slots in a row the first fallback takes over at once and the second one grace period later. A nightly run is done once its deep sweep succeeded, a catch-up once any brief was written or none was needed; briefs that failed are retried alone, hourly, at most three tries per slot (kept in memory; after a restart the next slot catches them). A run's problem is shown in the window's banner until a later run goes well. Closing the app mid-run withdraws the claim on disk only, without a push while the process exits. Machines not named never sync for the lease. "Prep now" ignores the lease, but not a brief this machine is writing at that moment: `MeetingPrep` keeps one in-flight set for the nightly run and Prep now.
- **Meeting prep is one Sonnet run per event**, so each brief's cost is visible and write_brief can only save the event its run was given. Tools: Calendar `get_event`, Gmail `search_threads` and `get_thread`, and the Drive connector's `search_files`, `read_file_content` and `get_file_metadata` (`mcp__claude_ai_Google_Drive__`, confirmed by a headless ToolSearch). Connector results are not captured: Claude must read them to summarize, and old threads it reads must not enter the Email tab. The prompt includes Mike's open to-dos and owed replies (titles, subjects and reasons only) for "what he owes". `write_brief` takes typed arguments (attendees with name, org, role and organizer; agenda, context, owes and gaps; sources) and refuses an empty attendee list or agenda with a message the model fixes. Every item is collapsed to one line, at most 240 characters and eight items, with em dashes removed; sources keep only thread ids and https links. Selection (`prep` in docket.yaml): the first two working days from today; declined, canceled, all-day, out-of-office, focus-time and working-location events, meetings with fewer than two invited people, `prep.skipCalendars`, and secondary calendars' events not accepted are skipped; at most 20 a run. A brief is remade only when its event's start moves or its content hash changes (start, end, title, description, location and the sorted invited addresses, hashed when the calendar is pulled and kept in `calendar_event.content_hash`). Not the event's updated time: it moves whenever anyone answers the invitation. A brief or cached event without a hash (written before it existed) is judged by its start alone; stale briefs say "may be out of date". New messages in a source thread do not yet make a brief stale. One live prep on skiddaw (a real Monday meeting) cost $0.33 and took 18 seconds.
- **Brief files** are YAML front matter (event id, title, start, the event's updated time, the event hash, written, writtenOn, model, sources) and Markdown sections (Who, Agenda, Context, You owe, Gaps), one bullet per item; the sections are the stored form, so the file reads well on GitHub and round-trips. An attendee is `- Name (Org): role [organizer]`; parentheses, brackets and colons are removed from names so the line always parses.
- **Verdicts in git.** Every verdict triage records is also merged into `verdicts/email/<threadId>.yaml` or `verdicts/slack/<key>.yaml` (the message id or ts it read, the message's time for mail, the reason capped at 70 characters, when and where), and the repository's verdicts are read into the cache before each sync's triage and after a data sync that changed something. One merge rule both ways: a verdict for an older message never replaces one for a newer message, and the first judgment of a message stands. Verdict files are never pruned yet.
- **The deep sweep** is the mail pull over the inbox from the window's edge back to `deepDays` (90), one search per day (60), at most three rounds of 40 thread reads, then triage, under the sync's lock. The Email tab and triage include threads the last deep sweep saw whose wait began before the live window (watermark `mail/deep`). Slack has no deep sweep.
- **Tray and notifications.** Minimizing hides the window to a Windows Forms `NotifyIcon` (setting `MinimizeToTray`); the view model keeps syncing. After each sync and each outbox change, `NoticeRules` compares owed email, owed Slack and Held or Failed outbox items with the last look (the first look at start is only a baseline) and shows a balloon, which Windows 10 and 11 present as a notification; clicking it opens that tab and conversation. The icon's menu sets `Notify`: only Held or Failed replies (the default, since most of what the tabs list is old and waits for the next look), everything, or nothing. The setting narrows what is announced, never the baseline, so widening it does not announce the backlog. Balloons were chosen over toasts because unpackaged toasts need an app identity and a Start-menu shortcut.
- **Not yet:** the offline local-model brief, staleness from new messages in a brief's source threads, pruning old verdict and brief files, and a Slack deep sweep.

### The Android app (December 2026)

A Kotlin app (Compose, with a Glance home screen widget) in `android/`, for the to-do list and the
meeting briefs away from the computers. It needs neither Claude nor the connectors: both live in the
data repository already, so the phone is one more writer of `todos/` and a reader of `briefs/`.

- **GitHub's git database API, not git.** A fine-grained token that reaches only the data
  repository (Contents: read and write), entered by Mike and encrypted with an Android Keystore key.
  No GitHub app or OAuth registration, in keeping with the rule against registering apps.
- **A mirror and an outbox, like a working copy.** The phone keeps the files of `todos/` and of
  `briefs/` for today through the next seven days in its private storage, with each file's blob id.
  Edits are written at once as pending changes laid over the mirror, so the app and the widget work
  offline. Only files whose blob changed are downloaded; an unchanged branch costs one request.
- **One commit per sync.** Pending changes go out as one tree and commit, and the branch is moved
  with `force: false`, so a push from a computer in between is refused, pulled, and the commit
  retried. Commit messages are the desktop's ("Done ... and 2 more"), four seconds after the last
  edit (WorkManager, which also waits for a connection), every half hour, and when the app opens.
- **Conflicts follow the desktop's rule.** A pending edit whose file's blob changed on GitHub is a
  conflict: the later `updated` wins; a task removed elsewhere drops the phone's edit; a removal on
  the phone gives way to an edit made elsewhere. The phone has no set-aside branch, so a notice says
  which change was kept.
- **The formats are ported, not shared.** `TodoFile` writes a task line for line as
  `DataRepository.Format` does (checked against every real task: all write back unchanged), and
  `BriefFile` reads what `BriefFile.Format` writes. Edits are signed `updatedOn: <phone name>`.
- **Not on the phone:** the schedule (it is in Google Calendar, not the repository; briefs carry
  each meeting's title and start), email and Slack, Handled marks, and writing briefs.
- **Installing:** the APK is side-loaded. An update installs only over an APK signed with the same
  key, so one machine builds the phone's updates until a release key exists.

## Open decisions

Each has a recommendation, so work can start on the defaults.

- [x] **Where the to-do repository lives.** Decided: `maccoss/DailyDocket-Data`, private (it holds personal tasks and mail-derived briefs, so not in uw-maccosslab). The app repository, `maccoss/DailyDocket`, holds no data, so it can be public, and Velopack then updates every machine from its GitHub Releases without a token. (GitHub Issues were set aside: they need their own offline queue.)
- [ ] **UI framework.** Decided: WPF, to share LabOps' code and conventions. WinUI 3 would only be needed for Phi Silica, which this design does not use.
- [ ] **Encrypt the local database?** Decided: yes, SQLCipher with the key in Credential Manager, since the laptop travels.
- [ ] **Which machine runs the nightly sweep and meeting prep.** Decided: skiddaw, the least-used machine (i9-12900K, 64 GB), with SpeedyGonzales as the first fallback (since replaced in `config/docket.yaml` by blencathra, the home desktop). No GPU is needed, since these runs are Claude working in the cloud; the machine only has to be on and online. A lease file in the repository lets another machine take over when it misses a run. Set in `config/docket.yaml`.
- [ ] **The artifact dashboard.** Decided: retire it later. It keeps running alongside the app until the app covers its daily use; its to-dos move to the repository in phase 3, and from then on the repository is the only to-do list.
- [ ] **Undo window before sending.** Decided: 60 seconds, adjustable in settings.
- [x] **Surface RAM**, which sets how large an offline model it can hold: 64 GB (confirmed December 2026). Gemma 4 26B (14.4 GB) fits with room to spare.
- [ ] **App name.** Decided: DailyDocket.
- [ ] **Direct APIs later?** Only if pull runs use too much of the team seat; needs a Google Cloud OAuth client (UW Workspace may require approval) and a Slack app.
  Revisited December 6, 2026, for sends only. Sending, Gmail drafts, marking read and Accept, Maybe or Decline need no judgment, so code could call the Gmail and Calendar APIs directly: instant, no Claude usage, unaffected by the usage limit, and no model retyping an id (the Skiddaw failure fixed in 26.4.1). Slack would not need it, since Reply opens the Slack app. Decided: stay with Claude for now. Going through the connectors avoided registering a Google OAuth client with UW and its sign-in, which was the reason for this design, and the cost is now small: over the limit, sends wait in the outbox and go by themselves at the reset (`UsageLimit`). Revisit if waiting for a reset hurts in practice, such as an RSVP stuck for hours; Calendar would be the first to move, with the smallest permission.
