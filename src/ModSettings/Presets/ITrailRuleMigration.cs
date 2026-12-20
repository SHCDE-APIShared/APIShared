namespace APIShared.ModSettings
{
    /// <summary>Optional converter for retired setting names in Map and Trail authoring rules.</summary>
    public interface ITrailRuleMigration
    {
        /// <summary>Update a detached entry before applying the mission. Preserve unrelated names.
        /// Called on the game thread. Do not mutate live settings. Conversion must be idempotent.</summary>
        void System_MigrateTrailRules(MissionModSettingsEntry entry);
    }
}
