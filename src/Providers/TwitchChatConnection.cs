using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Core.Tests")]

namespace DisposablePersonnel.Providers
{
    [DataContract] internal sealed class TwitchFrame
    {
        [DataMember(Name="metadata")]public TwitchFrameMetadata Metadata{get;set;}
        [DataMember(Name="payload")]public TwitchPayload Payload{get;set;}
    }
    [DataContract] internal sealed class TwitchFrameMetadata
    {
        [DataMember(Name="message_type")]public string Type{get;set;}
        [DataMember(Name="message_timestamp")]public string Timestamp{get;set;}
        [DataMember(Name="subscription_type")]public string SubscriptionType{get;set;}
        [DataMember(Name="subscription_version")]public string SubscriptionVersion{get;set;}
    }
    [DataContract] internal sealed class TwitchPayload
    {
        [DataMember(Name="session")]public TwitchSocketSession Session{get;set;}
        [DataMember(Name="subscription")]public TwitchSubscription Subscription{get;set;}
        [DataMember(Name="event")]public TwitchChatEvent Event{get;set;}
    }
    [DataContract] internal sealed class TwitchSocketSession
    {
        [DataMember(Name="id")]public string Id{get;set;}
        [DataMember(Name="keepalive_timeout_seconds")]public int? KeepaliveSeconds{get;set;}
        [DataMember(Name="reconnect_url")]public string ReconnectUrl{get;set;}
    }
    [DataContract] internal sealed class TwitchSubscription
    {
        [DataMember(Name="type")]public string Type{get;set;}
        [DataMember(Name="version")]public string Version{get;set;}
        [DataMember(Name="condition")]public TwitchCondition Condition{get;set;}
    }
    [DataContract] internal sealed class TwitchCondition
    {
        [DataMember(Name="broadcaster_user_id")]public string Broadcaster{get;set;}
        [DataMember(Name="user_id")]public string User{get;set;}
    }
    [DataContract] internal sealed class TwitchChatEvent
    {
        [DataMember(Name="broadcaster_user_id")]public string Broadcaster{get;set;}
        [DataMember(Name="source_broadcaster_user_id")]public string Source{get;set;}
        [DataMember(Name="chatter_user_id")]public string Viewer{get;set;}
        [DataMember(Name="chatter_user_name")]public string Alias{get;set;}
        [DataMember(Name="message_id")]public string MessageId{get;set;}
        [DataMember(Name="target_user_id")]public string Target{get;set;}
        [DataMember(Name="message")]public TwitchMessage Message{get;set;}
    }
    [DataContract] internal sealed class TwitchMessage
    {
        [DataMember(Name="text")]public string Text{get;set;}
    }

    public static class TwitchEventDispatch
    {
        public const int MaximumFrameBytes=131072;

        // Dispatch only frames from the authenticated TLS connection. Public
        // for fixture/replay testing, not an endpoint accepting viewer JSON.
        public static ChatIntakeResult Dispatch(byte[] json,TwitchChatIntake intake,
            DateTimeOffset receivedUtc,long nowMs,Func<TwitchChatMetadata,ChatPermissions> policy,
            Func<string,bool> moderate)
        {
            if(json==null||json.Length>MaximumFrameBytes)throw new TwitchApiException("invalid-frame-size");
            return Dispatch(TwitchJson.Read<TwitchFrame>(json),intake,receivedUtc,nowMs,policy,moderate);
        }

