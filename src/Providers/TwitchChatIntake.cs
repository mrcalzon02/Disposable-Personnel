using System;
using System.Collections.Generic;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

namespace DisposablePersonnel.Providers
{
    // Created by a future authenticated EventSub adapter, not from arbitrary
    // overlay/extension input. Times are mapped to the same monotonic clock
    // as visibility snapshots; do not replace old provider times with arrival.
    public sealed class TwitchChatMetadata
    {
        public string ChannelId { get; }
        public string SourceChannelId { get; }
        public string ViewerId { get; }
        public string Alias { get; }
        public string MessageId { get; }
        public long ObservedAtMs { get; }
        public bool CommandCandidate { get; }
        public TwitchChatMetadata(string channel,string sourceChannel,string viewerId,string alias,
            string messageId,long observedAtMs,bool commandCandidate=false)
        {
            ChannelId=channel;SourceChannelId=sourceChannel;ViewerId=viewerId;Alias=alias;
            MessageId=messageId;ObservedAtMs=observedAtMs;CommandCandidate=commandCandidate;
        }
    }

    // Decisions supplied by authenticated channel/consent/moderation policy.
    // TacticalConsent is the effective operator/channel participation policy, not
    // an individual opt-in requirement. Persisted viewer restrictions override it.
    public sealed class ChatPermissions
    {
        public bool RegistrationAllowed { get; }
        public bool TacticalConsent { get; }
        public bool CommandsAllowed { get; }
        public bool SpeechAllowed { get; }
        public ChatPermissions(bool registrationAllowed,bool tacticalConsent,bool commandsAllowed,bool speechAllowed)
        {
            RegistrationAllowed=registrationAllowed;TacticalConsent=tacticalConsent;
            CommandsAllowed=commandsAllowed;SpeechAllowed=speechAllowed;
        }
    }

    public enum MetadataDisposition { None, Known, Throttled, Submitted, Backpressure, Rejected }
    public enum ChatCommandDisposition { None, Queued, Coalesced, Status, Retry, Rejected, Duplicate, Unknown }

    public sealed class ChatIntakeResult
    {
        public bool AcceptedHeader { get; internal set; }
        public MetadataDisposition Metadata { get; internal set; }
        public RegistrationAdmission? Registration { get; internal set; }
        public ChatCommandDisposition Command { get; internal set; }
        public RegistryCommandTicket Ticket { get; internal set; }
        public PersonnelPreferenceSnapshot Personnel { get; internal set; }
        public bool SpeechQueued { get; internal set; }
    }

    // Fixed capacity and expiry. Never evict an unexpired entry to make room:
    // ordinary metadata can defer and speech can drop rather than defeat replay
    // protection. Each instance uses a single nondecreasing monotonic time.
    internal sealed class RecentKeys
    {
        private readonly int capacity;
        private readonly long lifetime;
        private readonly Dictionary<string,long> keys=new Dictionary<string,long>(StringComparer.Ordinal);
        private readonly Queue<KeyValuePair<string,long>> expiry=new Queue<KeyValuePair<string,long>>();
        internal RecentKeys(int capacity,long lifetime){this.capacity=capacity;this.lifetime=lifetime;}
        internal int Count=>keys.Count;
        private void Prune(long now)
        {
            while(expiry.Count>0&&expiry.Peek().Value<=now)
            {
                var first=expiry.Dequeue();
                keys.Remove(first.Key);
            }
        }
        internal bool Contains(string key,long now){Prune(now);return keys.ContainsKey(key);}
        internal bool HasRoom(long now){Prune(now);return keys.Count<capacity;}
        internal bool Remember(string key,long now)
        {
            Prune(now);
            if(keys.ContainsKey(key))return true;
            if(keys.Count>=capacity)return false;
            long until=checked(now+lifetime);
            keys.Add(key,until);expiry.Enqueue(new KeyValuePair<string,long>(key,until));
            return true;
        }
    }

