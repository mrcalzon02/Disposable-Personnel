# Personnel progression, audience participation and corporate analytics

Design extension v0.7, 2026-12-02.

The owner broadly accepted the proposed engagement metrics and additional features while rejecting most elaborate small contextual interactions. Keep the Magnum understated. The following feature catalogue is a staged design, not an assertion that features have been implemented or that every suggested threshold is owner-approved.

## 1. Product principles

Participation is voluntary and free by default. Engagement should follow from a meaningful persistent fictional career and entertaining campaign choices, not spam, payment pressure or compulsory attendance. No paid gameplay advantages, fake viewership, message-count farming, punitive streaks, artificial scarcity, or random paid chances. Predictions are free, non-wagering participation with cosmetic recognition only. Never confuse a viewer-named clone's performance (played by the broadcaster) with actions the viewer actually took. Maintain privacy, consent, retirement and anonymization controls from the core specification.

## 2. Personnel career data

Extend the existing registry with verified, source-attributed events and derived counters, not a separate identity system:
- First registered date; count of distinct sessions with an eligible voluntary participation event (not watch time).
- Assigned deployments, completed missions, extractions, casualties, abandonment, player-attributed kills, longest verified deployment survival, most difficult verified completed mission, and other supported mission statistics.
- Logistics sponsorship/requisitions, dispatched and reclaimed quantities, recovered assets, votes and accepted community contributions. Link stock-backed receipts from LOGISTICS.md; separate sponsor activity from operative statistics. No fictitious valuation where game data is unavailable.
- Number of distinct deck visits represented, cosmetic affiliations, commendations, and career milestones. Deck appearances do not imply viewing or attendance.
- All counters derive from unique durable event/deployment IDs. Define the event's owner, source, eligibility, time and outcome. Replays/reloads never increment twice. Unknown/unavailable metrics are marked unavailable, not zero. No real-world identity inference or raw chat history required.

Proposed display fields: personnel ID, alias, rank, titles, first service date, deployments/extractions/KIA, personal bests, participation contributions, and earned distinctions. Private operator controls for records and retention; public snapshots expose only opt-in display data and aggregate fields.

## 3. Ranks, titles and achievements

Cosmetic progression. Initial proposed rank thresholds (tunable, validate feasibility): Applicant (registered), Probationary Employee (first deployment), Contract Operative (5 completed deployments), Veteran Asset (10 successful extractions), Senior Specialist (25 successful extractions), Corporate Legend (50 successful extractions). Evaluate in order from durable records. Rank is presentation only; no stat bonuses or priority queue effect.

Proposed achievements: Expendable (first death), Unfortunate Statistic (death within 10 verified turns), Repeat Offender (10 deaths), Against All Odds (extraction below 10% health), Fiscal Responsibility (completed mission with no consumed requisitioned supplies; require an actual requisition for this distinction), Naked Ambition (verified unarmored completion), Corporate Immortality (100 deployments), Walking Liability (five consecutive failed deployments), and Employee of the Shift/Month (transparent operator-approved criteria). Only enable rules with reliable native statistics. Deduplicate award IDs; no achievement requires deliberate self-sabotage, and no leaderboard penalizes real viewers. Allow streamer and individual to hide unflattering titles. Earned medals/insignia may appear in dossiers or optional restrained nameplate icons; no new animation system for ranks. Quiet summary at mission end; optional brief notifications, default no recurring pop-up spam.

## 4. Magnum facilities and expansion

Reuse the 50-NPC hard ceiling, random selection, branching corridor layout, elevator and scalable HR registry in PERSONNEL-DECK.md. Facilities are interactable terminals/views, not separate simulations. Initial useful functions: HR (full roster), recruitment desk (queue), quartermaster (real available save stock, requisition receipts), memorial (clone records). Existing mess hall/lounge and bunks/engineering areas are primarily ambient scenery. Later optional rooms or combined terminal tabs: trophy/archive (records and achievements), auditorium (active votes/announcements), medical records (verified deployment injuries), executive office (aggregate performance), communications (integration status). Reuse shared stores and screens; do not introduce additional crew allocation per room or duplicate menus/databases. Any room expansion retains navigation and performance gates.

## 5. Ambient interactions — deliberately limited

Default NPC behaviors remain idle, wander, sit, work and station return. Player approaches/selects an NPC to inspect a dossier or issue an explicit commendation. Optional existing moderated speech bubbles and optional small static rank/nameplate indicators. Use existing compatible native animations only. No bespoke choreography for individual viewers, no automatic elevator arrivals on registration/raid, no scripted deployment procession, no group memorial gatherings, no coordinated celebrations or forced reactions to chat. No constant attention-seeking notifications. A raid may optionally produce a single quiet aggregate announcement in overlay/report, never a mass spawn. Default viewer-triggered emote commands are out of initial scope; revisit only if expressly desired and existing animations can be reused with strict limits. No ambient effect changes simulation state or impedes navigation. Keep the boss's ordinary controls available throughout.

## 6. Optional audience modules

