# Disposable Personnel — implementation blueprint 0.8

Baseline: design v0.7, approved owner constraints in DESIGN.md, PERSONNEL-DECK.md, LOGISTICS.md, ENGAGEMENT.md. This blueprint orders implementation; those requirements remain authoritative. No separate user-installed companion. Main branch only, non-destructive expected-head updates, exact commit and evidence at each checkpoint.

## 1. Build boundaries

The mod is one Workshop package with MCM required item (Steam Workshop item 3469678797). The game automatically loads subscribed mods. Native Options > Disposable Personnel is primary; MCM registers nonsecret fallback settings. Never ship game assemblies, MCM binaries unless explicitly redistributable, proprietary assets, confidential client secrets, developer SDKs, or live viewer data. The owner is not required to register a developer app, operate a server or perform manual test work.

- src/Core: portable domain rules, normalized identities, recruitment, ledger, supply accounting, session projections, votes, achievement rules, slot planning. No Unity, provider, filesystem or networking dependency. Initial target netstandard2.0 is provisional until actual runtime compatibility is verified. C# 7.3 avoids requiring a modern game runtime.
- src/Mod: version adapters, native loader/bootstrap, lifecycle, main/pause Options injection, MCM, game-thread scheduler, exact game-side verification and diagnostics. Compile only against authorized runner game references; do not guess signatures.
- src/Providers: separate Twitch authentication, Helix, EventSub; optional Streamlabs events/loyalty and extension relay. Network workers, bounded intake, scopes, reconnect and rate handling. Provider-specific IDs are never used as arbitrary game commands.
- src/Security: OS user-bound credential vault, masked input binding, private auth handoff, moderation, redaction.
- src/Persistence: per-channel/profile/save repositories, durable inbox/outbox, migrations, crash recovery. SQLite only after confirming runtime dependencies; otherwise journal+atomic snapshots with equivalent guarantees.
- src/Presentation: native display aliases, HUD, roster/dossier, speech, cards and report views. No clone-template mutation.
- src/ShipDeck: native isolated room, boss avatar, elevator/return context, actor slot manager, idle behavior and HR/other terminal interactions.
- src/WidgetHost: loopback read-only HTTP, static local assets and sanitized versioned snapshots; one default Streamlabs browser source; no control endpoint.
- src/IntegrationSDK: capability discovery and bounded registration contracts for optional content packs. No credentials in SDK.
- assets/workshop: mod-owned images/maps/layouts/localization, manifest generated/validated from actual loader requirements, required-items metadata. Reference installed assets only within their permitted usage.
- hosted: optional developer-operated TLS OAuth/Extension backend. Core cannot depend on availability. No customer-managed deployment.
- tests: portable fixture tests, provider contract simulations, native headed runner acceptance, package checks.

Dependencies: Core <- Persistence, Providers, GameAdapter, Presentation, ShipDeck. All enter via narrow interfaces; no cyclic references, no network callback directly changes a game object. Mod composition root owns service lifetime, cancellation and capability flags. Native adapters and widget host receive immutable views; write operations enter typed command paths.

## 2. Critical path and work packages

Parallelize only independent tasks, integrate on main with expected-head checks. Work package completion is code + relevant proof, not merely a document.