    // Single serialized provider worker. No socket, HTTP, file I/O, history
    // lookup, raw transcript, outgoing chat, or native mutation here.
    // Adapter must supply validated permission decisions and lazy bounded text.
    public sealed class TwitchChatIntake
    {
        public const int MaximumMetadataCache=4096;
        public const int MaximumSpeechReplay=4096;
        public const int MaximumCommandReplay=1024;
        public const int MaximumTextInput=256;
        private const long EventAgeMs=30000;
        private readonly RegistryCoordinator registry;
        private readonly VisibleSpeechRouter speech;
        private readonly RecentKeys metadata;
        private readonly RecentKeys speechIds;
        private readonly RecentKeys commandIds;
        private readonly RecentKeys deleted;
        private readonly bool automaticRecruitment,requireSayPrefix;
        private long lastTime=-1,enabledSince,speechBlockedUntil;
        private bool enabled;
        public string ChannelId=>registry.ChannelId;
        public int MetadataCacheCount=>metadata.Count;
        public int PendingSpeech=>speech.PendingCount;
        internal bool SpeechIntakeEnabled => enabled;
        public TwitchChatIntake(RegistryCoordinator registry,bool automaticRecruitment=true,
            bool requireSayPrefix=false,int metadataCapacity=MaximumMetadataCache)
        {
            this.registry=registry??throw new ArgumentNullException(nameof(registry));
            if(metadataCapacity<1||metadataCapacity>MaximumMetadataCache)
                throw new ArgumentOutOfRangeException(nameof(metadataCapacity));
            this.automaticRecruitment=automaticRecruitment;this.requireSayPrefix=requireSayPrefix;
            metadata=new RecentKeys(metadataCapacity,60000);
            speechIds=new RecentKeys(MaximumSpeechReplay,EventAgeMs);
            commandIds=new RecentKeys(MaximumCommandReplay,120000);
            deleted=new RecentKeys(MaximumSpeechReplay,EventAgeMs);
            speech=new VisibleSpeechRouter(registry.ChannelId);
        }
        private void CheckTime(long now)
        {
            if(now<0||now<lastTime||now>long.MaxValue-120000)
                throw new ArgumentOutOfRangeException(nameof(now));
            lastTime=now;
        }
        public void SetEnabled(bool value,long nowMs)
        {
            CheckTime(nowMs);
            if(value&&!enabled)enabledSince=nowMs;
            enabled=value;
            if(!enabled)speech.Clear();
        }
        public bool ReplaceVisibility(string sceneId,long revision,long nowMs,bool speechEnabled,
            IReadOnlyList<VisibleSpeechActor> actors)
        {
            CheckTime(nowMs);
            if(actors!=null&&actors.Count<=VisibleSpeechRouter.MaximumTargets)
            {
                var allowed=new List<VisibleSpeechActor>(actors.Count);
                foreach(var actor in actors)
                    if(actor==null||actor.Person.ChannelId!=registry.ChannelId||
                        registry.ParticipationFor(actor.Person.ViewerId)!=ParticipationMode.Retired)
                        allowed.Add(actor);
                actors=allowed;
            }
            return speech.ReplaceVisibility(sceneId,revision,nowMs,
                enabled&&speechEnabled&&nowMs>=speechBlockedUntil,actors);
        }
        private static bool SafeField(string value,int maximum)
        {
            if(string.IsNullOrWhiteSpace(value)||value.Length>maximum)return false;
            foreach(char c in value)
                if(char.IsControl(c)||char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format||
                    c=='<'||c=='>'||c=='['||c==']')return false;
            return true;
        }
        private bool Valid(TwitchChatMetadata header,long now)
        {
            return enabled&&header!=null&&header.ChannelId==registry.ChannelId&&
                (header.SourceChannelId==null||header.SourceChannelId==registry.ChannelId)&&
                SafeField(header.ViewerId,128)&&!header.ViewerId.StartsWith(OfflineNames.IdPrefix,StringComparison.OrdinalIgnoreCase)&&
                SafeField(header.Alias,OfflineNames.MaximumAliasLength)&&SafeField(header.MessageId,110)&&
                header.ObservedAtMs>=enabledSince&&header.ObservedAtMs<=now&&now-header.ObservedAtMs<EventAgeMs;
        }
        private PersonnelEntry Candidate(TwitchChatMetadata header,ChatPermissions access) =>
            new PersonnelEntry(registry.ChannelId,header.ViewerId,header.Alias,true,
                tacticalAllowed:access.TacticalConsent);

