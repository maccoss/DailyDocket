# DailyDocket vNEXT Release Notes

Working draft for the next release. Append entries in the same commit as each user-visible change;
rename to `RELEASE_NOTES_v{version}.md` at release time. See `README.md` here: past tense, user
impact first, empty headings deleted at release.

## New Features

## Bug Fixes

- Accepting, declining or marking Maybe on an event no longer fails with "the send was refused
  before it reached Gmail or Slack" for invitations with very long event ids (often ones sent from
  Outlook). The send guard now sends exactly what you chose, whatever Claude typed, still only once.
  A response that failed this way can be sent with Send again.
- A to-do changed on two computers before they synced is now merged instead of setting one
  computer's version aside with an error. Changes to different parts (a move on one, Done on the
  other) both survive; when both changed the same part, the later edit wins, and notes keep both
  texts. Conversations marked Handled on both computers keep the later mark.

## Performance

- Accept, Maybe and Decline on the Schedule go at once, with no one-minute undo wait and without
  queuing behind a reply that is being sent. Only email and Slack replies wait out the undo window.

## Breaking Changes
