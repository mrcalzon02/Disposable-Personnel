using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DisposablePersonnel.Core
{
    public enum AmbienceContext { Deck, Mission }

    public sealed class AmbienceLine
    {
        public AmbienceContext? Context { get; }
        public ServiceBranch? Branch { get; }
        public string Text { get; }
        internal AmbienceLine(AmbienceContext? context, ServiceBranch? branch, string text)
        { Context = context; Branch = branch; Text = text; }
    }

    // Local plain text, never commands or provider payloads.
    public sealed class AmbienceCatalog
    {
        public const int MaximumCharacters = 131072;
        public const int MaximumLines = 2048;
        public const int MaximumEntries = 512;
        public const int MaximumTextLength = 120;
        public IReadOnlyList<AmbienceLine> Lines { get; }
        public IReadOnlyList<int> InvalidLines { get; }
        private AmbienceCatalog(List<AmbienceLine> lines, List<int> invalid)
        { Lines = lines.AsReadOnly(); InvalidLines = invalid.AsReadOnly(); }

        public static AmbienceCatalog Parse(string content)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            if (content.Length > MaximumCharacters) throw new ArgumentException("Dialogue file exceeds size limit.");
            var result = new List<AmbienceLine>();
            var invalid = new List<int>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int number = 0;
            using (var reader = new StringReader(content))
            {
                string raw;
                while ((raw = reader.ReadLine()) != null)
                {
                    if (++number > MaximumLines) throw new ArgumentException("Dialogue file exceeds line limit.");
                    if (number == 1 && raw.Length > 0 && raw[0] == '\uFEFF') raw = raw.Substring(1);
                    if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart().StartsWith("#",StringComparison.Ordinal)) continue;
                    var parts = raw.Split(new[] {'|'},3);
                    if (parts.Length != 3) { invalid.Add(number); continue; }
                    AmbienceContext? context;
                    ServiceBranch? branch;
                    switch (parts[0].Trim().ToLowerInvariant())
                    {
                        case "any": context = null; break;
                        case "deck": context = AmbienceContext.Deck; break;
                        case "mission": context = AmbienceContext.Mission; break;
                        default: invalid.Add(number); continue;
                    }
                    switch (parts[1].Trim().ToLowerInvariant())
                    {
                        case "any": branch = null; break;
                        case "crew": branch = ServiceBranch.Crew; break;
                        case "clone": branch = ServiceBranch.Clone; break;
                        case "bot": branch = ServiceBranch.Bot; break;
                        default: invalid.Add(number); continue;
                    }
                    string line;
                    try { line = parts[2].Trim().Normalize(NormalizationForm.FormC); }
                    catch (ArgumentException) { invalid.Add(number); continue; }
                    if (!ValidText(line)) { invalid.Add(number); continue; }
                    string key = (context.HasValue ? context.Value.ToString() : "any") + "|" +
                        (branch.HasValue ? branch.Value.ToString() : "any") + "|" + line;
                    if (!seen.Add(key)) continue;
                    if (result.Count >= MaximumEntries) throw new ArgumentException("Dialogue file exceeds entry limit.");
                    result.Add(new AmbienceLine(context,branch,line));
                }
            }
            return new AmbienceCatalog(result,invalid);
        }

        private static bool ValidText(string value)
        {
            if (value.Length == 0 || value.Length > MaximumTextLength || value[0] == '!' || value[0] == '/' ||
                value.IndexOf("://",StringComparison.Ordinal) >= 0 || value.IndexOf("www.",StringComparison.OrdinalIgnoreCase) >= 0) return false;
            foreach (char c in value)
            {
                var kind = char.GetUnicodeCategory(c);
                if (char.IsControl(c) || kind == UnicodeCategory.Format || kind == UnicodeCategory.LineSeparator ||
                    kind == UnicodeCategory.ParagraphSeparator || c == '<' || c == '>' || c == '[' || c == ']') return false;
            }
            return true;
        }

        public IReadOnlyList<AmbienceLine> Matching(AmbienceContext context, ServiceBranch branch)
        {
            if (!Enum.IsDefined(typeof(AmbienceContext),context) || !Enum.IsDefined(typeof(ServiceBranch),branch))
                throw new ArgumentOutOfRangeException();
            var list = new List<AmbienceLine>();
            if (context == AmbienceContext.Mission && branch == ServiceBranch.Crew) return list.AsReadOnly();
            foreach (var line in Lines)
                if ((!line.Context.HasValue || line.Context.Value == context) &&
                    (!line.Branch.HasValue || line.Branch.Value == branch)) list.Add(line);
            return list.AsReadOnly();
        }

        public static AmbienceCatalog Default() => Parse(@"# Default Ambience Dialog
# Location | service branch | dialogue
# Use deck, mission or any; crew, clone, bot or any.
deck|crew|Has anyone seen the quartermaster?
deck|crew|Another shift aboard the Magnum.
deck|crew|The coffee is running dangerously low.
deck|crew|I have filed the appropriate paperwork.
deck|crew|Someone left the maintenance hatch open again.
deck|crew|Requisition forms are in the usual place.
deck|clone|How many deployments does this contract cover?
deck|clone|Equipment inspection is overdue.
deck|clone|I hope the ammunition requisition was approved.
deck|clone|I think I will stay near the elevator.
deck|bot|Diagnostic cycle complete.
deck|bot|Maintenance interval approaching.
deck|bot|Awaiting authorized assignment.
deck|bot|Standby mode nominal.
mission|clone|Checking equipment.
mission|clone|I hope the extraction coordinates are correct.
mission|clone|Corporate assets remain accounted for.
mission|clone|Another entry in the service record.
mission|bot|Systems nominal.
mission|bot|Operational status confirmed.
mission|bot|Awaiting instructions.
mission|bot|Signal integrity within tolerance.
");
    }

    public sealed class AmbienceSettings
    {
        public bool Enabled { get; }
        public bool OnDeck { get; }
        public bool InMission { get; }
        public int IntervalMs { get; }
        public int ChanceBasisPoints { get; }
        public int SpeakerCooldownMs { get; }
        public int LifetimeMs { get; }
        public AmbienceSettings(bool enabled, bool onDeck, bool inMission, int intervalMs,
            int chanceBasisPoints, int speakerCooldownMs, int lifetimeMs)
        {
            if (intervalMs < 1000 || intervalMs > 3600000) throw new ArgumentOutOfRangeException(nameof(intervalMs));
            if (chanceBasisPoints < 0 || chanceBasisPoints > 10000) throw new ArgumentOutOfRangeException(nameof(chanceBasisPoints));
            if (speakerCooldownMs < 1000 || speakerCooldownMs > 3600000) throw new ArgumentOutOfRangeException(nameof(speakerCooldownMs));
            if (lifetimeMs < 500 || lifetimeMs > 15000 || lifetimeMs > speakerCooldownMs)
                throw new ArgumentOutOfRangeException(nameof(lifetimeMs));
            Enabled = enabled; OnDeck = onDeck; InMission = inMission; IntervalMs = intervalMs;
            ChanceBasisPoints = chanceBasisPoints; SpeakerCooldownMs = speakerCooldownMs; LifetimeMs = lifetimeMs;
        }
        // Quiet opt-in preset, shared scene-wide roll.
        public static AmbienceSettings Default() => new AmbienceSettings(false,true,true,12000,3500,30000,4000);
    }

    // Native adapter supplies verified actor identity and actual representation.
    public sealed class AmbienceActor
    {
        public string ActorId { get; }
        public PersonnelEntry Person { get; }
        public ServiceBranch ActualBranch { get; }
        public bool Visible { get; }
        public AmbienceActor(string actorId, PersonnelEntry person, ServiceBranch actualBranch, bool visible)
        {
            ActorId = Guard.Id(actorId,nameof(actorId));
            Person = person ?? throw new ArgumentNullException(nameof(person));
            if (!Enum.IsDefined(typeof(ServiceBranch),actualBranch)) throw new ArgumentOutOfRangeException(nameof(actualBranch));
            ActualBranch = actualBranch; Visible = visible;
        }
    }

    // Synthetic chat-shaped presentation envelope; never a provider event.
    public sealed class AmbienceMessage
    {
        public const string Source = "DefaultAmbienceDialog";
        public string ChannelId { get; }
        public string SceneId { get; }
        public string ActorId { get; }
        public string PersonnelId { get; }
        public ServiceBranch Branch { get; }
        public string MessageId { get; }
        public string Text { get; }
        public long ExpiresAtMs { get; }
        internal AmbienceMessage(string channelId,string sceneId,AmbienceActor actor,string text,long now,int lifetime)
        {
            ChannelId = channelId; SceneId = sceneId; ActorId = actor.ActorId;
            PersonnelId = actor.Person.ViewerId; Branch = actor.ActualBranch; Text = text;
            MessageId = "ambience:" + now.ToString(CultureInfo.InvariantCulture);
            ExpiresAtMs = checked(now + lifetime);
        }

        // Recheck bindings before rendering or while a bubble remains visible.
        public bool CanPresent(string channelId,string sceneId,long nowMs,bool twitchEnabled,
            bool safePresentation,AmbienceActor actor)
        {
            return !twitchEnabled && safePresentation && nowMs >= 0 && nowMs < ExpiresAtMs &&
                ChannelId == channelId && SceneId == sceneId && actor != null && actor.Visible &&
                actor.Person.Eligible && actor.Person.Source == PersonnelSource.Offline &&
                actor.Person.ChannelId == ChannelId && actor.Person.ViewerId == PersonnelId &&
                actor.ActorId == ActorId && actor.ActualBranch == Branch;
        }
    }

    public enum AmbienceDecision { Inactive, Unsafe, NotDue, NoEvent, NoSpeaker, InvalidSnapshot, Selected }

    public sealed class AmbienceCheck
    {
        public AmbienceDecision Decision { get; }
        public AmbienceMessage Message { get; }
        internal AmbienceCheck(AmbienceDecision decision,AmbienceMessage message = null)
        { Decision = decision; Message = message; }
    }

    // Single-scene, single-owner pure reference model. Caller supplies monotonic
    // unpaused scene time, verified actor snapshot and presentation safety.
    // No full-roster scans, game mutation, outgoing chat or engagement accounting.
    public sealed class DefaultAmbienceDialog
    {
        public const int MaximumActors = 50;
        private readonly AmbienceSettings settings;
        private readonly Dictionary<ServiceBranch,IReadOnlyList<AmbienceLine>> matching =
            new Dictionary<ServiceBranch,IReadOnlyList<AmbienceLine>>();
        private readonly Dictionary<string,long> lastSpoken = new Dictionary<string,long>(StringComparer.Ordinal);
        private long lastCheck, activeUntil;
        public string ChannelId { get; }
        public string SceneId { get; }
        public AmbienceContext Context { get; }
        public DefaultAmbienceDialog(string channelId,string sceneId,AmbienceContext context,
            AmbienceSettings settings,AmbienceCatalog catalog)
        {
            ChannelId = Guard.Id(channelId,nameof(channelId));
            SceneId = Guard.Id(sceneId,nameof(sceneId));
            if (!Enum.IsDefined(typeof(AmbienceContext),context)) throw new ArgumentOutOfRangeException(nameof(context));
            Context = context;
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            foreach (ServiceBranch branch in Enum.GetValues(typeof(ServiceBranch)))
                matching.Add(branch,catalog.Matching(context,branch));
        }

        public AmbienceCheck Evaluate(long nowMs,bool twitchEnabled,bool safePresentation,
            IReadOnlyList<AmbienceActor> actors,Random random)
        {
            if (nowMs < 0 || nowMs > long.MaxValue-settings.LifetimeMs) throw new ArgumentOutOfRangeException(nameof(nowMs));
            if (!settings.Enabled || twitchEnabled ||
                (Context == AmbienceContext.Deck && !settings.OnDeck) ||
                (Context == AmbienceContext.Mission && !settings.InMission))
                return new AmbienceCheck(AmbienceDecision.Inactive);
            if (!safePresentation) return new AmbienceCheck(AmbienceDecision.Unsafe);
            if (nowMs < lastCheck || nowMs-lastCheck < settings.IntervalMs || nowMs < activeUntil)
                return new AmbienceCheck(AmbienceDecision.NotDue);
            if (actors == null) throw new ArgumentNullException(nameof(actors));
            if (random == null) throw new ArgumentNullException(nameof(random));
            // Advance even on no-event/invalid snapshot; no retries or catch-up burst.
            lastCheck = nowMs;
            if (actors.Count > MaximumActors) return new AmbienceCheck(AmbienceDecision.InvalidSnapshot);
            var actorIds = new HashSet<string>(StringComparer.Ordinal);
            var personnelIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var actor in actors)
                if (actor == null || actor.Person.ChannelId != ChannelId ||
                    !actorIds.Add(actor.ActorId) || !personnelIds.Add(actor.Person.ViewerId))
                    return new AmbienceCheck(AmbienceDecision.InvalidSnapshot);
            // Bound cooldown history by time window and scene-wide rate, not roster size.
            var expired = new List<string>();
            foreach (var previous in lastSpoken)
                if (nowMs-previous.Value >= settings.SpeakerCooldownMs) expired.Add(previous.Key);
            foreach (var id in expired) lastSpoken.Remove(id);
            if (random.Next(10000) >= settings.ChanceBasisPoints) return new AmbienceCheck(AmbienceDecision.NoEvent);
            var candidates = new List<AmbienceActor>();
            foreach (var actor in actors)
            {
                if (!actor.Visible || !actor.Person.Eligible || actor.Person.Source != PersonnelSource.Offline ||
                    lastSpoken.ContainsKey(actor.Person.ViewerId) || matching[actor.ActualBranch].Count == 0) continue;
                candidates.Add(actor);
            }
            if (candidates.Count == 0) return new AmbienceCheck(AmbienceDecision.NoSpeaker);
            var chosen = candidates[random.Next(candidates.Count)];
            var choices = matching[chosen.ActualBranch];
            var message = new AmbienceMessage(ChannelId,SceneId,chosen,choices[random.Next(choices.Count)].Text,nowMs,settings.LifetimeMs);
            lastSpoken[chosen.Person.ViewerId] = nowMs;
            activeUntil = message.ExpiresAtMs;
            return new AmbienceCheck(AmbienceDecision.Selected,message);
        }
    }
}
