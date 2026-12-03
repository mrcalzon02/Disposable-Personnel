# Journey to 1.0 — acceptance and evidence

No items are marked implemented by this design commit. Use one main branch. Before implementation checkpoint: record base commit, target files, planned test; after: exact commit, readback, automated result, headed evidence where applicable, unresolved capabilities. Preserve user-owned data and existing files.

| Stage | Deliverable | Required evidence |
|---|---|---|
| 00 | Runtime discovery | Authorized stable/beta game versions, actual assembly and loader/MCM signatures, Options insertion points, mission identity/actor/camera hooks, redistributable runtime dependencies. No guessed patches. |
| 01 | Load and native UI | Workshop-format package, MCM required item, automatic load and no companion; headed main/pause Options tabs, fallback, ordinary play with integration off. |
| 02 | Secure connections | Password-masked entry, safe browser OAuth, vault compatibility, redaction, disconnect and reconnect tests; no live credentials in screenshots or artifacts. |
| 03 | Twitch chat and recruitment | Real authorized test-channel event to eligible pool, free selection, manual override/retire, no viewer spam weighting. |
| 04 | Native names and lifecycle | New mission gets assigned viewer; native preparation/HUD/actor name as supported; reload/floor change retains same identity; original template and saves unaffected. |
| 05 | Native bubbles | Headed demonstration with synthetic authorized operative chat, second unrelated user excluded, moderation clear, lifecycle and emergency disable, no frame/turn disruption. |
| 06 | Persistence and reporting | Extraction/death/abandonment tracked once; records survive restart, crash and backup recovery; anonymization. |
| 07 | Embedded Streamlabs | Single URL, actual Streamlabs browser source preview/recording, sanitized widget data, stale/offline handling, no extra executable. |
| 08 | Channel Points | Actual test redemption reserved then fulfilled only after successful game assignment; duplicate/reload/cancel/reconnect proof; noneligible channels still work. |
| 09 | Optional Streamlabs events/credits | Verified endpoint/scopes, correct Twitch account mapping, debit/ambiguous response recovery; disabled safely if unavailable. |
| 10 | Interventions | Allowlisted actions, bounds, receipts, safe rejection and suspension; independent result check. |
| 11 | SDK/Imperium | Vanilla and optional integration install/test independently; no secret access. |
| 12 | Optional Twitch panel | Developer-operated backend, verified viewer/channel auth, outbound relay, platform review and live test; core independent of it. |
| 13 | Release qualification | Clean Workshop installation, automated stable/beta checks, headed evidence, compatibility report, GitHub release and Workshop readback. |

## Required edge cases

- Credentials: type, paste, tab switch, cancel, replace, restart, invalid token, auth timeout, revoke, unsupported vault; no plaintext in visible frames, MCM/config/save, HTTP responses, logs, exception traces or artifacts. Test with a fake canary only. Check stream-safe mode and provider user-code private handoff. Verify encrypted storage separately from masking.
- Recruitment: no audience, duplicate events, same-name different IDs, renamed user, blocked bot, opt-out, queue saturation, source fairness, disconnect, crash after reserve/apply/verify/fulfill, repeated floor/resume and new mission. Use deterministic fixtures and at least one authorized real provider test.
- Native identity: same viewer display across supported screens, stable archetype/attributes, no template mutation, fallback HUD, correct floor and actor lifetime.
- Bubbles: disabled by default; active viewer vs other viewer, command and links suppressed, markup/control character injection, malformed unicode, moderation deletion and clear, rate flood, missing actor, hidden actor, death, extraction, camera movement/zoom, UI scale, pause, disconnect, floor transition, reload, instant hide. Check real-time fade and actor pooling. Capture headed proof; preview is not runtime evidence.
- API and rewards: duplicate IDs, out-of-order messages, stale intents, unauthorized channel, revocation, refresh race, provider 429, broken network, uncertain debit; no blind duplicate charge or fulfillment. Optional monetized features remain disabled pending policy/provider checks.
- Overlay: loopback only, invalid Host, unsupported routes/methods, no control plane, malicious names, stale data, game exit, port conflict and provider failure. Real Streamlabs capture, not only HTTP health response.
- Compatibility: vanilla plus MCM, optional Imperial pack, stable/beta, missing hook/capability, no auth/network, no external host; core game always loads and plays. No artificial change to simulation tick.
- Performance: compare disabled vs enabled under representative gameplay and burst chat; bound queue, allocations, per-frame presentation and network work. Visual/style diagnostics are not build blockers unless they prevent required workflow. Build/load/run failures and required integrations that cannot execute are release blockers.

