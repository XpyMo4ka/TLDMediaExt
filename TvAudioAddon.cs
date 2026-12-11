using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace TLDMediaExt
{
    /// Complements the installed TvBrowser plugin (tldrevamp.tvbrowser):
    /// 1. Patches TvBrowser.Browser.StartHost to load uBlock Origin Lite (MV3), relax autoplay policy,
    ///    and (on legacy TvBrowser 0.2.0) remove --mute-audio.
    /// 2. On TvBrowser 0.3.0+ (native TvSound): lets Unity's native 3D AudioSource handle spatial sound
    ///    without double-spatialization or Web Audio lag, while driving TvSound volume from MpVolumeSync.
    ///    On legacy TvBrowser 0.2.0: falls back to the Web Audio 3D directional spatializer.
    /// 3. Synchronizes HTML5 <video>/<audio> playback position & play/pause state across all players
    ///    in multiplayer (authority = TV Driver -> StateObj.Owner -> Host) to eliminate video desync.
    internal static class TvAudioAddon
    {
        public static bool IsTvBrowserPresent { get; private set; }
        public static bool HasNativeAudio { get; private set; }
        public static bool CefPatchApplied { get; private set; }
        public static bool TabPatchApplied { get; private set; }
        public static int ActiveAudibleTvs { get; private set; }

        private static Type _tvScreenType;
        private static Type _tabType;
        private static Type _keyboardType;
        private static Type _tvSoundType;
        private static Type _cdpMsgType;

        private static FieldInfo _tvAllField;
        private static FieldInfo _tvTabField;
        private static FieldInfo _tvItemField;
        private static FieldInfo _tvSpeakerField;
        private static FieldInfo _tvStateObjField;
        private static PropertyInfo _tvStateProp;
        private static PropertyInfo _tvOnProp;
        private static MethodInfo _tvKeyMethod;

        private static FieldInfo _tvStateDriverField;
        private static PropertyInfo _sharedObjOwnerProp;

        private static FieldInfo _tvSoundSrcField;

        private static PropertyInfo _tabReadyProp;
        private static FieldInfo _tabLoadingField;
        private static FieldInfo _tabHomeField;
        private static FieldInfo _tabUrlField;
        private static MethodInfo _tabSendMethod;
        private static FieldInfo _cdpMsgResultField;
        private static MethodInfo _makeCallbackGeneric;

        private static FieldInfo _kbFocusedField;
        private static FieldInfo _kbLookedField;

        // Legacy 0.2.0 Web Audio state
        private static readonly Dictionary<object, SpatialAudioParams> LastStateByTab = new Dictionary<object, SpatialAudioParams>();
        private static readonly List<object> StaleTabs = new List<object>();
        private static float _nextLegacyTickAt;

        // Multiplayer media sync state
        private static float _nextMediaSyncTickAt;
        private static readonly Dictionary<object, float> LastMediaApplyByTab = new Dictionary<object, float>();
        private static readonly Dictionary<object, bool> LastLoadingByTab = new Dictionary<object, bool>();

        private static string _toastText;
        private static float _toastUntil;
        private static GUIStyle _toastBox;
        private static GUIStyle _toastLabel;
        private static Texture2D _toastBg;

        // Lightweight HTML5 media sync helper injected into every TvBrowser tab.
        // Reads/applies primary <video>/<audio> currentTime, paused, and playbackRate while ignoring YouTube ads.
        private const string MediaSyncJs = @"(function(){
if (window.__tldTvSync) return;
function isYtAd(){
  try {
    var p = document.querySelector('.html5-video-player');
    return !!(p && (p.classList.contains('ad-showing') || p.classList.contains('ad-interrupting')));
  } catch(e){ return false; }
}
function pickMedia(){
  var vids = document.querySelectorAll('video');
  var best = null, bestScore = -1;
  for (var i = 0; i < vids.length; i++){
    var v = vids[i];
    if (!v || v.readyState < 1) continue;
    var r = v.getBoundingClientRect();
    var area = Math.max(0, r.width) * Math.max(0, r.height);
    var score = area + (v.paused ? 0 : 10000000) + (v.classList && v.classList.contains('html5-main-video') ? 5000000 : 0);
    if (score > bestScore){ bestScore = score; best = v; }
  }
  if (best) return best;
  var auds = document.querySelectorAll('audio');
  for (var j = 0; j < auds.length; j++){
    if (auds[j] && auds[j].readyState >= 1) return auds[j];
  }
  return null;
}
window.__tldTvSync = {
  read: function(){
    if (isYtAd()) return '';
    var m = pickMedia();
    if (!m) return '';
    var dur = m.duration;
    var live = (!isFinite(dur) || dur <= 0) ? 1 : 0;
    var t = isFinite(m.currentTime) ? m.currentTime : 0;
    var rate = (isFinite(m.playbackRate) && m.playbackRate > 0) ? m.playbackRate : 1;
    return (m.paused ? '1' : '0') + '|' + live + '|' + t.toFixed(3) + '|' + rate.toFixed(3) + '|' + location.href;
  },
  apply: function(targetTime, paused, rate, maxDrift){
    if (isYtAd()) return;
    var m = pickMedia();
    if (!m) return;
    if (isFinite(rate) && rate >= 0.25 && rate <= 4 && Math.abs((m.playbackRate || 1) - rate) > 0.05){
      try { m.playbackRate = rate; } catch(e){}
    }
    if (paused){
      if (!m.paused){ try { m.pause(); } catch(e){} }
    } else {
      if (m.paused){
        try {
          var pr = m.play();
          if (pr && pr.catch) pr.catch(function(){});
        } catch(e){}
      }
    }
    if (m.readyState >= 2 && !m.seeking && isFinite(m.duration) && m.duration > 1 && isFinite(targetTime) && targetTime >= 0){
      var drift = Math.abs(m.currentTime - targetTime);
      if (drift > (maxDrift || 1.5)){
        try { m.currentTime = Math.max(0, Math.min(m.duration - 0.15, targetTime)); } catch(e){}
      }
    }
  }
};
})();";

        // Legacy Web Audio 3D directional spatializer (ONLY used on TvBrowser 0.2.0 without native TvSound).
        private const string SpatialAudioJs = @"(function(){
