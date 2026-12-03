# Magnum logistics — Quantum-Locked Requisition Containers

Design extension v0.6, 2026-12-02.

Owner requirements: all audience item call-ins use only items actually available in the current save's Magnum inventory. Unused or unreached supplies are automatically reclaimed. Supply containers are quantum locked; ship crew can retrieve their unclaimed contents at any time until opened and examined. These rules apply to Twitch, Streamlabs, manual, vote, extension and optional content-pack item call-ins alike.

## In-universe presentation

Proposed name: Quantum-Locked Requisition Container (QLRC).

"Magnum logistics employs quantum-locked supply containers to prevent the loss of corporate assets during remote deployments. Until their contents have been opened and examined, the containers remain tethered to the Magnum's storage facilities, allowing ship personnel to recall unclaimed supplies at any time. Corporate property is not considered abandoned simply because the operative is deceased."

Use sealed/quantum-linked, examined/claimed, expended, reclaimed and reconciliation-required statuses in native container information and logistics reports. Container opening alone does not claim every item; examination/withdrawal of specific contents ends their guaranteed quantum recall. Unexamined contents retain the tether. Examined but unused intact supplies remain eligible for automatic recovery when native state verifies them, via crew salvage or re-sealing as appropriate. This item-level distinction is a proposed interpretation reconciling the owner's unused-supply and quantum-lock requirements, not a verified native mechanic. Do not present guaranteed recall for contents already consumed/destroyed. Do not teleport items back during an active transfer or duplicate goods.

## Stock and dispatch

Select eligible real item instances or quantities exclusively from authoritative Magnum storage in the active native save/campaign. Supply packs are selectors and limits, never item creation entitlements. Preserve condition, quality, modifiers, charges, ammunition and native state. Exclude locked/protected/quest items, equipped items, reserved quantities and other saves. Operator may restrict item categories, pack quantities, reserve floors, cooldowns and mission budgets. Display only verified available categories; recheck stock at execution.

Request -> authorize/deduplicate -> bind save and mission -> reserve exact eligible stock -> validate placement -> record durable transfer intent -> remove exact units from ship and transfer them into native drop container -> verify both sides -> commit receipt -> fulfill eligible provider redemption -> announce. Serialize competing reservations; insufficient stock cancels/refunds eligible unfulfilled rewards. Default no partial delivery. Never accept arbitrary audience object IDs. No provider, optional mod or fallback may generate free stock.

Use native transactional transfer if available; otherwise verified staged operations with durable intent and reconciliation. Reservation is not a debit. On failure restore only proven removed units that have no surviving copy; ambiguous results quarantine for review, never blind retry. Pause old operations on save switch. No network/disk blocking on game thread.

## Provenance and recovery

Track original item instances or dispatched quantity lots using save identity, campaign, mission, transaction ID and verified native item identity. Preserve provenance across split/merge/movement, pickup, floor transition and save reload; never claim non-dispatched portions of mixed stacks.

Before mission teardown, on extraction, death, failure or abandonment, account for every dispatched unit. Recall unopened/unexamined intact contents to their originating Magnum inventory, even if never reached. Permit crew recall of unclaimed stock during a mission when safe, with operator confirmation and verified removal. Reclaim remaining unused intact dispatched quantities, including picked-up but unused supplies where verified. Consumed, used, destroyed or unverifiably lost items must not be recreated; used durable equipment follows ordinary extraction/loss rules. Normal extraction wins and must not receive a second auto-recovery credit. Return actual native state, not reset/repaired replacements. Never refund unrelated carried loot.

Reconcile floor unloads only where provenance and terminal floor status are verified; no duplicate return if floor can be reloaded. Run finalization idempotently using unique transaction and recovery receipts. Persist pending intents and reconcile after crashes/reload before further mutation. Distinguish save lineage/rollback; never merge inventories between saves. If native inventory access, usage detection, tagging, transfer or recovery cannot be proven for a category, disable that category rather than invent compensation.

Accounting invariant per dispatch: issued quantity = still deployed + automatically reclaimed + normally extracted + consumed/used/lost + unresolved quantity. All buckets nonnegative and mutually exclusive. No extra credit from reservations, duplicate events or repeated finalization. Unresolved quantity remains quarantined until verified. Reclamation does not automatically refund points for a successfully delivered reward; provider cancellation/refund applies to failed/unfulfilled requests under its policy.

## UI and streamer integrations

Native management > Interventions > Logistics: stock-aware supply definitions, permitted quantities, available/reserved stock, mission budget, request status and reclamation receipts. Native delivery label and optional quantum tether indicator; display crew recall action only for eligible unclaimed contents. Mission report shows dispatched, consumed/lost, extracted normally, automatically reclaimed, unresolved.

Streamlabs read-only overlay: optional "Requisition dispatched", "Quantum recall complete" and failure notices; do not expose private inventory unless operator chooses. Twitch chat/Channel Points, Streamlabs credits, native/manual and optional Extension share the same action/receipt pipeline. Reward costs are separate from actual in-game inventory. No paid advantage required. Recruitment, dialogue, personnel reports, votes, bounded hostile/ally events, faction packs, native Options, overlay and Personnel Deck remain independent parts of the same mod.

## Acceptance

- Synthetic accounting fixtures: zero stock; insufficient stock; concurrent requests for same stack; duplicate provider event; partial delivery failure; one item vs stack; distinct saves; protected items; repeated recall and finalization; failed transfer; crash before/after debit or delivery; reload and save rollback.
- Dispatch 100 existing rounds, use 30, recover exactly 70; untouched unopened container returns all 100; opening without claiming all retains recall eligibility; mixed stack only returns original dispatched share. Verify no credit for destroyed/used units and no duplicate credit for ordinary extraction.
- Headed native proof on authorized runner: stock read before/after dispatch, actual container, open/examine, crew recall, mission end, reclaimed items in same save inventory, failed-extraction/death scenario and exact state preservation.
- Verify floor transitions, unsupported hooks, overlay reporting, provider receipt semantics, and no creation of items when any adapter capability is missing. Check conservation across actual inventory states, not just ledger assertions.

No actual game inventory or provider hooks have been inspected or implemented yet. The precise container asset, examination semantics, recovery mechanism and runtime-safe provenance strategy are open engineering decisions subject to native runtime evidence.
