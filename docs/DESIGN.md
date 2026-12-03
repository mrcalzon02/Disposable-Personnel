# Disposable Personnel — End-to-end design v0.7

Status: proposed implementation baseline, 2026-12-02. Supersedes the separate-companion concept. Requirements from the owner are distinguished from configurable engineering defaults. No native hook signature is claimed verified until runtime inspection.

## 1. Non-negotiable requirements

One independent Workshop mod plus required MCM dependency. Workshop subscription installs and automatically loads; no native mod activation step. All integration work belongs inside the mod; no companion executable. The owner has supplied mrcalzon02/Disposable-Personnel as the canonical code repository. Use main, non-destructive updates, readback and exact commit receipts. Native Options tab is primary; MCM provides dependency-compatible registration and a fallback link/settings if supported. Mask every secret/security-code input. Operative names and primary audience presentation are native game features. Optional speech bubbles may appear above their associated in-game actor. Other mods, including Imperium of Man, are optional, not prerequisites. Failure must never prevent ordinary play.

## 2. Runtime and deployment topology

Twitch -> embedded OAuth/Helix/EventSub client -> bounded normalized event intake -> eligibility/recruitment/reward ledger -> safe game-thread dispatcher -> game adapters -> native labels/UI + sanitized read-only snapshots -> embedded loopback widget host -> existing Streamlabs browser source.

Optional Streamlabs events/loyalty and optional Twitch Extension use separately authorized adapters. Any confidential provider client secret remains on developer-operated HTTPS backend, never in the shipped DLL. Twitch viewer panel requests authenticate at backend; the mod connects outbound over TLS. Backend cannot execute arbitrary game commands. No LAN or Internet listener by default. Core Twitch chat and Channel Points and local presentation do not require the backend. Do not require additional software from streamer.

Module responsibilities:
- Bootstrap: automatic load, capability negotiation, isolated initialization/shutdown; no blocking startup.
- GameAdapter: version-specific lifecycle, clone display identity, actors, menus, statistics, actions. Detect hooks independently, fail closed for unsupported mutations.
- NativeUI/McmAdapter: native Options tab, first-run wizard, shared configuration, diagnostics fallback.
- Authentication/Vault: public-client OAuth, rotating token handling, encrypted storage, safe redaction.
- TwitchClient: EventSub WebSocket/Helix, reconnect and dedup; optional outgoing messages.
- StreamlabsClient: optional OAuth, socket events and supported loyalty operations; provider-specific receipts.
- RecruitmentEngine/PersonnelRegistry/DeploymentTracker: stable identities, fair queue, unique mission records and statistics.
- RewardManager/InterventionEngine: durable provider reconciliation and safe actions with policy/limits.
- ModerationEngine: identity/name filtering, message eligibility, deletion/clear handling, local blocklist and suspension.
- NativePresentation: operative label, HUD, deployment and after-action cards, anchored speech bubbles.
- Persistence: transactions, migrations, backup, anonymization; store outside Workshop install.
- WidgetHost/Renderer: local HTML/CSS/JS with read-only sanitized snapshots and optional event stream.
- ExtensionRelay/SDK: optional viewer panel transport, versioned in-process interfaces.
- Diagnostics: capabilities, timestamps, queues, sanitized error categories and synthetic fixtures.

## 3. First-run and activation flow

1. Steam subscriber installs Disposable Personnel and MCM (required-items declaration). Launch Quasimorph; subscribed mods load automatically. Disabled streaming services leave native gameplay unchanged.
2. Open Options > Disposable Personnel from main or pause menu; first-run wizard initializes per-user storage. Select Connect Twitch. Use developer-registered public client ID; browser Device Code Grant with private authorization-code handling. No streamer developer registration. Check signed-in broadcaster and consented scopes before listening.
3. Enable free recruitment, choose optional priority sources. Default automatic recruitment is enabled only when streamer enables integration and provides clear participation notice to viewers, with free opt-out. Create app-owned Twitch rewards when eligible and explicitly enabled. Unsupported account capability disables rewards but not free chat.
4. Enable native operative name/HUD/deployment card; bubbles off by default. Test with synthetic local identity and messages, never real redemptions.
5. Optional Streamlabs overlay: copy generated non-secret loopback URL into one Browser Source, set canvas sizing and preview. Advanced users may add individual sources. Existing scenes remain unchanged. No Streamlabs OAuth for browser source.
6. Optional Streamlabs events/loyalty: separate browser authorization through developer-operated service, select features and check scope/capability. No backend available -> disable only these features.
7. Optional Twitch Extension: install/activate published extension through Twitch dashboard; link using authenticated broadcaster flow. Developer manages hosting and review.
8. Finish and play. Future launches restore configuration and reconnect automatically. Streamer can disconnect/revoke or suspend at any time. Closing game stops embedded services; broadcast widget must gracefully clear/offline.

