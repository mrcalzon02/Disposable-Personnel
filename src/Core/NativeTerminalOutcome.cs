using System;

namespace DisposablePersonnel.Core
{
    // Use only final native dispatch enum labels confirmed by a successful
    // terminal processor call. In particular an initial death is not a result.
    public static class NativeTerminalOutcome
    {
        public static MissionResult Classify(string reason, string deathReason, bool dead, int? verifiedTurns)
        {
            if (reason != "MissionFinished" && reason != "PlayerDead") return null;
            if (string.IsNullOrEmpty(deathReason) || deathReason == "Unknown" || verifiedTurns < 0) return null;
            if (deathReason == "AbortMission")
                return new MissionResult(MissionOutcome.Abandoned, null, verifiedTurns);
            if (reason == "MissionFinished" && !dead && deathReason == "None")
                return new MissionResult(MissionOutcome.Extracted, null, verifiedTurns);
            if (dead && deathReason != "None")
                return new MissionResult(MissionOutcome.Died, null, verifiedTurns);
            return null;
        }
    }
}
