using System;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using TLDRevamp.Multiplayer;
using UnityEngine;

namespace TvBrowser
{
    /// Embedded TV Browser core (based on Normal99's TV Browser GPL-3.0, initialized directly by TLDMediaExt
    /// so no separate TV Browser dependency is needed). If standalone tldrevamp.tvbrowser is already installed,
    /// embedded initialization yields to it cleanly.
    public static class Plugin
    {
        public const string Guid = "tldrevamp.tvbrowser";
        public const string Version = "0.2.0";

        internal static ManualLogSource Log;
        internal static ModInfo Mod;
        internal static TvStateType StateType;
        internal static ReplayChannel Screen;
        internal static Runner Runner;
        internal static bool Initialized { get; private set; }

        internal static ConfigEntry<KeyCode> FocusKey;
        internal static ConfigEntry<string> SearchUrl;
        internal static ConfigEntry<float> ActiveRange, UseRange, PointerSpeed, Volume, HearWithin;
        internal static ConfigEntry<int> Fps, Quality;

        internal static void Initialize(ConfigFile config, ManualLogSource log, object sharedModObj)
        {
            if (Initialized) return;
            Log = log;

            if (Chainloader.PluginInfos.ContainsKey(Guid))
            {
                Log?.LogInfo("External tldrevamp.tvbrowser plugin detected; skipping embedded TV Browser initialization.");
                return;
            }

            Initialized = true;

            FocusKey = config.Bind("TVBrowser.Keys", "UseTv", KeyCode.U,
                "Look at a TV that is on and press this to take its keyboard (Esc gives it back)");
            SearchUrl = config.Bind("TVBrowser", "SearchUrl", "https://html.duckduckgo.com/html/?q=",
                "Words typed in the address bar are searched here (the words are appended)");
            ActiveRange = config.Bind("TVBrowser", "ShowWithin", 25f,
                new ConfigDescription("A TV that is on shows its page while you are this close (metres); farther away its page closes",
                    new AcceptableValueRange<float>(5f, 200f)));
            PointerSpeed = config.Bind("TVBrowser.Keys", "PointerSpeed", 10f,
                new ConfigDescription("How fast the mouse moves the pointer on a TV's page (the page's pixels for one unit of the game's mouse input)",
                    new AcceptableValueRange<float>(0.5f, 60f)));
            UseRange = config.Bind("TVBrowser.Keys", "UseWithin", 4f,
                new ConfigDescription("How close to a TV you must be to use its keyboard (metres)",
                    new AcceptableValueRange<float>(1f, 10f)));
            Fps = config.Bind("TVBrowser", "Fps", 15,
                new ConfigDescription("Most pictures a second a TV's page is redrawn with (a still page costs nothing)",
                    new AcceptableValueRange<int>(1, 30)));
            Quality = config.Bind("TVBrowser", "Quality", 70,
                new ConfigDescription("JPEG quality of the page's pictures (the browser makes them, the game shows them)",
                    new AcceptableValueRange<int>(20, 95)));
            Volume = config.Bind("TVBrowser.Sound", "Volume", 0.8f,
                new ConfigDescription("How loud a TV plays its page's sound (0 is silent; the game's own volume applies too)",
                    new AcceptableValueRange<float>(0f, 1f)));
            HearWithin = config.Bind("TVBrowser.Sound", "HearWithin", 20f,
                new ConfigDescription("How far away a TV can be heard (metres); it gets quieter all the way there",
                    new AcceptableValueRange<float>(5f, 100f)));

            bool mpAvailable = false;
            if (AccessTools.TypeByName("TLDRevamp.Multiplayer.MpApi") != null)
            {
                try
                {
                    mpAvailable = InitMpSafe(sharedModObj);
                }
                catch (Exception ex)
                {
                    Log?.LogWarning("Embedded TV Browser: MpApi init skipped: " + ex.Message);
                }
            }

            Browser.Init(Paths.ConfigPath);

            var go = new GameObject("TvBrowserRunner") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(go);
            Runner = go.AddComponent<Runner>();
            Application.quitting += Browser.Shutdown;

            Log?.LogInfo($"Embedded TV Browser {Version}: multiplayer API {(mpAvailable ? "found" : "not found (single player only)")}, browser {(Browser.Installed ? Browser.Pinned.Version : "not downloaded")}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool InitMpSafe(object sharedModObj)
        {
            Mod = sharedModObj as ModInfo ?? MpApi.RegisterMod("tldmedia.ext", TLDMediaExt.Plugin.Name, TLDMediaExt.Plugin.Version, typeof(Plugin).Assembly);
            StateType = MpApi.RegisterType(Mod, new TvStateType());
            MpApi.OnEvent(Mod, "keys", Keyboard.OnKeys);
            MpApi.PlayerLeft += TvStateType.PlayerLeft;
            try { ReplayChannels(); }
            catch (MissingMethodException) { Log?.LogInfo("this TLD Revamp has no replay channels (API 4): TVs are not in its replays"); }
            return MpApi.Available;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReplayChannels()
        {
            Screen = MpApi.RegisterReplayChannel(Mod, "screen");
            ReplayTv.Init(Screen);
        }
    }

    public sealed class Runner : MonoBehaviour
    {
        private void Update()
        {
            try { Browser.Tick(); } catch (Exception e) { Fault("browser", e); }
            try { Keyboard.Tick(); } catch (Exception e) { Fault("keyboard", e); }
            try { ReplayTv.Tick(); } catch (Exception e) { Fault("replay", e); }
        }

        private float _faultAt = -100f;
        private void Fault(string what, Exception e)
        {
            if (Time.realtimeSinceStartup - _faultAt < 10f) return;
            _faultAt = Time.realtimeSinceStartup;
            Plugin.Log?.LogError(what + ": " + e);
        }

        private void OnGUI() => Keyboard.Draw();
        private void OnApplicationQuit() => Browser.Shutdown();
    }

    /// Every screen of the game gets a TvScreen when it starts (the TV, a computer's monitor).
    [HarmonyPatch(typeof(displayscript), "Start")]
    internal static class DisplayStart
    {
        private static void Postfix(displayscript __instance)
        {
            if (!Plugin.Initialized) return;
            if (__instance != null && __instance.GetComponent<TvScreen>() == null)
                __instance.gameObject.AddComponent<TvScreen>();
        }
    }
}