| ID | Depends on | Implement | Acceptance checkpoint |
|---|---|---|---|
| W00 Runtime discovery | none | Read-only inventory of authorized stable/beta installations, managed assemblies, MCM version, loader attributes/manifest; inspect actual methods and sample map assets. Record exact version/hash/signature matrix and safe patch points. | runner report with paths redacted and no proprietary code in public repo |
| W01 Portable domain | none | scoped IDs, immutable roster snapshots and sampled crew slots, deployment lifecycle, quantity conservation; then event DTOs, command queue, reward/vote/achievement rules | portable build and deterministic synthetic tests |
| W02 Load/bootstrap | W00,W01 | actual mod entrypoint, isolated capabilities, native dependency discovery, disabled defaults, lifecycle and diagnostic sink | built Workshop-format package loads on stable/beta; ordinary play unaffected |
| W03 Native management/security | W02 | native Options tab, wizard, MCM fallback, shared nonsecret config, verified password controls, private OAuth handoff, OS vault | headed main/pause UI and fake credential canary; no plaintext in config/logs/widget |
| W04 Durable stores | W01,W02 | schema, unique inbox/receipts, transactional intent/outbox, save and channel isolation, backup/migration, retention | restart/crash/duplicate/rollback fixtures; no real credential data |
| W05 Twitch core | W03,W04 | public-client Device Code or verified PKCE, validate/refresh/revoke, EventSub session lifecycle, chat/moderation, eligible pool | authorized test-channel chat; disconnected play; no secret exposure |
| W06 Native deployments | W02,W04,W05 | verified new/resume boundary, operative alias, recruitment fairness and reserve/commit/announce, extraction/death/abandonment tracking, HUD and moderated actor-bound bubbles | headed one real deployment, floor/reload identity stability, correct result |
| W07 Widgets and reports | W04,W06 | embedded loopback host, composite/individual widgets, sanitized snapshots, native preview and session report | actual Streamlabs browser-source preview of game event, offline clear |
| W08 Channel Points | W05,W06 | app-owned reward provisioning, unique redemption queue, verification-before-fulfillment, cancel and reconnect reconciliation | eligible authorized test reward; duplicate/crash cancellation tests |
| W09 Quantum logistics | W04,W06,W08* | native stock read/reserve/transfer, item/quantity provenance, QLRC and reclaim, safe action whitelist, receipts and reporting | actual same-save stock before/after, 100 issued/30 used/70 recovered, untouched and death cases; no duplication |
| W10 Audience actions | W06,W09 | optional bounded contract/loadout votes, safe interventions, bounties, forecasts, community goals, optional moderation approval | real native actions, stock and permission gates, tie/expiry/failure receipts |
| W11 Personnel Deck A | W02,W03,W06 | isolated ship menu/button, room geometry/branch hallways, boss movement, elevator landing and physical return, recovery | headed interactive walk and elevator return to exact prior ship screen; no mission/time changes |
| W12 Personnel Deck B | W04,W06,W11 | hard cap 50 live/pooled crew, fair random visit sample, ambient idle/wander/sit/work, stable bindings, HR terminal, optional bubbles | 50 crew, HR search nonspawned identities in 1k/10k roster, navigation and actual performance evidence |
| W13 Career progression | W04,W06,W07 | verified metrics, cosmetic rank/title rules, dossiers, memorial, optional facility views, session analytics and recap | source attribution, replay/unknown-stat handling, quiet native display |
| W14 Streamlabs optional | W03,W04,W07,W08 | current authorized events/loyalty adapter, developer-side OAuth if required, no duplicate Twitch events, debit reconciliation | actual provider event and verified credits, disable only failed capability |
| W15 Highlight/expansion | W10,W13 | local bookmarks, opt-in Twitch marker submission, cosmetics, honorary departments/elections, bingo, moderated submissions, useful terminal expansions | provider capability and permissions checked; cosmetic only, quiet UI |
| W16 SDK/Imperium | W09,W10,W13 | versioned SDK, independent optional Imperial content pack and compatibility | standalone vanilla and optional integration both load and run |
| W17 Hosted viewer panel | W05,W08,W10,W13 | optional hosted viewer API/Extension, signed identity, channel isolation, outbound relay, Twitch review | actual authorized viewer request with verified game receipt; core offline independence |
| W18 Release qualification | W02–W08 plus enabled feature gates | clean Workshop subscription, actual integrations, stable/beta compatibility, install/update/uninstall, package audit, release artifacts and publication readback | no unresolved build/load/run or advertised required integration failures |

*W09 can develop local/manual stock transfers before W08 is complete; enabling Channel Points logistics needs W08. W11/W12 can proceed in parallel with W09 after runtime discovery, without blocking core. W13 may implement pure metrics concurrently with W07; native qualification requires verified lifecycle. Optional W14–W17 and optional deck may be omitted from an early core release only with explicit feature disclosure; no abandoned scope or fake completion. No required real-money participation.

## 3. First vertical slice (not a public release)

A synthetic test-channel chat event -> known eligible immutable viewer ID -> one new mission -> reserve/commit identity -> native name and HUD -> verified extraction/death -> persistent dossier -> Streamlabs overlay. Re-enter same mission: same operative, no second charge. Disconnect: base game keeps working. This crosses all fundamental boundaries; no social room or complex intervention needed to prove it. Add real Channel Points after that path is verified. Then add stock-backed logistics and the elevator/crew deck.

## 4. Runtime discovery contract

