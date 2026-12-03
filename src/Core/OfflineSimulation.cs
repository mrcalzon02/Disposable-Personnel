using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;

namespace DisposablePersonnel.Core
{
    public enum SimulatedAction
    {
        Medical, Ammunition, Food, Equipment, HostileReinforcement,
        Quasimorphosis, AlliedSupport, Bounty
    }

    public sealed class SimulationRule
    {
        public SimulatedAction Action { get; }
        public bool Enabled { get; }
        public int BasisPoints { get; }
        public SimulationRule(SimulatedAction action, bool enabled, int basisPoints)
        {
            if (!Enum.IsDefined(typeof(SimulatedAction), action)) throw new ArgumentOutOfRangeException(nameof(action));
            if (basisPoints < 0 || basisPoints > 10000) throw new ArgumentOutOfRangeException(nameof(basisPoints));
            Action = action; Enabled = enabled; BasisPoints = basisPoints;
        }
    }

    public sealed class SimulationSettings
    {
        public bool Enabled { get; }
        public int TurnInterval { get; }
        public IReadOnlyList<SimulationRule> Rules { get; }
        public int NoEventBasisPoints { get; }
        public SimulationSettings(bool enabled, int turnInterval, IEnumerable<SimulationRule> rules)
        {
            if (turnInterval < 1) throw new ArgumentOutOfRangeException(nameof(turnInterval));
            if (rules == null) throw new ArgumentNullException(nameof(rules));
            var list = new List<SimulationRule>();
            var seen = new HashSet<SimulatedAction>();
            int sum = 0;
            foreach (var rule in rules)
            {
                if (rule == null || !seen.Add(rule.Action)) throw new ArgumentException("Invalid or duplicate rule.", nameof(rules));
                if (rule.Enabled) sum += rule.BasisPoints;
                list.Add(rule);
            }
            if (sum > 10000) throw new ArgumentException("Enabled probabilities exceed 100%.", nameof(rules));
            list.Sort((a,b) => a.Action.CompareTo(b.Action));
            Enabled = enabled; TurnInterval = turnInterval;
            Rules = new ReadOnlyCollection<SimulationRule>(list);
            NoEventBasisPoints = 10000 - sum;
        }

        public static SimulationSettings Default() => new SimulationSettings(false, 10, new[] {
            new SimulationRule(SimulatedAction.Medical, true, 500),
            new SimulationRule(SimulatedAction.Ammunition, true, 500),
            new SimulationRule(SimulatedAction.Food, true, 300),
            new SimulationRule(SimulatedAction.Equipment, true, 200),
            new SimulationRule(SimulatedAction.HostileReinforcement, true, 400),
            new SimulationRule(SimulatedAction.Quasimorphosis, true, 300),
            new SimulationRule(SimulatedAction.AlliedSupport, true, 200),
            new SimulationRule(SimulatedAction.Bounty, true, 200)
        });
    }

    public sealed class SimulatedIntent
    {
        public const string Source = "OfflineSimulation";
        public string SaveLineageId { get; }
        public string MissionId { get; }
        public string ReceiptId { get; }
        public int Turn { get; }
        public SimulatedAction Action { get; }
        internal SimulatedIntent(string save, string mission, int turn, SimulatedAction action)
        {
            SaveLineageId = save; MissionId = mission; Turn = turn; Action = action;
            // Scoped by save + mission in the durable inbox; never a provider receipt.
            ReceiptId = "offline-check:" + turn.ToString(CultureInfo.InvariantCulture);
        }
    }

    public enum SimulationDecision { Inactive, Unsafe, NotDue, AlreadyChecked, NoEvent, NotPermitted, Selected }

    public sealed class SimulationCheck
    {
        public SimulationDecision Decision { get; }
        public SimulatedIntent Intent { get; }
        internal SimulationCheck(SimulationDecision decision, SimulatedIntent intent = null)
        { Decision = decision; Intent = intent; }
    }

    // Single-owner in-memory scheduler; actual coordinator must durably commit the
    // checked boundary and intent/no-event together BEFORE dispatch. Never mutates game.
    public sealed class OfflineSimulation
    {
        private readonly SimulationSettings settings;
        public string SaveLineageId { get; }
        public string MissionId { get; }
        public int LastCheckedTurn { get; private set; }
        public OfflineSimulation(string saveLineageId, string missionId, SimulationSettings settings, int lastCheckedTurn = 0)
        {
            SaveLineageId = Guard.Id(saveLineageId, nameof(saveLineageId));
            MissionId = Guard.Id(missionId, nameof(missionId));
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            if (lastCheckedTurn < 0) throw new ArgumentOutOfRangeException(nameof(lastCheckedTurn));
            LastCheckedTurn = lastCheckedTurn;
        }

        public SimulationCheck Evaluate(int turn, bool twitchEnabled, bool safeActiveMissionBoundary,
            Random random, Func<SimulatedAction,bool> permitted)
        {
            if (turn < 0) throw new ArgumentOutOfRangeException(nameof(turn));
            if (!settings.Enabled || twitchEnabled) return new SimulationCheck(SimulationDecision.Inactive);
            if (!safeActiveMissionBoundary) return new SimulationCheck(SimulationDecision.Unsafe);
            if (turn == 0 || turn % settings.TurnInterval != 0) return new SimulationCheck(SimulationDecision.NotDue);
            if (turn <= LastCheckedTurn) return new SimulationCheck(SimulationDecision.AlreadyChecked);
            if (random == null) throw new ArgumentNullException(nameof(random));
            if (permitted == null) throw new ArgumentNullException(nameof(permitted));
            LastCheckedTurn = turn;
            int roll = random.Next(10000);
            foreach (var rule in settings.Rules)
            {
                if (!rule.Enabled) continue;
                if (roll < rule.BasisPoints)
                    return permitted(rule.Action)
                        ? new SimulationCheck(SimulationDecision.Selected, new SimulatedIntent(SaveLineageId, MissionId, turn, rule.Action))
                        : new SimulationCheck(SimulationDecision.NotPermitted);
                roll -= rule.BasisPoints;
            }
            return new SimulationCheck(SimulationDecision.NoEvent);
        }
    }
}