## 4. Native management UI

Options > Disposable Personnel, top-level tab, scrollable subviews with native styling and usable scaled text:
- Overview: enable/suspend, active operative, mission statistics, next candidate, queue count, provider status, stream mode.
- Connections: Twitch authorize/reconnect/revoke, optional Streamlabs and panel link, masked key/code controls when necessary, widget endpoint status.
- Recruitment: eligibility, recent activity, fair selection, free/priority allocation, reward costs and limits, manual assignment.
- Queue: source and status, reorder/cancel/manual next selection, per-user limits, rejection reason and reconciliation. No paid priority by default.
- Personnel: search, deployments, extractions/deaths/abandonments, titles, opt-out, anonymize/delete, memorial.
- In-game display: names, HUD, cards, speech bubbles, filters, positioning, size, opacity, duration and preview.
- Interventions: per-action permissions, rewards, cooldown, bounded budgets, approval, testing.
- Overlays: optional master and individual browser-source URLs, layouts, scale, sound, previews; never reveal credentials in source.
- Diagnostics: nonsecret version and capability data, last event/connection, retry/recovery status, test fixtures, safe log export.

Use a single settings store; MCM fallback must never display or serialize secret values. UI initialization failure is contained, not fatal to base game. Do not assert MCM supports tab insertion; examine actual installed UI and MCM first.

## 5. Credential security and stream privacy (mandatory)

Password masking is presentation, not encryption. Use actual secure/password input mode of the available UI toolkit (Unity InputField.ContentType.Password or equivalent verified TMP control). Numeric PINs/codes receive equivalent mask. Never merely draw an overlay on top of plaintext text. Mask from first character and on paste, including IME/keyboard handling; do not allow a one-character preview or show-password feature in stream-safe mode. Prefer no reveal capability at all. No plaintext tooltips, validation errors, copy buttons, backing inspector, debug labels or hidden UI duplicates. Never populate stored secrets back into editable fields: show fixed-length configured indicator, Replace/Clear/Disconnect controls. Disable copy/cut of secret fields where supported, allow paste, clear temporary buffers/field on save, cancel, tab close, focus loss or timeout as appropriate. Do not claim managed strings can be perfectly wiped.

Treat API keys, access/refresh tokens, socket tokens, pairing codes, OAuth device codes/user codes, relay keys and session credentials as sensitive. Public Twitch client ID is not a secret. Prefer provider consent flow rather than manual token input. OAuth user codes must be usable privately: open provider verification URL in external browser; if manual transfer is required, use deliberate private-only confirmation and do not display it in captured game UI. Warn that game capture, display capture, clipboard history and browser capture differ; no claim that masking protects a compromised machine or all OS capture. Never automatically manipulate the streamer’s scenes. No actual tokens in example screenshots/tests.

Use Windows user-bound DPAPI or verified OS credential vault (runtime compatibility required); atomic refresh replacement and single-flight refresh, least scopes, TLS certificate validation. If no secure vault available, keep authorization session-only or disable affected service; never fall back to plaintext. No secrets in MCM config, source, Workshop, SQLite personnel records, game saves, overlays, telemetry, exceptions, crash reports, support bundles, URLs or screenshots. Redact Authorization headers, query params and provider payloads; allowlist exported fields. Optional developer backend secrets stay in server secret store. Invalidate/revoke on disconnect where provider supports. Distinguish local deletion from provider revocation. Public repo: no real viewer records, tokens, private logs or licensed game binaries.

## 6. Recruitment and identity

Default enabled mode when connected: collect distinct eligible chatters from official Twitch chat events, select one per new mission; no spam weighting. Inform audience that chat names can be used; !enlist free, !retire opt-out, !status/!merc optional. Filter bots, blocked names, opt-outs and unsuitable names; support manual name alias without altering Twitch identity. Key by broadcaster ID + Twitch user ID, not mutable username. Use native game name when no eligible viewer or adapter unavailable.
Priority requests: separate Twitch Channel Points and optional Streamlabs loyalty queues. FIFO within source, free reservation policy, one pending per viewer, no random paid chance or monetary exchange. Proposed defaults: 60-minute activity window; at least 50% free slots when eligible; exclude previous three assignments unless no alternative; max 20 pending priority requests; 1000 Twitch points, 500 Streamlabs credits, configurable. Direct monetary sponsorship off; not a 1.0 dependency and must be policy-reviewed before enabling. A tip is not an automatically refundable payment or verified Twitch identity. No pay-to-win requirement or mandatory subscription.

