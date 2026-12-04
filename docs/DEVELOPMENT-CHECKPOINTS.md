# Disposable Personnel development checkpoints

Start from the installed build that opened Quasimorph and the offline roster released on `main`. Use the [acceptance checklist](ACCEPTANCE.md) for release evidence and the [implementation blueprint](IMPLEMENTATION.md) for the full feature scope.

| Checkpoint | Deliverable | Evidence required to advance |
|---|---|---|
| 1. Twitch connection and roster | Package the existing provider, open authorization in a private browser from Options or MCM, and start one broadcaster-scoped registry. Give the operator independent controls for recruiting, suspending, and disconnecting. | Simulated authorization and chat reach the real SQLite registry. Recruitment stays off until enabled, retirement survives restart, and no codes appear in the UI or logs. Repeat once with a developer-registered public app and an authorized test channel in the installed game. |
| 2. Deployment identity and HUD | Detect the fresh mission boundary, assign one eligible viewer, and bind that name to a mod-owned operative label. Store an opaque deployment identity tied to the native save lineage. | One new mission creates one assignment. Floor changes, a save reload, and a process restart retain the same viewer. The next fresh mission can draw a new viewer. Unsupported builds use the native name. |
| 3. Visible chat and offline ambience | Route recent moderated speech for the active viewer through camera and fog visibility. Add the optional local ambience file for disconnected play. | Camera pan, zoom, fog, pausing, death, and floor transitions clear or hide speech correctly. An unrelated viewer and offscreen messages produce no bubble or stored dialogue. Local ambience uses its own source and controls. |
| 4. Mission results and HR | Capture verified extraction, death, and abandonment around native teardown, then project the durable result into the viewer's HR record. | Repeated callbacks and save reloads cannot double-count. Confirm a living extraction, death, abort, post-result restart, and a floor transition with no terminal result. |
| 5. Streamlabs and reward settlement | Feed one local read-only Streamlabs browser source from verified game state. Add Channel Points for eligible accounts after assignment works. | Actual Streamlabs preview and recording agree with the roster and mission state. One authorized test redemption is fulfilled only after a verified assignment. Duplicates, cancellation, reconnect, and unsupported channels follow the acceptance checklist. |
| 6. Workshop qualification | Package the selected core features and qualify stable and beta, update and recovery, MCM, and ordinary disconnected gameplay. | Fresh Workshop subscription loads the intended revision, headed checks exercise enabled features, and release and Workshop artifacts match the tested commit. |

Checkpoint 1 is the first implementation increment. The native test package defaults to the project's supplied **public application ID**, with `--twitch-client-id` as a developer override. `--offline-only` deliberately disables Twitch. Missing or malformed default configuration fails packaging instead of silently shipping a disabled connection panel. Authentication starts only on an explicit Sign in or Resume saved pairing action; saved-only resume never opens a browser or starts device authorization. Recruiting starts off and can be enabled after the operator has announced recruitment and the `!retire` opt-out. This increment admits crew records. It has no operative name or speech adapter yet.

The integration work, native controls, provider fixtures, and native mission discovery can proceed independently. Live account acceptance follows integration and uses an authorized channel. Keep the native references and compiled package tied to one revision when reporting evidence.

## Native mission discovery started

The sibling Quasimorph reference assembly (`768a6b663289e9a0f2d5edc3be73e15abf1f260cf39aaffcbaeb6831f38b9314`) exposes the following candidate boundaries. The installed game has reported a different assembly hash. Check the installed signatures and behavior before patching or enabling mission features.

- **Assignment.** `SpaceGameMode.StartMission(SpaceModeFinishedData, Mission, bool)` supplies fresh raid intent. `DungeonStarted` confirms initialization. A regenerated floor and a deserialized floor both belong to an existing deployment. Station, save slot, and floor identifiers alone cannot establish a deployment or a save lineage.
- **Alias.** `DungeonUI.Hud` exposes the HUD. Start with a mod-owned label. Inspect preparation and debrief separately because they render mercenary profile and agent fields through different code paths.
- **Speech.** Check the one bound actor's life and active view, `Creature.IsSeenByPlayer`, and the actual dungeon camera's bounds. Publish visibility changes to the existing speech router. Headed proof must distinguish real camera visibility from the fog flag and from visibility reported by other cameras.
- **Results.** `DungeonGameMode.FinishGame` can revise the outcome. Capture the final dungeon event before state teardown and verify the native transition and `MissionSystem.ProcessFinishedDungeonData`. Explicit abort can appear as a death-type reason. Confirm outcome and departure context together before writing a receipt.

