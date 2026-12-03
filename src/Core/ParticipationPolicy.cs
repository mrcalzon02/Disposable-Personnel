namespace DisposablePersonnel.Core
{
    public enum ParticipationMode { Automatic, CrewOnly, Retired }

    // Selection policy only: native capabilities, actual clone/bot role,
    // moderation, save context and authoritative current restrictions must also
    // be checked before a name is bound. Enemy naming never spawns enemies.
    public static class ParticipationPolicy
    {
        public static ParticipationMode ModeOf(PersonnelEntry person)
        {
            if(person==null)return ParticipationMode.Automatic;
            if(!person.Eligible)return ParticipationMode.Retired;
            return person.TacticalAllowed?ParticipationMode.Automatic:ParticipationMode.CrewOnly;
        }

        public static bool CanAppearAboard(PersonnelEntry person) =>
            person!=null&&person.Eligible;

        public static bool CanNameCombatant(PersonnelEntry person) =>
            person!=null&&person.Eligible&&person.TacticalAllowed;

        public static bool CanNameEnemy(PersonnelEntry person,bool enemyNamingEnabled) =>
            enemyNamingEnabled&&CanNameCombatant(person);
    }
}
