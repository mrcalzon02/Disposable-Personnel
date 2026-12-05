using System;
using System.Collections.Generic;
using System.Globalization;

namespace DisposablePersonnel.Core
{
    // Adapter supplies only actually visible, authorized, actor-bound personnel.
    // No whole-roster dependency and no Unity objects in the worker.
    public sealed class VisibleSpeechActor
    {
        public string ActorId { get; }
        public PersonnelEntry Person { get; }
        public VisibleSpeechActor(string actorId, PersonnelEntry person)
        {
            ActorId = Guard.Id(actorId, nameof(actorId));
            Person = person ?? throw new ArgumentNullException(nameof(person));
        }
    }

    // Object identity is the visibility-window ticket. Leaving/re-entering invalidates it.
    public sealed class SpeechTarget
    {
        public string ChannelId { get; }
        public string SceneId { get; }
        public string ActorId { get; }
        public string ViewerId { get; }
        public long VisibleSinceMs { get; }
        internal SpeechTarget(string channel, string scene, VisibleSpeechActor actor, long now)
        {
            ChannelId = channel; SceneId = scene; ActorId = actor.ActorId;
            ViewerId = actor.Person.ViewerId; VisibleSinceMs = now;
        }
    }

    public sealed class VisibleSpeechMessage
    {
        public SpeechTarget Target { get; }
        public string MessageId { get; }
        public string Text { get; }
        public long ObservedAtMs { get; }
        public long ExpiresAtMs { get; }
        internal VisibleSpeechMessage(SpeechTarget target, string id, string text, long observed, int ttl)
        {
            Target = target; MessageId = id; Text = text; ObservedAtMs = observed;
            ExpiresAtMs = checked(observed + ttl);
        }
    }

    // Serialize all methods on a worker. Native render path uses a separately published
    // immutable projection and rechecks actual visibility immediately before rendering.
    // No network, history retrieval, provider parsing, or thread/blocking I/O in this model.
    public sealed class VisibleSpeechRouter
    {
        public const int MaximumTargets = 50;
        public const int MaximumDrain = 4;
        public const int MaximumTextLength = 120;
        private sealed class Slot
        {
            internal readonly SpeechTarget Target;
            internal VisibleSpeechMessage Pending, Delivered;
            internal long LastOffered = -1, LastDelivered = -1;
            internal Slot(SpeechTarget target) { Target = target; }
        }
        private Dictionary<string,Slot> visible = new Dictionary<string,Slot>(StringComparer.Ordinal);
        private readonly int ttlMs, cooldownMs;
        private long revision = -1;
        private string sceneId;
        public string ChannelId { get; }
        public int VisibleCount => visible.Count;
        public int PendingCount
        {
            get
            {
                int count = 0;
                foreach (var slot in visible.Values) if (slot.Pending != null) count++;
                return count;
            }
        }

        public VisibleSpeechRouter(string channelId, int ttlMs = 8000, int cooldownMs = 3000)
        {
            ChannelId = Guard.Id(channelId,nameof(channelId));
            if (ttlMs < 500 || ttlMs > 15000) throw new ArgumentOutOfRangeException(nameof(ttlMs));
            if (cooldownMs < 0 || cooldownMs > 60000) throw new ArgumentOutOfRangeException(nameof(cooldownMs));
            this.ttlMs = ttlMs; this.cooldownMs = cooldownMs;
        }

        // Monotonically increasing revision across scene changes. Call on actual
        // visibility/binding changes, not for every frame or incoming chat message.
        public bool ReplaceVisibility(string newSceneId, long newRevision, long nowMs,
            bool speechEnabled, IReadOnlyList<VisibleSpeechActor> actors)
        {
            Guard.Id(newSceneId,nameof(newSceneId));
            if (newRevision < 0 || nowMs < 0) throw new ArgumentOutOfRangeException();
            if (newRevision <= revision) return false;
            revision = newRevision;
            bool sameScene = sceneId == newSceneId;
            sceneId = newSceneId;
            var next = new Dictionary<string,Slot>(StringComparer.Ordinal);
            if (!speechEnabled)
            {
                visible = next;
                return true;
            }
            if (actors == null || actors.Count > MaximumTargets)
            {
                visible = next;
                return false;
            }
            var actorIds = new HashSet<string>(StringComparer.Ordinal);
            var viewerIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var actor in actors)
            {
                if (actor == null || actor.Person.ChannelId != ChannelId ||
                    !actorIds.Add(actor.ActorId) || !viewerIds.Add(actor.Person.ViewerId))
                {
                    visible = new Dictionary<string,Slot>(StringComparer.Ordinal);
                    return false;
                }
                if (!actor.Person.Eligible || actor.Person.Source != PersonnelSource.Twitch) continue;
                Slot existing;
                if (sameScene && visible.TryGetValue(actor.Person.ViewerId,out existing) &&
                    existing.Target.ActorId == actor.ActorId)
                    next.Add(actor.Person.ViewerId,existing);
                else
                    next.Add(actor.Person.ViewerId,new Slot(new SpeechTarget(ChannelId,sceneId,actor,nowMs)));
            }
            visible = next; // omitted actors and their pending/delivered speech are gone
            return true;
        }

