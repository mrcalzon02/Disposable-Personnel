# Viewer databases

The portable mod stores viewer data under the current OS user's local application data directory. Loading, rolling back, copying or deleting a Quasimorph campaign does not move the roster or reset participation choices. The same broadcaster and mod profile use the same directory across campaigns. A different broadcaster or mod profile gets a separate directory.

```
DisposablePersonnel/databases/<scope>/
    personnel.sqlite3
    operations.sqlite3
    analytics.sqlite3
```

The three files open independently on first use. The scope directory name is a SHA-256 hash of the length-prefixed broadcaster and mod-profile IDs. Each database also checks its kind, scope and format when opened. The OS user account controls access to these local files.

| File | Stored data | Identity used |
| --- | --- | --- |
| `personnel.sqlite3` | Roster, aliases, recruitment roles, participation restrictions, preference revisions and receipts, verified mission career totals | Viewer ID within broadcaster and mod profile |
| `operations.sqlite3` | Deployment and outcome receipts, issued supply lots and verified moves, intervention requests, offline turn checkpoints | Save lineage and native mission ID, plus a receipt or lot ID where applicable |
| `analytics.sqlite3` | Mission outcomes grouped by stream session, measured kill and turn counts, opaque replay receipts | Session and receipt identifiers |

The roster is authoritative for names and participation. A deployment holds the viewer and role IDs needed to identify its operative. Careers retain credit when a native save disappears. Analytics counts verified mission activity for results attributed to a stream session. It does not ingest speech, chat history or viewer aliases. Twitch credentials continue to use the credential vault.

## Opening the stores

`TwitchPersonnelService.ForProfile(api, profileId, roles, policy, moderate)` resolves the account after Twitch authorization. For offline work, resolve `PersonnelDatabaseFiles.ForProfile(channelId, profileId)` with a stable local scope. Pass the result to `PersonnelImportJob.StartForProfile` for finite imports or `RegistryCoordinator.StartForProfile` for continuous registration. Both open and write on their existing background workers. Poll the import status for phase, progress and pending counts. One roster writer owns the scope at a time. The empty `.owner` file can remain after shutdown.

The host can open the corresponding operations, careers and analytics stores from the same file set. Record verified assignments and results in operations. On a persistence worker, call `careers.Project(operations, limit)` and `analytics.Project(operations, limit)` to process bounded pages, including after a restart. Each destination commits its own receipts and cursor together. Replaying the same mission preserves the original credit. Conflicting verified results stop the affected page for reconciliation. A missing kill or survival observation stays distinct from a measured zero. If the operations database itself is restored from an older backup, existing career and session credit survives. Recreated matching receipts are deduplicated.

## Upgrading an existing roster

A host using the v0.19 `ForProfile` overload can keep its existing journal-path callback. That path supplies the old roster for import. An offline host can pass the same path as `legacyJournalPath` on its first import or registry start. The importer validates the old scope and checksums and commits the roster, roles, pre-registration restrictions, revisions and receipts together. It reads the source without rewriting it. A structurally incomplete final frame is excluded and its byte count is retained.

A missing legacy file allows a new roster to start. An empty SQLite registry can import an old journal later. If a previously unimported journal and the new registry both contain history, the worker reports an open failure and preserves both histories for reconciliation. The explicit `PersonnelJournal.Open` and path-based worker APIs remain available to legacy journal callers.

For a consistent backup, stop the mod, then copy the whole scope directory. A campaign backup on its own contains the native game state. This storage layer does not execute native interventions or move game inventory. Hosted fixtures cover the portable database and provider paths. In-game presentation is a separate integration step.

Personnel writers request SQLite WAL mode after scope verification and use synchronous=FULL, so concurrent HR reads need not hold a rollback-journal writer lock. A supported durable rollback mode is retained if WAL is unavailable. Backups still require the stopped profile's whole database directory. Do not copy only a live main database file. Portable test output records import wall-clock duration and peak pending count; this is not native frame profiling.
