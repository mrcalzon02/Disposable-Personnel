# Native UI and scene wireframes — 0.8

Design sketch, not gameplay screenshots. Use native scale/layout conventions and verify accessibility on headed runner. No fixed coordinates until game UI and tile geometry are inspected.

## Options > Disposable Personnel

```
OPTIONS   [existing tabs...]  [DISPOSABLE PERSONNEL]
---------------------------------------------------
Overview | Connections | Recruitment | Queue
Personnel | In-game display | Interventions | Overlays
Analytics | Diagnostics
---------------------------------------------------
Integration: [enable/suspend]    Twitch: [state]
Current operative: ALDEN         Mission: [state]
Next eligible: [name/none]       Queue: [count]
[session summary]                [last verified event]
[Emergency suspend]              [Run synthetic test]
```

Connections: Connect opens provider browser authorization; status, reconnect, disconnect/revoke; secret replace field uses verified password input, existing value never echoed. No reveal while streaming. Diagnostics redacts tokens, codes and URLs. Scope capability/status separate. First-run wizard asks authorization, free recruitment, optional reward, one browser-source URL; does not force Streamlabs loyalty or viewer panel.

Personnel: search and virtualized page, alias, presence, ranks, deployments, extractions and casualties. Select row -> lazy dossier. Retire, anonymize or approved manual next selection. Distinguish active chatter, actual assigned deployment and merely aboard avatar.

In-game display: nameplate/HUD toggle, speech off by default, operative/opted-in actor scope, optional prefix, cooldown/lifetime/scale, moderation, preview. No choreographed events.

Interventions: categorized safe action definitions; permission, reward cost, cooldown, mission limit, approval. Logistics tab lists actual save stock/reservations and quantities, receipt status, recall/reconciliation. Unsupported category disabled with reason. No free item grants.

Analytics: unique observed participants vs returning, queue times, accepted/fulfilled/canceled, mission and logistics totals; missing data not zero. Session summary and highlight bookmarks/optional marker status. No individual watch-time estimate.

## Magnum

```
[Ship management] [Personnel Deck]
           |
        ELEVATOR
           |
  ===== CENTRAL SPINE =====
     |             |
  MESS / LOUNGE  QUARTERS
     |             |
  --- CROSS CORRIDOR ---
     |             |
  ENGINEERING      HR OFFICE [terminal]
     |             |
  RECRUITMENT      MEMORIAL
     |             |
  --- RESERVED BRANCHES ---
```

Physical elevator arrival and exit to exact prior ship screen. Boss controlled directly. Branching connected circulation with adequate clear paths, no tactical state or time change. At most 50 unique randomly sampled eligible named crew (all pooled/instantiated crew included), ambient idle/wander/sit/work, optional bubbles. No scripted raids, processions or celebrations. HR terminal queries complete authorized registry; nonspawned viewer has full dossier without actor. Station roles reuse same registry, logistics and report views. More facilities only after practical core. Emergency Return to Magnum shares cleanup path. Room dimensions, movement and scene loading require native verification.

## Tactical and overlay

Deployment preparation: assigned alias / verified pending or confirmed state. Mission HUD: small optional name and counters, actor-bound speech if enabled. Supply container: quantum tether status, stock-backed receipt and recall eligibility. End report: verified mission outcome, career changes, issue/expended/reclaimed/unresolved quantities. No duplicate normal extraction credit.

Streamlabs composite: transparent single browser source, compact name, optional counters, brief deployment/after-action cards, contextual vote and receipt, optional end-of-shift summary. Native game features work without it. Advanced individual read-only sources optional. Preview is labeled synthetic. No secret or raw chat export.

## Offline and service roles

Recruitment: source Live only / Offline only / Automatic fallback; file status/open folder/reload; branch/type and consent, current preference, specific transfer cost, free return to crew/retire. HR source and role columns/filters. Interventions > Offline Simulation: independent master, check interval, per-event toggle and probability, remaining no-event percentage, last decision, reset preset. Disable while Twitch enabled; no provider identities or loyalty charges from simulated requests. All screens are proposed, not native implementation.

### Default Ambience Dialog

In-game Display: master off by default; deck and mission toggles, scene-wide chance, interval, speaker cooldown, duration, editable local file/reload, isolated preview and source diagnostics. Automatic mode requires Twitch explicitly disabled. Preview labeled local synthetic; no outgoing chat or reward effects. All controls remain wireframes until native implementation.

### Nonmodal personnel processing (v0.11)

Small native status: Processing personnel — 640 / 2,000 [bar] when stable total known; otherwise 640 processed • 96 queued [indeterminate]. Details: created/updated/unchanged/rejected, pending, backpressure, retry reason. Finite import pause/cancel, resume, close while continuing play. Live registration shows ongoing counts. Publish coalesced immutable progress (proposed 4Hz); no database waits on UI. Speech status reports visible target count, coalesced/expired/dropped counts, no raw chat. See PERFORMANCE.md.
