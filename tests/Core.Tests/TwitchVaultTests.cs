using System;
using System.Runtime.InteropServices;
using System.Threading;
using DisposablePersonnel.Providers;

internal static class TwitchVaultTests
{
    internal static void Run()
    {
        RunWithDeviceGrant().GetAwaiter().GetResult();
    }

    private static async System.Threading.Tasks.Task RunWithDeviceGrant()
    {
        var http = new Program.TwitchHttpFixture();
        var cancellation = CancellationToken.None;
        using (var api = new TwitchApi("fixture-client", http))
        using (var otherApi = new TwitchApi("other-client", new Program.TwitchHttpFixture()))
        {
            var grant = await api.BeginAuthorizationAsync(cancellation);
            var session = await api.CompleteAuthorizationAsync(grant, "fixture-channel", cancellation);
            string profile = "Fixture-" + Guid.NewGuid().ToString("N");
            var vault = new WindowsTwitchCredentialVault(api.ClientId, profile);
            var otherClient = new WindowsTwitchCredentialVault(otherApi.ClientId, profile);
            Expect<ArgumentException>(() => otherClient.Replace(session));
            bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            TwitchSavedAuthorization saved;
            if (!windows)
            {
                Expect<PlatformNotSupportedException>(() => vault.Load());
                Expect<PlatformNotSupportedException>(() => vault.Replace(session));
                Expect<PlatformNotSupportedException>(() => vault.Delete());
                saved = TwitchSavedAuthorization.FromSession(session);
            }
            else
            {
                try
                {
                    Check(vault.Load() == null, "Fresh test credential unexpectedly existed.");
                    vault.Replace(session);
                    saved = new WindowsTwitchCredentialVault(api.ClientId, profile).Load();
                    Check(otherClient.Load() == null &&
                        new WindowsTwitchCredentialVault(api.ClientId, profile.ToLowerInvariant()).Load() == null,
                        "Credential scope leaked across profiles or apps.");
                }
                finally { vault.Delete(); }
            }

            Check(saved != null && saved.UserId == "fixture-channel", "Broadcaster was lost on restore.");
            Check(!saved.ToString().Contains("fixture-refresh"), "Saved authorization exposed credential.");
            Expect<ArgumentException>(() => saved.RestoreAsync(otherApi, cancellation).GetAwaiter().GetResult());
            Expect<OperationCanceledException>(() => saved.RestoreAsync(api, new CancellationToken(true)).GetAwaiter().GetResult());
            int refreshes = http.Refreshes;
            var rotated = await saved.RestoreAsync(api, cancellation);
            Check(rotated.UserId == session.UserId && http.Refreshes == refreshes + 1,
                "Restore did not exchange and validate the stored grant.");
            Expect<TwitchApiException>(() => saved.RestoreAsync(api, cancellation).GetAwaiter().GetResult());
            Check(http.Refreshes == refreshes + 1, "Restore replayed a spent refresh token.");

            if (windows)
            {
                try
                {
                    vault.Replace(session);
                    vault.Replace(rotated);
                    var restoredAgain = vault.Load();
                    Check(restoredAgain != null && restoredAgain.UserId == rotated.UserId,
                        "Replacement credential was unavailable.");
                    var inspector = new RefreshInspector();
                    using (var inspectApi = new TwitchApi(api.ClientId, inspector))
                        await restoredAgain.RestoreAsync(inspectApi, cancellation);
                    Check(inspector.ReceivedRotated, "Vault kept the original token after rotation.");
                }
                finally { vault.Delete(); }
                vault.Delete();
                Check(vault.Load() == null, "Local disconnect left a credential.");
            }
        }
    }

    private sealed class RefreshInspector : System.Net.Http.HttpMessageHandler
    {
        internal bool ReceivedRotated;
        protected override async System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellation)
        {
            string json;
            if (request.RequestUri.AbsolutePath == "/oauth2/token")
            {
                string body = await request.Content.ReadAsStringAsync();
                ReceivedRotated = Array.IndexOf(body.Split('&'), "refresh_token=fixture-refresh2") >= 0;
                json = "{\"access_token\":\"fixture-access3\",\"refresh_token\":\"fixture-refresh3\",\"expires_in\":3600}";
            }
            else if (request.RequestUri.AbsolutePath == "/oauth2/validate")
                json = "{\"client_id\":\"fixture-client\",\"user_id\":\"fixture-channel\",\"scopes\":[\"user:read:chat\"],\"expires_in\":3600}";
            else throw new Exception("Unexpected endpoint during credential validation.");
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new System.Net.Http.StringContent(json) };
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    private static void Expect<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}
