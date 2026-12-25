# DailyDocket v26.8.0

The local model was removed, so replies are drafted only by Claude.

## Breaking Changes

- Removed the local model that drafted replies offline or over Claude's usage limit, because its
  drafts were not good enough: **Draft locally**, **Set up offline drafting** and the tray icon's
  **Local model** menu are gone, and **Draft** is **Draft with Claude** again. While Claude is not
  available, write the reply yourself; it waits in the outbox as before. The installer no longer
  includes llama.cpp's `llama-server`.
- A model downloaded for it is not deleted. To free its 14.4 GB, delete the folder
  `%LOCALAPPDATA%\DailyDocket\models`, or the model file you chose yourself.
