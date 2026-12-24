using System;
using BepInEx.Logging;

namespace APIShared.Presentation
{
    /// <summary>One unit body picture the game has just drawn.</summary>
    public readonly struct UnitPicture
    {
        internal UnitPicture(int unitId, int file, int image) { UnitId = unitId; File = file; Image = image; }
        /// <summary>The unit's one-based game ID. The renderer belonged to it when it was last drawn; resolve it with
        /// <see cref="APIShared.Units.UnitAccess"/> and test what you read.</summary>
        public int UnitId { get; }
        /// <summary>The sprite file (GM number) the game used.</summary>
        public int File { get; }
        /// <summary>The one-based image the game chose, already turned with the camera.</summary>
        public int Image { get; }
    }

    /// <summary>Chooses the own picture for a drawn unit.</summary>
    /// <param name="picture">What the game drew.</param>
    /// <returns>The frame number in the atlas of this sprite file, or 0 or less to keep the game's picture.</returns>
    public delegate int UnitPictureSelector(in UnitPicture picture);

    /// <summary>Draws own pictures for units while a mod-defined state applies, for example climbing or kneeling.</summary>
    /// <remarks>Unlike <see cref="LordGraphicVariants"/>, which replaces fixed images, a selector decides for every
    /// drawn unit. Position, team colour, transparency and sunken feet stay the game's. The game draws a unit again only
    /// when its image changes, so a state that begins or ends without a new image shows up with the next one.
    /// Presentation is local: a selector must not change the simulation.</remarks>
    public static class UnitPictures
    {
        /// <summary>Paint order: before <see cref="LordGraphicVariants"/>, whose pictures ignore the state.</summary>
        public const int PaintOrder = 50;

        /// <summary>Loads an atlas folder and draws from it whatever the selector chooses, for the rest of the process.</summary>
        /// <remarks>Unity main thread, once the Script Extender is ready. The folder holds one folder per graphics group,
        /// named like the game's <c>body_*</c> group, with <c>atlas.png</c>, the team-colour mask <c>atlas_m.png</c>
        /// of the same size and <c>atlas.json</c>. Either picture may be a block-compressed <c>.dds</c> instead. Frames
        /// are named <c>&lt;group&gt;-&lt;number&gt;</c> with numbers of your own choice from 1. A group that cannot be
        /// loaded is skipped and logged. The selector runs on the painting thread for every new unit image of the loaded
        /// groups, so keep it short; if it throws, the game's picture stays. Among several registrations the first one
        /// that chooses a frame wins, in the order of their registration.</remarks>
        /// <param name="ownerGuid">Your stable mod GUID.</param>
        /// <param name="registrationId">A stable ID, unique within your mod.</param>
        /// <param name="folder">The folder with the group folders.</param>
        /// <param name="selector">Chooses the picture.</param>
        /// <param name="reason">Empty on success; otherwise why nothing was registered.</param>
        /// <returns>True when at least one group is drawn.</returns>
        public static bool TryRegisterFolder(string ownerGuid, string registrationId, string folder,
            UnitPictureSelector selector, out string reason) =>
            UnitPictureService.Instance.TryRegisterFolder(ownerGuid, registrationId, folder, selector, out reason);

        internal static void Initialize(ManualLogSource log) => UnitPictureService.Log = log;
    }
}