        internal static ChatIntakeResult Dispatch(TwitchFrame frame,TwitchChatIntake intake,
            DateTimeOffset receivedUtc,long nowMs,Func<TwitchChatMetadata,ChatPermissions> policy,
            Func<string,bool> moderate)
        {
            if(intake==null||policy==null)throw new ArgumentNullException();
            var meta=frame?.Metadata;
            var payload=frame?.Payload;
            var sub=payload?.Subscription;
            var evt=payload?.Event;
            if(meta==null||meta.Type!="notification"||sub==null||evt==null||
                meta.SubscriptionType!=sub.Type||meta.SubscriptionVersion!="1"||sub.Version!="1"||
                sub.Condition==null||sub.Condition.User!=intake.ChannelId||
                sub.Condition.Broadcaster!=intake.ChannelId||evt.Broadcaster!=intake.ChannelId||
                (!string.IsNullOrEmpty(evt.Source)&&evt.Source!=intake.ChannelId))return null;

            // Provider timestamps must not become fresh solely because arrival
            // was delayed. A small future skew is rejected, not replayed.
            DateTimeOffset timestamp;
            if(!DateTimeOffset.TryParse(meta.Timestamp,CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,out timestamp))return null;
            double age=(receivedUtc-timestamp).TotalMilliseconds;
            if(age<0||age>=30000||age>nowMs)return null;
            long observed=nowMs-(long)Math.Ceiling(age);
            switch(sub.Type)
            {
                case "channel.chat.message_delete":
                    intake.DeleteMessage(evt.MessageId,nowMs);return null;
                case "channel.chat.clear_user_messages":
                    intake.RemoveSpeaker(evt.Target,nowMs);return null;
                case "channel.chat.clear":
                    intake.ClearSpeech(nowMs);return null;
                case "channel.chat.message":
                    var line=evt.Message?.Text;
                    // The JSON decoder necessarily sees the bounded frame;
                    // no further dialogue filtering/storage for offscreen chat.
                    bool command=line!=null&&line.Length<=TwitchChatIntake.MaximumTextInput&&
                        line.TrimStart().StartsWith("!",StringComparison.Ordinal);
                    var header=new TwitchChatMetadata(evt.Broadcaster,evt.Source,evt.Viewer,evt.Alias,
                        evt.MessageId,observed,command);
                    return intake.Receive(header,policy(header),nowMs,()=>line,moderate);
                default:return null;
            }
        }
    }

    public enum TwitchConnectionPhase { Idle, Connecting, Connected, Reconnecting, AuthorizationRequired, Failed, Stopped }

    public sealed class TwitchChatConnection
    {
        private static readonly Uri InitialUri=new Uri("wss://eventsub.wss.twitch.tv/ws?keepalive_timeout_seconds=30");
        private static readonly Stopwatch ProcessClock = Stopwatch.StartNew();
        internal static long MonotonicMs() => ProcessClock.ElapsedMilliseconds;
        private readonly Func<Uri, CancellationToken, Task<WebSocket>> connect;
        private readonly Func<long> nowMs;
        private readonly Func<DateTimeOffset> utcNow;
        private readonly Action<TwitchAccessSession> onSessionRefreshed;
        private readonly Action beforeRefresh;
        private readonly TwitchApi api;
        private readonly TwitchChatIntake intake;
        private readonly Func<TwitchChatMetadata,ChatPermissions> policy;
        private readonly Func<string,bool> moderate;
        private readonly Action<TwitchChatIntake,long> workerTick;
        private readonly Action<ChatIntakeResult> onCommand;
        private int phase,started;
        private TwitchAccessSession current;
        public TwitchConnectionPhase Phase=>(TwitchConnectionPhase)Volatile.Read(ref phase);
        public TwitchAccessSession CurrentSession=>Volatile.Read(ref current);

        // Hooks execute on the serialized connection worker, never Unity.
        // workerTick should consume a coalesced native visibility snapshot and
        // publish bounded presentation results; it must not block or do I/O.
        public TwitchChatConnection(TwitchApi api,TwitchChatIntake intake,
            Func<TwitchChatMetadata,ChatPermissions> policy,Func<string,bool> moderate,
            Action<TwitchChatIntake,long> workerTick=null,Action<ChatIntakeResult> onCommand=null,
            Action<TwitchAccessSession> onSessionRefreshed=null, Action beforeRefresh=null)
            : this(api, intake, policy, moderate, workerTick, onCommand, Connect,
                  MonotonicMs, () => DateTimeOffset.UtcNow, onSessionRefreshed, beforeRefresh)
        {
        }

