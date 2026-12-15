# DailyDocket vNEXT Release Notes

Working draft for the next release. Append entries in the same commit as each user-visible change;
rename to `RELEASE_NOTES_v{version}.md` at release time. See `README.md` here: past tense, user
impact first, empty headings deleted at release.

## New Features

- Replies could be drafted by a local model on the computer itself, with no connection or Claude
  usage. **Draft** (formerly Draft with Claude) still asks Claude, and uses the local model when the
  computer is offline or Claude is over its usage limit; **Draft locally** uses it any time. The
  note under the reply box says which one wrote the draft. To turn it on, download a model file
  (Gemma 4 26B is the recommended one) and choose it from the tray icon's **Local model** menu,
  where **Run on the GPU** is also set. The installer now includes llama.cpp's `llama-server`,
  which runs the model; it starts with the first local draft and stops 15 minutes after the last.
- Threads that need a reply could carry a Gmail label, so they stood out in Gmail too. Set
  `mail.needReplyLabel` in `docket.yaml` to the label's id; after each sync the app added it to
  every thread the Email tab showed as needing a reply, and took it off at the next sync once you
  replied, pressed Handled, or the thread no longer needed a reply. Threads stayed in the inbox,
  and a label you added by hand was left alone. Only one of your own labels was accepted (not
  INBOX or another Gmail system label), changing or clearing the setting took the old label off,
  and a change Gmail kept refusing was tried less and less often, up to once a day.

## Bug Fixes

## Performance

## Breaking Changes
