using UnityEngine;

namespace CoSync
{
    /// <summary>
    /// Stable cross-machine id for a GameObject created while CoSync is live. Objects that already existed in a saved
    /// scene don't need one (their ids derive from the scene file), so this only appears on live-created objects.
    /// Hidden in the Inspector; inert at runtime.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("")]
    public sealed class SyncIdentity : MonoBehaviour
    {
        [SerializeField] string guid = "";

        public string Guid
        {
            get => guid;
            set => guid = value;
        }
    }
}
