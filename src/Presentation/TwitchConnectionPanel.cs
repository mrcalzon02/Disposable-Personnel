using System;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Providers;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Presentation
{
    public sealed class TwitchConnectionView
    {
        public string Status { get; }
        public string PairedAccount { get; }
        public bool SavedForRestart { get; }
        public bool IsPaired => PairedAccount != null;
        public int? RegisteredPersonnel { get; }
        public bool CanConnect { get; }
        public bool CanSuspend { get; }
        public bool CanDisconnect { get; }
        public bool CanChangeRecruitment { get; }
        public bool RecruitmentEnabled { get; }

        internal TwitchConnectionView(string status, string account, bool saved, int? registered, bool connect, bool suspend,
            bool disconnect, bool changeRecruitment, bool recruiting)
        {
            Status = status;
            PairedAccount = account;
            SavedForRestart = saved;
            RegisteredPersonnel = registered;
            CanConnect = connect;
            CanSuspend = suspend;
            CanDisconnect = disconnect;
            CanChangeRecruitment = changeRecruitment;
            RecruitmentEnabled = recruiting;
        }

        internal bool Matches(string status, string account, bool saved, int? registered, bool connect, bool suspend, bool disconnect,
            bool changeRecruitment, bool recruiting) => Status == status && PairedAccount == account && SavedForRestart == saved && RegisteredPersonnel == registered &&
            CanConnect == connect && CanSuspend == suspend && CanDisconnect == disconnect &&
            CanChangeRecruitment == changeRecruitment && RecruitmentEnabled == recruiting;
    }

    // One instance per mod profile, called on the presentation thread. The
    // service owns network and database work. Tick handles one private browser
    // request from the service and never exposes its URI to the view.
    public sealed class TwitchConnectionPanel
    {
        private static readonly ChatPermissions NoRecruitment = new ChatPermissions(false, false, true, false);
        private static readonly ChatPermissions RecruitCrew = new ChatPermissions(true, false, true, false);
        private static readonly ChatPermissions RecruitClones = new ChatPermissions(true, true, true, false);
        private static readonly ChatPermissions RecruitClonesSpeech = new ChatPermissions(true, true, true, true);
        private readonly TwitchSpeechBridge speech;
        private readonly TwitchPersonnelService service;
        private readonly Action<Uri> openPrivateBrowser;
        private TwitchApi ownedApi;
        private Task<TwitchConnectionPhase> running;
        private Task<TwitchDisconnectResult> disconnecting;
        private CancellationTokenSource runStop;
        private Task stopping;
        private BrowserRequest browserRequest;
        private TwitchConnectionView view;
        private int recruitment, speechEnabled;
        private long tacticalGeneration;
        public bool SpeechEnabled => Volatile.Read(ref speechEnabled) != 0;
        public bool SpeechSupported => speech != null;
        public bool CanRenderSpeech => speech != null && SpeechEnabled && TacticalRecruitmentEnabled &&
            service?.Phase == TwitchConnectionPhase.Connected;
        public bool TacticalRecruitmentEnabled => Volatile.Read(ref recruitment) == 2;
        private bool browserOpened, closing, savedOnly;

        private sealed class BrowserRequest
        {
            internal readonly Uri Uri;
            internal readonly CancellationToken Cancellation;
            internal readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            internal BrowserRequest(Uri uri, CancellationToken cancellation)
            {
                Uri = uri;
                Cancellation = cancellation;
            }
        }

        public TwitchConnectionPanel(Func<Func<TwitchChatMetadata, ChatPermissions>, TwitchPersonnelService> createService,
            Action<Uri> openPrivateBrowser, TwitchSpeechBridge speechBridge = null)
        {
            speech = speechBridge;
            if (createService == null) return;
            this.openPrivateBrowser = openPrivateBrowser ?? throw new ArgumentNullException(nameof(openPrivateBrowser));
            service = createService(header => RecruitmentPermissions(header))
                ?? throw new InvalidOperationException("Twitch service unavailable.");
        }

        public static TwitchConnectionPanel ForProfile(string publicClientId, string profileId,
            ServiceRoleCatalog roles, Action<Uri> openPrivateBrowser)
        {
            if (string.IsNullOrEmpty(publicClientId)) return new TwitchConnectionPanel(null, null);
            var api = new TwitchApi(publicClientId);
            try
            {
                var bridge = new TwitchSpeechBridge();
                return new TwitchConnectionPanel(policy => TwitchPersonnelService.ForProfile(api, profileId, roles,
                    policy, VisibleSpeechRouter.IsSafeText, bridge.WorkerTick), openPrivateBrowser, bridge) { ownedApi = api };
            }
            catch { api.Dispose(); throw; }
        }

        public TwitchConnectionView View
        {
            get
            {
                bool active = Active(running);
                bool disconnectingNow = Active(disconnecting);
                var phase = service?.Phase ?? TwitchConnectionPhase.Idle;
                bool available = !closing && service != null;
                bool suspending = active && runStop.IsCancellationRequested;
                bool canConnect = available && !active && !disconnectingNow;
                bool canSuspend = available && active && !suspending && !disconnectingNow;
                bool canDisconnect = available && !disconnectingNow;
                bool canChange = canSuspend && (phase == TwitchConnectionPhase.Connected ||
                    phase == TwitchConnectionPhase.Reconnecting);
                bool recruiting = canChange && Volatile.Read(ref recruitment) != 0;
                int? registered = available ? service.Roster?.Count : null;
                string status = Describe(phase, disconnectingNow, suspending);
                string account = available && !disconnectingNow && phase != TwitchConnectionPhase.AuthorizationRequired ? service.PairedAccount : null;
                bool saved = account != null && service.SavedForRestart;
                if (view == null || !view.Matches(status, account, saved, registered, canConnect, canSuspend, canDisconnect, canChange, recruiting))
                    view = new TwitchConnectionView(status, account, saved, registered, canConnect, canSuspend, canDisconnect, canChange, recruiting);
                return view;
            }
        }

        // Use the actual SQLite worker's scope, not an inferred account name or the offline registry.
        private PersonnelDatabaseFiles ActiveRosterFiles
        {
            get
            {
                var state = View;
                if (!state.IsPaired || !state.CanChangeRecruitment) return null;
                var files = service.RosterFiles;
                var snapshot = service.Roster;
                return files != null && snapshot != null && files.ChannelId == snapshot.ChannelId &&
                    files.ProfileId == snapshot.ProfileId ? files : null;
            }
        }

        public bool CanBrowseRoster => ActiveRosterFiles != null;

        public RosterBrowser CreateRosterBrowser(ServiceRoleCatalog roles)
        {
            var files = ActiveRosterFiles;
            if (files == null) return null;
            bool ScopeAvailable() => ReferenceEquals(files, ActiveRosterFiles);
            return new RosterBrowser(files, roles, () => ScopeAvailable() ? service.Roster : null, ScopeAvailable);
        }

        private ChatPermissions RecruitmentPermissions(TwitchChatMetadata header)
        {
            int mode = Volatile.Read(ref recruitment);
            if (mode == 2) return SpeechEnabled && speech?.Matches(header) == true ? RecruitClonesSpeech : RecruitClones;
            return mode == 1 ? RecruitCrew : NoRecruitment;
        }

        public bool SetSpeechEnabled(bool enabled)
        {
            if (speech == null) return false;
            if (enabled && (!TacticalRecruitmentEnabled || !View.CanChangeRecruitment)) return false;
            Volatile.Write(ref speechEnabled, enabled ? 1 : 0);
            if (!enabled) speech.Clear();
            return true;
        }

        // All three presentation calls are on the native UI thread. Only the
        // immutable actor snapshot crosses into the provider worker.
        public bool PublishSpeech(string owner, TwitchMissionScope scope, DeploymentRecord assignment)
        {
            var person = CanRenderSpeech ? scope?.PresentPerson(assignment) : null;
            if (person == null) { speech?.Hide(owner); return false; }
            return speech.Publish(owner, person);
        }

        public VisibleSpeechMessage ReadSpeech(string owner)
            => CanRenderSpeech ? speech.Read(owner) : null;

        public void HideSpeech(string owner) => speech?.Hide(owner);

        private void SetRecruitmentMode(int mode)
        {
            if (Interlocked.Exchange(ref recruitment, mode) != mode)
            {
                Interlocked.Increment(ref tacticalGeneration);
                Volatile.Write(ref speechEnabled, 0);
                speech?.Clear();
            }
        }

        public bool SetTacticalRecruitmentEnabled(bool enabled)
        {
            if (!View.CanChangeRecruitment || !View.RecruitmentEnabled) return false;
            SetRecruitmentMode(enabled ? 2 : 1);
            return true;
        }

        public TwitchMissionScope CreateMissionScope(ServiceRoleCatalog roles)
        {
            if (!TacticalRecruitmentEnabled || ActiveRosterFiles == null) return null;
            long generation = Volatile.Read(ref tacticalGeneration);
            return service.OpenMissionScope(roles, () => TacticalRecruitmentEnabled &&
                Volatile.Read(ref tacticalGeneration) == generation);
        }

        private static bool Active(Task task) => task != null && !task.IsCompleted;

        private string Describe(TwitchConnectionPhase phase, bool disconnectingNow, bool suspending)
        {
            if (service == null) return "Twitch is unavailable in this build.";
            if (closing) return "Twitch is stopped.";
            if (disconnectingNow) return "Disconnecting Twitch…";
            if (disconnecting != null)
            {
                if (disconnecting.Status != TaskStatus.RanToCompletion) return "Twitch disconnect could not be confirmed.";
                var result = disconnecting.Result;
                if (!result.LocalCredentialsCleared) return "Could not clear saved Twitch authorization.";
                if (result.ProviderRevocation == TwitchRevocation.Unconfirmed)
                    return "Local authorization cleared. Twitch revocation is unconfirmed.";
                return "Twitch is disconnected.";
            }
            if (suspending) return "Suspending Twitch…";
            if (phase == TwitchConnectionPhase.AuthorizationRequired || phase == TwitchConnectionPhase.Failed)
            {
                var failure = service.PairingFailure;
                if (failure != null) return failure;
            }
            switch (phase)
            {
                case TwitchConnectionPhase.Connecting: return service.PairedAccount != null ? "Opening Twitch chat…" :
                    browserOpened ? "Approve Twitch in your browser." : "Connecting to Twitch…";
                case TwitchConnectionPhase.Connected: return service.SavedForRestart ? "Twitch connected." : "Twitch connected for this session.";
                case TwitchConnectionPhase.Reconnecting: return "Reconnecting to Twitch…";
                case TwitchConnectionPhase.AuthorizationRequired: return savedOnly
                    ? "No usable saved pairing. Sign in with Twitch to authorize."
                    : "Twitch authorization required.";
                case TwitchConnectionPhase.Failed: return "Twitch connection failed.";
                default: return service.PairedAccount != null ? "Chat is suspended. Resume when ready." : "Twitch is offline.";
            }
        }

        public bool TryConnect() => BeginConnection(false);

        // A saved-only attempt is explicit, but cannot launch a browser or begin a new device grant.
        public bool TryResumeSaved() => BeginConnection(true);

        private bool BeginConnection(bool onlySaved)
        {
            if (!View.CanConnect) return false;
            savedOnly = onlySaved;
            disconnecting = null;
            browserOpened = false;
            runStop?.Dispose();
            runStop = new CancellationTokenSource();
            SetRecruitmentMode(0);
            running = service.RunAsync(onlySaved ? (Func<Uri, CancellationToken, Task>)null : RequestBrowser, runStop.Token);
            return true;
        }

        public bool TrySuspend()
        {
            if (!View.CanSuspend) return false;
            SetRecruitmentMode(0);
            runStop.Cancel();
            return true;
        }

        public bool TryDisconnect()
        {
            if (!View.CanDisconnect) return false;
            SetRecruitmentMode(0);
            runStop?.Cancel();
            disconnecting = service.DisconnectAsync(CancellationToken.None);
            return true;
        }

        public bool SetRecruitmentEnabled(bool enabled)
        {
            if (!View.CanChangeRecruitment) return false;
            SetRecruitmentMode(enabled ? 1 : 0);
            return true;
        }

        private async Task RequestBrowser(Uri uri, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var request = new BrowserRequest(uri, cancellation);
            if (Interlocked.CompareExchange(ref browserRequest, request, null) != null)
                throw new InvalidOperationException("An authorization request is pending.");
            try
            {
                using (cancellation.Register(() => request.Completion.TrySetCanceled()))
                    await request.Completion.Task.ConfigureAwait(false);
            }
            finally { Interlocked.CompareExchange(ref browserRequest, null, request); }
        }

        public void Tick()
        {
            // Consume any task failure without showing transport/OS exception details.
            if (disconnecting?.IsFaulted == true) _ = disconnecting.Exception;
            if (running?.IsFaulted == true) _ = running.Exception;
            var request = Interlocked.Exchange(ref browserRequest, null);
            if (request == null) return;
            if (closing || request.Cancellation.IsCancellationRequested)
            {
                request.Completion.TrySetCanceled();
                return;
            }
            try
            {
                openPrivateBrowser(request.Uri);
                browserOpened = true;
                request.Completion.TrySetResult(true);
            }
            catch (Exception)
            {
                request.Completion.TrySetException(new InvalidOperationException("The private browser could not be opened."));
            }
        }

        // Quit suspends the provider and releases its HTTP client after any
        // active run or requested revocation ends. The game callback need not wait.
        public Task StopAsync()
        {
            if (stopping != null) return stopping;
            closing = true;
            SetRecruitmentMode(0);
            runStop?.Cancel();
            return stopping = FinishAsync(disconnecting ?? (Task)running);
        }

        private async Task FinishAsync(Task pending)
        {
            try { if (pending != null) await pending.ConfigureAwait(false); }
            catch (Exception) { }
            finally
            {
                runStop?.Dispose();
                ownedApi?.Dispose();
            }
        }
    }
}
