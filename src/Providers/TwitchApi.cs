using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DisposablePersonnel.Providers
{
    // All errors are safe to display: no response bodies, URLs containing
    // authorization codes, access tokens, or refresh tokens.
    public sealed class TwitchApiException : Exception
    {
        public int Status { get; }
        public string Code { get; }
        internal TwitchApiException(string code,int status=0):base(code)
        {Code=code;Status=status;}
    }

    public sealed class TwitchDeviceAuthorization
    {
        internal string ClientId { get; }
        internal string DeviceCode { get; }
        internal int Consumed;
        // Pass only to the private browser authorization flow. Never log or
        // display this URI in a stream overlay or diagnostics.
        public Uri PrivateVerificationUri { get; }
        public DateTimeOffset ExpiresAt { get; }
        public int PollIntervalSeconds { get; }
        internal TwitchDeviceAuthorization(string client,string code,Uri uri,int expires,int interval)
        {
            ClientId=client;DeviceCode=code;PrivateVerificationUri=uri;
            ExpiresAt=DateTimeOffset.UtcNow.AddSeconds(expires);PollIntervalSeconds=interval;
        }
    }

    // Credentials are opaque; only the verified account identity is public.
    // Neither token is publicly exposed or included in ToString().
    public sealed class TwitchAccessSession
    {
        internal string ClientId { get; }
        internal string AccessToken { get; }
        internal string RefreshToken { get; }
        internal int RefreshConsumed;
        public string UserId { get; }
        public string Login { get; }
        public DateTimeOffset ExpiresAt { get; }
        internal TwitchAccessSession(string client,string user,string access,string refresh,int expiry,string login=null)
        {
            ClientId=client;UserId=user;AccessToken=access;RefreshToken=refresh;
            Login=IsLogin(login)?login:null;
            ExpiresAt=DateTimeOffset.UtcNow.AddSeconds(expiry);
        }
        private static bool IsLogin(string value)
        {
            if(string.IsNullOrEmpty(value)||value.Length>25)return false;
            foreach(char c in value)if(!(c>='a'&&c<='z'||c>='0'&&c<='9'||c=='_'))return false;
            return true;
        }
    }

    internal static class TwitchJson
    {
        internal static T Read<T>(byte[] data)
        {
            try
            {
                using(var stream=new MemoryStream(data,false))
                    return (T)new DataContractJsonSerializer(typeof(T),new DataContractJsonSerializerSettings{
                        MaxItemsInObjectGraph=8192
                    }).ReadObject(stream);
            }
            catch(SerializationException){throw new TwitchApiException("invalid-json");}
            catch(System.Xml.XmlException){throw new TwitchApiException("invalid-json");}
            catch(ArgumentException){throw new TwitchApiException("invalid-json");}
        }
        internal static byte[] Write<T>(T value)
        {
            using(var stream=new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(stream,value);
                return stream.ToArray();
            }
        }
    }

    public sealed class TwitchApi : IDisposable
    {
        public const string ReadChatScope="user:read:chat";
        private const string OAuth="https://id.twitch.tv/oauth2/";
        private const string Subscriptions="https://api.twitch.tv/helix/eventsub/subscriptions";
        private const int MaximumResponse=131072;
        private readonly HttpClient http;
        public string ClientId { get; }

        [DataContract] private sealed class DeviceReply
        {
            [DataMember(Name="device_code")]public string Code{get;set;}
            [DataMember(Name="verification_uri")]public string Uri{get;set;}
            [DataMember(Name="expires_in")]public int Expires{get;set;}
            [DataMember(Name="interval")]public int Interval{get;set;}
        }
        [DataContract] private sealed class TokenReply
        {
            [DataMember(Name="access_token")]public string Access{get;set;}
            [DataMember(Name="refresh_token")]public string Refresh{get;set;}
            [DataMember(Name="expires_in")]public int Expires{get;set;}
        }
        [DataContract] private sealed class ValidationReply
        {
            [DataMember(Name="client_id")]public string Client{get;set;}
            [DataMember(Name="user_id")]public string User{get;set;}
            [DataMember(Name="login")]public string Login{get;set;}
            [DataMember(Name="scopes")]public string[] Scopes{get;set;}
            [DataMember(Name="expires_in")]public int Expires{get;set;}
        }
        [DataContract] private sealed class ErrorReply
        {
            [DataMember(Name="message")]public string Message{get;set;}
            [DataMember(Name="error")]public string Error{get;set;}
        }
        [DataContract] private sealed class SubscriptionRequest
        {
            [DataMember(Name="type")]public string Type{get;set;}
            [DataMember(Name="version")]public string Version{get;set;}
            [DataMember(Name="condition")]public ChatCondition Condition{get;set;}
            [DataMember(Name="transport")]public SocketTransport Transport{get;set;}
        }
        [DataContract] private sealed class ChatCondition
        {
            [DataMember(Name="broadcaster_user_id")]public string Broadcaster{get;set;}
            [DataMember(Name="user_id")]public string User{get;set;}
        }
        [DataContract] private sealed class SocketTransport
        {
            [DataMember(Name="method")]public string Method{get;set;}
            [DataMember(Name="session_id")]public string Session{get;set;}
        }
        private sealed class Reply
        {
            internal int Status;
            internal byte[] Data;
            internal bool Ok=>Status>=200&&Status<=299;
        }

        // The optional handler is for trusted local test fixtures only.
        // Production uses the platform TLS verifier with redirects disabled.
        public TwitchApi(string clientId,HttpMessageHandler handler=null)
        {
            if(!Identifier(clientId,128))throw new ArgumentException("Twitch client ID required.",nameof(clientId));
            ClientId=clientId;
            http=new HttpClient(handler??new HttpClientHandler{AllowAutoRedirect=false});
            http.Timeout=Timeout.InfiniteTimeSpan;
        }

        internal static bool Identifier(string value,int max)
        {
            if(string.IsNullOrEmpty(value)||value.Length>max)return false;
            foreach(char c in value)
                if(!(c>='a'&&c<='z'||c>='A'&&c<='Z'||c>='0'&&c<='9'||c=='_'||c=='-'))return false;
            return true;
        }
        private static bool Secret(string value)
        {
            if(string.IsNullOrEmpty(value)||value.Length>4096)return false;
            foreach(char c in value)if(c<=32||c>=127)return false;
            return true;
        }
        private static bool ValidExpiry(int seconds)=>seconds>0&&seconds<=604800;
        private static KeyValuePair<string,string> Pair(string key,string value)=>new KeyValuePair<string,string>(key,value);

        private async Task<Reply> Send(HttpRequestMessage request,CancellationToken cancellation)
        {
            using(request)
            using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    using(var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false))
                    {
                        byte[] bytes=Array.Empty<byte>();
                        if(response.Content!=null)
                        {
                            if(response.Content.Headers.ContentLength>MaximumResponse)
                                throw new TwitchApiException("response-too-large");
                            using(var input=await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using(var output=new MemoryStream())
                            {
                                var buffer=new byte[4096];
                                int count;
                                while((count=await input.ReadAsync(buffer,0,buffer.Length,timeout.Token).ConfigureAwait(false))>0)
                                {
                                    if(output.Length+count>MaximumResponse)throw new TwitchApiException("response-too-large");
                                    output.Write(buffer,0,count);
                                }
                                bytes=output.ToArray();
                            }
                        }
                        return new Reply{Status=(int)response.StatusCode,Data=bytes};
                    }
                }
                catch(OperationCanceledException) when(!cancellation.IsCancellationRequested)
                {throw new TwitchApiException("http-timeout");}
                catch(HttpRequestException){throw new TwitchApiException("network-error");}
                catch(IOException){throw new TwitchApiException("network-error");}
            }
        }

        private Task<Reply> Form(string endpoint,CancellationToken cancellation,params KeyValuePair<string,string>[] fields)=>
            Send(new HttpRequestMessage(HttpMethod.Post,OAuth+endpoint){Content=new FormUrlEncodedContent(fields)},cancellation);

        private static void RequireSuccess(Reply reply,string code)
        {if(!reply.Ok)throw new TwitchApiException(code,reply.Status);}

        public async Task<TwitchDeviceAuthorization> BeginAuthorizationAsync(CancellationToken cancellation)
        {
            var response=await Form("device",cancellation,Pair("client_id",ClientId),Pair("scopes",ReadChatScope)).ConfigureAwait(false);
            RequireSuccess(response,"device-authorization-failed");
            var grant=TwitchJson.Read<DeviceReply>(response.Data);
            Uri uri;
            if(grant==null||!Secret(grant.Code)||!ValidExpiry(grant.Expires)||grant.Interval<1||grant.Interval>60||
                !System.Uri.TryCreate(grant.Uri,UriKind.Absolute,out uri)||uri.Scheme!="https"||
                !uri.IsDefaultPort||!string.IsNullOrEmpty(uri.UserInfo)||
                !(uri.Host=="www.twitch.tv"||uri.Host=="twitch.tv"||uri.Host=="id.twitch.tv"))
                throw new TwitchApiException("invalid-device-grant");
            return new TwitchDeviceAuthorization(ClientId,grant.Code,uri,grant.Expires,grant.Interval);
        }

        // First sign-in: learn the account from Twitch's validated user token.
        public Task<TwitchAccessSession> CompleteAuthorizationAsync(TwitchDeviceAuthorization grant,
            CancellationToken cancellation) => ExchangeGrantAsync(grant,null,cancellation);

        // An existing personnel registry is bound to a particular broadcaster.
        public Task<TwitchAccessSession> CompleteAuthorizationAsync(TwitchDeviceAuthorization grant,
            string expectedBroadcasterId,CancellationToken cancellation)
        {
            if(!Identifier(expectedBroadcasterId,128))
                throw new ArgumentException("Broadcaster ID required.",nameof(expectedBroadcasterId));
            return ExchangeGrantAsync(grant,expectedBroadcasterId,cancellation);
        }

        private async Task<TwitchAccessSession> ExchangeGrantAsync(TwitchDeviceAuthorization grant,
            string expectedBroadcasterId,CancellationToken cancellation)
        {
            if(grant==null||grant.ClientId!=ClientId)
                throw new ArgumentException("Wrong Twitch device grant.",nameof(grant));
            cancellation.ThrowIfCancellationRequested();
            if(Interlocked.Exchange(ref grant.Consumed,1)!=0)throw new TwitchApiException("device-grant-used");
            int interval=grant.PollIntervalSeconds;
            while(DateTimeOffset.UtcNow<grant.ExpiresAt)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval),cancellation).ConfigureAwait(false);
                if(DateTimeOffset.UtcNow>=grant.ExpiresAt)break;
                var reply=await Form("token",cancellation,Pair("client_id",ClientId),Pair("scopes",ReadChatScope),
                    Pair("device_code",grant.DeviceCode),Pair("grant_type","urn:ietf:params:oauth:grant-type:device_code")).ConfigureAwait(false);
                if(reply.Ok)return await VerifiedToken(reply,expectedBroadcasterId,cancellation).ConfigureAwait(false);
                if(reply.Status==400)
                {
                    var error=TwitchJson.Read<ErrorReply>(reply.Data);
                    string code=error?.Error??error?.Message;
                    if(code=="authorization_pending")continue;
                    if(code=="slow_down"){interval=Math.Min(60,interval+5);continue;}
                }
                throw new TwitchApiException("authorization-denied-or-expired",reply.Status);
            }
            throw new TwitchApiException("device-grant-expired");
        }

        private async Task<ValidationReply> ValidateToken(string access,string expectedUser,CancellationToken cancellation)
        {
            var request=new HttpRequestMessage(HttpMethod.Get,OAuth+"validate");
            request.Headers.Authorization=new AuthenticationHeaderValue("OAuth",access);
            var response=await Send(request,cancellation).ConfigureAwait(false);
            RequireSuccess(response,"token-validation-failed");
            var validation=TwitchJson.Read<ValidationReply>(response.Data);
            if(validation==null||validation.Client!=ClientId||!Identifier(validation.User,128)||
                (expectedUser!=null&&validation.User!=expectedUser)||
                validation.Scopes==null||Array.IndexOf(validation.Scopes,ReadChatScope)<0||!ValidExpiry(validation.Expires))
                throw new TwitchApiException("token-scope-mismatch");
            return validation;
        }

        private async Task<TwitchAccessSession> VerifiedToken(Reply reply,string expectedUser,CancellationToken cancellation)
        {
            var token=TwitchJson.Read<TokenReply>(reply.Data);
            if(token==null||!Secret(token.Access)||!Secret(token.Refresh)||!ValidExpiry(token.Expires))
                throw new TwitchApiException("invalid-token-response");
            var validation=await ValidateToken(token.Access,expectedUser,cancellation).ConfigureAwait(false);
            return new TwitchAccessSession(ClientId,validation.User,token.Access,token.Refresh,
                Math.Min(token.Expires,validation.Expires),validation.Login);
        }

        private void CheckSession(TwitchAccessSession session)
        {if(session==null||session.ClientId!=ClientId)throw new ArgumentException("Wrong Twitch session.");}

        public async Task ValidateAsync(TwitchAccessSession session,CancellationToken cancellation)
        {
            CheckSession(session);
            await ValidateToken(session.AccessToken,session.UserId,cancellation).ConfigureAwait(false);
        }

        public async Task<TwitchAccessSession> RefreshAsync(TwitchAccessSession session,CancellationToken cancellation)
        {
            CheckSession(session);
            cancellation.ThrowIfCancellationRequested();
            // Device grant refresh credentials rotate. If the request outcome
            // is uncertain, require new authorization; never replay the old token.
            if(Interlocked.Exchange(ref session.RefreshConsumed,1)!=0)
                throw new TwitchApiException("reauthorization-required");
            return await RefreshSavedAsync(session.UserId,session.RefreshToken,cancellation).ConfigureAwait(false);
        }

        // The caller owns a single-use refresh grant, either in memory or in
        // the credential vault. Every rotated token must belong to its owner.
        internal async Task<TwitchAccessSession> RefreshSavedAsync(string expectedUser,string refreshToken,
            CancellationToken cancellation)
        {
            if(!Identifier(expectedUser,128)||!Secret(refreshToken))
                throw new TwitchApiException("reauthorization-required");
            var reply=await Form("token",cancellation,Pair("client_id",ClientId),Pair("grant_type","refresh_token"),
                Pair("refresh_token",refreshToken)).ConfigureAwait(false);
            RequireSuccess(reply,"reauthorization-required");
            return await VerifiedToken(reply,expectedUser,cancellation).ConfigureAwait(false);
        }

        public async Task RevokeAsync(TwitchAccessSession session,CancellationToken cancellation)
        {
            CheckSession(session);
            var reply=await Form("revoke",cancellation,Pair("client_id",ClientId),Pair("token",session.AccessToken)).ConfigureAwait(false);
            RequireSuccess(reply,"revoke-failed");
        }

        internal async Task SubscribeChatAsync(TwitchAccessSession session,string socketId,CancellationToken cancellation)
        {
            CheckSession(session);
            if(!Identifier(socketId,256))throw new TwitchApiException("invalid-socket-session");
            foreach(string type in new[]{"channel.chat.message","channel.chat.message_delete","channel.chat.clear_user_messages","channel.chat.clear"})
            {
                var request=new HttpRequestMessage(HttpMethod.Post,Subscriptions);
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",session.AccessToken);
                request.Headers.Add("Client-Id",ClientId);
                request.Content=new ByteArrayContent(TwitchJson.Write(new SubscriptionRequest{
                    Type=type,Version="1",Condition=new ChatCondition{Broadcaster=session.UserId,User=session.UserId},
                    Transport=new SocketTransport{Method="websocket",Session=socketId}
                }));
                request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
                var reply=await Send(request,cancellation).ConfigureAwait(false);
                if(reply.Status!=202)throw new TwitchApiException("subscription-failed",reply.Status);
            }
        }

        public void Dispose(){http.Dispose();}
    }
}
