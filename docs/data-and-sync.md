# Data and sync

DailyDocket keeps three kinds of data, each where it belongs:

| Data | Lives in | Shared between computers? | If it is lost |
| --- | --- | --- | --- |
| Mail, events, Slack messages, verdicts | The local cache on each computer | No; each computer pulls its own | Rebuilt by the next full pull |
| Replies waiting to go (the outbox) | The local cache, mirrored to `outbox.json` | No; each computer sends its own | Recovered from `outbox.json` |
| To-dos, Handled marks, shared verdicts, meeting briefs, the nightly lease, configuration | The data repository (git) | Yes, through GitHub | On GitHub and on every other computer |

Gmail, Google Calendar and Slack stay the single source of truth for messages and events. The app
never tries to be a second mailbox: its cache can be deleted at any time.

## On each computer

Everything is under `%LOCALAPPDATA%\DailyDocket` (or the folder in `DAILYDOCKET_DATA`, for a
development copy):

| Path | What it is |
| --- | --- |
| `docket.db` | The local cache: SQLite, encrypted with SQLCipher. The key is in Windows Credential Manager on that computer. A file the key cannot open is moved aside (with its `-wal` and `-shm` files) to `docket.db.unreadable-<time>`, and a new cache is filled by the next pull. The moved-aside copy is deleted as soon as the outbox has come back from `outbox.json`, since nothing else in it is irreplaceable. If `outbox.json` is missing or cannot be read, the copy is kept and the log says where; delete it yourself once nothing is missing from the outbox, since it still holds mail. A new key is made only when Credential Manager says there is none; any other error reading the key stops DailyDocket with a message instead |
| `outbox.json` | Every unsent outbox item, rewritten on each change, encrypted with DPAPI for the Windows account. It survives losing the database |
| `settings.json` | This computer's settings: models, sync interval, undo window, list order, notifications, beta updates |
| `repo\` | The clone of the data repository |
| `runs\` | One folder per Claude run: its captures, its settings and, for a send, its claim. Folders more than two hours old are removed when the next run starts, so the last runs' captures can stay longer if the app is closed or Claude is paused |
| `logs\` | One log file a day. No message bodies at the normal level |

Inside the cache, raw captures (the connector results exactly as returned) are kept for 14 days,
so a parser fix can be replayed over real data without pulling again. Thread reads and the drafts
list are the exception: each replaces what the one before it stored, so only the newest of each
(and any that failed to parse) is kept. Threads are reread every 10 to 30 minutes, and keeping
every read once grew a cache to 2 GB in two weeks. Searches and calendar lists are all kept, since
a later search can leave out a message only an earlier one holds. The purge runs after each sync
and gives the freed space back to the disk.

## The data repository

A private GitHub repository (`maccoss/DailyDocket-Data` for the owner; Setup can point at another),
separate from this public code repository. One file per item, so two computers editing different
things never conflict:

```text
todos/<id>.md                         one task: YAML front matter and notes
handled/email/<threadId>.yaml         a conversation marked Handled, up to the message it covers
handled/slack/<channel>~<threadTs>.yaml
verdicts/email/<threadId>.yaml        Claude's needs-a-reply verdict, for the newest message it read
verdicts/slack/<channel>~<threadTs>.yaml
briefs/<date>/<eventId>.md            a meeting brief, written by the nightly computer
state/lease.yaml                      which computer runs the nightly jobs, and when they are next due
labels/need-reply/<threadId>.yaml     a thread the app put the need-reply label on in Gmail, and which label (mail.needReplyLabel)
config/docket.yaml                    the owner's addresses, calendars, Slack id, nightly settings
config/replies/*.md                   reply guides that Draft follows for matching email (Claude and the local model)
```

A task file looks like this:

```markdown
---
title: Send the collaborator the revised target list
due: 2026-12-09
tags: [project-a]
rank: 1
done: false
created: 2026-12-04T15:10:00-08:00
updated: 2026-12-05T09:00:00-08:00
updatedOn: pillar
---
Notes typed by hand.
```

**What never goes in git:** message bodies. Files carry ids, subjects and what the owner typed.
Two exceptions: a meeting brief is a short summary written for the owner, and a task's notes may
keep a line Claude suggested when the task was captured from a message. The repository is private
for that reason.

## How computers stay in step

`DataSync` keeps the clone in step with GitHub, and git does the work offline: each computer
commits locally and pushes when it can.

1. **A change is written to its file at once,** so nothing is lost if the app closes. Four seconds
   after the last edit it is committed, then pulled and pushed, so a burst of edits is one commit.
2. **The repository also syncs** at startup, on **Refresh**, and when a nightly job is due. The
   15-minute connector pulls do not sync git by themselves; another computer's edits arrive with
   the next of these, or with this computer's own next change.
3. **Rebase, never merge:** the computer fetches, replays its own commits on top of GitHub's, and
   pushes. Nothing is ever force-pushed.
4. **Offline,** the commit waits and goes with the next sync.

### When two computers changed the same file

Each file is settled on its own, during the rebase:

- **A task changed on both** is merged field by field. A field changed on one side keeps that
  change; a field changed differently on both takes the later edit; notes changed on both keep both
  texts, the other under "(Also written on <computer>:)". Done and the time it was done move
  together.
- **A task deleted on one side and edited on the other** keeps the edit. Deleting it again costs a
  click; losing an edit cannot be undone.
- **A conversation marked Handled on both** keeps the later mark.
- **Files the app writes by itself** (verdicts, briefs, the lease) take the copy already on GitHub:
  the first judgment stands, and the loser of a lease race sees the winner's claim.
- **Anything else** (a hand-edited config both sides changed, or a file no rule can read) takes
  GitHub's copy, and this computer's whole version goes to a local `set-aside/<computer>-<time>`
  branch. A banner says so, and names the branch.

## Verdicts: judged once, shown everywhere

Triage writes each verdict to the local cache and to `verdicts/` in the repository. Before each
sync's triage, every computer reads the repository's verdicts into its cache, so a conversation
judged on one computer is not judged again on another. A verdict for an older message never
replaces one for a newer message, and the first judgment of a message stands.

## Settings that matter for sync

| Setting (`settings.json`) | Default | Effect |
| --- | --- | --- |
| `PullIntervalMinutes` | 15 | How often each computer pulls (at least 5) |
| `UndoWindowSeconds` | 60 | How long a reply waits in the outbox before it is sent |
| `PullModel` | haiku | The model for pulls and sends |
| `JudgmentModel` | sonnet | The model for triage, drafting and meeting briefs |
| `MarkReadInGmail` | true | Mark a thread read in Gmail when it is Handled or answered |
| `BetaUpdates` | false | Take beta releases on this computer before the others |
