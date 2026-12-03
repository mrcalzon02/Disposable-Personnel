using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;
using DisposablePersonnel.Providers;

internal static class TwitchConnectionTests
{
    private const string ChannelId = "fixture-channel";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    internal sealed class Socket : WebSocket
    {
        private readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
        private WebSocketState state = WebSocketState.Open;
        internal Action OnCloseOutput;
        internal bool Disposed { get; private set; }

        internal void Queue(object frame) => incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(frame));
        public override WebSocketState State => state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string CloseStatusDescription => null;
        public override string SubProtocol => null;
        public override void Abort() => Dispose();
        public override void Dispose()
        {
            Disposed = true;
            state = WebSocketState.Closed;
            incoming.Writer.TryComplete();
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus status, string reason, CancellationToken token)
        {
            state = WebSocketState.CloseSent;
            OnCloseOutput?.Invoke();
            incoming.Writer.TryWrite(Array.Empty<byte>());
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken token)
            => CloseOutputAsync(status, reason, token);

        public override Task SendAsync(ArraySegment<byte> data, WebSocketMessageType type, bool end,
            CancellationToken token) => throw new NotSupportedException();

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
            CancellationToken cancellation)
        {
            byte[] bytes = await incoming.Reader.ReadAsync(cancellation);
            if (bytes.Length == 0)
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            Array.Copy(bytes, 0, buffer.Array, buffer.Offset, bytes.Length);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }
    }

    private sealed class Http : HttpMessageHandler
    {
        internal readonly List<string> Subscriptions = new List<string>();
        internal Action<int> OnSubscribe;
        internal Func<string, HttpStatusCode> Validation;
        internal Action OnRefresh;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            if (request.RequestUri.AbsolutePath == "/oauth2/token")
            {
                if (OnRefresh == null) throw new InvalidOperationException("Unexpected token refresh");
                OnRefresh();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        access_token = "fresh-access", refresh_token = "fresh-refresh", expires_in = 3600
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (request.RequestUri.AbsolutePath == "/oauth2/validate")
            {
                var status = Validation?.Invoke(request.Headers.Authorization.Parameter) ?? HttpStatusCode.OK;
                if (status != HttpStatusCode.OK) return new HttpResponseMessage(status);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        client_id = "fixture-client", user_id = ChannelId,
                        scopes = new[] { TwitchApi.ReadChatScope }, expires_in = 3600
                    }), Encoding.UTF8, "application/json")
                };
            }
            if (request.RequestUri.AbsolutePath != "/helix/eventsub/subscriptions")
                throw new InvalidOperationException("Unexpected HTTP request " + request.RequestUri.AbsolutePath);
            using (var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellation)))
            {
                if (json.RootElement.GetProperty("transport").GetProperty("session_id").GetString() != "original")
                    throw new InvalidOperationException("Handover attempted to recreate subscriptions");
                Subscriptions.Add(json.RootElement.GetProperty("type").GetString());
            }
            OnSubscribe(Subscriptions.Count);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    internal static object Welcome(string id) => new
    {
        metadata = new { message_type = "session_welcome" },
        payload = new { session = new { id, keepalive_timeout_seconds = 30 } }
    };

    internal static object Notification(string id, DateTimeOffset timestamp, string text = "!status")
    {
        const string type = "channel.chat.message";
        return new
        {
            metadata = new { message_type = "notification", message_timestamp = timestamp.ToString("O"),
                subscription_type = type, subscription_version = "1" },
            payload = new { subscription = new { type, version = "1",
                condition = new { broadcaster_user_id = ChannelId, user_id = ChannelId } },
                @event = new { broadcaster_user_id = ChannelId, chatter_user_id = "viewer", chatter_user_name = "Viewer",
                    message_id = id, message = new { text } } }
        };
    }

    internal static void Run()
    {
        Handover().GetAwaiter().GetResult();
        RejectedAccess(HttpStatusCode.Unauthorized, HttpStatusCode.OK).GetAwaiter().GetResult();
        RejectedAccess(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized).GetAwaiter().GetResult();
        RejectedAccess(HttpStatusCode.Forbidden, HttpStatusCode.OK).GetAwaiter().GetResult();
    }

    private static RegistryCoordinator StartRegistry(string directory)
    {
        var catalog = new ServiceRoleCatalog(new[] { new ServiceRole("crew", "Crew",
            ServiceBranch.Crew, true, true, false) });
        return RegistryCoordinator.Start(Path.Combine(directory, "personnel.bin"), ChannelId, "profile", catalog);
    }

    private static async Task RejectedAccess(HttpStatusCode originalStatus, HttpStatusCode refreshedStatus)
    {
        string directory = Directory.CreateTempSubdirectory("dp-refresh-").FullName;
        var registry = StartRegistry(directory);
        using var stop = new CancellationTokenSource();
        using var http = new Http();
        using var api = new TwitchApi("fixture-client", http);
        var trace = new List<string>();
        var socket = new Socket();
        DateTimeOffset utc = DateTimeOffset.UtcNow;
        Task worker = null;
        try
        {
            http.Validation = access =>
            {
                trace.Add("validate " + access);
                return access == "old-access" ? originalStatus : refreshedStatus;
            };
            http.OnRefresh = () => trace.Add("redeem");
            http.OnSubscribe = count => { };
            socket.Queue(Welcome("original"));
            socket.Queue(Notification("connected", utc));
            var connection = new TwitchChatConnection(api, new TwitchChatIntake(registry),
                _ => new ChatPermissions(false, false, true, false), _ => true, null,
                result => { if (result.Command == ChatCommandDisposition.Status) stop.Cancel(); },
                (uri, token) => Task.FromResult<WebSocket>(socket), () => 1000, () => utc,
                updated => trace.Add("saved " + updated.AccessToken), () => trace.Add("forget"));
            var session = new TwitchAccessSession("fixture-client", ChannelId, "old-access", "old-refresh", 3600);
            worker = connection.RunAsync(session, stop.Token);
            await worker.WaitAsync(Deadline);
            var expected = new List<string> { "validate old-access" };
            bool attempted = originalStatus == HttpStatusCode.Unauthorized;
            bool recovered = attempted && refreshedStatus == HttpStatusCode.OK;
            if (attempted) expected.AddRange(new[] { "forget", "redeem", "validate fresh-access" });
            if (recovered) expected.Add("saved fresh-access");
            if (!trace.SequenceEqual(expected))
                throw new InvalidOperationException("Unexpected refresh sequence: " + string.Join(", ", trace));
            var phase = recovered ? TwitchConnectionPhase.Stopped : TwitchConnectionPhase.AuthorizationRequired;
            if (connection.Phase != phase || http.Subscriptions.Count != (recovered ? 4 : 0))
                throw new InvalidOperationException("Invalid connection or subscription state after token validation");
        }
        finally
        {
            stop.Cancel();
            try { if (worker != null) await worker.WaitAsync(Deadline); }
            finally
            {
                registry.RequestStop();
                await registry.Completion.WaitAsync(Deadline);
                Directory.Delete(directory, true);
            }
        }
    }

    private static async Task Handover()
    {
        string directory = Directory.CreateTempSubdirectory("dp-reconnect-").FullName;
        var registry = StartRegistry(directory);
        using var stop = new CancellationTokenSource();
        using var http = new Http();
        using var api = new TwitchApi("fixture-client", http);
        var original = new Socket();
        var next = new Socket();
        var opening = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var midHandover = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task worker = null;
        long elapsed = 1000;
        DateTimeOffset epoch = DateTimeOffset.UtcNow.AddSeconds(-1);
        DateTimeOffset Utc() => epoch.AddMilliseconds(Interlocked.Read(ref elapsed));
        var session = new TwitchAccessSession("fixture-client", ChannelId, "access", "refresh", 3600);

        try
        {
            original.Queue(Welcome("original"));
            http.OnSubscribe = count =>
            {
                if (count == 1)
                {
                    Interlocked.Exchange(ref elapsed, 1100);
                    original.Queue(Notification("during-subscriptions", Utc()));
                }
                if (count == 4)
                {
                    Interlocked.Exchange(ref elapsed, 1200);
                    original.Queue(new { metadata = new { message_type = "session_reconnect" },
                        payload = new { session = new { reconnect_url = "wss://edge.wss.twitch.tv/ws?opaque=1" } } });
                }
            };

            Task<WebSocket> Connect(Uri uri, CancellationToken unused)
            {
                if (uri.Host == "eventsub.wss.twitch.tv")
                    return Task.FromResult<WebSocket>(original);
                if (uri.AbsoluteUri != "wss://edge.wss.twitch.tv/ws?opaque=1")
                    throw new InvalidOperationException("Changed reconnect URL");
                opening.SetResult(true);
                return Task.FromResult<WebSocket>(next);
            }

            var commands = new List<string>();
            string messageId = null;
            var intake = new TwitchChatIntake(registry);
            var connection = new TwitchChatConnection(api, intake, header =>
            {
                messageId = header.MessageId;
                return new ChatPermissions(false, false, true, false);
            }, _ => true, null, result =>
            {
                if (result.Command != ChatCommandDisposition.Status)
                    throw new InvalidOperationException("Unexpected command result");
                commands.Add(messageId);
                if (messageId == "before-welcome") midHandover.SetResult(true);
                if (messageId == "new-session") stop.Cancel();
            }, Connect, () => Interlocked.Read(ref elapsed), Utc);

            original.OnCloseOutput = () => original.Queue(Notification("buffered-on-old", Utc()));
            worker = connection.RunAsync(session, stop.Token);
            await opening.Task.WaitAsync(Deadline);
            original.Queue(Notification("before-welcome", Utc()));
            await midHandover.Task.WaitAsync(Deadline);
            next.Queue(Welcome("replacement"));
            next.Queue(Notification("new-session", Utc()));
            await worker.WaitAsync(Deadline);
            string[] expected = { "during-subscriptions", "before-welcome", "buffered-on-old", "new-session" };
            if (!commands.SequenceEqual(expected))
                throw new InvalidOperationException("Connection lost or reordered a command: " + string.Join(", ", commands));
            if (http.Subscriptions.Distinct().Count() != 4 || http.Subscriptions.Count != 4 ||
                !original.Disposed || !next.Disposed || connection.Phase != TwitchConnectionPhase.Stopped)
                throw new InvalidOperationException("Unexpected connection cleanup, state or subscription count");
        }
        finally
        {
            stop.Cancel();
            try { if (worker != null) await worker.WaitAsync(Deadline); }
            finally
            {
                registry.RequestStop();
                await registry.Completion.WaitAsync(Deadline);
                Directory.Delete(directory, true);
            }
        }
    }
}