        private void AdmitMetadata(TwitchChatMetadata header,ChatPermissions access,long now,ChatIntakeResult result)
        {
            if(!automaticRecruitment||!access.RegistrationAllowed)return;
            if(registry.ParticipationFor(header.ViewerId)==ParticipationMode.Retired)
            {result.Metadata=MetadataDisposition.Rejected;return;}
            var index=registry.ReadIndex;
            var old=index?.Find(header.ViewerId);
            if(old!=null&&!old.Eligible){result.Metadata=MetadataDisposition.Rejected;return;}
            if(old!=null&&old.Alias==header.Alias){result.Metadata=MetadataDisposition.Known;return;}
            if(metadata.Contains(header.ViewerId,now)||!metadata.HasRoom(now))
            {result.Metadata=MetadataDisposition.Throttled;return;}
            var admission=registry.TryRegister(Candidate(header,access));
            result.Registration=admission;
            if(admission==RegistrationAdmission.Queued||admission==RegistrationAdmission.Coalesced)
            {
                metadata.Remember(header.ViewerId,now);
                result.Metadata=MetadataDisposition.Submitted;
            }
            else result.Metadata=admission==RegistrationAdmission.Full?
                MetadataDisposition.Backpressure:MetadataDisposition.Rejected;
        }

        // readText is called at most once, only for visible speech or an
        // authorized command candidate. No expensive text work for offscreen
        // ordinary messages. Transport may still have parsed a bounded frame.
        public ChatIntakeResult Receive(TwitchChatMetadata header,ChatPermissions access,long nowMs,
            Func<string> readText,Func<string,bool> moderate)
        {
            CheckTime(nowMs);
            var result=new ChatIntakeResult();
            if(access==null||!Valid(header,nowMs))return result;
            result.AcceptedHeader=true;
            var target=access.SpeechAllowed&&nowMs>=speechBlockedUntil&&
                registry.ParticipationFor(header.ViewerId)!=ParticipationMode.Retired?
                speech.Match(registry.ChannelId,header.ViewerId,header.ObservedAtMs,nowMs):null;
            if(header.CommandCandidate)
            {
                if(!access.CommandsAllowed&&target==null)return result;
                string raw=readText==null?null:readText();
                if(string.IsNullOrWhiteSpace(raw)||raw.Length>MaximumTextInput)
                {result.Command=ChatCommandDisposition.Rejected;return result;}
                string command=raw.Trim();
                if(command.StartsWith("!say ",StringComparison.OrdinalIgnoreCase))
                {
                    OfferSpeech(header,target,command.Substring(5).Trim(),nowMs,moderate,result);
                    return result;
                }
                if(access.CommandsAllowed)HandleCommand(header,access,command,nowMs,result);
                return result; // no command body goes to automatic registration or ordinary dialogue
            }
            AdmitMetadata(header,access,nowMs,result);
            if(target!=null&&!requireSayPrefix&&!speechIds.Contains(header.MessageId,nowMs)&&
                !deleted.Contains(header.MessageId,nowMs)&&speechIds.HasRoom(nowMs))
                OfferSpeech(header,target,readText==null?null:readText(),nowMs,moderate,result);
            return result;
        }

        private void OfferSpeech(TwitchChatMetadata header,SpeechTarget target,string line,long now,
            Func<string,bool> moderate,ChatIntakeResult result)
        {
            if(target==null||string.IsNullOrWhiteSpace(line)||line.Length>VisibleSpeechRouter.MaximumTextLength||
                speechIds.Contains(header.MessageId,now)||deleted.Contains(header.MessageId,now)||
                !speechIds.HasRoom(now)||moderate==null||!moderate(line))return;
            if(speech.Offer(target,header.MessageId,line,header.ObservedAtMs,now))
            {
                speechIds.Remember(header.MessageId,now);
                result.SpeechQueued=true;
            }
        }

