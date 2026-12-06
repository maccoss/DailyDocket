# DailyDocket v26.4.1

Accept, Maybe and Decline go at once and no longer fail on long event ids, and a to-do changed on
two computers is merged instead of set aside.

## Bug Fixes

- **Schedule: responses no longer fail on long event ids.** Accepting, declining or marking Maybe
  on some invitations (often ones sent from Outlook, whose event ids are about 200 characters)
  failed with "the send was refused before it reached Gmail or Slack". The send guard now sends
  exactly the response you chose, whatever Claude typed, still only once. A response that failed
  this way goes out with **Send again** (`src/DailyDocket.Hook/SendGuard.cs`).

- **To do: changes made on two computers are merged.** A to-do changed on two computers before
  they synced put up "changed on two computers at once" and set one version aside. Now the changes
  are merged: a move on one computer and Done on the other both survive; when both changed the
  same thing, the later edit wins; notes changed on both keep both texts, the other under
  "(Also written on ...)". A conversation marked Handled on both keeps the later mark. Only a file
  that cannot be read (a hand-edited config, say) is still set aside, and this computer's version
  is saved on the set-aside branch before anything is replaced
  (`src/DailyDocket.Core/Todos/RepositoryMerge.cs`, `src/DailyDocket.Core/Sync/DataSync.cs`).

## Performance

- **Schedule: Accept, Maybe and Decline go at once.** There is no longer a one-minute undo wait,
  and a response no longer queues behind a reply that is being sent; it goes out as soon as one
  Claude run finishes. Email and Slack replies still wait out the undo window
  (`src/DailyDocket.Core/Outbox/OutboxWorker.cs`).