On the test runner, use `tools/Inspect-GameRuntime.ps1 -GameRoot <game root> -McmDll <MCM.dll> -InspectSignatures` to record assembly hashes, loader hooks and public settings and MCM signatures. The probe uses metadata-only reflection. Refer to the report for the actual version being tested. Official mod packaging requires a manifest, DLL and thumbnail. Validate dependency resolution against the installed loader. Official MCM registration is `RegisterModConfig(modName, configFilePath, onConfigSaved)` or the property-list overload. Only register supported nonsecret fields.

The offline adapter uses `MGSC.Hook(ModHookType.AfterBootstrap)` and the public `MGSC.GameSettingsScreen.Show(System.Action)` signature found in the sibling Imperium reference assembly. The disposable test build patches that method to attach the roster controls once per settings screen. The application-owned import survives closing or recreating the view. Verify the same API, loader behavior and main/pause access on the actual game build before qualifying Workshop installation.

Inspect actual native method and object contracts for:
- game init/shutdown, main/pause Options and scale/scene lifetime;
- save/profile identity, mission prepare/start/resume, floor/load, end before teardown, extraction/death/abandonment;
- actor/display name, HUD/character UI, kill/damage/item attribution, camera and native speech presentation;
- ship screen selection/return context, isolated map loading, boss actor, input and collision/navigation/elevator interaction;
- authoritative active-save Magnum stock, native instance/stack condition, reservation/debit, placement, pickup/split/merge/usage/destruction, normal extraction credit and pre-teardown recovery.

For each: stable/beta build hash; declaring type/method overload, native inputs/outputs, lifecycle and thread, read-only probe evidence, patch location, fail-closed capability flag. Do not embed proprietary game code in public repo. If a required mutation hook cannot be validated, that feature remains disabled. Never create a fake native method just to make a build succeed.

## 5. State and integration contracts

These are proposed owned interfaces; game-side signatures are discovered separately. Every actionable request carries provider/channel, unique request ID, current save lineage/mission context where needed, expiry and allowed action type. Validate against current context at execution.

- IProviderAdapter: StartAsync(session, cancellation), StopAsync, Capabilities, receive normalized event, reconcile provider request. Provider sends no Unity object references.
- ICredentialVault: Load/Replace/Delete via OS credential protection, no plaintext fallback. UI never reads back secret value; state shows only configured/reauthorization. All sensitive entry uses native password mode and private browser handoff.
- IEventInbox: atomically accept unique provider/channel/event ID; persist actionable requests before game dispatch; duplicate vs conflicting payload distinguishable. Ephemeral chat bounded/drop stale; no raw chat archive.
- IRecruitmentStore: candidate eligibility, free/priority reservation, one pending request per viewer, explicit cancel, atomic assignment per save+mission; viewer identity stays scoped by broadcaster and immutable ID.
- IGameCapabilities: flags and supported methods with evidence. IGameDispatcher: bounded TryEnqueue(typed action) and drain at verified safe boundary; no blocking I/O. Reject wrong-save or stale commands before touching state.
- IDeploymentAdapter: observe new/resume, apply alias without altering clone identity, verify assignment and terminal outcome; persist intent and receipt. Result unknown remains unknown.
- IInventoryAdapter: read exact stock for save, validate/transfer existing instances, verify both sides, preserve lots through native operations and reconcile return. Provider success never substitutes for native proof. No item-generation fallback.
- IDeckAdapter: enter isolated scene, capture/restore ship context, allocate fixed 0..49 crew slots and boss separately, release actor before rebind; physical elevator and recovery handler; register actor-to-viewer binding. Deck visits never create deployments or advance tactical time.
- IPersonnelQuery: indexed paged/filter queries and lazy dossier; async on a worker; cancellation/revision prevents stale result repaint. No thousand-row UI creation.
- IProjectionPublisher: immutable sanitized revisioned public snapshot, heartbeat, native report, read-only widgets. No token, raw chat or undisclosed private data.
- IInterventionRegistry: known definitions with capability, state prerequisites, stock rules, max amounts, cooldown/budget and independently checked result. Optional SDK registration uses same validation, cannot bypass.
- IReceiptStore: durable state transitions and reconciliation evidence. No automatic retry of an ambiguous debit, transfer or reward.

Lifecycle: received -> validated -> reserved (if necessary) -> durable intent -> dispatched to main thread -> observed actual result -> verified receipt -> provider fulfillment/cancel -> publish. Error before mutation cancels/release reservation; ambiguous mutation -> reconciliation_required, no blind retry. On reload resume only after native and durable state agree. Outbox persists provider operation; provider callback cannot create a second game action.

