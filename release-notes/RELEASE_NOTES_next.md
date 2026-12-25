# DailyDocket vNEXT Release Notes

Working draft for the next release. Append entries in the same commit as each user-visible change;
rename to `RELEASE_NOTES_v{version}.md` at release time. See `README.md` here: past tense, user
impact first, empty headings deleted at release.

## New Features

- Added an Android app with a home screen widget for the to-do list and meeting briefs. It reads
  and changes the same files in the data repository as the desktop app, through GitHub with a
  fine-grained token that reaches only that repository, and keeps working offline. Tasks can be
  added, edited, ticked off (also from the widget), reordered by dragging and removed; briefs for
  the coming week are read-only. When the same task was changed on the phone and on a computer, the
  later change is kept and the app says which.
- Offline drafting could be set up with one button: **Set up offline drafting**, in Setup and in the
  tray icon's **Local model** menu, downloaded the recommended model (Gemma 4 26B, 14.4 GB), checked
  it and turned it on. The status bar showed the progress, and the download could be paused and
  resumed where it stopped. Finding and choosing a model file by hand was no longer needed, though
  another file can still be chosen.

## Bug Fixes

## Performance

## Breaking Changes
