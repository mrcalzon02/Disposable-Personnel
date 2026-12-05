using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Presentation;
using DisposablePersonnel.Providers;

internal static class TwitchConnectionPanelTests
{
    private const string Client = "fixture-client";
    private const string Channel = "fixture-channel";
    private const string PrivateCode = "fixture-private-code";
    private const string AccessToken = "fixture-private-access";
    private static readonly Uri Verification = new Uri("https://www.twitch.tv/activate?device-code=" + PrivateCode);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(12);
    private static readonly ServiceRoleCatalog Roles = new ServiceRoleCatalog(new[]
    {
        new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false)
    });

    internal static void Run()
    {
        DisabledBuild();
        ConnectRecruitSuspendAndRevoke();
        ResumeSavedPairingWithoutBrowser();
        MissionScopeAndTacticalRecruitment();
    }

    private static void DisabledBuild()
    {
        int browserOpens = 0;
        var panel = new TwitchConnectionPanel(null, _ => browserOpens++);
        panel.Tick();
        Check(!panel.View.CanConnect && !panel.View.CanSuspend && !panel.View.CanDisconnect &&
            !panel.View.CanChangeRecruitment && panel.View.RegisteredPersonnel == null && !panel.View.IsPaired && !panel.View.SavedForRestart,
            "An unconfigured build exposed Twitch actions or a fabricated roster count.");
        Check(!panel.CanBrowseRoster && panel.CreateRosterBrowser(Roles) == null,
            "An unconfigured build exposed a Twitch roster.");
        Check(!panel.TryConnect() && !panel.TryResumeSaved() && !panel.TrySuspend() && !panel.TryDisconnect(),
            "An unconfigured build accepted a Twitch action.");
        panel.SetRecruitmentEnabled(true);
        panel.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
        panel.Tick();
        Check(!panel.View.RecruitmentEnabled && browserOpens == 0,
            "An unconfigured build activated recruitment or opened a browser.");
    }

    private static void ResumeSavedPairingWithoutBrowser()
    {
        using var profile = new Profile();
        int browserOpens = 0;
        var panel = new TwitchConnectionPanel(profile.Create, _ => browserOpens++);
        try
        {
            Check(panel.TryResumeSaved(), "Saved-only attempt could not start.");
            Until(panel, () => panel.View.CanConnect, "Missing saved grant did not settle.");
            Check(profile.Http.Requests == 0 && browserOpens == 0 && !panel.View.IsPaired &&
                panel.View.Status.Contains("No usable saved pairing", StringComparison.Ordinal),
                "A missing saved grant started fresh authorization or falsely claimed pairing.");

            profile.Vault.Replace(new TwitchAccessSession(Client, Channel, AccessToken, "fixture-refresh", 3600));
            Check(panel.TryResumeSaved(), "Existing saved grant could not be resumed.");
            Until(panel, () => profile.Service.Phase == TwitchConnectionPhase.Connected && panel.View.CanChangeRecruitment,
                "Saved grant did not establish a verified connection.");
            Check(panel.View.PairedAccount == "@fixture_streamer" && panel.View.SavedForRestart &&
                !panel.View.RecruitmentEnabled && browserOpens == 0 && !profile.Http.DeviceRequested.Task.IsCompleted &&
                profile.Http.TokenRequests == 1 && panel.CanBrowseRoster,
                "Saved-only resume opened a browser, opted into recruitment, or failed to restore the verified scope.");
        }
        finally { panel.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult(); }
    }

    private static void MissionScopeAndTacticalRecruitment()
    {
        const string role = "clone.fixture";
        var catalog = new ServiceRoleCatalog(new[] { Roles.Find(ServiceRole.CrewId),
            new ServiceRole(role, "Fixture clone", ServiceBranch.Clone, true, false, true) });
        using var profile = new Profile(catalog);
        profile.SeedClone(role);
        var panel = new TwitchConnectionPanel(profile.Create, _ => throw new InvalidOperationException("Unexpected browser"));
        try
        {
            profile.Vault.Replace(new TwitchAccessSession(Client, Channel, AccessToken, "fixture-refresh", 3600));
            Check(panel.TryResumeSaved(), "Saved fixture could not resume.");
            Until(panel, () => panel.View.CanChangeRecruitment && panel.CanBrowseRoster, "Fixture registry unavailable.");
            Check(panel.CreateMissionScope(catalog) == null && !panel.SetTacticalRecruitmentEnabled(true),
                "Tactical scope opened before operator consent.");
            Check(panel.SetRecruitmentEnabled(true) && panel.SetTacticalRecruitmentEnabled(true), "Tactical toggle failed.");
            var scope = panel.CreateMissionScope(catalog);
            Check(scope != null && scope.Active, "Verified broadcaster assignment scope unavailable.");
            var key = new DeploymentKey("campaign", "raid");
            var assigned = scope.Assignments.ResolveAsync(key, role, MissionEntryKind.Fresh).WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(assigned?.ViewerId == "clone-viewer" && scope.CanPresent(assigned), "Actual scope did not select the compatible clone.");
            Check(panel.SetTacticalRecruitmentEnabled(false) && !scope.Active && !scope.CanPresent(assigned),
                "Disabling clone naming left a visible assignment.");
            Check(panel.SetTacticalRecruitmentEnabled(true) && !scope.Active, "Old lease was resurrected by toggling.");
            var resumed = panel.CreateMissionScope(catalog);
            var restored = resumed.Assignments.ResolveAsync(key, role, MissionEntryKind.Resume).WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(restored?.ViewerId == assigned.ViewerId && resumed.CanPresent(restored), "Resume lost the original assignment.");
            var result = new MissionResult(MissionOutcome.Extracted, null, 23);
            Check(scope.RecordTerminalAsync(assigned, result).WaitAsync(Deadline).GetAwaiter().GetResult() == MutationResult.Rejected,
                "Invalidated tactical lease finalized a career.");
            Check(resumed.RecordTerminalAsync(restored, result).WaitAsync(Deadline).GetAwaiter().GetResult() == MutationResult.Applied &&
                resumed.RecordTerminalAsync(restored, result).WaitAsync(Deadline).GetAwaiter().GetResult() == MutationResult.Duplicate,
                "Active scope did not commit exactly one terminal receipt.");
            var totals = new MissionResultService(profile.Service.RosterFiles).ReadCareerAsync(restored.ViewerId).WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(totals.Finalized == 1 && totals.Extracted == 1 && totals.LongestKnownTurns == 23,
                "Twitch career did not reflect the committed result.");
            Check(panel.TrySuspend() && !resumed.Active && !resumed.CanPresent(restored) &&
                resumed.RecordTerminalAsync(restored, result).WaitAsync(Deadline).GetAwaiter().GetResult() == MutationResult.Rejected,
                "Suspension left a tactical lease active.");
        }
        finally { panel.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult(); }
    }

    private static void ConnectRecruitSuspendAndRevoke()
    {
        using var profile = new Profile();
        int uiThread = Environment.CurrentManagedThreadId;
        int browserThread = 0;
        int browserOpens = 0;
        Uri opened = null;
        var panel = new TwitchConnectionPanel(profile.Create, uri =>
        {
            Volatile.Write(ref browserThread, Environment.CurrentManagedThreadId);
            Volatile.Write(ref opened, uri);
            Interlocked.Increment(ref browserOpens);
        });

        try
        {
            panel.Tick();
            Check(panel.View.CanConnect && !panel.View.RecruitmentEnabled && profile.Http.Requests == 0,
                "Opening the controller contacted Twitch or opted into recruitment.");

            Check(panel.TryConnect() && !panel.TryConnect(), "Overlapping connect requests were accepted.");
            profile.Http.DeviceRequested.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(Volatile.Read(ref browserOpens) == 0 && profile.Http.TokenRequests == 0,
                "The worker opened a browser or exchanged a grant without a UI tick.");
            Check(panel.TrySuspend(), "An in-progress sign-in could not be suspended.");
            Until(panel, () => panel.View.CanConnect, "Canceled sign-in did not return to a connectable state.");
            Check(Volatile.Read(ref browserOpens) == 0 && profile.Http.TokenRequests == 0 && !panel.View.IsPaired,
                "A canceled sign-in opened a stale browser, exchanged its grant, or claimed pairing.");

            Check(panel.TryConnect(), "A fresh connect request was rejected after canceling sign-in.");
            Until(panel, () => profile.Service?.Phase == TwitchConnectionPhase.Connected &&
                panel.View.CanSuspend && panel.View.RegisteredPersonnel == 0, "The test session did not connect.");
            Check(browserOpens == 1 && browserThread == uiThread && opened == Verification &&
                profile.Http.TokenRequests == 1 && profile.Vault.Load() != null &&
                panel.View.IsPaired && panel.View.PairedAccount == "@fixture_streamer" && panel.View.SavedForRestart,
                "The verified grant did not open once through the UI thread and save its authorization.");

            profile.Chat("disabled-viewer", "blocked-chat");
            var blocked = profile.BlockedPolicy.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(!blocked.RegistrationAllowed && panel.View.RegisteredPersonnel == 0,
                "Chat was permitted to recruit before the operator opted in.");
            Check(panel.View.CanChangeRecruitment, "A connected operator could not enable recruitment.");
            panel.SetRecruitmentEnabled(true);
            profile.Chat("enabled-viewer", "accepted-chat");
            Until(panel, () => panel.View.RegisteredPersonnel == 1, "The committed roster count did not reach one.");
            Check(panel.View.RecruitmentEnabled && profile.Service.Roster.Find("enabled-viewer") != null &&
                profile.Service.Roster.Find("disabled-viewer") == null,
                "The controller displayed a count that disagreed with the committed SQLite roster.");

            using var roster = panel.CreateRosterBrowser(Roles);
            Check(roster != null && panel.CanBrowseRoster, "Verified broadcaster roster is unavailable.");
            roster.Open();
            Until(panel, () => { roster.Tick(); return roster.View.Phase == RosterBrowserPhase.Ready; },
                "The Twitch roster did not load its committed SQLite records.");
            Check(roster.View.Page.TotalRegistered == 1 && roster.View.Page.Rows[0].Person.ViewerId == "enabled-viewer",
                "The browser did not read the paired channel's own database.");
            profile.Chat("second-viewer", "second-accepted-chat");
            Until(panel, () => { roster.Tick(); return roster.View.Phase == RosterBrowserPhase.Ready &&
                roster.View.Page.TotalRegistered == 2; }, "The open Twitch roster did not receive committed registrations.");
            Check(roster.OpenCareer(0), "A broadcaster roster row did not open a career.");
            var firstSocket = profile.Socket;
            Check(panel.TrySuspend(), "A connected session could not be suspended.");
            roster.Tick();
            Check(!panel.CanBrowseRoster && !roster.ScopeAvailable && roster.View.Page == null &&
                roster.Career.Phase == PersonnelCareerPhase.Closed && panel.CreateRosterBrowser(Roles) == null,
                "Suspension left a stale broadcaster roster or dossier accessible.");
            Until(panel, () => panel.View.CanConnect, "Suspension did not drain the test session.");
            Check(firstSocket.Disposed && profile.Vault.Load() != null && profile.Http.Revokes == 0 &&
                panel.View.IsPaired && panel.View.PairedAccount == "@fixture_streamer",
                "Suspend failed to close chat and keep the grant without revoking it.");
            Check(panel.TryConnect(), "The suspended session could not reconnect.");
            Until(panel, () => profile.Service?.Phase == TwitchConnectionPhase.Connected &&
                panel.View.CanDisconnect && panel.View.RegisteredPersonnel == 2, "Reconnect did not reopen the committed roster.");
            Check(browserOpens == 1 && !roster.ScopeAvailable, "Reconnect opened a browser or resurrected a stale roster.");
            using var resumedRoster = panel.CreateRosterBrowser(Roles);
            Check(resumedRoster != null, "The resumed connection did not expose a new scoped browser.");
            resumedRoster.Open();
            Until(panel, () => { resumedRoster.Tick(); return resumedRoster.View.Phase == RosterBrowserPhase.Ready; },
                "Resumed registry did not open.");
            Check(resumedRoster.View.Page.TotalRegistered == 2, "Resumed registry lost records.");

            var secondSocket = profile.Socket;
            Check(panel.TryDisconnect(), "An authorized connection could not request revocation.");
            resumedRoster.Tick();
            Check(!panel.CanBrowseRoster && resumedRoster.View.Page == null && !resumedRoster.ScopeAvailable,
                "Unpair exposed stale roster data.");
            profile.Http.Revoking.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            Check(!panel.TryConnect() && !panel.TryDisconnect() && profile.Http.Revokes == 1,
                "Reconnection or a duplicate revoke overlapped the pending revoke.");
            var stop = panel.StopAsync();
            Check(!stop.IsCompleted, "Shutdown returned before the existing revoke operation finished.");
            profile.Http.AllowRevoke.TrySetResult(true);
            stop.WaitAsync(Deadline).GetAwaiter().GetResult();
            panel.Tick();
            Check(!panel.TryConnect() && secondSocket.Disposed && profile.Vault.Load() == null &&
                profile.Http.Revokes == 1 && browserOpens == 1 && !panel.View.IsPaired,
                "Shutdown did not settle the disconnect exactly once.");
        }
        finally
        {
            profile.Http.AllowRevoke.TrySetResult(true);
            panel.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
        }
    }

    private static void Until(TwitchConnectionPanel panel, Func<bool> condition, string failure)
    {
        Check(SpinWait.SpinUntil(() =>
        {
            panel.Tick();
            var status = panel.View.Status;
            Check(status?.Contains(PrivateCode, StringComparison.Ordinal) != true &&
                status?.Contains(AccessToken, StringComparison.Ordinal) != true &&
                panel.View.PairedAccount?.Contains(PrivateCode, StringComparison.Ordinal) != true &&
                panel.View.PairedAccount?.Contains(AccessToken, StringComparison.Ordinal) != true,
                "The connection status exposed private authorization data.");
            return condition();
        }, Deadline), failure);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Vault : ITwitchCredentialVault
    {
        private TwitchSavedAuthorization saved;
        public TwitchSavedAuthorization Load() => Volatile.Read(ref saved);
        public void Replace(TwitchAccessSession session) => Volatile.Write(ref saved, TwitchSavedAuthorization.FromSession(session));
        public void Delete() => Volatile.Write(ref saved, null);
    }

    private sealed class TwitchHttp : HttpMessageHandler
    {
        internal int Requests, TokenRequests, Revokes;
        internal readonly TaskCompletionSource<bool> DeviceRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Revoking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> AllowRevoke = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            HttpStatusCode status = HttpStatusCode.OK;
            object body = new { };
            switch (request.RequestUri.AbsolutePath)
            {
                case "/oauth2/device":
                    DeviceRequested.TrySetResult(true);
                    body = new { device_code = PrivateCode, verification_uri = Verification.AbsoluteUri, interval = 1, expires_in = 60 };
                    break;
                case "/oauth2/token":
                    Interlocked.Increment(ref TokenRequests);
                    body = new { access_token = AccessToken, refresh_token = "fixture-refresh", expires_in = 14400 };
                    break;
                case "/oauth2/validate":
                    body = new { client_id = Client, user_id = Channel, login = "fixture_streamer", scopes = new[] { TwitchApi.ReadChatScope }, expires_in = 14400 };
                    break;
                case "/helix/eventsub/subscriptions":
                    status = HttpStatusCode.Accepted;
                    break;
                case "/oauth2/revoke":
                    Interlocked.Increment(ref Revokes);
                    Revoking.TrySetResult(true);
                    await AllowRevoke.Task.WaitAsync(token);
                    break;
                default: throw new InvalidOperationException("Unexpected Twitch fixture request.");
            }
            return new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        }
    }

    private sealed class Profile : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("dp-twitch-panel-").FullName;
        private readonly DateTimeOffset epoch = DateTimeOffset.UtcNow;
        private readonly TwitchApi api;
        private readonly ServiceRoleCatalog catalog;
        internal readonly Vault Vault = new();
        internal readonly TwitchHttp Http = new();
        internal readonly TaskCompletionSource<ChatPermissions> BlockedPolicy = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TwitchPersonnelService Service;
        internal TwitchConnectionTests.Socket Socket;

        internal Profile(ServiceRoleCatalog catalog = null)
        { this.catalog = catalog ?? Roles; api = new TwitchApi(Client, Http); }

        internal void SeedClone(string role)
        {
            var files = PersonnelDatabaseFiles.InApplicationData(directory, Channel, "profile");
            using var owner = files.OpenPersonnel();
            owner.ApplyBatch(new[] { new PersonnelEntry(Channel, "clone-viewer", "Clone Viewer", true, tacticalAllowed: true) },
                catalog, new FirstRole());
            Check(owner.Find("clone-viewer")?.ServiceRoleId == role, "Fixture clone role was not seeded.");
        }

        private sealed class FirstRole : Random
        { public override int Next(int maxValue) => 0; }

        internal TwitchPersonnelService Create(Func<TwitchChatMetadata, ChatPermissions> policy)
        {
            Service = new TwitchPersonnelService(api, Vault, account =>
                RegistryCoordinator.StartForProfile(PersonnelDatabaseFiles.InApplicationData(directory, account, "profile"), catalog),
                (registry, rotate, beforeRefresh) =>
                {
                    var socket = new TwitchConnectionTests.Socket();
                    socket.Queue(TwitchConnectionTests.Welcome("panel-session"));
                    Socket = socket;
                    return new TwitchChatConnection(api, new TwitchChatIntake(registry), metadata =>
                    {
                        var access = policy(metadata);
                        if (metadata.MessageId == "blocked-chat") BlockedPolicy.TrySetResult(access);
                        return access;
                    }, _ => true, null, null, (_, _) => Task.FromResult<WebSocket>(socket),
                        () => 10000L, () => epoch, rotate, beforeRefresh);
                });
            return Service;
        }

        internal void Chat(string viewerId, string messageId)
        {
            const string type = "channel.chat.message";
            Socket.Queue(new
            {
                metadata = new { message_type = "notification", message_timestamp = epoch.ToString("O"), subscription_type = type, subscription_version = "1" },
                payload = new
                {
                    subscription = new { type, version = "1", condition = new { broadcaster_user_id = Channel, user_id = Channel } },
                    @event = new { broadcaster_user_id = Channel, chatter_user_id = viewerId, chatter_user_name = viewerId,
                        message_id = messageId, message = new { text = "hello" } }
                }
            });
        }

        public void Dispose()
        {
            api.Dispose();
            Http.Dispose();
            Directory.Delete(directory, true);
        }
    }
}