Lifecycle: new mission detected -> select/reserve candidate -> durable pending assignment -> apply presentation at verified native boundary -> verify actor and durable mission identity -> commit assignment -> announce -> fulfill associated provider request -> track -> finalize once. Stable mod deployment ID plus save/profile/campaign and native mission identity. No name reroll or duplicate charge on floor change/resume/load. New mission gets a fresh assignment even if same archetype. Distinguish player death/extraction/abandonment/other outcomes. Preserve original clone identity, template, perks, inventory, health and save references. If crash between apply and receipt, reconcile persisted identity before retry; if uncertain, hold for review, don't blindly repeat.

## 7. Native presentation (primary), optional in-world chat

Native presentation comes first: display assigned viewer on deployment preparation/confirmation, active operative HUD and relevant character panel, in-world nameplate where enabled, mission-end summary and personnel registry. Name is a display alias bound to mission/actor; never mutate template ID or global clone record. Fallback native HUD/nameplate if safe native field substitution unavailable; show capability status rather than silently claiming full integration. Names are plain text, sanitized for markup, control/bidi characters and length, with safe font fallback/truncation. Respect hide-all and stream-safe switches.

Speech bubbles are optional native visual effects, disabled by default. Default source: only messages from the Twitch user assigned to the active operative, matched by immutable user ID, not matching names. Other registered allied actors can receive their own sponsor's bubbles only if a valid actor-to-viewer binding exists; never imply a random viewer controls an enemy, nor impersonate a viewer. Optional separate general chat panel/radio channel for other chatters. Do not relay commands, secrets, links, blocked terms, moderation-deleted messages or unrestricted markup into the world. Treat chat as untrusted data. Provide scope choices Off / operative only / opted-in mapped actors, and optional prefix-triggered speech mode. Source attribution and moderation always enabled. No invented speech attributed to viewer.

Presentation flow: provider message -> normalized user/message IDs and text -> moderation and optional short delay -> current deployment/actor binding -> bounded presentation queue -> main-thread world-to-screen projection anchored to actor head -> timed fade -> recycle. Prefer reuse of native speech UI if safely accessible; otherwise pooled mod-owned UI, billboard/screen-space placement, safe area, zoom-aware sizing, occlusion and visibility checks. Never reveal hidden entities or change simulation, AI or turn timing. Limit length (proposed 120 visible characters), one active bubble per actor, 3-second per-actor cooldown, 4-second lifetime, max 4 concurrent visible bubbles globally and bounded queue; expire stale messages rather than backlog flooding. These defaults are tunable; separate real-time UI clock from game turns. Hide during menus/load/screens with no visible actor, on death, floor transition, pause (configurable), disconnect, moderation clear or emergency suspend. No bubble persistence or raw message history by default. Event deletion/clear removes pending and visible matching IDs where supported; moderation cannot guarantee nothing inappropriate ever appears, so support preview/approval mode and instant kill switch. Optional visible nameplates on/off independent of chat. No effect on gameplay stats or collision.

## 8. External integration contracts

Twitch: developer registers public game integration once. Device Code Grant POST https://id.twitch.tv/oauth2/device then /oauth2/token, validate /oauth2/validate, revoke /oauth2/revoke. User access token for EventSub WebSocket wss://eventsub.wss.twitch.tv/ws; register via POST https://api.twitch.tv/helix/eventsub/subscriptions. Installed chatbot reads own channel with user:read:chat, optional user:write:chat only when enabled; broadcaster and reader conditions match authorized IDs. Resolve users via Helix /users. Subscribe channel.chat.message, supported chat deletion/clear, custom reward redemption add/update and optional stream online/offline, moderation, cheer/sub notifications with appropriate scopes. Custom rewards /channel_points/custom_rewards and /redemptions use channel:manage:redemptions for app-owned reward creation/update (read-only scope when only reading), subject to Affiliate/Partner eligibility. Do not fulfill until actual verified assignment/action. Cancel eligible unfulfilled requests on reject/expiry. WebSocket welcome/keepalive/reconnect/revocation handling, dedup message IDs, re-subscribe after unexpected disconnect, reconcile outstanding rewards. HTTP 401 refresh/re-authorize; 429 respect rate limit; bounded backoff. Twitch origin authoritative for Twitch events duplicated by other providers. Do not store raw event payloads unnecessarily.

