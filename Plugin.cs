using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace TLDMediaExt
{
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency("tldrevamp.core", BepInDependency.DependencyFlags.SoftDependency)]
    // the standalone TV Browser loads first, so the embedded one sees it and stays off
    [BepInDependency("tldrevamp.tvbrowser", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "tldmedia.ext";
        public const string Name = "TLD Media & TV Browser";
        public const string Version = "2.1.0";

        internal static Plugin Instance;
        internal static ManualLogSource Log;
        internal static Harmony HarmonyInstance;
        internal static MediaRunner Runner;

        // TV Browser Audio, Adblock & Media Sync settings
        internal static ConfigEntry<bool> TvAudioEnabled;
        internal static ConfigEntry<bool> TvAutoplayEnabled;
        internal static ConfigEntry<bool> TvAdblockEnabled;
        internal static ConfigEntry<bool> TvMediaSyncEnabled;
        internal static ConfigEntry<float> TvMasterVolume;
        internal static ConfigEntry<float> TvMaxAudioDistance;

        // In-Game Radio settings
        internal static ConfigEntry<KeyCode> RadioOpenKey;
        internal static ConfigEntry<float> RadioUseRange;
        internal static ConfigEntry<float> RadioMasterVolume;

        // Spotify OAuth PKCE settings
        internal static ConfigEntry<string> SpotifyClientId;
        internal static ConfigEntry<int> SpotifyRedirectPort;

        internal static string DataDir => Path.Combine(Paths.ConfigPath, "TLDMediaExt");
        internal static string ToolsDir => Path.Combine(DataDir, "tools");
        internal static string UblockDir => Path.Combine(DataDir, "ublock");
        internal static string CacheDir => Path.Combine(Paths.CachePath, "TLDMediaExt");

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(ToolsDir);
            Directory.CreateDirectory(CacheDir);

            TvAudioEnabled = Config.Bind("TVAudio", "Enabled", true,
                "Enable audio output in TV Browser (removes --mute-audio from CEF and applies spatial distance volume).");
            TvAutoplayEnabled = Config.Bind("TVAudio", "AllowAutoplay", true,
                "Allow videos/audio on TV Browser pages to autoplay without extra user gesture.");
            TvAdblockEnabled = Config.Bind("TVAudio", "AdblockEnabled", true,
                "Load uBlock Origin Lite (MV3) in TV Browser to block YouTube and web ads (auto-downloads if missing).");
            TvMediaSyncEnabled = Config.Bind("TVAudio", "MediaSyncEnabled", true,
                "Synchronize TV video/audio playback position & play/pause state across all players in multiplayer.");
            TvMasterVolume = Config.Bind("TVAudio", "MasterVolume", 0.85f,
                new ConfigDescription("Master volume multiplier for TV Browser sound (0..1).", new AcceptableValueRange<float>(0f, 1f)));
            TvMaxAudioDistance = Config.Bind("TVAudio", "MaxAudioDistance", 22f,
                new ConfigDescription("Distance (metres) at which TV Browser sound fades to silence.", new AcceptableValueRange<float>(4f, 60f)));

            RadioOpenKey = Config.Bind("Radio", "OpenKey", KeyCode.U,
                "Key to open the Radio Media menu (YouTube / Spotify) when looking at an in-game radio.");
            RadioUseRange = Config.Bind("Radio", "UseRange", 4.5f,
                new ConfigDescription("Maximum distance (metres) to open the Radio Media menu.", new AcceptableValueRange<float>(1.5f, 10f)));
            RadioMasterVolume = Config.Bind("Radio", "MasterVolume", 0.9f,
                new ConfigDescription("Master volume multiplier for custom radio playback (multiplied by the radio's physical volume knob).", new AcceptableValueRange<float>(0f, 1.5f)));

            SpotifyClientId = Config.Bind("Spotify", "ClientId", "",
                "Your Spotify Developer App Client ID for OAuth PKCE login (Redirect URI: http://127.0.0.1:8888/callback). Leave blank to still play public Spotify links without login.");
            SpotifyRedirectPort = Config.Bind("Spotify", "RedirectPort", 8888,
                new ConfigDescription("Local loopback port for Spotify OAuth callback.", new AcceptableValueRange<int>(1024, 65535)));

            HarmonyInstance = new Harmony(Guid);
            HarmonyInstance.PatchAll(typeof(Plugin).Assembly);

            MpVolumeSync.Initialize();
            InitEmbeddedTvBrowserSafe();
            TvAudioAddon.Initialize(HarmonyInstance);
            AudioToolsManager.Initialize();
            SpotifyAuthService.Initialize();

            // Spawn dedicated DontDestroyOnLoad runner (TLD destroys BepInEx's manager GameObject on scene load)
            var go = new GameObject("TLDMediaExtRunner")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            DontDestroyOnLoad(go);
            Runner = go.AddComponent<MediaRunner>();
            AudioToolsManager.EnsureUblockInstalled();

            Application.quitting += OnQuitting;

            Log.LogInfo($"{Name} v{Version} loaded. TvBrowser detected: {TvAudioAddon.IsTvBrowserPresent} (nativeAudio={TvAudioAddon.HasNativeAudio}), uBlock: {(AudioToolsManager.HasUblock ? "ready" : "downloading")}, yt-dlp: {(AudioToolsManager.HasYtdlp ? "ready" : "missing")}, ffmpeg: {(AudioToolsManager.HasFfmpeg ? "ready" : "missing")}");
        }

        private static void InitEmbeddedTvBrowserSafe()
        {
            TvBrowser.Plugin.Initialize(Instance.Config, Log, MpVolumeSync.ModInfoObj);
        }

        private static void OnQuitting()
        {
            SpotifyAuthService.StopListener();
            AudioToolsManager.KillAllProcesses();
        }
    }

    internal sealed class MediaRunner : MonoBehaviour
    {
        private void Update()
        {
            AudioToolsManager.PumpMainThread();
            MpVolumeSync.Tick();
            SpotifyAuthService.Tick();
            TvAudioAddon.Tick();
            RadioMediaController.Tick();
            RadioMediaUI.Tick();
        }

        private void LateUpdate()
        {
            if (RadioMediaUI.IsOpen)
                RadioMediaUI.ApplyCursorUnlock();
        }

        private void OnGUI()
        {
            if (RadioMediaUI.IsOpen)
                RadioMediaUI.ApplyCursorUnlock();
            TvAudioAddon.DrawHud();
            RadioMediaUI.Draw();
        }
    }
}
