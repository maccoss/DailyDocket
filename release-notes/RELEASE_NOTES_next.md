# DailyDocket vNEXT Release Notes

Working draft for the next release. Append entries in the same commit as each user-visible change;
rename to `RELEASE_NOTES_v{version}.md` at release time. See `README.md` here: past tense, user
impact first, empty headings deleted at release.

## New Features

- When Claude's usage limit was reached, DailyDocket paused instead of failing at every sync. One
  banner said which limit (five-hour or weekly) and when Claude would be back, and the status line
  showed "Claude paused". Syncing, meeting briefs and Draft with Claude waited, and anything sent
  stayed in the outbox rather than being held as unconfirmed. It all resumed by itself when the
  limit reset, with a sync at that moment.

## Bug Fixes

## Performance

## Breaking Changes
