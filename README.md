# Disposable Personnel

A standalone Twitch-connected Quasimorph mod, with optional Streamlabs integrations.

*Your participation is voluntary. Your survival is optional.*

## Project status

The portable build includes a campaign-independent SQLite personnel registry, separate operations and analytics databases, participation controls, the Twitch chat service and the offline import panel. The Portable core workflow packages the tested assemblies after its fixtures pass. Workshop installation and a live broadcaster sign-in still require qualification.

## Product contract

- Steam Workshop subscription installs and automatically loads the mod; MCM is a required Workshop dependency.
- Dedicated native **Options > Disposable Personnel** console, available in main and pause menus. MCM provides compatibility/fallback access, not a separate management application.
- No companion executable, runtime installer, user-created developer app, public port, or manual server administration.
- The game itself displays viewer-assigned operative names and optional moderated in-world speech bubbles. Streamlabs browser sources supplement rather than replace native presentation.
- Optional walkable Magnum Personnel Deck: control the boss, meet up to 50 randomly selected viewer-named crew, explore branching corridors, browse the complete roster via an HR terminal, and use a physical elevator to enter and return.
- Stock-backed supply call-ins use only the active save's Magnum inventory; quantum-locked containers permit crew recall and unused-supply reclamation.
- Fresh deployments recruit viewers automatically when enabled; an existing mission keeps its operative across floor transitions and reloads.
- All secret entry uses password masking, and secrets never enter Git, Workshop assets, logs, saves, or public overlay state.
- Vanilla play remains unaffected when integrations are disabled, unavailable, or incompatible.

Read [design specification](docs/DESIGN.md) and [acceptance and development gates](docs/ACCEPTANCE.md). See [Magnum Personnel Deck](docs/PERSONNEL-DECK.md) for the native social-space design. See [Magnum logistics](docs/LOGISTICS.md) for stock-backed call-ins and quantum recall. See [personnel progression and engagement](docs/ENGAGEMENT.md) for cosmetic careers, optional audience activities, analytics, reports, and restrained ambient behavior. See [implementation blueprint](docs/IMPLEMENTATION.md) and [native wireframes](docs/UI-WIREFRAMES.md). See [offline recruitment and simulation](docs/OFFLINE-RECRUITMENT.md) for service classifications, local name lists and configurable offline events. Main is the canonical branch. No release claims without readback and actual evidence.

## Planned source layout

```
src/Mod/              bootstrap, game adapters, native UI, MCM
src/Core/             recruitment, personnel, deployments, receipts
src/Providers/        Twitch, optional Streamlabs and extension relay
src/Security/         credential vault, moderation, authorization
src/Presentation/     native HUD, world labels, speech bubbles
src/ShipDeck/         optional Magnum room, elevator, crew
src/WidgetHost/       read-only local Streamlabs feeds
src/IntegrationSDK/   optional third-party mod contracts
assets/              UI, widgets, themes, localization
hosted/              optional developer-operated services
integrations/         optional Imperium content pack
workshop/            distribution metadata
tests/               automated and headed acceptance
docs/                design and evidence
```

The layout includes planned modules. Use references from an authorized installation when building the native test package. Keep game binaries outside the repository and package.

## Portable foundation

Initial code under `src/Core` models crew sampling, roster paging, deployment receipts and supply-lot conservation. It is not wired to Quasimorph, providers or durable persistence. Run the synthetic harness with `dotnet run --project tests/Core.Tests/Core.Tests.csproj -c Release`; inspect the actual CI result for the commit rather than assume it passed. The `netstandard2.0` game-core target is provisional. `tools/Inspect-GameRuntime.ps1` inventories authorized local runtime assemblies read-only; the actual native hook matrix is still required.

### Offline and service-role foundation (v0.9)

Portable models now include service-role catalog/preferences, exact clone/bot eligibility checks, local name-file parsing, source fallback and offline probability scheduling. These are reference models only; the live game adapter, on-disk import, persistent role/receipt journals, actual loyalty transactions and native intervention execution are not yet implemented. See [offline specification](docs/OFFLINE-RECRUITMENT.md) and [example name file](config/offline-names.example.txt).

### Default Ambience Dialog (v0.10)

Optional offline-file personnel dialogue and synthetic bubble fixtures: [specification](docs/AMBIENCE-DIALOG.md), [editable example](config/ambience-dialog.example.txt), portable parser and scheduler under src/Core. Independent of simulated gameplay events. Native file loading/rendering remain outstanding.

### Audience-scale performance (v0.11)

[Performance specification](docs/PERFORMANCE.md): visible-only speech tickets and bounded latest-message routing, progressive background personnel admission and real progress counters. Portable models compile independently of the game; actual provider intake, DB worker, native culling, progress UI and headed profiling remain required.

### Progressive registration storage (v0.12)

[Registry persistence](docs/REGISTRY-PERSISTENCE.md) adds a real background finite-import worker, checksummed local batch journal, immutable progress and offline UTF-8 file reading. Initial roles survive restarts and repeated import. Portable tests run synthetic files; native progress rendering, live intake, consent/transfer transactions, indexed HR and actual runtime integration remain outstanding.

### Human Resources search foundation (v0.13)

[HR query and snapshots](docs/HR-QUERY.md) adds immutable committed roster indexes, background latest-only searches, role/source/presence filters, cached paging and read access during ongoing imports. Native terminal and dossier rendering remain outstanding.

### Durable preferences (v0.14)