## Initial scope

Start with Stage 00 and Stage 01, then prove secure auth + one new mission with native viewer name + optional filtered speech bubble. No live account changes, real payments, hosted deployment or Workshop publication until corresponding authorized test and review. No claim of implementation without evidence.

## Optional native Personnel Deck feature gate

After Stage 05 and core scene discovery: add Magnum button, physical elevator entry/exit and boss movement; then branching corridors, randomly sampled named crew (hard ceiling 50 instantiated crew including generic fill), ambient behavior, optional bubbles, and a physical HR terminal for the full roster. Verify 50 crew and searchable nonspawned identities with 1,000 and 10,000 synthetic registry entries; collect headed evidence and performance measurements, including no population overshoot during refresh or transition. Require headed interactive end-to-end evidence and failure/recovery tests in [PERSONNEL-DECK.md](PERSONNEL-DECK.md). No claim that the deck works until actual native navigation and return are verified. Core streaming release may omit the optional deck until qualified.

## Mandatory stock-backed logistics gate

Any release enabling item call-ins must pass [Magnum logistics](LOGISTICS.md) acceptance: save-specific stock availability, exact transfer/provenance, quantum recall, unused-supply reclamation, conservation, duplicate protection, failed-mission recovery and native headed proof. All providers share this gate. Unsupported inventory categories remain disabled. The original streaming integrations remain in scope independently of the optional Personnel Deck.

## Personnel progression and engagement gates

See [engagement specification](ENGAGEMENT.md). Validate event-derived metrics and achievement deduplication, cosmetic-only progression, optional voting and forecasts, private analytics with missing-data semantics, sanitized summary and marker fallback, and quiet native presentation. Do not implement default scripted crew reactions or increase the deck population cap. Later optional modules require their own scoped qualification and must not block the core integration release.

## Implementation blueprint and initial portable fixtures (0.8)

See [implementation blueprint](IMPLEMENTATION.md) for W00–W18 dependencies and native discovery contracts. The initial portable code models roster/crew planning, mission result idempotency, and quantity-lot conservation; fixture harness exercises these independent rules. This does not qualify actual native actor allocation, inventory transfers, secure storage, crash persistence, or any provider integration. CI evidence must be read back for the exact commit. Native discovery script inventories files only; inspect actual runtime signatures before any native patches. No phase marked complete merely because source is committed.

## Offline recruitment and simulation qualification

Use [offline recruitment and simulation](OFFLINE-RECRUITMENT.md) gates. Portable OfflineSimulationChecks verifies defaults, toggles, chance range, invalid sum, disabled Twitch requirement, safe boundary, one check per turn, no reroll and restored checkpoint. Actual offline actor/name, role catalog, durable replay and native stock/action proof remain required.

Additional portable groups: ServiceRolePreferences and OfflineNameSources. Require actual CI logs before marking tests passed; no native acceptance implied. Verify revision-bound swaps, no free rerolls, source/consent, reserved offline identities, file parsing, role-specific fallback, 10,000 names and 50-slot cap. Durable journals, actual file I/O and provider settlement remain separate gates.

## Default Ambience Dialog qualification

See [Ambience Dialog](AMBIENCE-DIALOG.md). Verify portable parser and scheduler fixture groups; then native offline names and correct bound bubble rendering, visibility/scene/expiry and safe clearing, no provider effects, no extra actors, editable import and isolated preview. No native acceptance inferred from pure tests.

## Audience-scale performance gate (v0.11)