## Assignment persistence and game validation

The operations database resolves a deployment by its verified save-lineage and raid identifiers. Only a fresh entry may select a viewer. It stores the selected viewer and display name with one assignment receipt, or stores the decision to keep the base game name. Floor changes and reloads use the saved decision. A renamed viewer keeps the assignment's display name on that deployment. On lookup the assignment worker checks current tactical participation, so a viewer who opts out keeps their historical receipt and the resolver withholds their name. Candidate selection uses the matching clone-role index in the committed roster.

The reference slot metadata saves played ticks and a last-save date. Its global serializer loads a fixed list of game components. A raid object can be correlated in memory during a live session, and a complete save fingerprint could identify one exact saved revision. Reload across a game restart still needs a trustworthy link from that revision to a raid and campaign. An unknown, copied, or overwritten slot cannot establish that link by its slot number alone. The current native observation work leaves Quasimorph's names and saves as they are while collecting lifecycle evidence.

Generate a signature report for the installed assembly with the metadata probe. It reads the assembly file and can run off the game machine when given the matching reference.

```sh
dotnet run --project tools/NativeOptionsProbe/NativeOptionsProbe.csproj -- --mission "/path/to/Quasimorph_Data/Managed/Assembly-CSharp.dll"
```

For the installed-game pass, set `DISPOSABLE_PERSONNEL_MISSION_PROBE=1` on the game process to capture sanitized route labels. Capture a fresh launch, a new floor, a visited floor, loading a save, returning to the main menu, restarting, and overwriting a save slot. Check that later observations cannot turn an unknown or resumed raid into a fresh assignment. Record the tested assembly hash along with the observed route. Enable native alias binding only after the link survives those cases.

## Exact save revision recovery

The persistence layer can now fingerprint the logical sections of an independently verified, complete native save. The fingerprint depends on the section names and contents. File paths, filesystem timestamps, and input order do not affect it. Hashing streams on a worker keeps save I/O off the game thread.

The operations database can attach multiple exact saved revisions to one verified raid. Loading one of those revisions can restore its active assignment without running selection again. If the same fingerprint is observed against two different raid identities, it becomes permanently ambiguous. Unknown, modified, or ambiguous revisions return no alias. Recovery also checks the clone role and current viewer consent.

The native adapter still needs installed-game evidence that it can capture all sections from a completed save and the exact sections consumed on load. The older reference uses a binary metadata section. One installed build uses a text header and different file-method signatures. A metadata fallback can mix manual and autosave sections, and the save routine can return after an I/O failure. The installed build can also autosave before `DungeonStarted`, so that callback alone cannot establish the identity of the earlier revision. The opt-in trace reports the observed section types as manual or autosave and records write exceptions. It omits filenames, slot IDs, and save contents. The game's normal save data and names stay under native control until binding is verified.

With both `DISPOSABLE_PERSONNEL_MISSION_PROBE=1` and `DISPOSABLE_PERSONNEL_SAVE_CAPTURE=1`, the trace can collect one active body, one header or legacy metadata section, and one session in the audited save order. Loads observe these in reverse order. The trace caps retained payloads at 8 MiB and hashes one attempt at a time on a worker. Mixed slots, a save family different from the manager request, duplicate or missing sections, failed native reads or writes, and load fallback prevent a candidate. The trace reports whether the observed load matches the last observed save attempt for the same slot and save family in that process. It omits the payload and fingerprint.

These candidates describe the observed active sections. Text sections are represented as UTF-8 from the native string calls. They cannot establish a complete native revision, particularly when previously visited floor bodies were outside the observed operation. The native probe does not write candidate bindings. The portable fixture explicitly confirms the test revision, writes its binding through `RecordVerifiedSaveRevisionAsync`, and checks recovery through `ResumeFromSaveRevisionAsync`.

