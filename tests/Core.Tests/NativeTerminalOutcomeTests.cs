using System;
using System.IO;
using DisposablePersonnel.Core;
using DisposablePersonnel.Persistence;

internal static class NativeTerminalOutcomeTests
{
    internal static void Run()
    {
        foreach (string reason in new[] { "FinishReached", "MoveNextLocation", "LoadLastSave",
            "ExitToMainMenu", "LeaveStation", "GameOver", "RegenerateDungeon", "Unknown", null })
            Check(NativeTerminalOutcome.Classify(reason, "AbortMission", true, 4) == null &&
                NativeTerminalOutcome.Classify(reason, "None", false, 4) == null,
                "Nonterminal dispatch created a receipt: " + reason);
        Check(NativeTerminalOutcome.Classify("MissionFinished", "None", false, 42)?.Outcome == MissionOutcome.Extracted,
            "Living extraction not recognized.");
        Check(NativeTerminalOutcome.Classify("MissionFinished", "VictoryDeath", true, 43)?.Outcome == MissionOutcome.Died &&
            NativeTerminalOutcome.Classify("PlayerDead", "Damage", true, 44)?.Outcome == MissionOutcome.Died,
            "Dead clone or victory death was counted as extraction.");
        Check(NativeTerminalOutcome.Classify("MissionFinished", "AbortMission", true, 45)?.Outcome == MissionOutcome.Abandoned &&
            NativeTerminalOutcome.Classify("PlayerDead", "AbortMission", false, 45)?.Outcome == MissionOutcome.Abandoned,
            "Explicit abort was not distinguished from death.");
        Check(NativeTerminalOutcome.Classify("MissionFinished", "None", true, 1) == null &&
            NativeTerminalOutcome.Classify("PlayerDead", "Damage", false, 1) == null &&
            NativeTerminalOutcome.Classify("MissionFinished", "Damage", false, 1) == null &&
            NativeTerminalOutcome.Classify("PlayerDead", "Unknown", true, 1) == null &&
            NativeTerminalOutcome.Classify("MissionFinished", null, false, 1) == null &&
            NativeTerminalOutcome.Classify("MissionFinished", "None", false, -1) == null,
            "Contradictory or unknown native terminal evidence was accepted.");
        var result = NativeTerminalOutcome.Classify("MissionFinished", "None", false, 42);
        Check(result.ConfirmedKills == null && result.SurvivalTurns == 42, "Unknown metrics became zero or turns were lost.");

        string root = Directory.CreateTempSubdirectory("dp-terminal-exact-").FullName;
        try
        {
            const string role = "clone.fixture", channel = "fixture";
            var catalog = new ServiceRoleCatalog(new[] { new ServiceRole(ServiceRole.CrewId, "Crew", ServiceBranch.Crew, true, true, false),
                new ServiceRole(role, "Clone", ServiceBranch.Clone, true, false, true) });
            var a = PersonnelDatabaseFiles.InApplicationData(root, channel, "a");
            var b = PersonnelDatabaseFiles.InApplicationData(root, channel, "b");
            var key = new DeploymentKey("lineage", "raid");
            DeploymentRecord captured;
            using (var store = a.OpenOperations())
            {
                Check(store.RecordAssignment(key, new PersonnelEntry(channel, "viewer-a", "A", true, role, tacticalAllowed: true), catalog, role)
                    == MutationResult.Applied, "Fixture assignment A.");
                captured = store.FindDeployment(key);
            }
            using (var store = b.OpenOperations())
                Check(store.RecordAssignment(key, new PersonnelEntry(channel, "viewer-b", "B", true, role, tacticalAllowed: true), catalog, role)
                    == MutationResult.Applied, "Fixture assignment B.");
            var foreign = new MissionResultService(b);
            Check(foreign.RecordAssignmentAsync(captured, result).GetAwaiter().GetResult() == MutationResult.Rejected,
                "A different viewer's receipt was finalized in another profile.");
            var own = new MissionResultService(a);
            Check(own.RecordAssignmentAsync(captured, result).GetAwaiter().GetResult() == MutationResult.Applied &&
                own.RecordAssignmentAsync(captured, result).GetAwaiter().GetResult() == MutationResult.Duplicate &&
                own.RecordAssignmentAsync(captured, new MissionResult(MissionOutcome.Died, null, 42)).GetAwaiter().GetResult() == MutationResult.Conflict,
                "Exact receipt commit, replay or conflict handling failed.");
            var career = own.ReadCareerAsync("viewer-a").GetAwaiter().GetResult();
            Check(career.Finalized == 1 && career.Extracted == 1 && career.LongestKnownTurns == 42 &&
                career.DeploymentsWithKnownKills == 0, "HR did not project the verified terminal receipt once.");
            Check(foreign.ReadCareerAsync("viewer-b").GetAwaiter().GetResult().Finalized == 0,
                "Foreign assignment was changed.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
