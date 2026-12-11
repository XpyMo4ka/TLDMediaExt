using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TLDRevamp.Multiplayer;
using UnityEngine;

namespace TLDMediaExt
{
    public sealed class SyncedRadioState
    {
        public uint RadioKey;
        public bool CustomModeActive;
        public bool Paused;
        public bool LoopTrack;
        public double StartSessionTime;
        public float PausedAtSec;
        public string Title;
        public string SourceUrl;
        public string VideoId;
        public bool IsDirectAudio;
    }

    public sealed class SyncedTvMediaState
    {
        public uint TvKey;
        public bool Paused;
        public bool IsLive;
        public float MediaTime;
        public float PlaybackRate;
        public double SentSessionTime;
        public string PageKey;
        public float ReceivedRealtime;
    }

    /// Synchronizes TV volume, TV media playback (time/play/pause), Radio volume, AND full Radio playback state
    /// (11-char YouTube VideoId or validated remote audio URL, play/pause, loop, and MpApi.SessionTime timestamp)
    /// across all players via TLD-RevaMP MpApi.
    /// Soft-dependency safe: works seamlessly in single-player if TLDRevamp.Multiplayer is absent.
    internal static class MpVolumeSync
    {
        public static bool RevampAvailable { get; private set; }
        public static object ModInfoObj => _modInfoObj;
        public static bool InMultiplayerSession => RevampAvailable && InSessionSafe();
        public static double SessionTime => RevampAvailable ? SessionTimeSafe() : Time.realtimeSinceStartupAsDouble;
        public static int MyPlayerId => RevampAvailable ? MyPlayerIdSafe() : -1;
        public static bool IsHost => !RevampAvailable || IsHostSafe();

        private static readonly Dictionary<uint, float> TvVolumes = new Dictionary<uint, float>();
        private static readonly Dictionary<uint, float> RadioVolumes = new Dictionary<uint, float>();
        private static readonly Dictionary<uint, SyncedRadioState> LatestRadioStates = new Dictionary<uint, SyncedRadioState>();
        private static readonly Dictionary<uint, SyncedTvMediaState> LatestTvMediaStates = new Dictionary<uint, SyncedTvMediaState>();

        private static object _modInfoObj;
        private static bool _requestedSyncInSession;
        private static bool _receivedAnySync;
        private static int _syncRequestRetries;
        private static float _nextSyncRequestAt;
        private static float _pendingFollowupSyncAt = -1f;
        private static float _lastBroadcastAt;