[Personnel preferences](docs/PERSONNEL-PREFERENCES.md) adds journaled free role/consent/retirement actions and verified-transfer receipt replay, with revisions in HR snapshots. No actual provider debit or game integration; global settlement, reliable worker dispatch and native controls remain pending.

### Continuous registry worker (v0.15)

[Registry coordinator](docs/REGISTRY-COORDINATOR.md): one background journal owner, independently bounded registration and free preference lanes, registration pause/resume, operation tickets, graceful drain and committed snapshots. Pending queues are not durable; paid provider settlement and native/provider integration remain outstanding.

### Normalized chat intake (v0.16)

[Chat intake](docs/CHAT-INTAKE.md) connects validated synthetic Twitch metadata to bounded registration, priority free enlistment, revision-bound personnel commands and visible speech. Live OAuth/EventSub transport, durable opt-out and provider inbox, native presentation and actual game verification remain outstanding.

### Automatic participation and voluntary restrictions (v0.17)

[Participation policy](docs/PARTICIPATION.md): automatic eligible chatter recruitment, free crew-only/retirement, durable pre-registration ID-only restrictions, pending selection gates and optional enemy-pool eligibility. Native actor removal, actual enemy naming and live provider authorization remain outstanding.

### Twitch transport (v0.18)

The embedded provider now contains real public-client Device Code authorization, account/scope validation, session-only token rotation/revoke, Helix WebSocket subscription creation, bounded EventSub reception, retry/reconnect, and chat JSON dispatch to the registry/speech intake. All network operations are asynchronous; no companion or native-entry-point work. Use a developer-registered public client ID and authorized broadcaster. Token vault, production app registration/authorization, reliable provider command inbox, native visibility/UI and live account acceptance remain outstanding. Reconnect may lose old-socket buffered events; do not claim lossless delivery. No live requests in fixtures.

### Twitch sign-in and reconnect (v0.19)

The host creates one `TwitchPersonnelService.ForProfile` per active profile, supplying the existing broadcaster journal path, role catalog, moderation policy and visibility callbacks. `RunAsync` with a private browser callback starts sign-in and discovers the broadcaster from Twitch. On game startup, passing a null browser callback resumes a saved grant or returns `AuthorizationRequired`. Chat starts after the scoped roster and participation restrictions have loaded. Cancel the lifetime token to suspend. `DisconnectAsync` forgets the local grant and reports Twitch revocation independently.

Windows Credential Manager holds the rotating refresh grant for each app and profile. Unsupported platforms can use session-only authorization. Chat arriving during subscription setup and server-directed socket handover is processed by the same intake. Unexpected connection loss can still lose events. The portable fixtures exercise the service using simulated Twitch endpoints and a real personnel journal. A live broadcaster and an installed game have yet to exercise this path.

### Viewer databases (v0.20)

Twitch recruitment and offline imports share the broadcaster/profile roster across campaign saves. The mod keeps verified deployments and logistics in a separate operations database. Careers and session reports consume durable mission receipts in bounded pages. Existing journal users can import their roster and consent history on the background worker. See [database locations, upgrade behavior and worker APIs](docs/DATABASES.md).

### Offline roster processing

The offline import panel reads progress from committed SQLite batches. It offers pause, resume and cancel, and retains committed records when an import is canceled or retried. See the [processing contract](docs/PERFORMANCE.md#offline-import-panel).

Open **Disposable Personnel** in Quasimorph Options or via its button in the Mod Configuration Menu. Both entry points share the local offline profile and the active import. The test package reads `DisposablePersonnel/offline-names.txt` under the OS user's local application data directory. Copy [the example file](config/offline-names.example.txt) there for a synthetic smoke test.

```sh
python tools/build_native_test_package.py --managed "/path/to/Quasimorph_Data/Managed" --output "artifacts/DisposablePersonnel-native-test.zip"
```

Build against the authorized installation intended for the test. The ZIP includes the mod manifest and its five assemblies, and the manifest declares MCM. Testing still needs to verify input in the main and pause options, including reopening during a 10,000-name import. See the [runtime probe](docs/IMPLEMENTATION.md#4-runtime-discovery-contract) and [acceptance gates](docs/ACCEPTANCE.md#required-edge-cases).

**Twitch Connections** uses the project's registered public application ID in `config/twitch-public-client-id.txt` by default when packaging. A developer can override it with `--twitch-client-id` or explicitly build a disconnected package with `--offline-only`. No app secret or user authorization is included. Sign in opens Twitch approval in the browser if needed; **Resume saved pairing (no browser)** attempts only the locally stored grant and does not start new device authorization. After confirming the participation notice in chat, enable recruitment to collect crew records in the signed-in broadcaster's database. Offline roster controls remain in the same panel. See the [development checkpoints](docs/DEVELOPMENT-CHECKPOINTS.md) for live acceptance and the remaining mission, speech, results, and release work.

### Native HR roster browser (v0.21)

**Personnel registry** reads an existing SQLite database on a worker. It uses the import worker's committed snapshots during import and displays eight reusable rows with name search, eligibility, paging and Refresh. Refresh reads the latest committed records from storage. The reader checks the database type and profile before loading rows. A missing database opens as an empty roster without creating files. The MCM entry uses the same browser and import controls as Options. Headed interaction checks remain part of the [native smoke test](docs/ACCEPTANCE.md#native-offline-import-smoke-test).

The native Options adapter selects the earlier reference's Show(Action)/IsViewActive interface or the installed Steam runner's metadata-verified private OnEnable() signature. The game-load and headed UI acceptance remain separate from compilation. The metadata-only probe in tools/NativeOptionsProbe does not execute game assemblies.
