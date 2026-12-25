# The computers and their roles

DailyDocket runs on several computers at once, all signed in to the same accounts. Every computer
is a full copy: each one pulls Gmail, Calendar and Slack for itself, keeps its own local cache and
outbox, and works offline on its own. They never talk to each other directly. What they share goes
through the private data repository on GitHub (see [data-and-sync.md](data-and-sync.md)).

Only the expensive work that does not need to happen everywhere, the nightly jobs, runs on one
computer and is shared.

## The computers

| Computer | Hardware | Build | Role |
| --- | --- | --- | --- |
| **skiddaw** | Intel i9-12900K, 64 GB | win-x64 | The designated machine for the nightly jobs: the deep sweep of older mail and meeting prep. Least used for everyday work, so it is the one left on |
| **blencathra** | Intel i9-9900K, GeForce GTX 1650 (4 GB), 64 GB | win-x64 | The home desktop. First fallback for the nightly jobs when skiddaw misses a night. Also where the first local-model test ran (December 2026) |
| **pillar** | Intel i9-14900K, RTX 4060 Ti (16 GB), 64 GB | win-x64 | The work desktop. Everyday use |
| **SpeedyGonzales** | AMD Ryzen AI 9 HX 370, Radeon 890M, 96 GB | win-x64 | Everyday use |
| **Surface Laptop 7** | Snapdragon X Elite, Adreno X1-85 GPU, 64 GB | win-arm64 | The laptop, and the computer most often offline. The main target for the planned local model |

Which computer runs the nightly jobs, and which ones stand in for it, is set in the data
repository's `config/docket.yaml`:

```yaml
nightly:
  machine: skiddaw
  fallback: [blencathra]
  at: "02:00"        # the nightly run
  catchUpAt: "12:30" # the midday catch-up for meetings added or changed since
  graceHours: 2
```

Computers not named there never take part in the nightly jobs.

## What every computer does

- **Pulls every 15 minutes** (and on **Refresh**) while the app is open or in the tray: calendar,
  mail and Slack together, then triage of new or changed conversations.
- **Sends its own outbox.** A reply written on the laptop is sent by the laptop. Once sent, it
  becomes a Handled mark in git, so the conversation leaves the list on every computer.
- **Syncs the data repository** four seconds after each change, at startup, on **Refresh**, and
  when a nightly job is due: to-dos, Handled marks, verdicts, briefs and the nightly lease. The
  15-minute connector pulls do not sync it by themselves.
- **Reads shared verdicts before triage.** A conversation Claude already judged on another computer
  is not judged (and paid for) again.
- **Updates itself** from GitHub Releases, each from its own channel: the x64 computers take x64
  builds and the Surface takes ARM64 builds.

## The nightly jobs and the lease

Two jobs run on one computer only, because they cost the most Claude usage and their results are
shared anyway:

- **The deep sweep** (02:00): mail from the edge of the normal window back 90 days, one search a
  day, then triage of up to 150 conversations, so anything still owed from weeks ago surfaces.
- **Meeting prep** (02:00 for the next two working days, a 12:30 catch-up for events added or
  changed since, and **Prep now** on any event): a short brief per meeting, saved to `briefs/` in
  the data repository so every computer shows it under the event.

Who runs them is decided by a lease file, `state/lease.yaml`, in the data repository:

```yaml
holder: "skiddaw"
renewed: 2026-12-06T12:34:08-08:00
due: 2026-12-07T02:00:00-08:00
nightly: 2026-12-06T02:03:59-08:00
catchUp: 2026-12-06T12:34:08-08:00
```

- **skiddaw always runs** when a slot is due. Before starting, it writes itself in as the holder
  with the time it started and pushes, so no other computer starts the same run.
- **blencathra stands in** when skiddaw has missed its slot by more than two hours (`graceHours`),
  or has failed two slots in a row. A second fallback, if one were listed, would wait twice as long.
  When skiddaw comes back, it takes the lease back.
- **Two claims at once** are settled by git: the copy pushed first wins, and the other computer
  reads the winner's claim and stands down.
- **A run that died** (the computer slept or crashed) is ignored once its claim is three and a half
  hours old.
- **Only success moves the schedule on.** A failed run renews the lease, counts a failed slot, and
  is retried an hour later. Briefs that failed are retried on their own, hourly, up to three tries.
  A run refused for Claude's usage limit is not counted against those tries.

Each computer checks the schedule every ten minutes, and syncs the repository for it only when
something is due, so the lease costs nothing the rest of the day.

## The local model

A local model drafts replies while offline, while Claude is paused, or when you press **Draft
locally**. It runs in llama.cpp's `llama-server`, bundled with the app, on whatever each computer
has. It is off on each computer until **Set up offline drafting** is pressed, in Setup or in the tray
icon's **Local model** menu: that downloads Gemma 4 26B (14.4 GB, each computer keeps its own copy)
and turns it on. It uses the GPU only when the card's own memory holds the whole model, and the CPU
otherwise; **Run on the GPU** in that menu changes it:

| Computer | Where the model runs |
| --- | --- |
| Surface Laptop 7 | The CPU, which tested faster than the Adreno GPU (llama.cpp's OpenCL build) |
| pillar | The RTX 4060 Ti, through Vulkan |
| SpeedyGonzales | The CPU, or the Radeon 890M through Vulkan if **Run on the GPU** is ticked |
| skiddaw, blencathra | The CPU, if turned on. Off by default, since both are always online |

The first test, on blencathra, favored Gemma 4 26B for the quality of its drafts. The Surface test
(December 7, 2026) confirmed it: on the Surface's CPU, 26B starts writing in about 3 seconds and
finishes a draft in about 6, faster than on its GPU. Gemma 4 26B on the CPU is the Surface's model.
Details in [design.md](design.md#ai-help-claude-online-a-local-model-offline-or-over-the-limit).