See [performance specification](PERFORMANCE.md). Require visibility-only fresh speech, no offscreen backlog, separate bounded admission and critical lanes, responsive 2k/10k-person registration with honest processing progress, native actor cap and measured frame/turn/memory evidence. Portable VisibilityGatedSpeech and BoundedAudienceRegistration fixtures exercise reference models only; actual native culling, threaded persistence and headed UI proof remain mandatory.

## Durable finite registration fixtures (v0.12)

See [registry persistence](REGISTRY-PERSISTENCE.md). Verify temporary-file commit/reopen, 10k import and replay, bounded batches, cancellation, corrupt vs incomplete suffix, scope isolation, UTF-8 and source failure. Native progress UI, real game-thread timing and provider/critical transaction gates remain outstanding.

## HR query qualification (v0.13)

See [HR query](HR-QUERY.md). Portable IndexedHrSearchAndPaging and HrWhileImporting fixtures exercise 10k records, bounded pages, cached filters, latest-only query and scope, immutable revisions and query while journal remains locked by an active import. Native input, UI virtualization, actual actor presence and frame timing still require headed proof.

## Durable preference qualification (v0.14)

See [Personnel preferences](PERSONNEL-PREFERENCES.md). Synthetic DurablePersonnelPreferences and PreferenceJournalInterruptedFrame exercise applied receipt replay, revision-bound role and consent changes, inactive records, legacy/extended frames and incomplete-frame recovery. No actual provider debit, global receipt settlement or native UI acceptance implied.

## Continuous registry qualification (v0.15)

See [registry coordinator](REGISTRY-COORDINATOR.md). Require portable ConcurrentRegistryCommandsAndRegistration, RegistryCoordinatorBurstAndDrain and RegistryCoordinatorScopeFailure evidence: separate command capacity under full paused ordinary queue, retirement replay, bounded 2k burst, graceful drain, scope failure and preservation. No paid provider or native acceptance inferred.

## Normalized chat intake qualification (v0.16)

See [Chat intake](CHAT-INTAKE.md). Portable ChatIntakeMetadataAndVisibility and ChatExplicitCommandsAndPriorityEnlistment exercise integrated local worker, 10k offscreen senders with no text work, bounded metadata, visible speech and replay, priority explicit enlistment/retirement, source scope and graceful drain. No actual OAuth, network event reception, unknown-identity opt-out or native game acceptance implied.

## Automatic participation qualification (v0.17)

[Participation](PARTICIPATION.md) supersedes earlier mandatory individual opt-in language. Test AutomaticParticipationAndRestrictions including pending/unknown retirement, crew-only, explicit resume and enemy-pool gating, with durable replay. Require native current-state selection and name removal proof for all actual pools, authorized provider notice, moderation and reliable inbox before live rollout.

## Native offline import smoke test

Build the [native test package](../README.md#offline-roster-processing) from the target installation and collect the read-only signature report. Use an isolated game profile with MCM installed and a synthetic UTF-8 name file. Confirm the `Disposable Personnel` control is present in the main menu and paused game's Options. Open and close Options twice and check that one control renders and responds on each screen.

Run separate 2,000-name and 10,000-name imports. Capture the progress bar and committed counts during import and after completion. Close Options, continue interacting with the game, then reopen Options and check that the same import is still there. Pause until the count stops at a batch boundary, resume, then cancel a separate run and confirm the committed count after reopening the roster. Reimport the original file and verify that already committed names are counted as unchanged. Use the frame and input measurements from the [performance gate](PERFORMANCE.md#4-acceptance-and-performance-evidence).

Restart the game and open **Personnel registry** before starting another import. Search for a name outside the first page, switch eligibility filters, and verify paging and an empty result. Keep a filtered roster open while a matching alias is committed by an import. Verify that the alias appears without pressing Refresh. Open the Disposable Personnel button in MCM and switch back to Options during the same import to check that both views follow the shared profile and active job.

The portable fixture groups exercise the panel and database. The native test package can be compiled against reference assemblies. Game launch, input, rendering, MCM fallback and Workshop installation need their own runtime evidence.