Streamlabs: embedded read-only browser source, no API consent for overlays. Optional OAuth/event/loyalty adapter via developer backend where confidential app credentials required. Candidate interfaces to validate against current provider docs/account: /api/v2.0/socket/token, sockets.streamlabs.com Socket.IO, /api/v2.0/points and /points/subtract, /alerts. Confirm exact endpoint/scopes, identity mapping and compensation support before implementation. Never silently charge or retry an ambiguous debit; durable reservation, verified debit, explicit compensation/review. Separate credits and Twitch points. If provider lacks reliable semantics, disable paid/credit action. No automatic native alert by default.

Twitch Extension: optional developer-hosted HTTPS panel/backend, Extension Helper signed viewer authorization verified on server, account linkage/consent for identity, isolate channels, allowlisted requests and outbound mod relay, replay protection, rate limits and revocation. No audience arbitrary RPC. Free queue, stats, voting and preferences; panel requires platform testing/review. Core unaffected if host unavailable.

Local widget protocol proposal: bind 127.0.0.1 with stable configurable port (18470 proposed); validate Host and restrict routes/methods, no CORS wildcard or control endpoints, no credentials or PII beyond intended display aliases in snapshots. No remote binding/port forwarding by default. GET /widget/all, /widget/operative, /widget/queue, /widget/report, /widget/memorial, /widget/vote, /v1/public/state, /v1/public/events (SSE or bounded polling). Versioned sanitized DTOs, heartbeat/stale clear, output encode all text, CSP/local assets, no external scripts. Browser source supplementary; native labels and announcements work without Streamlabs. One default transparent overlay URL; independent widgets optional. Layout presets and native preview; no permanent obstruction of game capture. Overlay host must not serve credential fields or raw chat. Multi-PC setup deferred unless separately designed and authenticated.

## 9. Game adapter and data contracts

Actual signatures require stable/beta assembly inspection on authorized runner. Contracts: bootstrap; main and pause Options; save/profile load; clone selection; mission prepare/start/resume; actor spawn/despawn; camera/UI projection; floor transition; kill attribution; damage; item recovery; extraction/death/abandon; shutdown. Use Harmony only where supported, isolate each patch, no broad mutation or tick polling. On unavailable hook disable specific capability and surface diagnostic; no fake metrics.

Proposed versioned internal DTOs: ProviderEvent(provider,eventId,broadcasterId,viewerId,kind,receivedAt); RecruitmentRequest(requestId,source,viewerId,redemptionId,state,expiresAt); Deployment(deploymentId,campaignId,nativeMissionId,viewerId,displayAlias,startedAt,outcome); ActorBinding(deploymentId,actorId,viewerId); SpeechMessage(messageId,viewerId,normalizedText,expiresAt); InterventionRequest(actionId,definitionId,deploymentId,source,state); PublicSnapshot(schemaVersion,revision,operativeAlias,missionStatus,publicStats,queueSummary,updatedAt). Never place credential values in DTOs.

Persistence: proposed SQLite if compatible, otherwise transaction-like atomic journal and snapshots. Record broadcaster, personnel, deployment, stats, achievements, requests, reward definitions, receipts, sessions and intervention outcomes. Separate per-account/profile contexts. Durable outbox/inbox and unique provider IDs. Data minimization, local retention settings, anonymization/deletion; no raw chat persistence. Automatic integrity checks, backup, migration and recovery outside Workshop. Never overwrite game save. No test real records. State transitions queued/reserved/applied/verified/fulfilled or canceled/expired/reconciliation_required; ambiguous results must not re-execute.

## 10. Audience actions and interoperability

Optional catalog: free votes for contracts/requisitions, supply packs (food/ammo/medicine/equipment), supported allies/hostiles, hazards/quasimorphosis, bounties, emergency extraction, faction-themed actions, cosmetic memorial/commendations. Disabled by default. Define action schema, eligible states, permitted quantities, cooldown, global per-mission budgets, expiry, capability/version, optional moderator/operator approval, safe handler and independent success verification. Network workers never mutate Unity/game objects. Main-thread bounded queue at safe lifecycle/turn boundary; no network or storage wait on simulation thread; durable intent/receipt coordinated asynchronously. Reject unsupported, stale, malformed, duplicate or cross-campaign requests. Stop accepting and clear pending presentation on suspend; reconcile authorized pending redemptions safely. No arbitrary code, console, path or unrestricted object IDs.