Core30 compiled `5c4ba49` against installed Quasimorph stable build `25651594` and produced a five-assembly package and ABI report. That workflow performs compilation only. For the headed pass, use a disposable campaign and capture a manual save and reload, an autosave and reload, an autosave fallback, and a return to a previously visited floor.

`tools/verify_native_save_trace.py` converts local probe logs into a report of observed routes and missing evidence. Give it the tested commit and installed assembly SHA-256. Supply separate trace windows for the new floor, visited floor, fallback and process-restart scenarios so the report can distinguish their observations. It emits only recognized event counts and check outcomes. Save the report alongside headed artifacts and the runner cleanup receipt.

The installed stable code audit identified a candidate for durable raid identity. A confirmed new raid can allocate an opaque raid ID after successful player creation and before the first autosave. Mirror that ID and the campaign lineage ID in the global session and active dungeon body. Require both markers on a successful load and recheck the actual spawned mercenary and supported clone role before presenting a mod-owned label. An interrupted save can pair a session and body from different raids, so one marker alone is insufficient. This adapter and its installed-game acceptance remain open.

## Personnel career and local dialogue

Open **Personnel registry**, then **Career** on a roster row to see verified outcomes and confirmed statistics. Selecting a row projects any committed operations receipts into the personnel database on a worker. A projection interrupted after an operations commit resumes from its persisted cursor. The terminal receipt service ignores floors and resume and requires a verified outcome for an assigned raid. The native result adapter remains open.

Open **Ambience** to load and preview local dialogue using a synthetic speaker. The preview runs on a worker and preserves the last valid catalogue on a bad edit. Rendering dialogue on actual visible actors remains part of the native speech checkpoint.

The walkable Personnel Deck, stock-backed supply calls and recall, and additional audience events have separate acceptance gates. The logistics gate applies before enabling any supply intervention. Streamlabs loyalty and the hosted Twitch viewer panel remain optional extensions.

## Paired broadcaster HR browser

The Twitch Connections panel now opens the committed broadcaster-scoped SQLite roster with **Browse Twitch personnel** after the registry and chat connection are ready. It reuses the existing bounded search, paging, eligibility filters, and career view, with the verified account in the heading. Offline import remains independent. Suspend, unpair, and loss of the active registry invalidate the browser and discard pending dossier presentation; resuming creates a new scoped browser. The portable panel fixture exercises recruitment, live roster updates, career selection, suspend, resume, and unpair against a temporary database. Installed-game interaction and authorized Twitch acceptance are still required. This increment does not bind native mission names or results.

## Pairing-capable package and saved-grant resume

The compile-only runner previously reported `twitch_client_configured: false` even on a successful native build. The package builder now defaults to the project public application ID, validates it, and requires explicit offline-only packaging to omit it. The native connection panel also has a saved-only resume action. Portable fixtures cover both a missing saved grant (no HTTP or browser) and successful refresh into the verified broadcaster registry with recruitment disabled. A real broadcaster authorization and native headed interaction remain separate acceptance gates.

## Dual marker entry and native result observation

`RaidIdentityMarker` defines a versioned, opaque campaign/raid token with strict canonical encoding. The assignment and terminal-result services now have marker-pair entry points: missing, malformed or mismatched markers cannot select or finalize a viewer. Resume never draws an unknown assignment. The portable fixture checks mixed lineages/raids, missing markers, fresh assignment, reload, floor transition, terminal replay and receipt counts. Native adapters must read the session and active body independently; passing the same arbitrary string twice is not native verification. Actual allocation and serialization into native sections remain gated on installed-game evidence.

The opt-in mission probe now observes `DungeonGameMode.FinishGame`, the state machine's `DungeonFinished` dispatch, and the exact installed stable ABI for `MissionSystem.ProcessFinishedDungeonData`. The latter logs a separate processed event only when the original method completes. Only fixed stage labels and native enum names are recorded, not identities or save contents. `LoadGame` fallback no longer qualifies as a resumed dungeon route. Use headed fixtures to correlate extraction, death, explicit abort, floor changes and load fallback; do not infer terminal outcomes from a finish reason alone. No native receipt writer or save modification is enabled by this increment.