        private void HandleCommand(TwitchChatMetadata header,ChatPermissions access,string text,long now,ChatIntakeResult result)
        {
            string command=text.ToLowerInvariant();
            bool recognized=command=="!enlist"||command=="!reenlist"||command=="!retire"||
                command=="!crew"||command=="!combat on"||command=="!combat off"||command=="!status";
            if(!recognized){result.Command=ChatCommandDisposition.Unknown;return;}
            if(commandIds.Contains(header.MessageId,now)){result.Command=ChatCommandDisposition.Duplicate;return;}
            if(!commandIds.HasRoom(now)){result.Command=ChatCommandDisposition.Retry;return;}
            var state=registry.ReadIndex?.FindPreference(header.ViewerId);
            result.Personnel=state;
            if(command=="!status")
            {result.Command=ChatCommandDisposition.Status;commandIds.Remember(header.MessageId,now);return;}
            string operation="chat:"+header.MessageId;
            RegistryCommandTicket ticket;
            CommandAdmission admission;
            if(command=="!enlist")
            {
                if(!access.RegistrationAllowed){result.Command=ChatCommandDisposition.Rejected;return;}
                // Never reactivates an inactive record, even with stale snapshots.
                admission=registry.TryEnlist(operation,Candidate(header,access),out ticket);
            }
            else
            {
                // These free self-restrictions work even before a roster row
                // exists, and must not fail because a role quote went stale.
                if(command=="!retire")speech.RemoveSpeaker(header.ViewerId);
                PreferenceAction action;
                long expectedRevision=state?.Revision??0;
                switch(command)
                {
                    case "!reenlist":
                        if(!access.RegistrationAllowed){result.Command=ChatCommandDisposition.Rejected;return;}
                        action=PreferenceAction.ResumeCrew;expectedRevision=0;break;
                    case "!retire":action=PreferenceAction.RetireAll;expectedRevision=0;break;
                    case "!crew":action=PreferenceAction.CrewOnly;expectedRevision=0;break;
                    case "!combat off":
                        action=state==null?PreferenceAction.CrewOnly:PreferenceAction.DisallowTactical;break;
                    default:
                        if(!access.TacticalConsent){result.Command=ChatCommandDisposition.Rejected;return;}
                        if(state==null){result.Command=ChatCommandDisposition.Retry;return;}
                        action=PreferenceAction.AllowTactical;break;
                }
                admission=registry.TrySubmit(new PreferenceCommand(registry.ChannelId,registry.ProfileId,
                    header.ViewerId,operation,expectedRevision,action),out ticket);
            }
            result.Ticket=ticket;
            if(admission==CommandAdmission.Queued||admission==CommandAdmission.Coalesced)
            {
                commandIds.Remember(header.MessageId,now);
                result.Command=admission==CommandAdmission.Queued?ChatCommandDisposition.Queued:ChatCommandDisposition.Coalesced;
            }
            else result.Command=admission==CommandAdmission.Full||admission==CommandAdmission.Closed?
                ChatCommandDisposition.Retry:ChatCommandDisposition.Rejected;
        }

        // Delete before/after offer, including delayed duplicate deliveries.
        // If tombstone capacity saturates, fail closed until the freshness horizon.
        public void DeleteMessage(string messageId,long nowMs)
        {
            CheckTime(nowMs);
            if(!SafeField(messageId,110))return;
            speech.DeleteMessage(messageId);
            if(!deleted.Remember(messageId,nowMs))
            {
                speech.Clear();speechBlockedUntil=checked(nowMs+EventAgeMs);
            }
        }
        public void RemoveSpeaker(string viewerId,long nowMs)
        {CheckTime(nowMs);speech.RemoveSpeaker(viewerId);}
        public void ClearSpeech(long nowMs)
        {
            CheckTime(nowMs);speech.Clear();
            // Recreated bindings must not accept a pre-clear provider message.
            speechBlockedUntil=checked(nowMs+8000);
        }
        public IReadOnlyList<VisibleSpeechMessage> Drain(long nowMs,int availableSlots)
        {
            CheckTime(nowMs);
            var drained=speech.Drain(nowMs,enabled&&nowMs>=speechBlockedUntil?availableSlots:0);
            var allowed=new List<VisibleSpeechMessage>(drained.Count);
            foreach(var message in drained)
                if(registry.ParticipationFor(message.Target.ViewerId)==ParticipationMode.Retired)
                    speech.RemoveSpeaker(message.Target.ViewerId);
                else allowed.Add(message);
            return allowed.AsReadOnly();
        }
        public bool CanPresent(VisibleSpeechMessage message,long nowMs)
        {CheckTime(nowMs);return enabled&&nowMs>=speechBlockedUntil&&message!=null&&
            registry.ParticipationFor(message.Target.ViewerId)!=ParticipationMode.Retired&&speech.CanPresent(message,nowMs);}
    }
}
