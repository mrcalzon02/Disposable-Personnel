using System;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Providers
{
    public enum TwitchRevocation { NoAuthorization, Confirmed, Unconfirmed }

    public sealed class TwitchDisconnectResult
    {
        public bool LocalCredentialsCleared { get; }
        public TwitchRevocation ProviderRevocation { get; }

        internal TwitchDisconnectResult(bool cleared, TwitchRevocation revocation)
        {
            LocalCredentialsCleared = cleared;
            ProviderRevocation = revocation;
        }
    }

    // One service per mod profile. Twitch validates the broadcaster before opening the registry.
    public sealed class TwitchPersonnelService
    {
        private readonly object gate = new object();
        private readonly TwitchApi api;
        private readonly ITwitchCredentialVault vault;
        private readonly Func<string, RegistryCoordinator> openRegistry;
        private readonly Func<RegistryCoordinator, Action<TwitchAccessSession>, Action, TwitchChatConnection> createConnection;
        private CancellationTokenSource stop;
        private Task<TwitchConnectionPhase> running;
        private Task<TwitchDisconnectResult> disconnecting;
        private TwitchAccessSession current;
        private string knownAccountId;
        private TwitchChatConnection connection;
        private RegistryCoordinator registry;
        private int persisted;
        private int phase;
        private string pairingFailure;

        public TwitchConnectionPhase Phase => Volatile.Read(ref connection)?.Phase ??
            (TwitchConnectionPhase)Volatile.Read(ref phase);
        public bool SavedForRestart => Volatile.Read(ref persisted) != 0;
        public string PairedAccount
        {
            get
            {
                var session = Volatile.Read(ref current);
                return session == null ? null : (session.Login == null ? "ID " + session.UserId : "@" + session.Login);
            }
        }
        // Fixed UI-safe messages only; never expose provider responses.
        public string PairingFailure => Volatile.Read(ref pairingFailure);
        public PersonnelReadIndex Roster => Volatile.Read(ref registry)?.ReadIndex;
        public PersonnelDatabaseFiles RosterFiles => Volatile.Read(ref registry)?.DatabaseFiles;

        // Capture the actual worker, not merely its channel ID. A later sign-in or
        // recruitment-policy generation must never resurrect an old assignment scope.
        public TwitchMissionScope OpenMissionScope(ServiceRoleCatalog roles, Func<bool> permitted)
        {
            if (roles == null || permitted == null) throw new ArgumentNullException();
            var worker = Volatile.Read(ref registry);
            if (worker?.DatabaseFiles == null) return null;
            bool ActiveScope() => permitted() && ReferenceEquals(worker, Volatile.Read(ref registry)) &&
                (Phase == TwitchConnectionPhase.Connected || Phase == TwitchConnectionPhase.Reconnecting) &&
                worker.Status.Phase == RegistryWorkerPhase.Running;
            return ActiveScope() ? new TwitchMissionScope(worker, roles, ActiveScope) : null;
        }

        public static TwitchPersonnelService ForProfile(TwitchApi api, string profileId,
            ServiceRoleCatalog roles, Func<TwitchChatMetadata, ChatPermissions> policy, Func<string, bool> moderate,
            Action<TwitchChatIntake, long> workerTick = null, Action<ChatIntakeResult> onCommand = null,
            bool automaticRecruitment = true, bool requireSayPrefix = false)
            => ForProfile(api, profileId, null, roles, policy, moderate, workerTick, onCommand,
                automaticRecruitment, requireSayPrefix);

        // Existing hosts can supply their v0.19 journal locator for one-time import.
        // New writes go to the same application-data database as the overload above.
        public static TwitchPersonnelService ForProfile(TwitchApi api, string profileId,
            Func<string, string> journalPath, ServiceRoleCatalog roles,
            Func<TwitchChatMetadata, ChatPermissions> policy, Func<string, bool> moderate,
            Action<TwitchChatIntake, long> workerTick = null, Action<ChatIntakeResult> onCommand = null,
            bool automaticRecruitment = true, bool requireSayPrefix = false)
        {
            if (api == null || roles == null) throw new ArgumentNullException();
            return new TwitchPersonnelService(api, new WindowsTwitchCredentialVault(api.ClientId, profileId),
                userId => RegistryCoordinator.StartForProfile(PersonnelDatabaseFiles.ForProfile(userId, profileId),
                    roles, journalPath?.Invoke(userId)),
                policy, moderate, workerTick, onCommand, automaticRecruitment, requireSayPrefix);
        }

        public TwitchPersonnelService(TwitchApi api, ITwitchCredentialVault vault,
            Func<string, RegistryCoordinator> openRegistry, Func<TwitchChatMetadata, ChatPermissions> policy,
            Func<string, bool> moderate, Action<TwitchChatIntake, long> workerTick = null,
            Action<ChatIntakeResult> onCommand = null, bool automaticRecruitment = true, bool requireSayPrefix = false)
            : this(api, vault, openRegistry, (worker, rotated, beforeRefresh) => new TwitchChatConnection(api,
                  new TwitchChatIntake(worker, automaticRecruitment, requireSayPrefix), policy, moderate,
                  workerTick, onCommand, rotated, beforeRefresh))
        {
            if (policy == null || moderate == null) throw new ArgumentNullException();
        }

        internal TwitchPersonnelService(TwitchApi api, ITwitchCredentialVault vault,
            Func<string, RegistryCoordinator> openRegistry,
            Func<RegistryCoordinator, Action<TwitchAccessSession>, Action, TwitchChatConnection> createConnection)
        {
            this.api = api ?? throw new ArgumentNullException(nameof(api));
            this.vault = vault;
            this.openRegistry = openRegistry ?? throw new ArgumentNullException(nameof(openRegistry));
            this.createConnection = createConnection ?? throw new ArgumentNullException(nameof(createConnection));
        }

        // From Connect, provide a private browser handoff. On startup, omit
        // it to resume silently or return AuthorizationRequired. The returned
        // task represents the entire connection, including registry shutdown.
        public Task<TwitchConnectionPhase> RunAsync(Func<Uri, CancellationToken, Task> openPrivateBrowser,
            CancellationToken cancellation)
        {
            lock (gate)
            {
                if (disconnecting != null && !disconnecting.IsCompleted)
                    throw new InvalidOperationException("Disconnect in progress.");
                if (running != null && !running.IsCompleted)
                    throw new InvalidOperationException("Connection already running.");
                stop?.Dispose();
                stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                var token = stop.Token;
                Volatile.Write(ref pairingFailure, null);
                Volatile.Write(ref phase, (int)TwitchConnectionPhase.Connecting);
                running = Task.Run(() => Run(openPrivateBrowser, token));
                return running;
            }
        }

        private static bool VaultUnavailable(Exception error) =>
            error is PlatformNotSupportedException || error is TwitchCredentialVaultException;

        private void Remember(TwitchAccessSession session)
        {
            Volatile.Write(ref current, session);
            knownAccountId = session.UserId;
            Volatile.Write(ref persisted, 0);
            if (vault == null) return;
            try
            {
                vault.Replace(session);
                Volatile.Write(ref persisted, 1);
            }
            catch (Exception error) when (VaultUnavailable(error))
            {
                // A failed rotation must never leave an older account selected
                // for silent restart if the OS still permits deletion.
                ClearVault();
            }
        }

        private void BeforeRefresh()
        {
            if (SavedForRestart && !ClearVault())
                throw new TwitchCredentialVaultException("credential-delete-failed");
        }

        private bool ClearVault()
        {
            try { vault?.Delete(); }
            catch (PlatformNotSupportedException) { }
            catch (TwitchCredentialVaultException) { return false; }
            Volatile.Write(ref persisted, 0);
            return true;
        }

        private async Task<TwitchAccessSession> Acquire(Func<Uri, CancellationToken, Task> openBrowser,
            CancellationToken cancellation)
        {
            var existing = Volatile.Read(ref current);
            if (existing != null) return existing;
            TwitchSavedAuthorization saved = null;
            try { saved = vault?.Load(); }
            catch (Exception error) when (VaultUnavailable(error)) { }
            if (saved != null)
            {
                knownAccountId = saved.UserId;
                cancellation.ThrowIfCancellationRequested();
                // Remove the single-use grant before submitting it. A crash or
                // ambiguous network failure must not redeem the same grant twice.
                if (!ClearVault()) throw new TwitchApiException("vault-delete-failed");
                try
                {
                    var restored = await saved.RestoreAsync(api, cancellation).ConfigureAwait(false);
                    Remember(restored);
                    return restored;
                }
                catch (TwitchApiException error) when (error.Code == "reauthorization-required" ||
                    error.Code == "token-scope-mismatch" || error.Status == 401)
                {
                    // Only an explicitly initiated Connect may open the browser.
                }
            }
            if (openBrowser == null) return null;
            var grant = await api.BeginAuthorizationAsync(cancellation).ConfigureAwait(false);
            await openBrowser(grant.PrivateVerificationUri, cancellation).ConfigureAwait(false);
            // Reauthorizing an existing profile must verify the original account.
            var authorized = knownAccountId == null
                ? await api.CompleteAuthorizationAsync(grant, cancellation).ConfigureAwait(false)
                : await api.CompleteAuthorizationAsync(grant, knownAccountId, cancellation).ConfigureAwait(false);
            Remember(authorized);
            return authorized;
        }

        private async Task<TwitchConnectionPhase> Run(Func<Uri, CancellationToken, Task> openBrowser,
            CancellationToken cancellation)
        {
            var outcome = TwitchConnectionPhase.Failed;
            RegistryCoordinator worker = null;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var session = await Acquire(openBrowser, cancellation).ConfigureAwait(false);
                if (session == null) outcome = TwitchConnectionPhase.AuthorizationRequired;
                else
                {
                    cancellation.ThrowIfCancellationRequested();
                    worker = openRegistry(session.UserId);
                    if (worker == null || worker.ChannelId != session.UserId)
                        throw new TwitchApiException("registry-account-mismatch");
                    if (await worker.Ready.ConfigureAwait(false) == RegistryWorkerPhase.Running)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        Volatile.Write(ref registry, worker);
                        var chat = createConnection(worker, Remember, BeforeRefresh);
                        Volatile.Write(ref connection, chat);
                        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                        {
                            var receiving = chat.RunAsync(session, lifetime.Token);
                            if (await Task.WhenAny(receiving, worker.Completion).ConfigureAwait(false) == worker.Completion)
                                lifetime.Cancel();
                            await receiving.ConfigureAwait(false);
                        }
                        outcome = chat.Phase;
                        if (outcome == TwitchConnectionPhase.AuthorizationRequired)
                        {
                            Volatile.Write(ref current, null);
                            ClearVault();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            { outcome = TwitchConnectionPhase.Stopped; }
            catch (TwitchApiException error)
            {
                string failure = null;
                switch (error.Code)
                {
                    case "authorization-denied-or-expired":
                    case "device-grant-expired": failure = "Pairing expired or declined. Sign in again."; break;
                    case "token-scope-mismatch": failure = "Account or permission mismatch. Unpair to switch accounts."; break;
                    case "device-authorization-failed":
                    case "invalid-device-grant": failure = "Twitch rejected pairing. Check public app registration."; break;
                    case "network-error":
                    case "http-timeout": failure = "Twitch could not be reached. Retry when online."; break;
                    case "reauthorization-required": failure = "Authorization expired. Sign in again."; break;
                }
                if (error.Status == 401 || error.Status == 403 ||
                    error.Code == "token-scope-mismatch" || error.Code == "reauthorization-required" ||
                    error.Code == "authorization-denied-or-expired" || error.Code == "device-grant-expired")
                {
                    outcome = TwitchConnectionPhase.AuthorizationRequired;
                    Volatile.Write(ref current, null);
                    ClearVault();
                }
                Volatile.Write(ref pairingFailure, failure);
            }
            catch (Exception) { outcome = TwitchConnectionPhase.Failed; }
            finally
            {
                if (worker != null)
                {
                    worker.RequestStop();
                    if (await worker.Completion.ConfigureAwait(false) == RegistryWorkerPhase.Failed)
                        outcome = TwitchConnectionPhase.Failed;
                }
                Volatile.Write(ref registry, null);
                Volatile.Write(ref phase, (int)outcome);
                Volatile.Write(ref connection, null);
            }
            return outcome;
        }

        // Cancelling RunAsync suspends intake and retains authorization.
        // Disconnect additionally forgets the local grant and attempts revoke.
        public Task<TwitchDisconnectResult> DisconnectAsync(CancellationToken cancellation)
        {
            lock (gate)
            {
                if (disconnecting != null && !disconnecting.IsCompleted) return disconnecting;
                var pending = running;
                var pendingStop = stop;
                disconnecting = Task.Run(async () =>
                {
                    pendingStop?.Cancel();
                    if (pending != null) await pending.ConfigureAwait(false);
                    return await ForgetAndRevoke(cancellation).ConfigureAwait(false);
                });
                return disconnecting;
            }
        }

        private async Task<TwitchDisconnectResult> ForgetAndRevoke(CancellationToken cancellation)
        {
            var session = Volatile.Read(ref current);
            Volatile.Write(ref current, null);
            Volatile.Write(ref pairingFailure, null);
            knownAccountId = null;
            TwitchSavedAuthorization saved = null;
            var revocation = TwitchRevocation.NoAuthorization;
            try { if (session == null) saved = vault?.Load(); }
            catch (PlatformNotSupportedException) { }
            catch (TwitchCredentialVaultException) { revocation = TwitchRevocation.Unconfirmed; }
            bool cleared = ClearVault();
            if (session != null || saved != null)
            {
                revocation = TwitchRevocation.Unconfirmed;
                try
                {
                    if (session == null && cleared)
                        session = await saved.RestoreAsync(api, cancellation).ConfigureAwait(false);
                    if (session != null)
                    {
                        await api.RevokeAsync(session, cancellation).ConfigureAwait(false);
                        revocation = TwitchRevocation.Confirmed;
                    }
                }
                catch (TwitchApiException) { }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
            Volatile.Write(ref phase, (int)TwitchConnectionPhase.Stopped);
            return new TwitchDisconnectResult(cleared, revocation);
        }
    }
}
