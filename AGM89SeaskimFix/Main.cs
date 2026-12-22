using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace AGM89SeaskimFix
{
    [ItemId("deconfined.agm89seaskimfix")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[AGM89SeaskimFix] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[AGM89SeaskimFix] " + message);
        }

        public void Awake()
        {
            Instance = this;
            Log("Awake - AGM-89 Seaskim Evasive terminal guidance fix active.");
        }

        public override void UnLoad()
        {
            if (!ReferenceEquals(Instance, this))
                return;

            Instance = null;
            AGM89SeaskimLogic.Cleanup();
            Log("Unloading AGM89SeaskimFix.");
        }
    }
}
