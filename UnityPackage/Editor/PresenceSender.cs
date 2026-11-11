using CoSync.Protocol;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoSync.Editor
{
    /// <summary>Streams this Editor's active scene and Scene view camera to the server (max 10 Hz, only on change).</summary>
    [InitializeOnLoad]
    internal static class PresenceSender
    {
        const double SendInterval = 0.1;

        /// <summary>GUID of the active scene asset, or "" for an unsaved scene. Others only see you in saved scenes.</summary>
        public static string CurrentSceneGuid { get; private set; } = "";

        static double nextSend;
        static string sentSceneGuid;
        static bool poseDirty = true;
        static Vector3 sentPosition;
        static Quaternion sentRotation;
        static float sentSize;
        static bool sentOrthographic;

        static PresenceSender()
        {
            EditorApplication.update += Update;
        }

        /// <summary>Called after (re)connecting so the server learns our scene and pose straight away.</summary>
        public static void ResendAll()
        {
            sentSceneGuid = null;
            poseDirty = true;
            nextSend = 0;
        }

        static void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextSend) return;
            nextSend = now + SendInterval;

            var scene = SceneManager.GetActiveScene();
            var guid = string.IsNullOrEmpty(scene.path) ? "" : AssetDatabase.AssetPathToGUID(scene.path);
            if (guid != CurrentSceneGuid)
            {
                CurrentSceneGuid = guid;
                CoSyncClient.NotifyChanged(); // "same scene" affects Jump/Follow in the window
            }

            if (CoSyncClient.State != ConnectionState.Connected) return;

            if (CurrentSceneGuid != sentSceneGuid)
            {
                sentSceneGuid = CurrentSceneGuid;
                CoSyncClient.Send(new UserStatus
                {
                    SceneGuid = CurrentSceneGuid,
                    SceneName = string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name,
                });
            }

            var view = SceneView.lastActiveSceneView;
            if (view == null || view.camera == null) return;
            var cam = view.camera.transform;

            bool moved = poseDirty
                || (cam.position - sentPosition).sqrMagnitude > 1e-6f
                || Quaternion.Angle(cam.rotation, sentRotation) > 0.05f
                || Mathf.Abs(view.size - sentSize) > 1e-4f
                || view.orthographic != sentOrthographic;
            if (!moved) return;

            poseDirty = false;
            sentPosition = cam.position;
            sentRotation = cam.rotation;
            sentSize = view.size;
            sentOrthographic = view.orthographic;

            var pivot = view.pivot;
            CoSyncClient.Send(new Presence
            {
                CameraPosition = new Vec3(sentPosition.x, sentPosition.y, sentPosition.z),
                CameraRotation = new Quat(sentRotation.x, sentRotation.y, sentRotation.z, sentRotation.w),
                Pivot = new Vec3(pivot.x, pivot.y, pivot.z),
                Size = sentSize,
                Orthographic = sentOrthographic,
            });
        }
    }
}