if (window.__tldTvAudio) return;
var gainVal = 1.0;
var panVal = 0.0;
var lpVal = 20000.0;

var volDesc = Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype, 'volume');
var origGet = volDesc && volDesc.get;
var origSet = volDesc && volDesc.set;
var userVols = new WeakMap();
var routedEls = new WeakSet();

var ctx = null, lpNode = null, panNode = null, gainNode = null;

function clamp(v, lo, hi){ return v < lo ? lo : (v > hi ? hi : v); }

function ensureCtx(){
  if (ctx) {
    if (ctx.state === 'suspended') { try { ctx.resume(); } catch(e){} }
    return ctx;
  }
  var AC = window.AudioContext || window.webkitAudioContext;
  if (!AC) return null;
  try {
    ctx = new AC();
    lpNode = ctx.createBiquadFilter();
    lpNode.type = 'lowpass';
    lpNode.frequency.value = lpVal;
    panNode = ctx.createStereoPanner ? ctx.createStereoPanner() : null;
    gainNode = ctx.createGain();
    gainNode.gain.value = gainVal;
    if (panNode) {
      panNode.pan.value = panVal;
      lpNode.connect(panNode);
      panNode.connect(gainNode);
    } else {
      lpNode.connect(gainNode);
    }
    gainNode.connect(ctx.destination);
    if (ctx.state === 'suspended') { try { ctx.resume(); } catch(e){} }
  } catch(e) {
    ctx = null;
  }
  return ctx;
}

function canWebAudioRoute(el){
  var src = el.currentSrc || el.src || '';
  if (!src) return true;
  if (src.indexOf('blob:') === 0 || src.indexOf('data:') === 0) return true;
  if (el.crossOrigin) return true;
  try {
    var u = new URL(src, location.href);
    if (u.origin === location.origin) return true;
  } catch(e){}
  return false;
}

function tryRoute(el){
  if (routedEls.has(el)) return true;
  if (!canWebAudioRoute(el)) return false;
  var c = ensureCtx();
  if (!c || !lpNode) return false;
  try {
    var srcNode = c.createMediaElementSource(el);
    srcNode.connect(lpNode);
    routedEls.add(el);
    if (origSet) {
      var u = userVols.has(el) ? userVols.get(el) : (origGet ? origGet.call(el) : 1.0);
      origSet.call(el, clamp(Number(u) || 1.0, 0, 1));
    }
    return true;
  } catch(e) {
    return false;
  }
}

var fallbackEls = [];
function applyEl(el){
  if (tryRoute(el)) return;
  if (fallbackEls.indexOf(el) < 0) fallbackEls.push(el);
  if (!origSet) return;
  var u = userVols.has(el) ? userVols.get(el) : (origGet ? origGet.call(el) : 1.0);
  if (typeof u !== 'number' || isNaN(u)) u = 1.0;
  try { origSet.call(el, clamp(u * gainVal, 0, 1)); } catch(e){}
}

if (origGet && origSet) {
  Object.defineProperty(HTMLMediaElement.prototype, 'volume', {
    configurable: true,
    get: function(){ return userVols.has(this) ? userVols.get(this) : origGet.call(this); },
    set: function(v){
      var c = clamp(Number(v), 0, 1);
      if (isNaN(c)) c = 1.0;
      userVols.set(this, c);
      if (routedEls.has(this)) {
        try { origSet.call(this, c); } catch(e){}
      } else {
        try { origSet.call(this, clamp(c * gainVal, 0, 1)); } catch(e){}
      }
    }
  });
}

