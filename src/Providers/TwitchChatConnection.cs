using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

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
            Action<TwitchChatIntake,long> workerTick=null,Action<ChatIntakeResult> onCommand=null)
        {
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
                uri.Host!="eventsub.wss.twitch.tv"||!uri.IsDefaultPort||
                !string.IsNullOrEmpty(uri.UserInfo)||!string.IsNullOrEmpty(uri.Fragment))
                throw new TwitchApiException("invalid-reconnect-url");
            return uri;
        }

        private static async Task<ClientWebSocket> Connect(Uri uri,CancellationToken cancellation)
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

        private static async Task<TwitchFrame> Receive(ClientWebSocket socket,int timeoutSeconds,CancellationToken cancellation)
        {
            using(var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using(var memory=new MemoryStream())
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                var buffer=new byte[8192];
                while(true)
                {
                    var part=await socket.ReceiveAsync(new ArraySegment<byte>(buffer),deadline.Token).ConfigureAwait(false);
                    if(part.MessageType!=WebSocketMessageType.Text)throw new TwitchApiException("socket-closed-or-invalid-frame");
                    if(memory.Length+part.Count>TwitchEventDispatch.MaximumFrameBytes)
                        throw new TwitchApiException("frame-too-large");
                    memory.Write(buffer,0,part.Count);
                    if(part.EndOfMessage)break;
                }
                return TwitchJson.Read<TwitchFrame>(memory.ToArray());
            }
        }

        private static async Task<TwitchSocketSession> Welcome(ClientWebSocket socket,CancellationToken cancellation)
        {
            var frame=await Receive(socket,15,cancellation).ConfigureAwait(false);
            var session=frame?.Payload?.Session;
            if(frame?.Metadata?.Type!="session_welcome"||session==null||
                !TwitchApi.Identifier(session.Id,256)||!session.KeepaliveSeconds.HasValue||
                session.KeepaliveSeconds.Value<10||session.KeepaliveSeconds.Value>600)
                throw new TwitchApiException("invalid-welcome");
            return session;
        }

        private async Task Run(CancellationToken cancellation)
        {
            var clock=Stopwatch.StartNew();
            int failures=0;
            DateTimeOffset nextValidation=DateTimeOffset.MinValue;
            try
            {
                while(!cancellation.IsCancellationRequested)
                {
                    ClientWebSocket socket=null;
                    try
                    {
                        SetPhase(failures==0?TwitchConnectionPhase.Connecting:TwitchConnectionPhase.Reconnecting);
                        if(CurrentSession.ExpiresAt<=DateTimeOffset.UtcNow.AddMinutes(2))
                            Volatile.Write(ref current,await api.RefreshAsync(CurrentSession,cancellation).ConfigureAwait(false));
                        await api.ValidateAsync(CurrentSession,cancellation).ConfigureAwait(false);
                        nextValidation=DateTimeOffset.UtcNow.AddHours(1);
                        socket=await Connect(InitialUri,cancellation).ConfigureAwait(false);
                        var session=await Welcome(socket,cancellation).ConfigureAwait(false);
                        await api.SubscribeChatAsync(CurrentSession,session.Id,cancellation).ConfigureAwait(false);
                        intake.SetEnabled(true,clock.ElapsedMilliseconds);
                        SetPhase(TwitchConnectionPhase.Connected);
                        while(!cancellation.IsCancellationRequested)
                        {
                            if(CurrentSession.ExpiresAt<=DateTimeOffset.UtcNow.AddMinutes(2))
                            {
                                Volatile.Write(ref current,await api.RefreshAsync(CurrentSession,cancellation).ConfigureAwait(false));
                                failures=0;
                                break; // establish a new session using refreshed authorization
                            }
                            if(DateTimeOffset.UtcNow>=nextValidation)
                            {
                                await api.ValidateAsync(CurrentSession,cancellation).ConfigureAwait(false);
                                nextValidation=DateTimeOffset.UtcNow.AddHours(1);
                            }
                            var receive=Receive(socket,session.KeepaliveSeconds.Value+5,cancellation);
                            // Service local snapshots without waiting for chat or
                            // creating per-frame tasks. A single receive stays in flight.
                            while(!receive.IsCompleted)
                            {
                                await Task.WhenAny(receive,Task.Delay(100,cancellation)).ConfigureAwait(false);
                                cancellation.ThrowIfCancellationRequested();
                                workerTick?.Invoke(intake,clock.ElapsedMilliseconds);
                            }
                            var frame=await receive.ConfigureAwait(false);
                            var kind=frame?.Metadata?.Type;
                            if(kind=="session_reconnect")
                            {
                                // Keep old socket alive until the replacement welcome.
                                // Transfer subscriptions; do not create duplicates.
                                SetPhase(TwitchConnectionPhase.Reconnecting);
                                ClientWebSocket replacement=null;
                                try
                                {
                                    replacement=await Connect(ReconnectUri(frame.Payload?.Session?.ReconnectUrl),cancellation).ConfigureAwait(false);
                                    var next=await Welcome(replacement,cancellation).ConfigureAwait(false);
                                    socket.Dispose();
                                    socket=replacement;replacement=null;session=next;
                                }
                                finally{replacement?.Dispose();}
                                SetPhase(TwitchConnectionPhase.Connected);
                                continue;
                            }
                            if(kind=="revocation")
                                throw new TwitchApiException("authorization-revoked",403);
                            if(kind!="notification"&&kind!="session_keepalive")
                                throw new TwitchApiException("unexpected-frame");
                            failures=0;
                            if(kind=="notification")
                            {
                                long now=clock.ElapsedMilliseconds;
                                var result=TwitchEventDispatch.Dispatch(frame,intake,DateTimeOffset.UtcNow,now,policy,moderate);
                                if(result!=null&&result.Command!=ChatCommandDisposition.None)onCommand?.Invoke(result);
                            }
                            workerTick?.Invoke(intake,clock.ElapsedMilliseconds);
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
                        socket?.Dispose();
                        intake.SetEnabled(false,clock.ElapsedMilliseconds);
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
            finally{intake.SetEnabled(false,clock.ElapsedMilliseconds);}
        }
    }
}