        internal TwitchChatConnection(TwitchApi api, TwitchChatIntake intake,
            Func<TwitchChatMetadata, ChatPermissions> policy, Func<string, bool> moderate,
            Action<TwitchChatIntake, long> workerTick, Action<ChatIntakeResult> onCommand,
            Func<Uri, CancellationToken, Task<WebSocket>> connect, Func<long> nowMs,
            Func<DateTimeOffset> utcNow, Action<TwitchAccessSession> onSessionRefreshed=null, Action beforeRefresh=null)
        {
            this.onSessionRefreshed = onSessionRefreshed;
            this.beforeRefresh = beforeRefresh;
            this.connect = connect;
            this.nowMs = nowMs;
            this.utcNow = utcNow;
            this.api=api??throw new ArgumentNullException(nameof(api));
            this.intake=intake??throw new ArgumentNullException(nameof(intake));
            this.policy=policy??throw new ArgumentNullException(nameof(policy));
            this.moderate=moderate??throw new ArgumentNullException(nameof(moderate));
            this.workerTick=workerTick;this.onCommand=onCommand;
        }

        public Task RunAsync(TwitchAccessSession session,CancellationToken cancellation)
        {
            if(session==null||session.UserId!=intake.ChannelId||session.ClientId!=api.ClientId)
                throw new ArgumentException("Broadcaster/session mismatch.");
            if(Interlocked.Exchange(ref started,1)!=0)throw new InvalidOperationException("Connection already used.");
            current=session;
            return Task.Run(()=>Run(cancellation));
        }

        private void SetPhase(TwitchConnectionPhase value)=>Volatile.Write(ref phase,(int)value);

        private static Uri ReconnectUri(string raw)
        {
            Uri uri;
            if(!Uri.TryCreate(raw,UriKind.Absolute,out uri)||uri.Scheme!="wss"||
                !uri.Host.EndsWith(".wss.twitch.tv",StringComparison.OrdinalIgnoreCase)||!uri.IsDefaultPort||
                !string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Fragment))
                throw new TwitchApiException("invalid-reconnect-url");
            return uri;
        }