var origPlay = HTMLMediaElement.prototype.play;
if (origPlay) {
  HTMLMediaElement.prototype.play = function(){
    if (!userVols.has(this)) userVols.set(this, origGet ? origGet.call(this) : 1.0);
    applyEl(this);
    return origPlay.apply(this, arguments);
  };
}

function scanAll(){
  var list = document.querySelectorAll('video,audio');
  for (var i = 0; i < list.length; i++) {
    if (!userVols.has(list[i])) userVols.set(list[i], 1.0);
    applyEl(list[i]);
  }
}

function updateNodes(){
  if (ctx) {
    if (ctx.state === 'suspended') { try { ctx.resume(); } catch(e){} }
    var t = ctx.currentTime;
    try {
      if (gainNode) gainNode.gain.setTargetAtTime(gainVal, t, 0.055);
      if (panNode) panNode.pan.setTargetAtTime(panVal, t, 0.055);
      if (lpNode) lpNode.frequency.setTargetAtTime(lpVal, t, 0.065);
    } catch(e) {
      if (gainNode) gainNode.gain.value = gainVal;
      if (panNode) panNode.pan.value = panVal;
      if (lpNode) lpNode.frequency.value = lpVal;
    }
  }
  if (fallbackEls.length > 0 && origSet) {
    for (var i = fallbackEls.length - 1; i >= 0; i--) {
      var el = fallbackEls[i];
      if (!el.isConnected) { fallbackEls.splice(i, 1); continue; }
      var u = userVols.has(el) ? userVols.get(el) : 1.0;
      try { origSet.call(el, clamp(u * gainVal, 0, 1)); } catch(e){}
    }
  }
}

var scanTimer = 0;
try {
  var mo = new MutationObserver(function(){
    if (scanTimer) return;
    scanTimer = setTimeout(function(){ scanTimer = 0; scanAll(); }, 500);
  });
  mo.observe(document.documentElement || document, { childList: true, subtree: true });
} catch(e){}