## 6. Provider implementation notes

Twitch official docs: https://dev.twitch.tv/docs/authentication/getting-tokens-oauth/ and https://dev.twitch.tv/docs/eventsub/handling-websocket-events/. Public-client Device Code supports no distributed client secret; DCF refresh rotates one-use token, replace atomically and single flight; validate OAuth session as required. EventSub WebSocket welcome then subscribe using user token; keepalive timeout, server-directed reconnect hands over after new welcome, lost socket needs resubscription and does not replay missed events. Reconcile outstanding app-owned Channel Points via current Helix endpoints instead of assuming chat replay. Use required scopes only for enabled functionality (read chat, optional write chat, manage redemptions, optional marker). Obtain developer app ID and authorized test channel before any real requests; no user-created developer app requirement.

Streamlabs browser source is independent of Streamlabs OAuth. Serve the one local URL; verify actual Streamlabs Desktop source, opacity and stale/offline behavior. Optional events/loyalty endpoints and scopes must be validated against current provider docs and test account before enabling. Confidential OAuth credentials stay on developer backend; no backend secrets or personal tokens in mod. Optional Twitch Extension similarly requires developer host and review; core runs with neither.

## 7. Storage and threading

Scope all durable keys to broadcaster plus save lineage where applicable. Personnel roster is independent of individual deployment aliases. Tables/collections: settings (nonsecret), personnel, participation_session, recruitment_request, deployment, deployment_result, action_intent, provider_receipt, supply_lot, supply_move, vote/ballot, achievement_award, aggregate_session, marker. Primary/unique IDs enforce dedup, migration version and atomic writes. Retention and anonymization do not corrupt accounting. Secure vault separate. Native save is authoritative inventory; mod database is not an item warehouse. Do not write game saves manually.

Worker lanes: network -> bounded normalized intake; persistence worker -> serialized durable operations; game thread -> small typed dispatch budget; UI worker queries -> immutable page; widget host -> latest sanitized snapshot. Only native actor/game mutation on game thread, no network/disk blocking. Never lower simulation tick. Coalesce read-only snapshot updates, drop stale ephemeral chat, never silently discard durable actions. Circuit-break failed capabilities independently. Profile 50 crew with 1k/10k roster; no guaranteed FPS until measured.

## 8. First implementation checkpoint

Initial pure C# code: RosterSnapshot (channel-scoped unique identities, sorted bounded query pages), CrewVisit (uniform reservoir sampling, immutable fixed-slot bindings, remove without reassigning remaining slots), DeploymentLedger (in-memory idempotent new/final mission records and source-owned career totals), SupplyLot (verified-issue quantity accounting with idempotent scoped moves and conservation). These are in-memory domain models, not a complete persistence engine, inventory adapter, actor allocator, provider client or Unity mod. The 50-slot model is necessary but actual live actor cap still needs native adapter proof. Query scans an immutable sorted fixture snapshot; production HR must be indexed/paged asynchronously, not scan per frame. Code never calls Twitch, Steam, Streamlabs or game. Fixture tests use synthetic identities and fake lot IDs only. No native patch is asserted.

Targeting netstandard2.0 is provisional. Console fixture harness targets net8.0 and is run by core CI; it must not be shipped to players. Build command: dotnet build tests/Core.Tests/Core.Tests.csproj -c Release; run: dotnet run --project tests/Core.Tests/Core.Tests.csproj -c Release. GitHub Actions core workflow is for portable tests only. Actual mod/runtime discovery, auth, persistence and headed proof are subsequent work. See UI-WIREFRAMES.md for native UI layout and tools/Inspect-GameRuntime.ps1 for read-only runner inventory. Preserve original test file.

## 9. Release evidence

For each work package record base commit, files, test and observed result; after push read back exact head. CI must identify tested commit. Native UI/scene/Streamlabs evidence must be captured on authorized headed runner, never label a mock-up actual gameplay. Before destructive changes perform scope/target/backup/dependencies/rollback/verification preflight. Only actual build/load/run and required enabled integration failures block release; visual polish and balance are diagnostics unless preventing required workflow. No live account changes, real redemptions, hosted deployment or Workshop publication before matching authorized acceptance. Public release documents disabled/unsupported capabilities.

## v0.9 extension