SDK proposed interfaces: RegisterIntervention, RegisterMissionAdapter, RegisterFactionEventPack, RegisterPersonnelAchievement, GetActiveOperative, GetDeploymentContext, PublishMissionStatistic, PublishAudienceNotification. Versioned capability discovery and validation. Optional Imperium content pack (Munitorum, Mechanicus, Medicae, Inquisition, Chaos, themed records/overlays); independent install, no core dependence. Other mods do not receive credentials.

### Stock-backed logistics

All item call-ins are mandatory save-local transfers from real Magnum stock, never free item grants. Quantum-locked containers permit crew recall of unclaimed contents. Automatically reclaim unused intact dispatched supplies and reconcile normal extraction, consumption, destruction and uncertain ownership without duplication. See [Magnum logistics](LOGISTICS.md) for inventory conservation, item provenance, lore, native and provider integration, and acceptance.

## 11. Release and maintenance

Developer builds package with verified game runtime, MCM required item, safe defaults and only redistributable dependencies. Steam updates never overwrite external state. Main-branch build/readback; headed Windows runner required for menu, nameplate, bubbles and Streamlabs preview evidence. Stable and beta capability-specific compatibility; no mandatory beta feature. Automated tests and sanitized evidence in GitHub artifacts, no secrets. Production Twitch registration, account authorization, Streamlabs service, Extension review and Workshop publication remain outstanding. See ACCEPTANCE.md.

## Reference entry points

- Twitch game plugins: https://dev.twitch.tv/docs/game-engine-plugins/
- Twitch OAuth: https://dev.twitch.tv/docs/authentication/getting-tokens-oauth/
- Twitch installed chat clients: https://dev.twitch.tv/docs/chat/authenticating/
- Twitch EventSub: https://dev.twitch.tv/docs/eventsub/ and https://dev.twitch.tv/docs/eventsub/reference/
- Twitch Helix: https://dev.twitch.tv/docs/api/reference/
- Twitch Extensions: https://dev.twitch.tv/docs/extensions/
- Streamlabs developer documentation: https://dev.streamlabs.com/
- Unity password input: https://docs.unity3d.com/2017.4/Documentation/ScriptReference/UI.InputField.ContentType.html

These are implementation reference entry points, not proof of live integration. Twitch public-client and installed chat authentication, and Unity password mode are documented; installed runtime and optional provider capabilities still require verification.

## 12. Magnum Personnel Deck

The owner requested an optional walkable room aboard the Magnum, accessible by a dedicated ship management button and physical elevator, with the boss under direct player control and viewer-named NPC crew milling about. Branching corridors provide expansion room; the deck instantiates at most 50 randomly sampled eligible crew, regardless of channel/registry size. The physical HR terminal exposes the complete retained roster through asynchronous searchable, paginated and virtualized records, not additional NPCs. The [Personnel Deck specification](PERSONNEL-DECK.md) defines its isolated scene lifecycle, elevator entrance/exit, reuse of the registry and speech bubbles, safeguards and acceptance. This is not a tactical mission and must not trigger recruitment assignment, redemption, game time, or clone state changes.

## 13. Personnel progression and engagement

The [engagement specification](ENGAGEMENT.md) defines source-attributed career metrics, cosmetic ranks and achievements, optional audience participation, useful ship facilities, private corporate analytics, highlight bookmarks/optional provider markers and session reports. The owner asked to simplify most contextual interactions: keep ambient crew idle/wander/sit/work and optional speech bubbles, no default choreographed viewer arrivals, processions, ceremonies or reactions. Preserve the existing population cap and logistics conservation rules. No artificial engagement, individual watch-time inference or compulsory monetization.

## 14. Service classifications and offline play (v0.9)

[Offline recruitment and simulation](OFFLINE-RECRUITMENT.md) adds a free random initial crew/clone/bot classification, loyalty-funded specific transfers, free noncombat/retirement, optional local name file, and explicitly opt-in simulated audience interventions when Twitch is disabled. These rules supersede unrestricted enlistment. No fabricated provider activity or free stock; preserve the 50-crew cap.