window.__tldTvAudio = {
  setSpatial: function(g, p, lp){
    gainVal = clamp(Number(g) || 0, 0, 1);
    panVal = clamp(Number(p) || 0, -1, 1);
    lpVal = clamp(Number(lp) || 20000, 1000, 20000);
    updateNodes();
  },
  setGain: function(g){
    window.__tldTvAudio.setSpatial(g, panVal, lpVal);
  }
};
})();";

        public static void Initialize(Harmony harmony)
        {
            var browserType = AccessTools.TypeByName("TvBrowser.Browser");
            _tvScreenType = AccessTools.TypeByName("TvBrowser.TvScreen");
            _tabType = AccessTools.TypeByName("TvBrowser.Tab");
            _keyboardType = AccessTools.TypeByName("TvBrowser.Keyboard");
            // Check TvSound (0.3.0+) OR SoundSource (0.2.0 clean) — both use native Unity AudioSource!
            _tvSoundType = AccessTools.TypeByName("TvBrowser.TvSound");
            var soundSourceType = AccessTools.TypeByName("TvBrowser.SoundSource");
            _cdpMsgType = AccessTools.TypeByName("TvBrowser.Cdp+Message");

            if (browserType == null || _tvScreenType == null || _tabType == null)
            {
                IsTvBrowserPresent = false;
                Plugin.Log.LogInfo("TvBrowser plugin not detected; TV audio/adblock/sync addon is inactive.");
                return;
            }

            IsTvBrowserPresent = true;
            HasNativeAudio = _tvSoundType != null || soundSourceType != null;

            _tvAllField = AccessTools.Field(_tvScreenType, "All");
            _tvTabField = AccessTools.Field(_tvScreenType, "Tab");
            _tvItemField = AccessTools.Field(_tvScreenType, "Item");
            _tvSpeakerField = AccessTools.Field(_tvScreenType, "Speaker");
            _tvStateObjField = AccessTools.Field(_tvScreenType, "StateObj");
            _tvStateProp = AccessTools.Property(_tvScreenType, "State");
            _tvOnProp = AccessTools.Property(_tvScreenType, "On");
            _tvKeyMethod = AccessTools.Method(_tvScreenType, "Key");

            var tvStateType = AccessTools.TypeByName("TvBrowser.TvState");
            if (tvStateType != null)
                _tvStateDriverField = AccessTools.Field(tvStateType, "Driver");

            var sharedObjType = AccessTools.TypeByName("TLDRevamp.Multiplayer.SharedObject");
            if (sharedObjType != null)
                _sharedObjOwnerProp = AccessTools.Property(sharedObjType, "Owner");

            if (_tvSoundType != null)
                _tvSoundSrcField = AccessTools.Field(_tvSoundType, "Src");
            else if (soundSourceType != null)
                _tvSoundSrcField = AccessTools.Field(soundSourceType, "Src");

            _tabReadyProp = AccessTools.Property(_tabType, "Ready");
            _tabLoadingField = AccessTools.Field(_tabType, "Loading");
            _tabHomeField = AccessTools.Field(_tabType, "Home");
            _tabUrlField = AccessTools.Field(_tabType, "Url");
            _tabSendMethod = AccessTools.Method(_tabType, "Send");

            if (_cdpMsgType != null)
                _cdpMsgResultField = AccessTools.Field(_cdpMsgType, "Result");

            if (_keyboardType != null)
            {
                _kbFocusedField = AccessTools.Field(_keyboardType, "Focused");
                _kbLookedField = AccessTools.Field(_keyboardType, "Looked");
            }

            // 1. Embedded TvBrowser.Browser.StartHost calls TransformCefArgs directly (uBlock + autoplay).
            CefPatchApplied = true;
            Plugin.Log.LogInfo("TV Browser (embedded): uBlock Origin Lite + autoplay wired directly into Browser.StartHost.");

            // 2. Postfix TvBrowser.Tab.Setup to inject multiplayer media sync (and legacy audio on 0.2.0)
            try
            {
                var tabSetup = AccessTools.Method(_tabType, "Setup");
                var postfix = AccessTools.Method(typeof(TvAudioAddon), nameof(TabSetupPostfix));
                if (tabSetup != null && postfix != null)
                {
                    harmony.Patch(tabSetup, postfix: new HarmonyMethod(postfix));
                    TabPatchApplied = true;
                    Plugin.Log.LogInfo(HasNativeAudio
                        ? "TV Browser native 3D audio detected: disabled legacy Web Audio overlay (zero A/V drift) and enabled MP media sync."
                        : "TV Browser legacy mode detected: enabled Web Audio 3D spatializer + MP media sync.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("TV Browser: failed to patch Tab.Setup: " + ex);
            }

            // 3. Postfix TvSound/SoundSource.Settings so synced per-TV volume drives native Unity AudioSource
            var soundTargetType = _tvSoundType ?? soundSourceType;
            // A standalone TV Browser (the embedded one stayed off) has each TV's own volume, shared, since 0.5.0:
            // setting its sound's volume here would override its volume keys.
            if (HasNativeAudio && soundTargetType != null && TvBrowser.Plugin.Initialized)
            {
                try
                {
                    var settingsMethod = AccessTools.Method(soundTargetType, "Settings");
                    var postfix = AccessTools.Method(typeof(TvAudioAddon), nameof(TvSoundSettingsPostfix));
                    if (settingsMethod != null && postfix != null)
                    {
                        harmony.Patch(settingsMethod, postfix: new HarmonyMethod(postfix));
                        Plugin.Log.LogInfo($"TV Browser: patched {soundTargetType.Name}.Settings for synchronized per-TV volume.");
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError("TV Browser: failed to patch sound Settings: " + ex);
                }
            }
        }

        public static void ShowVolumeToast(string text)
        {
            _toastText = text;
            _toastUntil = Time.realtimeSinceStartup + 2.5f;
        }

        public static bool IsLookingAtOrUsingTv()
        {
            return GetTargetTvForVolume() != null;
        }

        private static Component GetTargetTvForVolume()
        {
            if (!IsTvBrowserPresent || _keyboardType == null)
                return null;
            try
            {
                var focused = _kbFocusedField?.GetValue(null) as Component;
                if (focused != null) return focused;
                var looked = _kbLookedField?.GetValue(null) as Component;
                if (looked != null) return looked;
            }
            catch { }
            return null;
        }

        private static uint GetTvKey(Component tvComp)
        {
            if (tvComp == null) return 0u;
            if (_tvKeyMethod != null)
            {
                try { return (uint)_tvKeyMethod.Invoke(tvComp, null); }
                catch { }
            }
            tosaveitemscript item = null;
            try { item = _tvItemField?.GetValue(tvComp) as tosaveitemscript; } catch { }
            return MpVolumeSync.GetObjectKey(tvComp.gameObject, item);
        }

        public static string TransformCefArgs(string raw)
        {
            bool unmute = Plugin.TvAudioEnabled == null || Plugin.TvAudioEnabled.Value;
            bool autoplay = Plugin.TvAutoplayEnabled == null || Plugin.TvAutoplayEnabled.Value;
            string ublockDir = null;
            if (Plugin.TvAdblockEnabled != null && Plugin.TvAdblockEnabled.Value &&
                File.Exists(Path.Combine(Plugin.UblockDir, "manifest.json")))
            {
                ublockDir = Plugin.UblockDir;
                // Under Proton the browser is the Linux build, a Linux program: it needs the folder's Linux path,
                // not the Windows one (Z:\...), or it never starts. No Linux path: start without uBlock.
                if (TvBrowser.Browser.UnderWine && TvBrowser.Browser.Linux)
                    ublockDir = TvBrowser.Browser.UnixName(ublockDir);
            }
            return MediaMath.PatchCefArgs(raw, unmute, autoplay, ublockDir);
        }

        public static IEnumerable<CodeInstruction> StartHostTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var transformMethod = AccessTools.Method(typeof(TvAudioAddon), nameof(TransformCefArgs));
            foreach (var inst in instructions)
            {
                yield return inst;
                if (inst.opcode == OpCodes.Ldstr && inst.operand is string s &&
                    (s.Contains("--mute-audio") || s.Contains("--autoplay-policy=") || s.Contains("--disable-extensions")))
                {
                    yield return new CodeInstruction(OpCodes.Call, transformMethod);
                }
            }
        }

        private static void TvSoundSettingsPostfix(object __instance)
        {
            var comp = __instance as Component;
            if (comp == null || _tvSoundSrcField == null || _tvScreenType == null)
                return;

            try
            {
                var src = _tvSoundSrcField.GetValue(__instance) as AudioSource;
                if (src == null) return;

                var tvComp = comp.GetComponentInParent(_tvScreenType);
                if (tvComp == null) return;

                uint tvKey = GetTvKey(tvComp);
                bool enabled = Plugin.TvAudioEnabled == null || Plugin.TvAudioEnabled.Value;
                src.volume = enabled ? MpVolumeSync.GetTvVolume(tvKey) : 0f;
                if (Plugin.TvMaxAudioDistance != null)
                    src.maxDistance = Mathf.Max(src.minDistance + 1f, Plugin.TvMaxAudioDistance.Value);
            }
            catch { }
        }

        public static void RefreshAllNativeVolumes()
        {
            if (!HasNativeAudio || _tvAllField == null) return;
            var allObj = _tvAllField.GetValue(null) as IList;
            if (allObj == null) return;
            for (int i = 0; i < allObj.Count; i++)
            {
                var tvComp = allObj[i] as Component;
                if (tvComp != null)
                    ApplyNativeSpeakerVolume(tvComp, GetTvKey(tvComp));
            }
        }

        private static void ApplyNativeSpeakerVolume(Component tvComp, uint tvKey)
        {
            if (!HasNativeAudio || tvComp == null || _tvSpeakerField == null || _tvSoundSrcField == null)
                return;
            try
            {
                object speaker = _tvSpeakerField.GetValue(tvComp);
                if (speaker == null) return;
                var src = _tvSoundSrcField.GetValue(speaker) as AudioSource;
                if (src == null) return;

                bool enabled = Plugin.TvAudioEnabled == null || Plugin.TvAudioEnabled.Value;
                src.volume = enabled ? MpVolumeSync.GetTvVolume(tvKey) : 0f;
            }
            catch { }
        }

        private static void TabSetupPostfix(object __instance)
        {
            if (__instance == null || _tabSendMethod == null)
                return;

            try
            {
                // Inject lightweight HTML5 media sync helper on all versions
                InvokeTabSend(__instance, "Page.addScriptToEvaluateOnNewDocument", new Dictionary<string, object> { { "source", MediaSyncJs } }, null);
                InvokeTabSend(__instance, "Runtime.evaluate", new Dictionary<string, object> { { "expression", MediaSyncJs } }, null);

                // Only inject legacy Web Audio spatializer if TvBrowser lacks native TvSound (0.2.0)
                if (!HasNativeAudio)
                {
                    InvokeTabSend(__instance, "Page.addScriptToEvaluateOnNewDocument", new Dictionary<string, object> { { "source", SpatialAudioJs } }, null);
                    InvokeTabSend(__instance, "Runtime.evaluate", new Dictionary<string, object> { { "expression", SpatialAudioJs } }, null);
                    LastStateByTab[__instance] = new SpatialAudioParams { Gain = -1f, Pan = 99f, LowpassHz = -1f };
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("TV Browser: failed to inject helper scripts into tab: " + ex.Message);
            }
        }

        private static Delegate CreateCdpReplyDelegate(Action<object> handler)
        {
            if (_cdpMsgType == null || handler == null) return null;
            if (_makeCallbackGeneric == null)
                _makeCallbackGeneric = typeof(TvAudioAddon).GetMethod(nameof(MakeTypedCallback), BindingFlags.NonPublic | BindingFlags.Static);
            return (Delegate)_makeCallbackGeneric.MakeGenericMethod(_cdpMsgType).Invoke(null, new object[] { handler });
        }

        private static Action<T> MakeTypedCallback<T>(Action<object> handler) => msg => handler(msg);

        private static void InvokeTabSend(object tab, string method, Dictionary<string, object> args, Action<object> reply)
        {
            if (tab == null || _tabSendMethod == null) return;
            var parms = _tabSendMethod.GetParameters();
            if (parms.Length == 3)
            {
                object del = reply != null ? CreateCdpReplyDelegate(reply) : null;
                _tabSendMethod.Invoke(tab, new object[] { method, args, del });
            }
            else if (parms.Length == 2)
            {
                _tabSendMethod.Invoke(tab, new object[] { method, args });
            }
        }

        private static bool IsMediaSyncAuthority(Component tvComp)
        {
            if (!MpVolumeSync.InMultiplayerSession)
                return false;

            int myId = MpVolumeSync.MyPlayerId;
            try
            {
                object state = _tvStateProp?.GetValue(tvComp, null);
                if (state != null && _tvStateDriverField != null)
                {
                    int driver = (int)_tvStateDriverField.GetValue(state);
                    if (driver >= 0)
                        return driver == myId;
                }

                object stateObj = _tvStateObjField?.GetValue(tvComp);
                if (stateObj != null && _sharedObjOwnerProp != null)
                {
                    int owner = (int)_sharedObjOwnerProp.GetValue(stateObj, null);
                    if (owner >= 0)
                        return owner == myId;
                }
            }
            catch { }

            return MpVolumeSync.IsHost;
        }

        public static void OnRemoteMediaState(SyncedTvMediaState st)
        {
            if (st == null || !IsTvBrowserPresent || !TabPatchApplied || _tvAllField == null)
                return;
            if (Plugin.TvMediaSyncEnabled != null && !Plugin.TvMediaSyncEnabled.Value)
                return;

            var allObj = _tvAllField.GetValue(null) as IList;
            if (allObj == null) return;

            for (int i = 0; i < allObj.Count; i++)
            {
                var tvComp = allObj[i] as Component;
                if (tvComp == null) continue;
                if (GetTvKey(tvComp) != st.TvKey) continue;
                if (IsMediaSyncAuthority(tvComp)) return; // Authority never overwrites itself

                object tab = _tvTabField?.GetValue(tvComp);
                if (tab == null) continue;
                ApplyMediaStateToTab(tab, st);
                break;
            }
        }

        private static void ApplyMediaStateToTab(object tab, SyncedTvMediaState st)
        {
            if (tab == null || st == null) return;

            bool ready = _tabReadyProp != null && (bool)_tabReadyProp.GetValue(tab, null);
            if (!ready) return;
            if (_tabHomeField != null && (bool)_tabHomeField.GetValue(tab)) return;
            if (_tabLoadingField != null && (bool)_tabLoadingField.GetValue(tab)) return;

            string tabUrl = _tabUrlField?.GetValue(tab) as string ?? "";
            string localPageKey = MediaMath.ExtractMediaPageKey(tabUrl);
            if (string.IsNullOrEmpty(localPageKey) || !string.Equals(localPageKey, st.PageKey, StringComparison.Ordinal))
                return;

            float now = Time.realtimeSinceStartup;
            if (LastMediaApplyByTab.TryGetValue(tab, out float lastApply) && now - lastApply < 0.75f)
                return;
            LastMediaApplyByTab[tab] = now;

            float rate = (float.IsNaN(st.PlaybackRate) || float.IsInfinity(st.PlaybackRate) || st.PlaybackRate < 0.25f || st.PlaybackRate > 4f)
                ? 1f
                : st.PlaybackRate;

            float targetTime = MediaMath.ComputeSyncedMediaTime(
                st.MediaTime, st.Paused, rate, st.SentSessionTime, MpVolumeSync.SessionTime);

            string expr = string.Format(
                CultureInfo.InvariantCulture,
                "window.__tldTvSync && window.__tldTvSync.apply({0:0.000},{1},{2:0.000},1.5);",
                targetTime, st.Paused ? "true" : "false", rate);

            try
            {
                InvokeTabSend(tab, "Runtime.evaluate", new Dictionary<string, object> { { "expression", expr } }, null);
            }
            catch { }
        }

        private static void TickMediaSync(IList allObj, float now)
        {
            if (Plugin.TvMediaSyncEnabled != null && !Plugin.TvMediaSyncEnabled.Value)
                return;
            if (!MpVolumeSync.InMultiplayerSession)
                return;

            for (int i = 0; i < allObj.Count; i++)
            {
                var tvComp = allObj[i] as Component;
                if (tvComp == null) continue;

                object tab = _tvTabField?.GetValue(tvComp);
                if (tab == null) continue;

                bool ready = _tabReadyProp != null && (bool)_tabReadyProp.GetValue(tab, null);
                if (!ready) continue;

                bool home = _tabHomeField != null && (bool)_tabHomeField.GetValue(tab);
                bool loading = _tabLoadingField != null && (bool)_tabLoadingField.GetValue(tab);
                LastLoadingByTab.TryGetValue(tab, out bool wasLoading);
                LastLoadingByTab[tab] = loading;

                if (home || loading) continue;

                uint tvKey = GetTvKey(tvComp);
                bool isAuth = IsMediaSyncAuthority(tvComp);

                if (isAuth)
                {
                    if (now < _nextMediaSyncTickAt) continue;

                    uint capturedKey = tvKey;
                    InvokeTabSend(
                        tab,
                        "Runtime.evaluate",
                        new Dictionary<string, object>
                        {
                            { "expression", "window.__tldTvSync ? window.__tldTvSync.read() : ''" },
                            { "returnByValue", true }
                        },
                        msg => HandleAuthorityMediaRead(capturedKey, msg));
                }
                else
                {
                    // Follower: snap immediately when page finishes loading, or periodically catch up
                    bool justLoaded = wasLoading && !loading;
                    if ((justLoaded || now >= _nextMediaSyncTickAt) &&
                        MpVolumeSync.TryGetTvMediaState(tvKey, out var remoteState) &&
                        now - remoteState.ReceivedRealtime < 15f)
                    {
                        ApplyMediaStateToTab(tab, remoteState);
                    }
                }
            }

            if (now >= _nextMediaSyncTickAt)
                _nextMediaSyncTickAt = now + 1.5f;
        }

        private static void HandleAuthorityMediaRead(uint tvKey, object cdpMsg)
        {
            if (cdpMsg == null || _cdpMsgResultField == null) return;
            try
            {
                var resultDict = _cdpMsgResultField.GetValue(cdpMsg) as Dictionary<string, object>;
                if (resultDict == null || !resultDict.TryGetValue("result", out var resObj)) return;
                if (!(resObj is Dictionary<string, object> inner) || !inner.TryGetValue("value", out var valObj)) return;
                if (!(valObj is string raw) || string.IsNullOrEmpty(raw)) return;

                string[] parts = raw.Split(new[] { '|' }, 5);
                if (parts.Length < 5) return;

                bool paused = parts[0] == "1";
                bool isLive = parts[1] == "1";
                if (!float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float mediaTime))
                    return;
                if (!float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float rate))
                    rate = 1f;
                string pageKey = MediaMath.ExtractMediaPageKey(parts[4]);
                if (string.IsNullOrEmpty(pageKey)) return;

                MpVolumeSync.BroadcastTvMediaState(new SyncedTvMediaState
                {
                    TvKey = tvKey,
                    Paused = paused,
                    IsLive = isLive,
                    MediaTime = mediaTime,
                    PlaybackRate = rate,
                    SentSessionTime = MpVolumeSync.SessionTime,
                    PageKey = pageKey,
                    ReceivedRealtime = Time.realtimeSinceStartup
                });
            }
            catch { }
        }

        public static void Tick()
        {
            if (!IsTvBrowserPresent || !TabPatchApplied || _tvAllField == null)
                return;

            HandleTvVolumeHotkeys();

            var allObj = _tvAllField.GetValue(null) as IList;
            if (allObj == null || allObj.Count == 0)
            {
                ActiveAudibleTvs = 0;
                if (LastStateByTab.Count > 0) LastStateByTab.Clear();
                if (LastMediaApplyByTab.Count > 0) LastMediaApplyByTab.Clear();
                if (LastLoadingByTab.Count > 0) LastLoadingByTab.Clear();
                return;
            }

            float now = Time.realtimeSinceStartup;

            // Always run multiplayer media playback sync (both 0.2.0 and 0.3.0+)
            TickMediaSync(allObj, now);

            // On TvBrowser 0.3.0+, native TvSound handles 3D spatialization cleanly with zero CDP traffic
            if (HasNativeAudio)
            {
                int audibleNative = 0;
                for (int i = 0; i < allObj.Count; i++)
                {
                    var tvComp = allObj[i] as Component;
                    if (tvComp == null) continue;
                    bool isOn = _tvOnProp != null && (bool)_tvOnProp.GetValue(tvComp, null);
                    if (isOn && _tvSpeakerField?.GetValue(tvComp) != null)
                        audibleNative++;
                }
                ActiveAudibleTvs = audibleNative;
                return;
            }

            // Legacy TvBrowser 0.2.0 Web Audio spatializer path
            if (now < _nextLegacyTickAt)
                return;
            _nextLegacyTickAt = now + 0.11f;

            if (mainscript.s == null || mainscript.s.player == null || mainscript.s.player.Cam == null)
            {
                ActiveAudibleTvs = 0;
                return;
            }

            Transform camT = mainscript.s.player.Cam.transform;
            Vector3 camPos = camT.position;
            Vector3 camFwd = camT.forward;
            Vector3 camRight = camT.right;

            bool enabled = Plugin.TvAudioEnabled.Value;
            float maxDist = Plugin.TvMaxAudioDistance.Value;
            int audible = 0;

            var seenTabs = new HashSet<object>();

            for (int i = 0; i < allObj.Count; i++)
            {
                var tvComp = allObj[i] as Component;
                if (tvComp == null) continue;

                object tab = _tvTabField?.GetValue(tvComp);
                if (tab == null) continue;

                bool ready = _tabReadyProp != null && (bool)_tabReadyProp.GetValue(tab, null);
                if (!ready) continue;

                seenTabs.Add(tab);

                if (_tabHomeField != null && (bool)_tabHomeField.GetValue(tab)) continue;
                if (_tabLoadingField != null && (bool)_tabLoadingField.GetValue(tab)) continue;

                bool isOn = _tvOnProp != null && (bool)_tvOnProp.GetValue(tvComp, null);
                uint tvKey = GetTvKey(tvComp);
                float tvVol = MpVolumeSync.GetTvVolume(tvKey);

                Vector3 srcPos = tvComp.transform.position;
                SpatialAudioParams target = enabled
                    ? MediaMath.ComputeDirectionalAudio(
                        camPos.x, camPos.y, camPos.z,
                        camFwd.x, camFwd.y, camFwd.z,
                        camRight.x, camRight.y, camRight.z,
                        srcPos.x, srcPos.y, srcPos.z,
                        maxDist, tvVol, isOn)
                    : new SpatialAudioParams { Gain = 0f, Pan = 0f, LowpassHz = 20000f };

                if (target.Gain > 0.01f)
                    audible++;

                bool changed = !LastStateByTab.TryGetValue(tab, out var prev) ||
                               Mathf.Abs(prev.Gain - target.Gain) >= 0.02f ||
                               Mathf.Abs(prev.Pan - target.Pan) >= 0.04f ||
                               Mathf.Abs(prev.LowpassHz - target.LowpassHz) >= 600f;

                if (changed)
                {
                    LastStateByTab[tab] = target;
                    string expr = string.Format(
                        CultureInfo.InvariantCulture,
                        "window.__tldTvAudio && window.__tldTvAudio.setSpatial({0:0.000},{1:0.000},{2:0});",
                        target.Gain, target.Pan, target.LowpassHz);
                    try
                    {
                        InvokeTabSend(tab, "Runtime.evaluate", new Dictionary<string, object> { { "expression", expr } }, null);
                    }
                    catch { }
                }
            }

            ActiveAudibleTvs = audible;

            if (LastStateByTab.Count > seenTabs.Count)
            {
                StaleTabs.Clear();
                foreach (var k in LastStateByTab.Keys)
                {
                    if (!seenTabs.Contains(k)) StaleTabs.Add(k);
                }
                for (int i = 0; i < StaleTabs.Count; i++)
                    LastStateByTab.Remove(StaleTabs[i]);
            }
        }

        private static void HandleTvVolumeHotkeys()
        {
            if (RadioMediaUI.IsOpen) return;

            var tvComp = GetTargetTvForVolume();
            if (tvComp == null) return;

            bool tvFocused = false;
            try { tvFocused = (_kbFocusedField?.GetValue(null) as UnityEngine.Object) != null; } catch { }

            float delta = 0f;
            if (Input.GetKeyDown(KeyCode.KeypadMinus) || (!tvFocused && Input.GetKeyDown(KeyCode.LeftBracket)))
                delta = -0.10f;
            else if (Input.GetKeyDown(KeyCode.KeypadPlus) || (!tvFocused && Input.GetKeyDown(KeyCode.RightBracket)))
                delta = +0.10f;

            if (Mathf.Abs(delta) > 0.001f)
            {
                uint tvKey = GetTvKey(tvComp);
                float cur = MpVolumeSync.GetTvVolume(tvKey);
                float next = Mathf.Clamp01(Mathf.Round((cur + delta) * 20f) / 20f);
                MpVolumeSync.SetTvVolume(tvKey, next, broadcast: true);
                ApplyNativeSpeakerVolume(tvComp, tvKey);
                ShowVolumeToast($"TV Volume (synced): {Mathf.RoundToInt(next * 100f)}%");
            }
        }

        public static void DrawHud()
        {
            if (Event.current.type != EventType.Repaint) return;

            bool showToast = !string.IsNullOrEmpty(_toastText) && Time.realtimeSinceStartup <= _toastUntil;
            var lookedTv = !RadioMediaUI.IsOpen ? GetTargetTvForVolume() : null;
            bool tvFocused = false;
            try { tvFocused = (_kbFocusedField?.GetValue(null) as UnityEngine.Object) != null; } catch { }

            if (!showToast && (lookedTv == null || tvFocused))
                return;

            if (_toastBg == null)
            {
                _toastBg = new Texture2D(1, 1);
                _toastBg.SetPixel(0, 0, new Color(0.06f, 0.07f, 0.09f, 0.82f));
                _toastBg.Apply();
                _toastBox = new GUIStyle(GUI.skin.box);
                _toastBox.normal.background = _toastBg;
                _toastLabel = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 15,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter
                };
                _toastLabel.normal.textColor = new Color(0.95f, 0.97f, 1f);
            }

            string msg;
            if (showToast)
            {
                msg = _toastText;
            }
            else
            {
                uint tvKey = GetTvKey(lookedTv);
                int pct = Mathf.RoundToInt(MpVolumeSync.GetTvVolume(tvKey) * 100f);
                msg = $"[ / ] or Num-/+ — TV Volume (synced): {pct}%";
            }

            float scale = Mathf.Max(1f, Screen.height / 1080f);
            float w = 440f * scale;
            float h = 30f * scale;
            var r = new Rect((Screen.width - w) * 0.5f, Screen.height - 215f * scale, w, h);
            GUI.Box(r, GUIContent.none, _toastBox);
            GUI.Label(r, msg, _toastLabel);
        }
    }
}
