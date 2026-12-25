# What DailyDocket does

DailyDocket puts one person's day on one screen: the week's schedule, the to-do list, the email
that needs a reply, and the Slack conversations that need a reply. It keeps a local copy of all of
it, so reading and writing work with no network, and nothing is sent until its owner presses
**Send** (or Accept, Maybe or Decline).

It replaced a dashboard artifact in claude.ai that did the same job in a browser. The rules that
artifact learned (what counts as "owed a reply", which mail is never worth showing) were carried
over as tested C# code.

## The four tabs

| Tab | Shows | What you can do |
| --- | --- | --- |
| **Schedule** | The week across the work, home, lab and department calendars; clashes flagged on primary events; a meeting brief under each event that has one | Accept, Maybe, Decline; **Prep now** for a brief; open the event in Calendar |
| **To do** | Open tasks in your dragged order or by date, with tag filters and due labels (today, tomorrow, 3d late) | Add, edit, mark done, drag to reorder, recolor a tag |
| **Email** | Threads where something arrived since your last reply, with Claude's one-line reason; unsent Gmail drafts first; the selected thread in full beside the list | **Reply** or **Reply all** in the app, **Draft** (Claude, or the local model when Claude cannot help), **Draft locally**, **Save to Gmail drafts**, **To do** (capture a task), **Handled** |
| **Slack** | DMs and mentions waiting on you, one row per conversation; the selected conversation beside the list | **Reply** (opens the conversation in the Slack app), **To do**, **Handled** |

The status line at the bottom always says whether the app is online (or "Claude paused" over the
usage limit, or "Syncing"), when each source last synced, and what is waiting in the outbox. A
banner above the tabs explains anything that needs attention, in words that say what to do.

Minimizing hides the window to the tray, where it keeps syncing. A notification appears when a send
is held or fails (or, by choice from the tray menu, for every new item, or never).

## A day with DailyDocket

- **Every 15 minutes** (and on **Refresh**) the app pulls what changed from Calendar, Gmail and
  Slack, then has Claude judge each new or changed conversation: does it need a reply from you?
- **You read** in the app. The thread or Slack conversation comes from the local copy, so it opens
  instantly and works on a plane.
- **You reply** in the app. The reply goes to the outbox. After a 60-second undo window, the app
  checks the conversation once more (if someone wrote in the meantime, the reply is **Held** for a
  look) and then sends exactly what you wrote.
- **You press Handled** on something that needs no reply. It leaves the list on every computer, and
  the thread is marked read in Gmail. It comes back if someone writes again.
- **In Gmail**, if `docket.yaml` names a label (`mail.needReplyLabel`), every thread you owe a
  reply carries it, and it comes off at the next sync once you reply or press Handled. The thread
  stays in the inbox. Clearing the setting takes the label off again.
- **Overnight**, one computer searches 90 days of older mail for anything still owed and writes a
  short brief for each meeting in the next two working days. Every computer shows the briefs.

## What works offline

Everything you do works offline; only fetching and sending wait for a connection.

| Works offline | Waits for a connection |
| --- | --- |
| Reading every tab, from the local copy | New mail, events and Slack messages |
| Writing replies (they wait in the outbox) | Sending them |
| **Draft** and **Draft locally**, once a local model is set up | |
| Accept, Maybe and Decline (they wait in the outbox) | Sending the response |
| To-dos and Handled marks (saved in git locally) | Sharing them with your other computers |
| | Claude's drafts, meeting briefs, triage |

When the connection returns, the outbox sends in order and git pushes what changed. Nothing is
lost if the lid closes mid-send: an item interrupted while sending is held for you to check rather
than sent twice.

## What needs Claude, and what happens without it

Claude Code is the only path to Gmail, Calendar and Slack (see [architecture.md](architecture.md)),
so every fetch and every send is a short Claude run. That choice avoided registering a Google
Cloud app and a Slack app with the university, at the cost that sends depend on Claude being
available.

**When Claude's usage limit is reached**, DailyDocket pauses rather than failing. One banner says
which limit (five-hour or weekly) and when Claude will be back; syncing and meeting briefs wait,
and **Draft** uses the local model if one is set up; anything sent stays queued in the outbox. At the reset it all resumes by itself,
with a sync at that moment.

**The local model** (llama.cpp's `llama-server` with Gemma 4 26B, running on the computer itself;
on the Surface, on its CPU) drafts replies offline or while Claude is paused, and whenever you
press **Draft locally**. It is off until you press **Set up offline drafting** in **Setup**, which
downloads the model once (14.4 GB) while you keep working; the download can be paused and resumes
where it stopped. The tray icon's **Local model** menu has the same button, and lets you choose
another model file. It cannot read new mail or send: it writes only from what the app already has. The
design is in
[design.md](design.md#ai-help-claude-online-a-local-model-offline-or-over-the-limit).

## Setup and updates

On first start, **Setup** walks through what the computer needs, one button per step: install
Claude Code and sign in to it, install Git, sign in to GitHub, and download the data repository.
Sign-ins open the browser; the app never handles a password. Setup stays available beside
**Refresh**.

Updates come from this repository's GitHub Releases. The app checks at startup and every four
hours, downloads in the background, and shows a bar with **Restart**. It never restarts by itself.