        public static void Initialize()
        {
            if (AccessTools.TypeByName("TLDRevamp.Multiplayer.MpApi") == null)
            {
                RevampAvailable = false;
                return;
            }

            try
            {
                RegisterSafe();
                RevampAvailable = true;
                Plugin.Log.LogInfo("MpVolumeSync: registered with TLD-RevaMP MpApi (volume + radio playback sync enabled).");
            }
            catch (Exception ex)
            {
                RevampAvailable = false;
                Plugin.Log.LogWarning("MpVolumeSync: TLD-RevaMP registration skipped: " + ex.Message);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RegisterSafe()
        {
            var mod = MpApi.RegisterMod(Plugin.Guid, Plugin.Name, Plugin.Version, typeof(Plugin).Assembly);
            _modInfoObj = mod;
            MpApi.OnEvent(mod, "tvvol", OnTvVolEvent);
            MpApi.OnEvent(mod, "tvmedia", OnTvMediaEvent);
            MpApi.OnEvent(mod, "radiovol", OnRadioVolEvent);
            MpApi.OnEvent(mod, "radiostate", OnRadioStateEvent);
            MpApi.OnEvent(mod, "volreq", OnSyncRequest);
            MpApi.PlayerJoined += OnPlayerJoined;
            MpApi.SessionStarted += OnSessionStarted;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnPlayerJoined(PlayerInfo p)
        {
            BroadcastFullSyncSnapshot();
            _pendingFollowupSyncAt = Time.realtimeSinceStartup + 2.0f;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnSessionStarted()
        {
            _requestedSyncInSession = false;
            _receivedAnySync = false;
            _syncRequestRetries = 0;
            _nextSyncRequestAt = 0f;
            if (MpApi.IsHost)
                BroadcastFullSyncSnapshot();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool InSessionSafe() => MpApi.Available && MpApi.InSession;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static double SessionTimeSafe() => MpApi.InSession ? MpApi.SessionTime : Time.realtimeSinceStartupAsDouble;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int MyPlayerIdSafe() => MpApi.InSession ? MpApi.MyPlayerId : -1;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsHostSafe() => !MpApi.InSession || MpApi.IsHost;

        public static void Tick()
        {
            if (!RevampAvailable || _modInfoObj == null) return;

            bool inSess = InSessionSafe();
            float now = Time.realtimeSinceStartup;

            if (inSess)
            {
                if (!_requestedSyncInSession)
                {
                    _requestedSyncInSession = true;
                    _receivedAnySync = false;
                    _syncRequestRetries = 0;
                    _nextSyncRequestAt = now + 2.0f;
                    RequestSyncSafe();
                }
                else if (!_receivedAnySync && !IsHost && _syncRequestRetries < 3 && now >= _nextSyncRequestAt)
                {
                    _syncRequestRetries++;
                    _nextSyncRequestAt = now + 2.5f;
                    RequestSyncSafe();
                }

                if (_pendingFollowupSyncAt > 0f && now >= _pendingFollowupSyncAt)
                {
                    _pendingFollowupSyncAt = -1f;
                    BroadcastFullSyncSnapshot();
                }
            }
            else if (_requestedSyncInSession)
            {
                _requestedSyncInSession = false;
                _receivedAnySync = false;
                _syncRequestRetries = 0;
                _pendingFollowupSyncAt = -1f;
                LatestRadioStates.Clear();
                LatestTvMediaStates.Clear();
            }
        }

        public static uint GetObjectKey(GameObject go, tosaveitemscript toSave = null)
        {
            if (go != null && RevampAvailable)
            {
                uint netId = GetWorldObjectIdSafe(go);
                if (netId != 0) return netId;
            }
            if (toSave != null && toSave.idInSave != 0)
                return (uint)toSave.idInSave;
            return go != null ? (uint)go.GetInstanceID() : 0u;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static uint GetWorldObjectIdSafe(GameObject go)
        {
            try { return MpApi.WorldObjectId(go); }
            catch { return 0u; }
        }

        public static float GetTvVolume(uint tvKey)
        {
            if (tvKey != 0 && TvVolumes.TryGetValue(tvKey, out float v))
                return v;
            return Plugin.TvMasterVolume.Value;
        }

        public static void SetTvVolume(uint tvKey, float volume, bool broadcast = true)
        {
            volume = Mathf.Clamp01(volume);
            if (tvKey == 0) Plugin.TvMasterVolume.Value = volume;
            else TvVolumes[tvKey] = volume;

            if (broadcast && InMultiplayerSession && _modInfoObj != null)
            {
                float now = Time.realtimeSinceStartup;
                if (now - _lastBroadcastAt >= 0.05f)
                {
                    _lastBroadcastAt = now;
                    SendVolEventSafe("tvvol", tvKey, volume);
                }
            }
        }

        public static float GetRadioVolume(uint radioKey)
        {
            if (radioKey != 0 && RadioVolumes.TryGetValue(radioKey, out float v))
                return v;
            return Plugin.RadioMasterVolume.Value;
        }

        public static void SetRadioVolume(uint radioKey, float volume, bool broadcast = true)
        {
            volume = Mathf.Clamp(volume, 0f, 1.5f);
            if (radioKey == 0) Plugin.RadioMasterVolume.Value = volume;
            else RadioVolumes[radioKey] = volume;

            if (broadcast && InMultiplayerSession && _modInfoObj != null)
            {
                float now = Time.realtimeSinceStartup;
                if (now - _lastBroadcastAt >= 0.05f)
                {
                    _lastBroadcastAt = now;
                    SendVolEventSafe("radiovol", radioKey, volume);
                }
            }
        }

        public static void BroadcastTvMediaState(SyncedTvMediaState state)
        {
            if (state == null || state.TvKey == 0) return;
            LatestTvMediaStates[state.TvKey] = state;

            if (!InMultiplayerSession || _modInfoObj == null) return;
            SendTvMediaStateSafe(state);
        }

        public static bool TryGetTvMediaState(uint tvKey, out SyncedTvMediaState state)
        {
            return LatestTvMediaStates.TryGetValue(tvKey, out state) && state != null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SendTvMediaStateSafe(SyncedTvMediaState st)
        {
            try
            {
                MpApi.SendEvent((ModInfo)_modInfoObj, "tvmedia", w =>
                {
                    w.UInt(st.TvKey);
                    byte flags = (byte)((st.Paused ? 1 : 0) | (st.IsLive ? 2 : 0));
                    w.Byte(flags);
                    w.Float(st.MediaTime);
                    w.Float(st.PlaybackRate);
                    w.Double(st.SentSessionTime);
                    w.String(st.PageKey ?? "");
                }, EventTarget.Others);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("MpVolumeSync: SendTvMediaState failed: " + ex.Message);
            }
        }

        public static void BroadcastRadioState(SyncedRadioState state)
        {
            if (state == null || state.RadioKey == 0) return;

            if (state.CustomModeActive)
            {
                if (state.IsDirectAudio)
                {
                    if (!MediaMath.IsSafeRemoteDirectAudioUrl(state.SourceUrl))
                        return;
                }
                else
                {
                    if (!MediaMath.IsValidYouTubeId(state.VideoId))
                        return;
                }
            }

            LatestRadioStates[state.RadioKey] = state;

            if (!InMultiplayerSession || _modInfoObj == null) return;
            SendRadioStateSafe(state);
        }

        public static bool TryTakePendingRadioState(uint radioKey, out SyncedRadioState state)
        {
            return LatestRadioStates.TryGetValue(radioKey, out state) && state != null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SendVolEventSafe(string evtName, uint key, float volume)
        {
            try
            {
                MpApi.SendEvent((ModInfo)_modInfoObj, evtName, w =>
                {
                    w.UInt(key);
                    w.Float(volume);
                }, EventTarget.Others);
            }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SendRadioStateSafe(SyncedRadioState st)
        {
            try
            {
                MpApi.SendEvent((ModInfo)_modInfoObj, "radiostate", w =>
                {
                    w.UInt(st.RadioKey);
                    byte flags = (byte)(
                        (st.CustomModeActive ? 1 : 0) |
                        (st.Paused ? 2 : 0) |
                        (st.LoopTrack ? 4 : 0) |
                        (st.IsDirectAudio ? 8 : 0));
                    w.Byte(flags);
                    w.Double(st.StartSessionTime);
                    w.Float(st.PausedAtSec);
                    w.String(st.Title ?? "");
                    // Security: never send raw yt-dlp URLs for YouTube tracks; send ONLY the 11-char VideoId.
                    // Direct HTTP/HTTPS audio stream URLs are sent only when IsDirectAudio is set and validated on receipt.
                    w.String(st.IsDirectAudio ? (st.SourceUrl ?? "") : "");
                    w.String(st.IsDirectAudio ? "" : (st.VideoId ?? ""));
                }, EventTarget.Others);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("MpVolumeSync: SendRadioState failed: " + ex.Message);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RequestSyncSafe()
        {
            try
            {
                MpApi.SendEvent((ModInfo)_modInfoObj, "volreq", w => w.Byte(1), EventTarget.Others);
            }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnTvVolEvent(ModEvent e)
        {
            uint key = e.Data.UInt();
            float rawVol = e.Data.Float();
            if (!e.Data.IsValid) return;

            _receivedAnySync = true;
            float vol = Mathf.Clamp01(rawVol);
            if (key == 0)
            {
                Plugin.TvMasterVolume.Value = vol;
                TvAudioAddon.ShowVolumeToast($"TV Volume (global): {Mathf.RoundToInt(vol * 100f)}%");
            }
            else
            {
                TvVolumes[key] = vol;
                TvAudioAddon.ShowVolumeToast($"TV Volume (synced): {Mathf.RoundToInt(vol * 100f)}%");
            }
            TvAudioAddon.RefreshAllNativeVolumes();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnTvMediaEvent(ModEvent e)
        {
            uint tvKey = e.Data.UInt();
            byte flags = e.Data.Byte();
            float mediaTime = e.Data.Float();
            float rate = e.Data.Float();
            double sentSess = e.Data.Double();
            string pageKey = e.Data.String();
            if (!e.Data.IsValid || tvKey == 0) return;

            _receivedAnySync = true;
            if (mediaTime < 0f) mediaTime = 0f;
            if (rate < 0.25f || rate > 4f) rate = 1f;

            var st = new SyncedTvMediaState
            {
                TvKey = tvKey,
                Paused = (flags & 1) != 0,
                IsLive = (flags & 2) != 0,
                MediaTime = mediaTime,
                PlaybackRate = rate,
                SentSessionTime = sentSess,
                PageKey = pageKey ?? "",
                ReceivedRealtime = Time.realtimeSinceStartup
            };

            LatestTvMediaStates[tvKey] = st;
            TvAudioAddon.OnRemoteMediaState(st);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnRadioVolEvent(ModEvent e)
        {
            uint key = e.Data.UInt();
            float rawVol = e.Data.Float();
            if (!e.Data.IsValid) return;

            _receivedAnySync = true;
            float vol = Mathf.Clamp(rawVol, 0f, 1.5f);
            if (key == 0) Plugin.RadioMasterVolume.Value = vol;
            else RadioVolumes[key] = vol;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnRadioStateEvent(ModEvent e)
        {
            uint radioKey = e.Data.UInt();
            byte flags = e.Data.Byte();
            double startSessTime = e.Data.Double();
            float pausedAt = e.Data.Float();
            string title = e.Data.String();
            string directUrl = e.Data.String();
            string videoId = e.Data.String();
            if (!e.Data.IsValid || radioKey == 0) return;

            _receivedAnySync = true;
            bool customActive = (flags & 1) != 0;
            bool isDirectAudio = (flags & 8) != 0;
            string rebuiltUrl = "";
            string cleanVideoId = "";

            if (customActive)
            {
                if (isDirectAudio)
                {
                    if (!MediaMath.IsSafeRemoteDirectAudioUrl(directUrl))
                    {
                        Plugin.Log.LogWarning($"MpVolumeSync: rejected unsafe direct audio URL from player {e.From}.");
                        return;
                    }
                    rebuiltUrl = directUrl.Trim();
                }
                else
                {
                    if (!MediaMath.IsValidYouTubeId(videoId))
                    {
                        Plugin.Log.LogWarning($"MpVolumeSync: rejected invalid YouTube VideoId from player {e.From}.");
                        return;
                    }
                    cleanVideoId = videoId;
                    rebuiltUrl = MediaMath.BuildSafeYouTubeUrl(cleanVideoId);
                }
            }

            var st = new SyncedRadioState
            {
                RadioKey = radioKey,
                CustomModeActive = customActive,
                Paused = (flags & 2) != 0,
                LoopTrack = (flags & 4) != 0,
                IsDirectAudio = isDirectAudio,
                StartSessionTime = startSessTime,
                PausedAtSec = Mathf.Max(0f, pausedAt),
                Title = title ?? "",
                SourceUrl = rebuiltUrl,
                VideoId = cleanVideoId
            };

            LatestRadioStates[radioKey] = st;
            RadioMediaController.ApplyRemoteRadioState(st);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OnSyncRequest(ModEvent e)
        {
            BroadcastFullSyncSnapshot();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BroadcastFullSyncSnapshot()
        {
            if (_modInfoObj == null || !InMultiplayerSession) return;

            if (MpApi.IsHost)
            {
                SendVolEventSafe("tvvol", 0u, Plugin.TvMasterVolume.Value);
                SendVolEventSafe("radiovol", 0u, Plugin.RadioMasterVolume.Value);

                foreach (var kv in TvVolumes)
                    SendVolEventSafe("tvvol", kv.Key, kv.Value);
                foreach (var kv in RadioVolumes)
                    SendVolEventSafe("radiovol", kv.Key, kv.Value);
            }

            // Broadcast all locally active radio playback states AND cached active states (e.g., host relaying)
            var sentRadios = new HashSet<uint>();
            foreach (var st in RadioMediaController.GetAllActiveStatesForSync())
            {
                if (sentRadios.Add(st.RadioKey))
                    SendRadioStateSafe(st);
            }
            if (MpApi.IsHost)
            {
                foreach (var kv in LatestRadioStates)
                {
                    if (kv.Value != null && kv.Value.CustomModeActive && sentRadios.Add(kv.Key))
                        SendRadioStateSafe(kv.Value);
                }
            }

            foreach (var kv in LatestTvMediaStates)
            {
                if (kv.Value != null && Time.realtimeSinceStartup - kv.Value.ReceivedRealtime < 60f)
                    SendTvMediaStateSafe(kv.Value);
            }
        }
    }
}