[Offline recruitment and simulation](OFFLINE-RECRUITMENT.md) specifies additional role/source and offline simulation work in W01/W04/W06/W09/W10/W12/W14. The portable OfflineSimulation scheduler implements deterministic single-check categorical probability, toggles and safety gates. Native role catalog, file I/O, durable no-reroll journal, provider settlement and real dispatcher remain separate implementation gates.

Portable service-role and offline-source reference models: ServiceRoles.cs, OfflineNames.cs, updated Roster and DeploymentLedger. The initial role draws once per identity with consent; transfers use revision-bound verified receipts; offline IDs are reserved and do not enter loyalty. Exact native role checks and fallback source selection precede assignment; HR can filter roles/sources. File parser only, not live disk integration; bot eligibility is modeled but support actor binding remains native work. CI exercises synthetic fixtures, not real provider or game behavior.

## v0.10: Default Ambience Dialog

[Ambience dialog](AMBIENCE-DIALOG.md) adds pure parser, context catalog, bounded scene scheduler and local synthetic message envelope to W01. W04 owns editable file import; W06/W12 own native rendering/binding checks and isolated diagnostics. CI fixture groups AmbienceCatalogFixtures and AmbienceSchedulingAndIsolation test reference rules only. No provider chat, rewards, simulated interventions or real audience metrics.

## v0.11 audience-scale performance

[Performance specification](PERFORMANCE.md) is mandatory across W04/W05/W06/W12/W13/W18. W01 adds VisibleSpeechRouter and AudienceRegistrationQueue, bounded worker-owned models for visibility tickets/latest-message routing and staged admission/ack/progress. Use native culling and immutable snapshot publication, separate critical/ordinary/speech lanes, durable idempotent batches and nonmodal progress. Never scan full chat/registry for speech or block simulation on registration. Native/provider/DB integration remains outstanding.

## v0.12: durable finite registration

[Registry persistence](REGISTRY-PERSISTENCE.md) advances W04 with a separate portable persistence assembly, background finite source worker, bounded commits, scope/checksum journal replay, progress snapshots and offline file reader. Explicit live intake, reliable critical transactions, consent changes, retention/compaction/indexed HR and native integration remain. No claim of full W04 acceptance.

## v0.13: Human Resources read model

[HR query](HR-QUERY.md) advances W04/W12: worker-published committed PersonnelReadIndex, indexed role/source/branch candidates, latest-only HrQueryWorker, cached page results, actual-presence snapshot contract and close/cancellation. Native terminal, durable history/preferences, live provider intake and headed evidence remain separate gates.

## v0.14: durable preferences

[Personnel preferences](PERSONNEL-PREFERENCES.md) extends W04 with revision-bound explicit commands in the registry journal, applied receipt replay and immutable HR preference revisions. Legacy frames read; older readers fail closed on extended frames. Live coordinator, cross-profile provider settlement, unresolved receipt ledger, consent/moderation authorization and native UI remain separate gates.

## v0.15: continuous registry coordinator

[Registry coordinator](REGISTRY-COORDINATOR.md) advances W04: background journal owner, independent bounded free command lane, fair batch scheduling, pause/resume, nonblocking drain and explicit failure states. The finite importer must not share the same file concurrently. Provider authorization, durable critical inbox, paid settlement and actual game integration remain separate gates.

## v0.16: provider-facing chat intake

[Chat intake](CHAT-INTAKE.md) connects W04/W05/W06 local components: lazy body access, bounded metadata and replay caches, priority explicit enlistment, committed preference tickets, visibility-gated speech. Actual authentication/socket transport and authoritative moderation/consent, durable unregistered opt-outs and provider inbox remain required before live rollout.

## v0.17: automatic participation policy

[Participation](PARTICIPATION.md) updates W04/W05/W06/W12: default automatic eligible chatter admission, explicit free crew-only and retirement, private pre-registration restrictions, pending selection protection, and independently configurable enemy namesake eligibility. Native naming pools and live provider authorization remain unimplemented.

### Installed Options ABI correction

The private Steam-runner metadata inspection (`Dens-Mortis` run 47164482497) found `MGSC.GameSettingsScreen : UnityEngine.MonoBehaviour` with private instance `void OnEnable()` and no `Show(Action)` or `IsViewActive` property in that type. The adapter selects the earlier exact Show/property ABI when present, otherwise the verified parameterless private OnEnable ABI, with a cached visibility predicate. Unknown ABIs remain disabled. Preserve the shared MCM fallback and offline panel. Native compilation and headed open/close/input proof remain distinct.
