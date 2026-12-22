using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace CustomSoundsFix
{
    [ItemId("deconfined.customsoundsfix")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[CustomSoundsFix] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[CustomSoundsFix] " + message);
        }

        public void Awake()
        {
            CustomSoundsFixLogic.ResetCache();
            Instance = this;
            Log("Awake - CustomSounds Betty/RWR Multiplayer & lockBlip fix active.");
        }

        public override void UnLoad()
        {
            if (!ReferenceEquals(Instance, this))
                return;

            Log("Unloading CustomSoundsFix.");
            CustomSoundsFixLogic.ResetCache();
            Instance = null;
        }
    }
}