All disabled until explicitly enabled where they affect game decisions. Reuse normalized provider events, deduplication, bounded queues, identity checks, safe game-thread actions and operator approval.
- Contract committee: vote on currently available native contracts; display results; streamer decides whether to accept.
- Equipment committee: vote among verified available inventory-backed loadout options; recheck stock and equip validity; no free equipment.
- Mission forecasts: free predictions of supported outcomes, e.g. extraction, kills bracket, or survival; close at a clear pre-outcome boundary, settle from durable verified mission data, void ambiguous outcomes, cosmetic results only. No wagers, payouts or chance-based paid participation.
- Corporate bingo: opt-in boards of verified stream/mission events, cosmetic completion only, no incentive to deliberately fail missions or spend.
- Community objectives: shared progress toward transparent supported milestones; no monetary gate, no punitive deadlines.
- Bounties: moderated proposals from an allowlist of safe mission objectives, operator acceptance, verify actual completion. No arbitrary commands or free item generation; any item reward follows LOGISTICS.md.
- Commendation nominations and moderated memorial/incident messages: approval before display, length and rate limits, editable/removeable by operator. No public raw-chat archive.
- Personnel customization and department affiliations: approved callsigns and compatible visual cosmetics; honor privacy/opt-out. Engineering/security/logistics/administration are cosmetic labels, not gameplay jobs, privilege, pay, hierarchy or priority.
- Optional honorary corporate elections: free nominations/votes, cosmetic temporary designation only; no moderator/security privileges. Later expansion, not required for core release.

All vote/campaign rules have explicit start/close, eligible identities, one ballot or explicitly allowed vote changes per viewer, tie/void behavior, deterministic outcome receipts and moderation. No counting repeated chat messages as additional participation. All providers share the core pipeline; Streamlabs tips/credits and Channel Points never bypass eligibility, safety, or save-specific stock.

## 7. Corporate Analytics (private)

Add a native management subview for per-session and historical aggregate metrics: distinct observed participants, returning participants, new personnel, unique votes/ballots, accepted interventions by type, fulfilled/canceled/reconciliation-required rewards, queue wait distributions, mission outcomes, requisition use and reclamation. Define denominators and measurement windows (e.g. returning participants are those with a prior recorded participation session; show observed participants rather than all viewers). Streamer may optionally enable sampled aggregate Twitch concurrent viewer count where authorized/available; correlate timestamps descriptively with mission events, not claim causal effects. Provider rate limits and outages produce missing samples, not zero. No individual watch-time estimates, tracking silent viewers, inferred personal attendance, chat frequency rankings or cross-channel identity profiling.

Use asynchronous bounded queries, aggregate snapshots, pagination and retention settings. Analytics never allocate NPCs or read every raw event on each frame. Aggregate dashboard and session charts are private by default; only explicitly selected fields appear in optional overlays/exports. Support export of sanitized summary without credentials or private records.

## 8. Highlight markers and session recap

Optional highlight nominations and automatic marker candidates for verified significant mission events (record, close extraction, dramatic death, accepted intervention, milestone). Streamer may enable provider submission, with moderation, rate limits, dedup, short sanitized labels and explicit consent for the required write permission. Verify current Twitch marker API, scopes, broadcast/VOD eligibility and rate behavior before implementation; fallback to local timestamped bookmarks when unavailable. No guarantee of clips or VOD creation. Local bookmarks and marker status visible privately.

End-of-shift report: completed contracts, assigned operatives, outcomes, casualties, verified kills, stock-backed requisitions and recovered supplies, new participating personnel, commendations and optional operator-selected employee of shift. Derive from durable session boundaries and receipts. Native report first; optional Streamlabs ending-scene widget, copyable sanitized text, later image export if supported. Do not announce private analytics unless operator chooses. Report appearance and notifications are optional and unobtrusive.

## 9. Implementation order and gates

Core: durable mission/personnel metrics and opt-in free progression, native records, session aggregation and recap. Then useful terminals, nonintrusive presentation and local highlight bookmarks. Add provider markers after verifying current authorization. Next implement votes, forecasts and community objectives via shared safe action pipeline. Later cosmetics/departments, optional bingo, honorary elections, approved memorial and incident submissions. Existing Twitch chat, Channel Points, Streamlabs, embedded overlays, secure native management, stock-backed call-ins and Personnel Deck remain in scope. No standalone application, forced animations or public hosting requirement for core.

Acceptance: synthetic distinct/repeated/replayed event sequences, source attribution, unavailable stats, achievement threshold edges, reload and duplicate protection, opt-out/anonymization, vote tie/void/duplicate and approval, provider disconnect and marker failure/local fallback, sanitized report exports, async large-roster queries. Check headed presentation on authorized runner, including quiet default display, no automatic NPC choreography, and unchanged 50-actor cap. Verify native stats and safe inventory rules before enabling dependent features. No claim of actual integration, performance or release readiness until measured/tested.

Engineering choices pending review: exact rank thresholds, title names, analytics retention and sampling cadence, optional room arrangement, voting rules and which later modules enter 1.0. No new executable code or live platform changes in this design update.
