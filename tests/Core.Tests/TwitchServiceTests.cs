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
using DisposablePersonnel.Providers;

internal static class TwitchServiceTests
{
    private const string Client = "fixture-client";
    private const string Channel = "fixture-channel";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    private sealed class Vault : ITwitchCredentialVault
    {
        internal TwitchSavedAuthorization Saved;
        internal bool RejectDelete;
        public TwitchSavedAuthorization Load() => Saved;
        public void Replace(TwitchAccessSession session) => Saved = TwitchSavedAuthorization.FromSession(session);
        public void Delete()
        {
            if (RejectDelete) throw new TwitchCredentialVaultException("fixture-delete-failed");
            Saved = null;
        }
    }

    private sealed class Http : HttpMessageHandler
    {
        internal int Devices, Refreshes, Subscriptions, Revokes, Requests;
        internal string ValidationUser = Channel;
        internal bool RejectRefresh, RejectRevoke;
        internal readonly TaskCompletionSource<bool> Revoking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task HoldRevoke = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            HttpStatusCode status = HttpStatusCode.OK;
            object body = new { };
            switch (request.RequestUri.AbsolutePath)
            {
                case "/oauth2/device":
                    Devices++;
                    body = new { device_code = "device", verification_uri = "https://www.twitch.tv/activate?device-code=fixture",
                        interval = 1, expires_in = 60 };
                    break;
                case "/oauth2/token":
                    if ((await request.Content.ReadAsStringAsync(token)).Contains("grant_type=refresh_token"))
                    {
                        Refreshes++;
                        if (RejectRefresh) status = HttpStatusCode.BadRequest;
                    }
                    body = new { access_token = "access-" + Refreshes, refresh_token = "refresh-" + Refreshes, expires_in = 14400 };
                    break;
                case "/oauth2/validate":
                    body = new { client_id = Client, user_id = ValidationUser, scopes = new[] { TwitchApi.ReadChatScope }, expires_in = 14400 };
                    break;
                case "/helix/eventsub/subscriptions":
                    Subscriptions++;
                    status = HttpStatusCode.Accepted;
                    break;
                case "/oauth2/revoke":
                    Revokes++;
                    Revoking.TrySetResult(true);
                    await HoldRevoke.WaitAsync(token);
                    status = RejectRevoke ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
                    break;
                default: throw new InvalidOperationException("Unexpected Twitch resource");
            }
            return new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        }
    }

    private sealed class Profile : IDisposable
    {
        internal readonly Vault Vault = new();
        internal readonly Http Http = new();
        internal readonly TwitchApi Api;
        internal readonly string Directory = System.IO.Directory.CreateTempSubdirectory("dp-service-").FullName;
        internal readonly DateTimeOffset Epoch = DateTimeOffset.UtcNow;
        internal int Registries;
        internal TwitchConnectionTests.Socket Socket;
        internal Profile() => Api = new TwitchApi(Client, Http);

        internal TwitchPersonnelService StartService()
        {
            var roles = new ServiceRoleCatalog(new[] { new ServiceRole("crew", "Crew", ServiceBranch.Crew, true, true, false) });
            return new TwitchPersonnelService(Api, Vault, account =>
            {
                Check(account == Channel, "Opened the wrong account's registry");
                Interlocked.Increment(ref Registries);
                return RegistryCoordinator.StartForProfile(PersonnelDatabaseFiles.InApplicationData(Directory, account, "profile"), roles);
            }, (registry, rotated, beforeRefresh) =>
            {
                var socket = new TwitchConnectionTests.Socket();
                Socket = socket;
                socket.Queue(TwitchConnectionTests.Welcome("session"));
                return new TwitchChatConnection(Api, new TwitchChatIntake(registry),
                    _ => new ChatPermissions(true, true, true, false), _ => true, null, null,
                    (_, _) => Task.FromResult<WebSocket>(socket), () => 10000L, () => Epoch, rotated, beforeRefresh);
            });
        }

        public void Dispose()
        {
            Api.Dispose();
            System.IO.Directory.Delete(Directory, true);
        }
    }

    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private static void ExpectBusy(Action start)
    {
        try { start(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("A second Run was allowed to overlap an active operation");
    }

    private static async Task WaitUntil(Func<bool> done, Task active)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!done())
        {
            if (active.IsCompleted) throw new InvalidOperationException("Twitch service ended before the expected event");
            await Task.Delay(10, deadline.Token);
        }
    }

    internal static void Run() => Task.WhenAll(RunAndResume(), ColdDisconnect(), InvalidGrant())
        .GetAwaiter().GetResult();

    private static async Task RunAndResume()
    {
        using var profile = new Profile();
        using var stop = new CancellationTokenSource();
        var service = profile.StartService();
        Task<TwitchConnectionPhase> running = service.RunAsync(null, stop.Token);
        var quiet = await running.WaitAsync(Deadline);
        Check(quiet == TwitchConnectionPhase.AuthorizationRequired && profile.Http.Requests == 0 &&
            profile.Registries == 0, "Quiet startup must not open the browser, network or registry");

        Task Prompt(Uri uri, CancellationToken token)
        {
            Check(uri.Host == "www.twitch.tv" && profile.Registries == 0, "Authorization handoff must precede registry startup");
            return Task.CompletedTask;
        }

        using var restartStop = new CancellationTokenSource();
        var releaseRevoke = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            running = service.RunAsync(Prompt, stop.Token);
            await WaitUntil(() => service.Phase == TwitchConnectionPhase.Connected, running);
            Check(service.SavedForRestart && profile.Http.Devices == 1 && profile.Http.Subscriptions == 4,
                "Verified account must be saved and subscribed");
            ExpectBusy(() => service.RunAsync(null, stop.Token));
            profile.Socket.Queue(TwitchConnectionTests.Notification("first-chat", profile.Epoch, "hello"));
            await WaitUntil(() => service.Roster?.Find("viewer") != null, running);
            profile.Socket.Queue(TwitchConnectionTests.Notification("retire", profile.Epoch, "!retire"));
            await WaitUntil(() => service.Roster?.ParticipationFor("viewer") == ParticipationMode.Retired, running);

            stop.Cancel();
            Check(await running.WaitAsync(Deadline) == TwitchConnectionPhase.Stopped && service.Roster == null &&
                service.SavedForRestart && profile.Socket.Disposed && profile.Http.Revokes == 0,
                "Suspending the mod must drain the journal, dispose the socket and retain authorization");

            service = profile.StartService();
            running = service.RunAsync(null, restartStop.Token);
            await WaitUntil(() => service.Phase == TwitchConnectionPhase.Connected, running);
            Check(profile.Http.Refreshes == 1 && profile.Http.Devices == 1 && service.SavedForRestart &&
                service.Roster.ParticipationFor("viewer") == ParticipationMode.Retired,
                "Restart must rotate the saved grant and restore the viewer's retirement");

            profile.Http.RejectRevoke = true;
            profile.Http.HoldRevoke = releaseRevoke.Task;
            var disconnect = service.DisconnectAsync(CancellationToken.None);
            await profile.Http.Revoking.Task.WaitAsync(Deadline);
            Check(ReferenceEquals(disconnect, service.DisconnectAsync(CancellationToken.None)), "Concurrent disconnect must share its result");
            ExpectBusy(() => service.RunAsync(null, restartStop.Token));
            releaseRevoke.SetResult(true);
            var result = await disconnect.WaitAsync(Deadline);
            Check(result.LocalCredentialsCleared && result.ProviderRevocation == TwitchRevocation.Unconfirmed &&
                await running.WaitAsync(Deadline) == TwitchConnectionPhase.Stopped && !service.SavedForRestart &&
                profile.Vault.Saved == null && profile.Http.Revokes == 1 && service.Roster == null && profile.Socket.Disposed,
                "Remote failure must report unconfirmed revocation after successful local cleanup");
            var empty = await service.DisconnectAsync(CancellationToken.None).WaitAsync(Deadline);
            Check(empty.ProviderRevocation == TwitchRevocation.NoAuthorization && profile.Http.Revokes == 1,
                "A repeated disconnect must not revoke twice");
        }
        finally
        {
            releaseRevoke.TrySetResult(true);
            stop.Cancel();
            restartStop.Cancel();
            await running.WaitAsync(Deadline);
        }
    }

    private static async Task ColdDisconnect()
    {
        using var profile = new Profile();
        profile.Vault.Replace(new TwitchAccessSession(Client, Channel, "original", "original-refresh", 3600));
        profile.Vault.RejectDelete = true;
        var service = profile.StartService();
        var first = await service.DisconnectAsync(CancellationToken.None).WaitAsync(Deadline);
        Check(!first.LocalCredentialsCleared && first.ProviderRevocation == TwitchRevocation.Unconfirmed &&
            profile.Http.Refreshes == 0 && profile.Vault.Saved != null, "A failed vault delete must stay visible and preserve the one-use grant");
        profile.Vault.RejectDelete = false;
        var retry = await service.DisconnectAsync(CancellationToken.None).WaitAsync(Deadline);
        Check(retry.LocalCredentialsCleared && retry.ProviderRevocation == TwitchRevocation.Confirmed &&
            profile.Http.Refreshes == 1 && profile.Http.Revokes == 1 && profile.Registries == 0,
            "Cold disconnect must rotate and revoke without opening chat");
    }

    private static async Task InvalidGrant()
    {
        using var profile = new Profile();
        profile.Vault.Replace(new TwitchAccessSession(Client, Channel, "original", "expired-refresh", 3600));
        profile.Http.RejectRefresh = true;
        var service = profile.StartService();
        Check(await service.RunAsync(null, CancellationToken.None).WaitAsync(Deadline) == TwitchConnectionPhase.AuthorizationRequired &&
            profile.Http.Devices == 0 && profile.Registries == 0, "Silent startup must stop when the saved grant is invalid");
        profile.Http.ValidationUser = "different-broadcaster";
        var retry = await service.RunAsync((_, _) => Task.CompletedTask, CancellationToken.None).WaitAsync(Deadline);
        Check(retry == TwitchConnectionPhase.AuthorizationRequired && profile.Registries == 0 && profile.Vault.Saved == null,
            "Retrying after silent credential expiry must stay bound to the original broadcaster");
    }
}
