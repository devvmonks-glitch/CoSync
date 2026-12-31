using UnityEditor;
using UnityEngine;
#if UNITY_6000_5_OR_NEWER
using ObjectId = UnityEngine.EntityId;
#else
using ObjectId = System.Int32;
#endif

namespace CoSync.Editor
{
    /// <summary>
    /// Unity 6.5 replaced integer instance IDs with EntityId. Files that need the type alias it to ObjectId the same
    /// way, and everything version-specific about reading or resolving one is here.
    /// </summary>
    internal static class ObjectIds
    {
#if UNITY_6000_5_OR_NEWER
        public static ObjectId Id(this Object o) => o.GetEntityId();
        public static Object Find(ObjectId id) => EditorUtility.EntityIdToObject(id);

        public static ObjectId Id(this in ChangeGameObjectOrComponentPropertiesEventArgs e) => e.entityId;
        public static ObjectId Id(this in CreateGameObjectHierarchyEventArgs e) => e.entityId;
        public static ObjectId Id(this in ChangeGameObjectStructureHierarchyEventArgs e) => e.entityId;
        public static ObjectId Id(this in ChangeGameObjectStructureEventArgs e) => e.entityId;
        public static ObjectId Id(this in ChangeGameObjectParentEventArgs e) => e.entityId;
        public static ObjectId Id(this in ChangeChildrenOrderEventArgs e) => e.entityId;
        public static ObjectId Id(this in DestroyGameObjectHierarchyEventArgs e) => e.entityId;
#else
        public static ObjectId Id(this Object o) => o.GetInstanceID();
        public static Object Find(ObjectId id) => EditorUtility.InstanceIDToObject(id);

        public static ObjectId Id(this in ChangeGameObjectOrComponentPropertiesEventArgs e) => e.instanceId;
        public static ObjectId Id(this in CreateGameObjectHierarchyEventArgs e) => e.instanceId;
        public static ObjectId Id(this in ChangeGameObjectStructureHierarchyEventArgs e) => e.instanceId;
        public static ObjectId Id(this in ChangeGameObjectStructureEventArgs e) => e.instanceId;
        public static ObjectId Id(this in ChangeGameObjectParentEventArgs e) => e.instanceId;
        public static ObjectId Id(this in ChangeChildrenOrderEventArgs e) => e.instanceId;
        public static ObjectId Id(this in DestroyGameObjectHierarchyEventArgs e) => e.instanceId;
#endif
    }
}