        private bool Fresh(long observedAtMs,long nowMs) =>
            observedAtMs >= 0 && nowMs >= observedAtMs &&
            nowMs <= long.MaxValue-ttlMs && nowMs-observedAtMs < ttlMs;

        // Ingress gate: sender metadata only, O(1) average dictionary lookup.
        // Caller maps fresh provider observation to the same monotonic clock.
        // Never call a history API or scan the personnel registry for dialogue.
        public SpeechTarget Match(string channelId,string viewerId,long observedAtMs,long nowMs)
        {
            Slot slot;
            if (channelId != ChannelId || viewerId == null || !Fresh(observedAtMs,nowMs) ||
                !visible.TryGetValue(viewerId,out slot) || observedAtMs < slot.Target.VisibleSinceMs) return null;
            return slot.Target;
        }

        private bool Current(SpeechTarget target,out Slot slot)
        {
            slot = null;
            return target != null && target.ChannelId == ChannelId && target.SceneId == sceneId &&
                visible.TryGetValue(target.ViewerId,out slot) && ReferenceEquals(slot.Target,target);
        }

        // Caller performs shared moderation only after Match. This defensive gate
        // rejects commands and unsafe markup; native renderer still escapes text.
        public bool Offer(SpeechTarget target,string messageId,string moderatedText,long observedAtMs,long nowMs)
        {
            Slot slot;
            if (!Current(target,out slot) || !Fresh(observedAtMs,nowMs) ||
                observedAtMs < target.VisibleSinceMs || observedAtMs <= slot.LastOffered ||
                string.IsNullOrWhiteSpace(messageId) || messageId.Length > 128 ||
                !IsSafeText(moderatedText)) return false;
            if ((slot.Pending != null && slot.Pending.MessageId == messageId) ||
                (slot.Delivered != null && slot.Delivered.MessageId == messageId)) return false;
            slot.LastOffered = observedAtMs;
            slot.Pending = new VisibleSpeechMessage(target,messageId,moderatedText,observedAtMs,ttlMs);
            return true;
        }

        public static bool IsSafeText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumTextLength) return false;
            string trimmed = text.TrimStart();
            if (trimmed[0] == '!' || trimmed[0] == '/' ||
                text.IndexOf("://",StringComparison.Ordinal) >= 0 ||
                text.IndexOf("www.",StringComparison.OrdinalIgnoreCase) >= 0) return false;
            foreach (char c in text)
            {
                var category = char.GetUnicodeCategory(c);
                if (char.IsControl(c) || category == UnicodeCategory.Format ||
                    category == UnicodeCategory.LineSeparator || category == UnicodeCategory.ParagraphSeparator ||
                    c == '<' || c == '>' || c == '[' || c == ']') return false;
            }
            return true;
        }

        // availableSlots reflects actual renderer capacity; max 4 active across both
        // real and synthetic dialogue is enforced by native presentation coordinator.
        public IReadOnlyList<VisibleSpeechMessage> Drain(long nowMs,int availableSlots)
        {
            if (nowMs < 0 || availableSlots < 0 || availableSlots > MaximumDrain) throw new ArgumentOutOfRangeException();
            var ready = new List<Slot>();
            foreach (var slot in visible.Values)
            {
                if (slot.Delivered != null && nowMs >= slot.Delivered.ExpiresAtMs) slot.Delivered = null;
                if (slot.Pending == null) continue;
                if (!Fresh(slot.Pending.ObservedAtMs,nowMs)) { slot.Pending = null; continue; }
                if (slot.LastDelivered < 0 || nowMs-slot.LastDelivered >= cooldownMs) ready.Add(slot);
            }
            ready.Sort((a,b) =>
            {
                int order = a.Pending.ObservedAtMs.CompareTo(b.Pending.ObservedAtMs);
                return order != 0 ? order : StringComparer.Ordinal.Compare(a.Target.ViewerId,b.Target.ViewerId);
            });
            var output = new List<VisibleSpeechMessage>(availableSlots);
            foreach (var slot in ready)
            {
                if (output.Count >= availableSlots) break;
                slot.Delivered = slot.Pending;
                slot.Pending = null;
                slot.LastDelivered = nowMs;
                output.Add(slot.Delivered);
            }
            return output.AsReadOnly();
        }

        // Worker-side projection validity. Native renderer must additionally verify
        // that the actual actor is still visible and unmuted before every draw.
        public bool CanPresent(VisibleSpeechMessage message,long nowMs)
        {
            Slot slot;
            return message != null && Current(message.Target,out slot) &&
                ReferenceEquals(slot.Delivered,message) && Fresh(message.ObservedAtMs,nowMs);
        }

        public void DeleteMessage(string messageId)
        {
            if (string.IsNullOrEmpty(messageId)) return;
            foreach (var slot in visible.Values)
            {
                if (slot.Pending != null && slot.Pending.MessageId == messageId) slot.Pending = null;
                if (slot.Delivered != null && slot.Delivered.MessageId == messageId) slot.Delivered = null;
            }
        }

        // Moderation source excludes blocked/cleared users from subsequent native
        // snapshots where applicable. Provider replay/tombstones live in intake.
        public void RemoveSpeaker(string viewerId)
        {
            if (viewerId != null) visible.Remove(viewerId);
        }

        public void Clear()
        {
            visible.Clear(); // invalidate all tickets, keep revision watermark
        }
    }
}
