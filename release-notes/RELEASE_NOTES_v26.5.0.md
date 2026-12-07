# DailyDocket v26.5.0

When Claude's usage limit is reached, DailyDocket pauses and says when Claude will be back, instead
of failing at every sync.

## New Features

- **Claude's usage limit: a pause, not a string of failures.** When Claude's usage limit was
  reached, DailyDocket paused instead of failing at every sync. One banner said which limit
  (five-hour or weekly) and when Claude would be back, and the status line showed "Claude paused".
  Syncing, meeting briefs and **Draft with Claude** waited, and anything sent (replies, Accept,
  Maybe and Decline) stayed in the outbox rather than being held as unconfirmed. It all resumed by
  itself when the limit reset, with a sync at that moment. Everything already in the app kept
  working meanwhile (`src/DailyDocket.Core/Jobs/UsageLimit.cs`).
