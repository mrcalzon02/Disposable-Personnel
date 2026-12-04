using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Providers;

internal static class TwitchAccountTests
{
    private const string CorrectIdentity =
        "{\"client_id\":\"mod-app\",\"user_id\":\"82736\",\"login\":\"fixture_streamer\",\"scopes\":[\"user:read:chat\"],\"expires_in\":14400}";

    private sealed class AccountHandler : HttpMessageHandler
    {
        internal string Validation = CorrectIdentity;
        internal int Exchanges;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            string json;
            switch (request.RequestUri.AbsolutePath)
            {
                case "/oauth2/device":
                    json = "{\"device_code\":\"device\",\"verification_uri\":\"https://www.twitch.tv/activate\",\"interval\":1,\"expires_in\":120}";
                    break;
                case "/oauth2/token":
                    Exchanges++;
                    json = "{\"access_token\":\"access\",\"refresh_token\":\"refresh\",\"expires_in\":14400}";
                    break;
                case "/oauth2/validate":
                    json = Validation;
                    break;
                default:
                    throw new InvalidOperationException("Unexpected Twitch request");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private static async Task ExpectMismatch(Func<Task> action)
    {
        try { await action(); }
        catch (TwitchApiException error) when (error.Code == "token-scope-mismatch") { return; }
        throw new Exception("Accepted a token with an invalid account, client, or scope");
    }

    private static async Task RejectAuthorization(string validation, string pinnedAccount = null)
    {
        var handler = new AccountHandler { Validation = validation };
        using (var api = new TwitchApi("mod-app", handler))
        {
            var grant = await api.BeginAuthorizationAsync(CancellationToken.None);
            await ExpectMismatch(() => pinnedAccount == null
                ? api.CompleteAuthorizationAsync(grant, CancellationToken.None)
                : api.CompleteAuthorizationAsync(grant, pinnedAccount, CancellationToken.None));
        }
    }

    private static async Task DiscoverAndRefresh()
    {
        var handler = new AccountHandler();
        using (var api = new TwitchApi("mod-app", handler))
        {
            var grant = await api.BeginAuthorizationAsync(CancellationToken.None);
            try { await api.CompleteAuthorizationAsync(grant, new CancellationToken(true)); }
            catch (OperationCanceledException) { }
            var session = await api.CompleteAuthorizationAsync(grant, CancellationToken.None);
            if (session.UserId != "82736" || session.Login != "fixture_streamer" || handler.Exchanges != 1)
                throw new Exception("First connection must use the account verified by Twitch");

            try { await api.RefreshAsync(session, new CancellationToken(true)); }
            catch (OperationCanceledException) { }
            var rotated = await api.RefreshAsync(session, CancellationToken.None);
            if (rotated.UserId != session.UserId || rotated.Login != session.Login || handler.Exchanges != 2)
                throw new Exception("Cancelling before refresh must preserve the single-use token");
            handler.Validation = CorrectIdentity.Replace("82736", "99999");
            await ExpectMismatch(() => api.RefreshAsync(rotated, CancellationToken.None));
        }
    }

    private static async Task WaitForScopedRoster()
    {
        var catalog = new ServiceRoleCatalog(new[] {
            new ServiceRole("crew", "Crew", ServiceBranch.Crew, true, true, false)
        });
        string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
        string path = Path.Combine(dir, "registry.bin");
        RegistryCoordinator worker = null;
        try
        {
            using (var journal = PersonnelJournal.Open(path, "82736", "profile"))
                journal.ApplyBatch(new[] { new PersonnelEntry("82736", "viewer", "Viewer", true) }, catalog, new Random(31));
            worker = RegistryCoordinator.Start(path, "82736", "profile", catalog);
            if (await worker.Ready != RegistryWorkerPhase.Running || worker.ReadIndex?.Find("viewer") == null)
                throw new Exception("Registry signaled readiness before restoring its personnel index");
            worker.RequestStop();
            await worker.Completion;
            worker = RegistryCoordinator.Start(path, "99999", "profile", catalog);
            if (await worker.Ready != RegistryWorkerPhase.Failed || worker.ReadIndex != null)
                throw new Exception("Opening a different channel's registry must fail before chat starts");
        }
        finally
        {
            if (worker != null) { worker.RequestStop(); await worker.Completion; }
            Directory.Delete(dir, true);
        }
    }

    public static void Run()
    {
        Task.WhenAll(
            WaitForScopedRoster(),
            DiscoverAndRefresh(),
            RejectAuthorization(CorrectIdentity, "99999"),
            RejectAuthorization(CorrectIdentity.Replace("82736", "")),
            RejectAuthorization(CorrectIdentity.Replace("mod-app", "another-app")),
            RejectAuthorization(CorrectIdentity.Replace("user:read:chat", "other"))
        ).GetAwaiter().GetResult();
    }
}
