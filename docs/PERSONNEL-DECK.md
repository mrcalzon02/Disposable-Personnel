# Magnum Personnel Deck — native social space

Design extension v0.4, 2026-12-02. Owner requirements: a button opening a walkable room inside the Magnum, direct control of the boss, NPC crew named after viewers, and a physical elevator to enter and leave. This is an optional native feature of Disposable Personnel, not an external app or a tactical mission.

## Navigation and elevator

1. A **Personnel Deck** button on the Magnum management screen opens the deck only in a supported aboard-ship state.
2. The boss arrives inside the elevator or on its landing. The doors open, the boss walks into the deck, and direct native movement becomes available.
3. The boss can wander freely among crew, inspect personnel, and interact with stations.
4. To leave normally, walk back into the elevator and interact with its control panel. Confirm return if necessary, close the doors, unload the deck and restore the exact originating Magnum management screen/selection.
5. A pause-menu **Return to Magnum** provides an emergency accessibility/recovery exit, including stuck actor, broken navmesh, or unsupported animation. It invokes the same safe cleanup and return handler. The elevator is the ordinary entrance/exit, not a decorative prop.

Proposed elevator states: unavailable / entering / doors opening / deck active / exit requested / doors closing / returning / returned / recovery. Guard against double activation and repeated callbacks. If the scene load fails, restore the original ship screen. On shutdown or load, recover safely to the ship; do not persist a half-complete scene transition. No tactical floor-load event, deployment assignment, reward charge, mission result, travel time, or game-world clock advance may be triggered by elevator use. Avoid blocking on a network operation or door animation. Elevator remains functional offline. One room initially; elevator destination model may later support additional ship decks, but no multi-floor implementation is required for first release.

## Interior and boss avatar

Proposed initial layout: elevator landing near the central passage, open mess/crew area, bunk alcove, small engineering/workstations area, recruitment desk, personnel terminal and memorial wall. Keep a walkable route from every occupied zone back to the elevator; crew cannot permanently block access. Reuse authorized native ship-themed assets where compatible, otherwise mod-owned assets. Match native camera and movement conventions; choose actual grid/turn or real-time movement after inspecting runtime rather than promise an unsupported control mode. Boss identity is separate from deployed clones and viewers. No weapons/combat, injury, starvation, inventory economy, faction changes or mission costs in this social scene; no tactical time advances. Provide safe camera bounds, navigation, selectable NPCs, accessibility and native scaling.

## Crew and audience

Populate the space from the same personnel registry as deployment recruitment, preferring eligible recent chatters and queued recruits. Use broadcaster ID + immutable Twitch user ID for identity; sanitize aliases and respect retire/block/anonymization and participation notice. Assign one avatar per viewer, not one per message. A viewer's ship representation is a crew/registry presence, not a persistent clone body: deployment death is recorded without deleting the viewer or implying their avatar physically survived. Generic native crew can fill unused positions offline; cached permitted identities can be shown according to privacy settings. Never fabricate chat from offline viewers. Proposed initial limit 12 named visible crew (configurable, bounded maximum 24 subject to performance test), with excess viewers represented in roster; preserve stable bindings during each visit, no constantly flickering replacement. Update membership safely when roster changes, remove opted-out/blocked aliases promptly. No new deployment or redemption just from visiting the room.

NPCs use lightweight idle, wander, sit, work and return-to-station behavior with bounded pathfinding and pooled actors. Station choice/cosmetics are illustrative; no real viewer hierarchy, economic advantage, or compulsory tasks. Idle animations and path replanning are budgeted. No per-frame scan of all chatters. Crew are nonhostile and cannot block the elevator. Clicking a crew member may show their public personnel dossier, queue status, recent deployment record or manual next-operative selection (operator-confirmed and subject to reward reconciliation). Optional stations open existing native queue/personnel views; no duplicate database. Memorial lists prior clone losses separately.

## Optional chat bubbles

Reuse the existing moderated native presentation pipeline. While in the deck, bind messages to the correct visible crew avatar by immutable ID. Opt-in display and existing filters, cooldowns, expiry and queue limits; optional !say prefix. Show only eligible actor-bound messages, never credentials, commands, unrestricted markup or invented viewer dialogue. Remove moderated/cleared messages and hide on exit. Existing operative-only mode remains separate from optional crew-deck chat; no unrelated messages projected onto the boss. Provide instant disable. When actor not visible, expire rather than stack up messages. No raw chat archive. Ordinary ambient NPC activity may be silent.

## Integration and data

Add optional ShipDeck module under src/Mod or src/ShipDeck: ShipMenuAdapter, DeckSceneController, ElevatorController, BossAvatarAdapter, CrewPopulation, CrewBehavior, CrewInteraction, DeckPresentation. Reuse Core personnel/recruitment, NativeUI management and Presentation speech/nameplates. Define internal contracts: CanEnterDeck, CaptureShipReturnContext, EnterDeck, RegisterCrewBinding, RequestElevatorExit, RestoreShipReturnContext, DisposeDeck. Distinct SceneKind=PersonnelDeck and synthetic actor namespace; no DeploymentTracker events. Optional public overlay may report 'Aboard Magnum' but never expose raw chat or sensitive records. No new credentials, server, Workshop item or companion. Options subview controls deck availability, max crew, nameplates, bubbles, preview/diagnostics; elevator travel does not require Twitch connection.

Inspect real Magnum management menu, native scene/map loading, boss/avatar movement, elevator or door assets, collision/navigation, actor UI, return context, and stable/beta compatibility on authorized runner. Do not invent hook signatures or patch a real mission into a social scene. Prefer isolated native scene/map and contained lifecycle; if unsupported, disable button and explain missing capability. Implementation must not overwrite or migrate base game saves. No new global time, inventory or mission state changes.

## Acceptance

- Headed proof: Magnum button -> elevator arrival -> boss walks through deck -> at least several distinct viewer-named NPCs visibly mill about -> correct actor receives synthetic chat bubble (when enabled) -> boss enters elevator -> returns to same Magnum screen.
- Verify actual interactive movement and elevator activation, not just screenshots of a mockup. Capture screenshot/video with synthetic names and no secrets.
- Verify repeated enter/exit, elevator double-click, stuck crew, missing animations, pause recovery, scene load failure, disconnect, save/load/quit recovery, stable/beta and integration disabled. Crew cannot trap boss or permanently obstruct exit. No tactical mission, deployment/charge, clone mutation, world-time advance or stale UI after transitions. Existing missions remain unaffected.
- Verify population cap, alias safety, moderation removal, hidden actors, no duplicated identity, no network wait, bounded idle/pathfinding and cleanup across repeated visits. Normal play remains functional when deck disabled/unsupported.

Roadmap: after core native naming and bubbles, add optional deck in a staged implementation (entry/exit/elevator and boss movement first, then crew behavior, then registry/chat/stations). Do not delay core recruitment release for an unverified optional scene hook. A release advertising the deck must pass its own runtime acceptance. All defaults/layout/interaction details beyond owner's requested room, boss, named crew and elevator are proposed engineering choices. No runtime implementation or asset availability has been verified.