        private static async Task<WebSocket> Connect(Uri uri,CancellationToken cancellation)
        {
            var socket=new ClientWebSocket();
            socket.Options.KeepAliveInterval=Timeout.InfiniteTimeSpan;
            try
            {
                using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    await socket.ConnectAsync(uri,deadline.Token).ConfigureAwait(false);
                }
                return socket;
            }
            catch{socket.Dispose();throw;}
        }

        private static async Task<TwitchFrame> Receive(WebSocket socket,int timeoutSeconds,CancellationToken cancellation)
        {
            using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using(var memory=new MemoryStream())
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                var buffer=new byte[8192];
                while(true)
                {
                    var part=await socket.ReceiveAsync(new ArraySegment<byte>(buffer),deadline.Token).ConfigureAwait(false);
                    if(part.MessageType==WebSocketMessageType.Close)throw new TwitchApiException("socket-closed");
                    if(part.MessageType!=WebSocketMessageType.Text)throw new TwitchApiException("invalid-frame-type");
                    if(memory.Length+part.Count>TwitchEventDispatch.MaximumFrameBytes)
                        throw new TwitchApiException("frame-too-large");
                    memory.Write(buffer,0,part.Count);
                    if(part.EndOfMessage)break;
                }
                return TwitchJson.Read<TwitchFrame>(memory.ToArray());
            }
        }

        private static async Task<TwitchSocketSession> Welcome(WebSocket socket,CancellationToken cancellation)
        {
            var frame=await Receive(socket,15,cancellation).ConfigureAwait(false);
            var session=frame?.Payload?.Session;
            if(frame?.Metadata?.Type!="session_welcome"||session==null||
                !TwitchApi.Identifier(session.Id,256)||!session.KeepaliveSeconds.HasValue||
                session.KeepaliveSeconds.Value<10||session.KeepaliveSeconds.Value>600)
                throw new TwitchApiException("invalid-welcome");
            return session;
        }

        private sealed class SessionSocket
        {
            internal readonly WebSocket Socket;
            internal readonly TwitchSocketSession Session;

            internal SessionSocket(WebSocket socket, TwitchSocketSession session)
            {
                Socket = socket;
                Session = session;
            }
        }

        private async Task<SessionSocket> OpenSession(Uri uri, CancellationToken cancellation)
        {
            var socket = await connect(uri, cancellation).ConfigureAwait(false);
            try
            {
                return new SessionSocket(socket, await Welcome(socket, cancellation).ConfigureAwait(false));
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private async Task<TwitchFrame> NextFrame(SessionSocket source, CancellationToken cancellation)
        {
            var receive = Receive(source.Socket, source.Session.KeepaliveSeconds.Value + 5, cancellation);
            while (workerTick != null && !receive.IsCompleted && !cancellation.IsCancellationRequested)
            {
                await Task.WhenAny(receive, Task.Delay(100, cancellation)).ConfigureAwait(false);
                if (!receive.IsCompleted && !cancellation.IsCancellationRequested)
                    workerTick(intake, nowMs());
            }
            return await receive.ConfigureAwait(false);
        }

        private void ProcessFrame(TwitchFrame frame)
        {
            // Apply coalesced visibility before routing a received frame, not
            // just after dispatch (including when chat is continuously busy).
            workerTick?.Invoke(intake, nowMs());
            switch (frame?.Metadata?.Type)
            {
                case "notification":
                    var result = TwitchEventDispatch.Dispatch(frame, intake, utcNow(), nowMs(), policy, moderate);
                    if (result != null && result.Command != ChatCommandDisposition.None)
                        onCommand?.Invoke(result);
                    break;
                case "session_keepalive":
                    break;
                case "revocation":
                    throw new TwitchApiException("authorization-revoked", 403);
                default:
                    throw new TwitchApiException("unexpected-frame");
            }
            workerTick?.Invoke(intake, nowMs());
        }

        private async Task DrainOldSession(SessionSocket old, CancellationToken cancellation)
        {
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var frame = await NextFrame(old, cancellation).ConfigureAwait(false);
                    if (frame?.Metadata?.Type != "session_reconnect")
                        ProcessFrame(frame);
                }
            }
            catch (TwitchApiException ex) when (ex.Code == "socket-closed") { }
            catch (WebSocketException) { }
            catch (OperationCanceledException) { }
        }

        private async Task<SessionSocket> Migrate(SessionSocket old, Uri uri, CancellationToken cancellation)
        {
            // Twitch continues delivering to the old socket until the new welcome.
            // Only the drain dispatches during overlap, preserving intake ordering.
            using (var drainDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var openingDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                var opening = OpenSession(uri, openingDeadline.Token);
                var draining = DrainOldSession(old, drainDeadline.Token);
                SessionSocket replacement = null;
                try
                {
                    // React to a revocation on the old socket even during connection setup.
                    if (await Task.WhenAny(opening, draining).ConfigureAwait(false) == draining)
                        await draining.ConfigureAwait(false);
                    replacement = await opening.ConfigureAwait(false);
                    drainDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    if (!draining.IsCompleted && old.Socket.State == WebSocketState.Open)
                    {
                        try
                        {
                            await old.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,
                                string.Empty, drainDeadline.Token).ConfigureAwait(false);
                        }
                        catch (WebSocketException) { }
                        catch (OperationCanceledException) when (drainDeadline.IsCancellationRequested) { }
                    }
                    await draining.ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    return replacement;
                }
                catch
                {
                    openingDeadline.Cancel();
                    if (replacement == null)
                    {
                        try { replacement = await opening.ConfigureAwait(false); }
                        catch { /* Preserve the original failure. */ }
                    }
                    replacement?.Socket.Dispose();
                    throw;
                }
                finally
                {
                    drainDeadline.Cancel();
                    try { await draining.ConfigureAwait(false); }
                    finally { old.Socket.Dispose(); }
                }
            }
        }

        private async Task Refresh(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            beforeRefresh?.Invoke();
            var refreshed = await api.RefreshAsync(CurrentSession, cancellation).ConfigureAwait(false);
            Volatile.Write(ref current, refreshed);
            onSessionRefreshed?.Invoke(refreshed);
        }

        private async Task ValidateOrRefresh(CancellationToken cancellation)
        {
            if (CurrentSession.ExpiresAt > utcNow().AddMinutes(2))
            {
                try
                {
                    await api.ValidateAsync(CurrentSession, cancellation).ConfigureAwait(false);
                    return;
                }
                catch (TwitchApiException error) when (error.Status == 401)
                {
                    // The access token can become invalid ahead of its stated expiry.
                }
            }

            // RefreshAsync also validates the new token, including its account and scope.
            // A second 401 propagates to the terminal authorization state.
            await Refresh(cancellation).ConfigureAwait(false);
        }

        private async Task Run(CancellationToken cancellation)
        {
            int failures=0;
            DateTimeOffset nextValidation=DateTimeOffset.MinValue;
            try
            {
                while(!cancellation.IsCancellationRequested)
                {
                    SessionSocket socket=null;
                    try
                    {
                        SetPhase(failures==0?TwitchConnectionPhase.Connecting:TwitchConnectionPhase.Reconnecting);
                        await ValidateOrRefresh(cancellation).ConfigureAwait(false);
                        nextValidation=utcNow().AddHours(1);
                        socket=await OpenSession(InitialUri,cancellation).ConfigureAwait(false);
                        // Chat can arrive as soon as the first subscription succeeds.
                        // Use the pre-subscription cutoff for queued startup events.
                        intake.SetEnabled(true,nowMs());
                        await api.SubscribeChatAsync(CurrentSession,socket.Session.Id,cancellation).ConfigureAwait(false);
                        SetPhase(TwitchConnectionPhase.Connected);
                        while(!cancellation.IsCancellationRequested)
                        {
                            if(CurrentSession.ExpiresAt<=utcNow().AddMinutes(2))
                            {
                                await Refresh(cancellation).ConfigureAwait(false);
                                failures=0;
                                break; // establish a new session using refreshed authorization
                            }
                            if(utcNow()>=nextValidation)
                            {
                                await ValidateOrRefresh(cancellation).ConfigureAwait(false);
                                nextValidation=utcNow().AddHours(1);
                            }
                            var frame = await NextFrame(socket, cancellation).ConfigureAwait(false);
                            if (frame?.Metadata?.Type == "session_reconnect")
                            {
                                SetPhase(TwitchConnectionPhase.Reconnecting);
                                var uri = ReconnectUri(frame.Payload?.Session?.ReconnectUrl);
                                socket = await Migrate(socket, uri, cancellation).ConfigureAwait(false);
                                SetPhase(TwitchConnectionPhase.Connected);
                                continue;
                            }
                            ProcessFrame(frame);
                            failures = 0;
                        }
                    }
                    catch(OperationCanceledException) when(cancellation.IsCancellationRequested){break;}
                    catch(TwitchApiException ex) when(ex.Status==401||ex.Status==403||
                        ex.Code=="reauthorization-required"||ex.Code=="token-scope-mismatch")
                    {SetPhase(TwitchConnectionPhase.AuthorizationRequired);return;}
                    catch(TwitchApiException ex) when(ex.Status==429)
                    {
                        // Stop rather than guess at the provider's rate-reset window.
                        SetPhase(TwitchConnectionPhase.Failed);return;
                    }
                    catch(TwitchApiException){failures++;}
                    catch(WebSocketException){failures++;}
                    catch(OperationCanceledException){failures++;}
                    finally
                    {
                        socket?.Socket.Dispose();
                        intake.SetEnabled(false,nowMs());
                        workerTick?.Invoke(intake, nowMs());
                    }
                    if(failures>=6){SetPhase(TwitchConnectionPhase.Failed);return;}
                    if(failures>0)
                    {
                        SetPhase(TwitchConnectionPhase.Reconnecting);
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(30,1<<failures)),cancellation).ConfigureAwait(false);
                    }
                }
                SetPhase(TwitchConnectionPhase.Stopped);
            }
            catch(OperationCanceledException) when(cancellation.IsCancellationRequested)
            {SetPhase(TwitchConnectionPhase.Stopped);}
            catch(Exception){SetPhase(TwitchConnectionPhase.Failed);}
            finally
            {
                intake.SetEnabled(false,nowMs());
                workerTick?.Invoke(intake, nowMs());
            }
        }
    }
}
