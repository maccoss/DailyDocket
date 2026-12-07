# DailyDocket vNEXT Release Notes

Working draft for the next release. Append entries in the same commit as each user-visible change;
rename to `RELEASE_NOTES_v{version}.md` at release time. See `README.md` here: past tense, user
impact first, empty headings deleted at release.

## New Features

## Bug Fixes

- **The local cache no longer grows to gigabytes.** Every re-read of a thread was kept for two
  weeks, which grew one computer's cache to 2 GB. Now only the newest read of each thread is kept,
  and the space is given back to the disk. The first sync after updating shrinks an existing cache
  once.
- **A cache that cannot be opened is no longer left on the disk.** When DailyDocket has to rebuild
  its cache (for example after its key was lost), the old file is now deleted once your unsent
  replies are safely back from the outbox's backup, rather than kept with its copy of your mail.
- **A passing Windows Credential Manager error no longer forces a rebuild.** DailyDocket now stops
  with a message instead of replacing the cache's key, so restarting keeps the cache.

## Performance

## Breaking Changes
