using APIShared.GameModes;

namespace ExtendedData
{
    internal static partial class ExtendedDataLaunchOriginApi
    {
        internal static void RegisterModeProvider() =>
            CustomizedLaunchOrigins.Register(TrailIntegration.Owner, CaptureModeOrigin);

        private static CustomizedLaunchOrigin CaptureModeOrigin()
        {
            lock (Sync)
                return new CustomizedLaunchOrigin((CustomizedLaunchOriginKind)origin,
                    trailType, trailId, missionId, restoredFromSave, launchPending,
                    supportsBuiltInOrigins: true);
        }
    }
}
