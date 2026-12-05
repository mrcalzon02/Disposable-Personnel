using System;
using System.Threading;
using DisposablePersonnel.Core;

namespace DisposablePersonnel.Providers
{
    // Initial native bridge is deliberately one actor: the assigned operative.
    // No Unity objects, per-viewer network requests, full-roster reads, or chat
    // history cross this boundary. The game thread owns Publish/Hide/Clear;
    // the serialized EventSub worker owns WorkerTick and Matches.
    public sealed class TwitchSpeechBridge
    {
        public const int HeartbeatLifetimeMs = 500;
        public const int DisplayLifetimeMs = 4000;
        private readonly Func<long> clock;
        private Window requested;
        private Projection projected;
        private Window applied;
        private TwitchChatIntake previousIntake;
        private long revision;

        private sealed class Window
        {
            internal readonly string Owner, Scene;
            internal readonly VisibleSpeechActor Actor;
            internal long Heartbeat;
            internal Window(string owner, PersonnelEntry person, long now)
            {
                Owner = owner; Scene = Guid.NewGuid().ToString("N");
                Actor = new VisibleSpeechActor("operative", person);
                Heartbeat = now;
            }
        }

        private sealed class Projection
        {
            internal readonly Window Window;
            internal readonly VisibleSpeechMessage Message;
            internal readonly long Until;
            internal long Validated;
            internal Projection(Window window, VisibleSpeechMessage message, long now)
            {
                Window = window; Message = message;
                Until = Math.Min(message.ExpiresAtMs, now + DisplayLifetimeMs);
                Validated = now;
            }
        }

        public TwitchSpeechBridge() : this(TwitchChatConnection.MonotonicMs) { }
        internal TwitchSpeechBridge(Func<long> clock) { this.clock = clock ?? throw new ArgumentNullException(nameof(clock)); }

        private static bool Fresh(long stamp, long now)
            => stamp >= 0 && now >= stamp && now - stamp < HeartbeatLifetimeMs;

        private Window Current(long now)
        {
            var window = Volatile.Read(ref requested);
            return window != null && Fresh(Interlocked.Read(ref window.Heartbeat), now) ? window : null;
        }

        public bool Publish(string owner, PersonnelEntry person)
        {
            if (string.IsNullOrWhiteSpace(owner) || person == null || !person.Eligible ||
                person.Source != PersonnelSource.Twitch || !person.TacticalAllowed)
            { Hide(owner); return false; }
            long now = clock();
            var window = Current(now);
            if (window != null && window.Owner == owner && window.Actor.Person.ChannelId == person.ChannelId &&
                window.Actor.Person.ViewerId == person.ViewerId && window.Actor.Person.ServiceRoleId == person.ServiceRoleId)
            {
                Interlocked.Exchange(ref window.Heartbeat, now);
                return true;
            }
            Volatile.Write(ref requested, new Window(owner, person, now));
            return true;
        }

        public void Hide(string owner)
        {
            var window = Volatile.Read(ref requested);
            if (window != null && window.Owner == owner)
                Interlocked.CompareExchange(ref requested, null, window);
        }

        public void Clear()
        {
            Interlocked.Exchange(ref requested, null);
            Volatile.Write(ref projected, null);
        }

        // Called on authenticated chat metadata before intake does any speech
        // consent lookup or body moderation. Offscreen users never qualify.
        public bool Matches(TwitchChatMetadata header)
        {
            var window = Current(clock());
            return window != null && header != null && window.Actor.Person.ChannelId == header.ChannelId &&
                window.Actor.Person.ViewerId == header.ViewerId;
        }

        public VisibleSpeechMessage Read(string owner)
        {
            long now = clock();
            var window = Current(now);
            var frame = Volatile.Read(ref projected);
            return frame != null && window != null && window.Owner == owner &&
                ReferenceEquals(frame.Window, window) && Fresh(Interlocked.Read(ref frame.Validated), now) &&
                now < frame.Until ? frame.Message : null;
        }

        // Both idle receive ticks and the before/after notification dispatch
        // are serialized. Recheck delivered messages for moderation deletion,
        // user clear, retirement, expiry and disabled intake on every tick.
        public void WorkerTick(TwitchChatIntake intake, long now)
        {
            if (intake == null) return;
            if (!ReferenceEquals(previousIntake, intake))
            {
                previousIntake = intake; applied = null;
                Volatile.Write(ref projected, null);
            }
            if (!intake.SpeechIntakeEnabled)
            {
                applied = null;
                Volatile.Write(ref projected, null);
                return;
            }
            var target = Current(now);
            if (target != null && target.Actor.Person.ChannelId != intake.ChannelId) target = null;
            if (!ReferenceEquals(applied, target))
            {
                intake.ReplaceVisibility(target?.Scene ?? "no-visible-operative", ++revision, now, target != null,
                    target == null ? null : new[] { target.Actor });
                applied = target;
                Volatile.Write(ref projected, null);
            }
            if (target == null) return;
            var frame = Volatile.Read(ref projected);
            if (frame != null && (now >= frame.Until || !ReferenceEquals(frame.Window, target) ||
                !intake.CanPresent(frame.Message, now)))
            {
                Volatile.Write(ref projected, null);
                frame = null;
            }
            if (frame == null)
            {
                var messages = intake.Drain(now, 1);
                if (messages.Count > 0)
                {
                    var message = messages[0];
                    if (message.Target.SceneId == target.Scene && message.Target.ViewerId == target.Actor.Person.ViewerId &&
                        intake.CanPresent(message, now))
                    {
                        frame = new Projection(target, message, now);
                        Volatile.Write(ref projected, frame);
                    }
                }
            }
            else Interlocked.Exchange(ref frame.Validated, now);
        }
    }
}
