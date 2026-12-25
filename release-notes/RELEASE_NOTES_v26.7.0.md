# DailyDocket v26.7.0

Offline drafting could be set up with one button, and an Android app showed the to-do list and
meeting briefs on a phone.

## New Features

- Added an Android app with a home screen widget for the to-do list and meeting briefs. It reads
  and changes the same files in the data repository as the desktop app, through GitHub with a
  fine-grained token that reaches only that repository, and keeps working offline. Tasks can be
  added, edited, ticked off (also from the widget), reordered by dragging and removed; briefs for
  the coming week are read-only. When the same task was changed on the phone and on a computer, the
  later change is kept and the app says which. The app is built from `android/`; it is not part of
  this download.
- Offline drafting could be set up with one button: **Set up offline drafting**, in Setup and in the
  tray icon's **Local model** menu, downloaded the recommended model (Gemma 4 26B, 14.4 GB), checked
  it and turned it on. The status bar showed the progress, and the download could be paused and
  resumed where it stopped. It needs about 24 GB of memory, and used the GPU only when the graphics
  card's own memory held the whole model; **Run on the GPU** in the same menu changes that. Finding
  and choosing a model file by hand was no longer needed, though another file can still be chosen.
