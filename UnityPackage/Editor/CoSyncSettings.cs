using System;
using System.IO;
using UnityEngine;

namespace CoSync.Editor
{
    /// <summary>
    /// Per-project, per-machine settings in UserSettings/CoSync.json (never shared or synced),
    /// so two copies of a project on one PC can sign in as different users.
    /// </summary>
    [Serializable]
    internal sealed class CoSyncSettings
    {
        const string FilePath = "UserSettings/CoSync.json";

        public string serverUrl = "wss://127.0.0.1:27460/ws";
        /// <summary>SHA-256 of a self-hosted server's certificate. Empty means only certificate-authority-signed servers are trusted.</summary>
        public string serverFingerprint = "";
        public string token = "";
        public Color color = new Color(0.26f, 0.39f, 0.85f);
        public bool autoConnect;

        static CoSyncSettings instance;

        public static CoSyncSettings Instance => instance ??= Load();

        static CoSyncSettings Load()
        {
            try
            {
                if (File.Exists(FilePath)) return JsonUtility.FromJson<CoSyncSettings>(File.ReadAllText(FilePath)) ?? new CoSyncSettings();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"CoSync: could not read {FilePath}: {e.Message}");
            }
            return new CoSyncSettings();
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, JsonUtility.ToJson(this, true));
        }
    }

    internal static class ColorUtil
    {
        public static uint ToRgb(Color c)
        {
            var c32 = (Color32)c;
            return ((uint)c32.r << 16) | ((uint)c32.g << 8) | c32.b;
        }

        public static Color FromRgb(uint rgb) =>
            new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);

        public static Color ReadableTextOn(Color background) =>
            background.r * 0.299f + background.g * 0.587f + background.b * 0.114f > 0.6f ? Color.black : Color.white;
    }
}
