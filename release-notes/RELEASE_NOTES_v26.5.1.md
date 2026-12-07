# DailyDocket v26.5.1

The local cache stays small instead of growing to gigabytes, and a cache that cannot be opened is
cleaned up safely.

## Bug Fixes

- **The local cache no longer grows to gigabytes.** Every re-read of a thread was kept for two
  weeks, which grew one computer's cache to 2 GB. Now only the newest read of each thread is kept,
  and the space is given back to the disk. The first sync after updating shrinks an existing cache
  once, which takes about a minute and a half on a 2 GB cache; DailyDocket keeps working meanwhile
  (`src/DailyDocket.Data/Store.cs`, `src/DailyDocket.Data/DocketDatabase.cs`).
- **A cache that cannot be opened is no longer left on the disk.** When DailyDocket has to rebuild
  its cache (for example after its key was lost), the old file is now deleted once your unsent
  replies are safely back from the outbox's backup, rather than kept with its copy of your mail.
  If the backup is missing or cannot be read, the old file is kept and the log says where
  (`src/DailyDocket.Data/OutboxStore.cs`).
- **A passing Windows Credential Manager error no longer forces a rebuild.** DailyDocket now stops
  with a message instead of replacing the cache's key, so restarting keeps the cache
  (`src/DailyDocket.Data/DatabaseKey.cs`).
