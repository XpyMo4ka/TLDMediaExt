using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Networking;

namespace TLDMediaExt
{
    public sealed class RadioSession
    {
        public radioscript Radio;
        public AudioSource Source;
        public readonly List<TrackItem> Queue = new List<TrackItem>();
        public int CurrentIndex = -1;
        public bool CustomModeActive;
        public bool UserPaused;
        public bool LoopTrack;
        public bool Shuffle;
        public bool IsLoading;
        public string Status = "Ready (Vanilla FM/AM Radio)";
        public AudioClip CurrentClip;
        public double StartSessionTime;
        public float PausedAtSec;
        internal int LoadGeneration;

        internal bool HasStartedPlayback;
        internal bool TrackFinished;
        internal bool TrackFailed;
        internal bool WasPowered;

        public TrackItem CurrentTrack =>
            (CurrentIndex >= 0 && CurrentIndex < Queue.Count) ? Queue[CurrentIndex] : null;
    }

    /// Manages 3D spatial custom audio playback on any in-game radioscript,
    /// with TLD-RevaMP multiplayer synchronization (11-char YouTube VideoId or validated audio URL,
    /// play/pause, loop, and MpApi.SessionTime timestamp).
    internal static class RadioMediaController
    {
        private static readonly Dictionary<radioscript, RadioSession> Sessions = new Dictionary<radioscript, RadioSession>();
        private static readonly Dictionary<uint, SyncedRadioState> PendingRemoteStates = new Dictionary<uint, SyncedRadioState>();
        private static readonly List<radioscript> DeadRadios = new List<radioscript>();
        private static readonly List<uint> ResolvedPendingKeys = new List<uint>();
        private static readonly System.Random Rng = new System.Random();
        private static float _nextPendingCheckAt;

        public static RadioSession GetOrCreateSession(radioscript radio)
        {
            if (radio == null) return null;
            if (Sessions.TryGetValue(radio, out var s) && s != null)
            {
                EnsureAudioSource(s);
                return s;
            }

            s = new RadioSession { Radio = radio, WasPowered = IsRadioPowered(radio) };
            EnsureAudioSource(s);
            Sessions[radio] = s;

            uint key = MpVolumeSync.GetObjectKey(radio.gameObject, radio.tosave);
            if (key != 0 && PendingRemoteStates.TryGetValue(key, out var pending))
            {
                PendingRemoteStates.Remove(key);
                ApplyRemoteToRadio(radio, pending);
            }

            return s;
        }

        public static bool TryGetActiveSession(radioscript radio, out RadioSession session)
        {
            if (radio != null && Sessions.TryGetValue(radio, out session) && session != null && session.CustomModeActive)
                return true;
            session = null;
            return false;
        }

        private static void EnsureAudioSource(RadioSession s)
        {
            if (s.Radio == null || s.Source != null) return;

            var child = new GameObject("TLDMediaExt_RadioAudio");
            child.transform.SetParent(s.Radio.transform, false);
            child.transform.localPosition = Vector3.zero;

            var src = child.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = false;

            AudioSource template = s.Radio.SC != null ? s.Radio.SC : s.Radio.SS;
            if (template != null)
            {
                src.spatialBlend = template.spatialBlend;
                src.minDistance = template.minDistance;
                src.maxDistance = template.maxDistance;
                src.rolloffMode = template.rolloffMode;
                src.dopplerLevel = template.dopplerLevel;
                src.spread = template.spread;
                src.outputAudioMixerGroup = template.outputAudioMixerGroup;
                src.priority = template.priority;
            }
            else
            {
                src.spatialBlend = 1f;
                src.minDistance = 1f;
                src.maxDistance = 25f;
                src.rolloffMode = AudioRolloffMode.Logarithmic;
            }

            s.Source = src;
        }

        private static void ClearCurrentClip(RadioSession session)
        {
            if (session == null) return;
            session.HasStartedPlayback = false;
            session.TrackFinished = false;
            session.TrackFailed = false;

            if (session.Source != null)
            {
                if (session.Source.isPlaying)
                    session.Source.Stop();
                session.Source.clip = null;
            }

            if (session.CurrentClip != null)
            {
                UnityEngine.Object.Destroy(session.CurrentClip);
                session.CurrentClip = null;
            }
        }

        public static void SubmitInput(RadioSession session, string rawInput, bool playImmediately)
        {
            if (session == null) return;
            var parsed = MediaMath.ParseInput(rawInput);

            switch (parsed.Kind)
            {
                case MediaInputKind.Invalid:
                    session.Status = "Enter a YouTube link, Spotify link, or track name.";
                    return;

                case MediaInputKind.DirectAudioUrl:
                    if (!MediaMath.IsSafeRemoteDirectAudioUrl(parsed.NormalizedUrl))
                    {
                        session.Status = "Blocked unsafe or local direct audio URL.";
                        return;
                    }
                    EnqueueTracks(session, new List<TrackItem>
                    {
                        new TrackItem
                        {
                            Title = Path.GetFileName(parsed.NormalizedUrl) ?? parsed.NormalizedUrl,
                            SourceUrl = parsed.NormalizedUrl,
                            IsDirectAudio = true
                        }
                    }, playImmediately);
                    return;

                case MediaInputKind.YouTubeVideo:
                    EnqueueTracks(session, new List<TrackItem>
                    {
                        new TrackItem
                        {
                            VideoId = parsed.Id,
                            Title = "YouTube: " + parsed.Id,
                            SourceUrl = MediaMath.BuildSafeYouTubeUrl(parsed.Id)
                        }
                    }, playImmediately);
                    return;

                case MediaInputKind.SearchQuery:
                    EnqueueTracks(session, new List<TrackItem>
                    {
                        new TrackItem
                        {
                            Title = parsed.Raw,
                            SourceUrl = ""
                        }
                    }, playImmediately);
                    return;

                case MediaInputKind.YouTubePlaylist:
                    session.Status = "Loading YouTube playlist...";
                    session.IsLoading = true;
                    AudioToolsManager.ResolveYouTubePlaylist(parsed.NormalizedUrl, (tracks, err) =>
                    {
                        session.IsLoading = false;
                        if (err != null || tracks == null || tracks.Count == 0)
                        {
                            session.Status = err ?? "Playlist is empty.";
                            return;
                        }
                        session.Status = $"Added {tracks.Count} track(s) from YouTube.";
                        EnqueueTracks(session, tracks, playImmediately);
                    });
                    return;

                case MediaInputKind.SpotifyLink:
                    session.Status = "Reading Spotify link...";
                    session.IsLoading = true;
                    SpotifyAuthService.ResolvePublicSpotifyLink(parsed.SubKind, parsed.Id, (spTracks, err) =>
                    {
                        session.IsLoading = false;
                        if (err != null || spTracks == null || spTracks.Count == 0)
                        {
                            session.Status = err ?? "No tracks found.";
                            return;
                        }
                        EnqueueSpotifyTracks(session, spTracks, playImmediately);
                    });
                    return;
            }
        }

        public static void EnqueueSpotifyTracks(RadioSession session, List<SpotifyTrackInfo> spTracks, bool playImmediately)
        {
            if (session == null || spTracks == null || spTracks.Count == 0) return;
            var items = new List<TrackItem>(spTracks.Count);
            for (int i = 0; i < spTracks.Count; i++)
            {
                string display = spTracks[i].DisplayName;
                items.Add(new TrackItem
                {
                    Title = display,
                    DurationSec = spTracks[i].DurationSec,
                    SourceUrl = ""
                });
            }
            session.Status = $"Added {items.Count} track(s) from Spotify.";
            EnqueueTracks(session, items, playImmediately);
        }

        public static void EnqueueTracks(RadioSession session, List<TrackItem> tracks, bool playImmediately)
        {
            if (session == null || tracks == null || tracks.Count == 0) return;

            int startIdx = session.Queue.Count;
            session.Queue.AddRange(tracks);

            if (playImmediately || !session.CustomModeActive || session.CurrentIndex < 0)
            {
                PlayIndex(session, startIdx, broadcast: true);
            }
        }

        public static void PlayIndex(RadioSession session, int index, bool broadcast = true)
        {
            if (session == null || index < 0 || index >= session.Queue.Count)
                return;

            EnsureAudioSource(session);
            ClearCurrentClip(session);

            session.CustomModeActive = true;
            session.UserPaused = false;
            session.CurrentIndex = index;
            session.PausedAtSec = 0f;
            session.StartSessionTime = MpVolumeSync.SessionTime;
            int gen = ++session.LoadGeneration;

            TrackItem track = session.Queue[index];
            session.IsLoading = true;
            session.Status = "Loading: " + track.Title + "...";

            // Resolve search queries / Spotify titles to an 11-char YouTube VideoId BEFORE broadcasting
            // so only safe VideoIds ever travel across multiplayer.
            if (!track.IsDirectAudio && !MediaMath.IsValidYouTubeId(track.VideoId))
            {
                string searchText = string.IsNullOrEmpty(track.Title) ? track.SourceUrl : track.Title;
                AudioToolsManager.ResolveSearchToVideoId(searchText, (videoId, resolvedTitle, err) =>
                {
                    if (gen != session.LoadGeneration) return;

                    if (err != null || !MediaMath.IsValidYouTubeId(videoId))
                    {
                        session.IsLoading = false;
                        session.TrackFailed = true;
                        session.Status = err ?? "Failed to find track on YouTube.";
                        return;
                    }

                    track.VideoId = videoId;
                    track.SourceUrl = MediaMath.BuildSafeYouTubeUrl(videoId);
                    if (!string.IsNullOrEmpty(resolvedTitle) && string.IsNullOrEmpty(track.Title))
                        track.Title = resolvedTitle;

                    StartDownloadForTrack(session, track, gen, broadcast);
                });
                return;
            }

            StartDownloadForTrack(session, track, gen, broadcast);
        }

        private static void StartDownloadForTrack(RadioSession session, TrackItem track, int gen, bool broadcast)
        {
            if (broadcast)
                BroadcastSession(session);

            AudioToolsManager.DownloadTrackAudio(track, (fileOrUrl, err) =>
            {
                if (gen != session.LoadGeneration) return;

                if (err != null || string.IsNullOrEmpty(fileOrUrl))
                {
                    session.IsLoading = false;
                    session.TrackFailed = true;
                    session.Status = err ?? "Failed to load track.";
                    return;
                }

                if (broadcast)
                {
                    session.StartSessionTime = MpVolumeSync.SessionTime;
                    BroadcastSession(session);
                }

                if (Plugin.Runner != null)
                    Plugin.Runner.StartCoroutine(LoadAndPlayAudioCoroutine(session, track, fileOrUrl, gen));
            });
        }

        private static IEnumerator LoadAndPlayAudioCoroutine(RadioSession session, TrackItem track, string fileOrUrl, int gen)
        {
            string uri = track.IsDirectAudio
                ? fileOrUrl
                : ("file:///" + fileOrUrl.Replace('\\', '/'));

            AudioType audioType = GuessAudioType(fileOrUrl);

            using (var req = UnityWebRequestMultimedia.GetAudioClip(uri, audioType))
            {
                if (req.downloadHandler is DownloadHandlerAudioClip dh)
                    dh.streamAudio = true;

                yield return req.SendWebRequest();

                if (gen != session.LoadGeneration) yield break;

                session.IsLoading = false;

                if (req.result != UnityWebRequest.Result.Success)
                {
                    session.TrackFailed = true;
                    session.Status = "Audio playback error: " + req.error;
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(req);
                if (clip == null)
                {
                    session.TrackFailed = true;
                    session.Status = "Failed to decode audio.";
                    yield break;
                }

                if (session.CurrentClip != null)
                    UnityEngine.Object.Destroy(session.CurrentClip);

                session.CurrentClip = clip;
                session.TrackFailed = false;
                session.TrackFinished = false;
                EnsureAudioSource(session);

                if (session.Source != null)
                {
                    session.Source.clip = clip;
                    session.Source.loop = session.LoopTrack;

                    float targetTime = session.UserPaused
                        ? session.PausedAtSec
                        : (float)Math.Max(0.0, MpVolumeSync.SessionTime - session.StartSessionTime);

                    if (clip.length > 0.5f)
                    {
                        if (session.LoopTrack && targetTime >= clip.length)
                            targetTime %= clip.length;
                        else if (targetTime >= clip.length - 0.25f)
                        {
                            session.TrackFinished = true;
                            session.HasStartedPlayback = true;
                            session.Status = "Finished: " + track.Title;
                            yield break;
                        }
                        targetTime = Mathf.Clamp(targetTime, 0f, Math.Max(0f, clip.length - 0.25f));
                    }

                    try { session.Source.time = targetTime; } catch { }

                    if (session.UserPaused)
                    {
                        session.Status = "Paused: " + track.Title;
                    }
                    else if (IsRadioPowered(session.Radio))
                    {
                        session.Source.Play();
                        session.HasStartedPlayback = true;
                        session.Status = "Playing: " + track.Title;
                    }
                    else
                    {
                        session.Status = "Turn on the radio volume knob! (" + track.Title + ")";
                    }
                }
            }
        }

        private static AudioType GuessAudioType(string pathOrUrl)
        {
            string lower = (pathOrUrl ?? "").ToLowerInvariant();
            if (lower.Contains(".ogg") || lower.Contains(".oga")) return AudioType.OGGVORBIS;
            if (lower.Contains(".wav")) return AudioType.WAV;
            return AudioType.MPEG;
        }

        public static bool IsRadioPowered(radioscript radio)
        {
            if (radio == null) return false;
            if (!radio.ON) return false;
            if (radio.electronics != null && radio.electronics.output <= mainscript.lightTurnOffValue)
                return false;
            return true;
        }

        public static void TogglePause(RadioSession session, bool broadcast = true)
        {
            if (session == null || !session.CustomModeActive || session.Source == null) return;
            session.UserPaused = !session.UserPaused;
            if (session.UserPaused)
            {
                session.PausedAtSec = session.Source.time;
                if (session.Source.isPlaying) session.Source.Pause();
                session.Status = "Paused: " + (session.CurrentTrack?.Title ?? "");
            }
            else
            {
                session.TrackFinished = false;
                session.StartSessionTime = MpVolumeSync.SessionTime - session.PausedAtSec;
                if (IsRadioPowered(session.Radio) && session.Source.clip != null && !session.TrackFailed)
                {
                    try { session.Source.time = Mathf.Clamp(session.PausedAtSec, 0f, Math.Max(0f, session.Source.clip.length - 0.25f)); } catch { }
                    session.Source.UnPause();
                    if (!session.Source.isPlaying)
                        session.Source.Play();
                    session.HasStartedPlayback = true;
                    session.Status = "Playing: " + (session.CurrentTrack?.Title ?? "");
                }
            }

            if (broadcast)
                BroadcastSession(session);
        }

        public static void SeekTo(RadioSession session, float targetSec, bool broadcast = true)
        {
            if (session == null || !session.CustomModeActive || session.Source == null || session.Source.clip == null)
                return;

            float maxSeek = Math.Max(0f, session.Source.clip.length - 0.25f);
            float clamped = Mathf.Clamp(targetSec, 0f, maxSeek);
            try { session.Source.time = clamped; } catch { }
            session.PausedAtSec = clamped;
            session.StartSessionTime = MpVolumeSync.SessionTime - clamped;
            session.TrackFinished = false;

            if (!session.UserPaused && !session.TrackFailed && IsRadioPowered(session.Radio) && !session.Source.isPlaying)
            {
                session.Source.Play();
                session.HasStartedPlayback = true;
            }

            if (broadcast)
                BroadcastSession(session);
        }

        public static void SetLoop(RadioSession session, bool loop, bool broadcast = true)
        {
            if (session == null) return;
            session.LoopTrack = loop;
            if (session.Source != null) session.Source.loop = loop;
            if (loop && session.TrackFinished && session.Source != null && session.Source.clip != null && !session.TrackFailed)
            {
                session.TrackFinished = false;
                try { session.Source.time = 0f; } catch { }
                session.StartSessionTime = MpVolumeSync.SessionTime;
                if (!session.UserPaused && IsRadioPowered(session.Radio))
                {
                    session.Source.Play();
                    session.HasStartedPlayback = true;
                }
            }
            if (broadcast && session.CustomModeActive)
                BroadcastSession(session);
        }

        public static void NextTrack(RadioSession session)
        {
            if (session == null || session.Queue.Count == 0) return;
            int next;
            if (session.Shuffle && session.Queue.Count > 1)
            {
                do { next = Rng.Next(session.Queue.Count); } while (next == session.CurrentIndex);
            }
            else
            {
                next = (session.CurrentIndex + 1) % session.Queue.Count;
            }
            PlayIndex(session, next, broadcast: true);
        }

        public static void PrevTrack(RadioSession session)
        {
            if (session == null || session.Queue.Count == 0) return;
            if (session.Source != null && session.Source.time > 4f)
            {
                SeekTo(session, 0f, broadcast: true);
                return;
            }
            int prev = session.CurrentIndex - 1;
            if (prev < 0) prev = session.Queue.Count - 1;
            PlayIndex(session, prev, broadcast: true);
        }

        public static void ReturnToVanillaRadio(RadioSession session, bool broadcast = true)
        {
            if (session == null) return;
            session.LoadGeneration++;
            session.CustomModeActive = false;
            session.UserPaused = false;
            session.IsLoading = false;
            ClearCurrentClip(session);
            session.Status = "Vanilla FM/AM Radio";

            if (broadcast)
                BroadcastSession(session);
        }

        public static void BroadcastSession(RadioSession session)
        {
            if (session == null || session.Radio == null) return;
            var st = BuildSyncedState(session);
            if (st != null)
                MpVolumeSync.BroadcastRadioState(st);
        }

        private static SyncedRadioState BuildSyncedState(RadioSession s)
        {
            if (s == null || s.Radio == null) return null;
            uint key = MpVolumeSync.GetObjectKey(s.Radio.gameObject, s.Radio.tosave);
            if (key == 0) return null;

            var tr = s.CurrentTrack;
            return new SyncedRadioState
            {
                RadioKey = key,
                CustomModeActive = s.CustomModeActive,
                Paused = s.UserPaused,
                LoopTrack = s.LoopTrack,
                StartSessionTime = s.StartSessionTime,
                PausedAtSec = s.UserPaused ? s.PausedAtSec : (s.Source != null ? s.Source.time : 0f),
                Title = tr?.Title ?? "",
                SourceUrl = tr != null && tr.IsDirectAudio ? (tr.SourceUrl ?? "") : "",
                VideoId = tr != null && !tr.IsDirectAudio ? (tr.VideoId ?? "") : "",
                IsDirectAudio = tr != null && tr.IsDirectAudio
            };
        }

        public static List<SyncedRadioState> GetAllActiveStatesForSync()
        {
            var list = new List<SyncedRadioState>();
            foreach (var kv in Sessions)
            {
                if (kv.Key != null && kv.Value != null && kv.Value.CustomModeActive)
                {
                    var st = BuildSyncedState(kv.Value);
                    if (st != null) list.Add(st);
                }
            }
            return list;
        }

        public static void ApplyRemoteRadioState(SyncedRadioState st)
        {
            if (st == null || st.RadioKey == 0) return;

            var radio = FindRadioByKey(st.RadioKey);
            if (radio == null)
            {
                PendingRemoteStates[st.RadioKey] = st;
                return;
            }

            PendingRemoteStates.Remove(st.RadioKey);
            ApplyRemoteToRadio(radio, st);
        }

        private static void ApplyRemoteToRadio(radioscript radio, SyncedRadioState st)
        {
            var session = GetOrCreateSession(radio);
            if (!st.CustomModeActive)
            {
                ReturnToVanillaRadio(session, broadcast: false);
                return;
            }

            session.LoopTrack = st.LoopTrack;
            if (session.Source != null) session.Source.loop = st.LoopTrack;
            session.StartSessionTime = st.StartSessionTime;
            session.PausedAtSec = st.PausedAtSec;

            bool sameTrack = session.CustomModeActive && session.CurrentTrack != null &&
                             (st.IsDirectAudio
                                 ? session.CurrentTrack.IsDirectAudio && string.Equals(session.CurrentTrack.SourceUrl, st.SourceUrl, StringComparison.Ordinal)
                                 : !session.CurrentTrack.IsDirectAudio && MediaMath.IsValidYouTubeId(st.VideoId) && string.Equals(session.CurrentTrack.VideoId, st.VideoId, StringComparison.Ordinal));

            if (sameTrack)
            {
                session.UserPaused = st.Paused;
                if (session.Source != null && session.Source.clip != null && !session.TrackFailed)
                {
                    if (st.Paused)
                    {
                        try { session.Source.time = Mathf.Clamp(st.PausedAtSec, 0f, Math.Max(0f, session.Source.clip.length - 0.25f)); } catch { }
                        if (session.Source.isPlaying) session.Source.Pause();
                        session.Status = "Paused (synced): " + st.Title;
                    }
                    else
                    {
                        float expected = (float)Math.Max(0.0, MpVolumeSync.SessionTime - st.StartSessionTime);
                        if (session.Source.clip.length > 0.5f)
                        {
                            if (st.LoopTrack && expected >= session.Source.clip.length)
                                expected %= session.Source.clip.length;
                            expected = Mathf.Clamp(expected, 0f, Math.Max(0f, session.Source.clip.length - 0.25f));
                        }
                        if (Mathf.Abs(session.Source.time - expected) > 1.2f)
                        {
                            try { session.Source.time = expected; } catch { }
                            session.TrackFinished = false;
                        }
                        if (IsRadioPowered(radio) && !session.Source.isPlaying && !session.TrackFinished)
                        {
                            session.Source.Play();
                            session.HasStartedPlayback = true;
                        }
                        session.Status = "Playing (synced): " + st.Title;
                    }
                }
                return;
            }

            // New track from remote player — clear previous clip immediately so failed tracks can never replay old audio
            ClearCurrentClip(session);

            var item = new TrackItem
            {
                Title = string.IsNullOrEmpty(st.Title) ? (st.IsDirectAudio ? st.SourceUrl : ("YouTube: " + st.VideoId)) : st.Title,
                SourceUrl = st.SourceUrl,
                VideoId = st.VideoId,
                IsDirectAudio = st.IsDirectAudio
            };

            session.Queue.Add(item);
            int idx = session.Queue.Count - 1;
            session.CustomModeActive = true;
            session.UserPaused = st.Paused;
            session.CurrentIndex = idx;
            session.StartSessionTime = st.StartSessionTime;
            session.PausedAtSec = st.PausedAtSec;
            int gen = ++session.LoadGeneration;

            session.IsLoading = true;
            session.Status = "Syncing: " + item.Title + "...";

            AudioToolsManager.DownloadTrackAudio(item, (fileOrUrl, err) =>
            {
                if (gen != session.LoadGeneration) return;
                if (err != null || string.IsNullOrEmpty(fileOrUrl))
                {
                    session.IsLoading = false;
                    session.TrackFailed = true;
                    session.Status = err ?? "Track sync failed (open U menu to install yt-dlp + Deno + ffmpeg).";
                    return;
                }
                if (Plugin.Runner != null)
                    Plugin.Runner.StartCoroutine(LoadAndPlayAudioCoroutine(session, item, fileOrUrl, gen));
            });
        }

        private static radioscript FindRadioByKey(uint key)
        {
            foreach (var r in Sessions.Keys)
            {
                if (r != null && MpVolumeSync.GetObjectKey(r.gameObject, r.tosave) == key)
                    return r;
            }

            var all = UnityEngine.Object.FindObjectsOfType<radioscript>();
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && MpVolumeSync.GetObjectKey(all[i].gameObject, all[i].tosave) == key)
                    return all[i];
            }
            return null;
        }

        public static void Tick()
        {
            if (PendingRemoteStates.Count > 0 && Time.realtimeSinceStartup >= _nextPendingCheckAt)
            {
                _nextPendingCheckAt = Time.realtimeSinceStartup + 1.5f;
                ResolvedPendingKeys.Clear();
                foreach (var kv in PendingRemoteStates)
                {
                    var r = FindRadioByKey(kv.Key);
                    if (r != null)
                    {
                        ApplyRemoteToRadio(r, kv.Value);
                        ResolvedPendingKeys.Add(kv.Key);
                    }
                }
                for (int i = 0; i < ResolvedPendingKeys.Count; i++)
                    PendingRemoteStates.Remove(ResolvedPendingKeys[i]);
            }

            if (Sessions.Count == 0) return;

            DeadRadios.Clear();
            foreach (var kv in Sessions)
            {
                var radio = kv.Key;
                var s = kv.Value;

                if (radio == null)
                {
                    if (s.CurrentClip != null) UnityEngine.Object.Destroy(s.CurrentClip);
                    DeadRadios.Add(radio);
                    continue;
                }

                // Check for pending remote state if this radio just got a network key
                uint key = MpVolumeSync.GetObjectKey(radio.gameObject, radio.tosave);
                if (!s.CustomModeActive && key != 0 && PendingRemoteStates.TryGetValue(key, out var pending))
                {
                    PendingRemoteStates.Remove(key);
                    ApplyRemoteToRadio(radio, pending);
                    continue;
                }

                if (!s.CustomModeActive || s.Source == null)
                    continue;

                bool powered = IsRadioPowered(radio);
                bool hasClip = s.Source.clip != null;
                var action = hasClip
                    ? MediaMath.EvaluateRadioTick(
                        s.Source.isPlaying,
                        powered,
                        s.WasPowered,
                        s.UserPaused,
                        s.IsLoading,
                        s.TrackFailed,
                        s.TrackFinished,
                        s.HasStartedPlayback,
                        s.LoopTrack,
                        s.Queue.Count)
                    : RadioPlaybackAction.None;

                if (s.Source.isPlaying)
                    s.HasStartedPlayback = true;

                switch (action)
                {
                    case RadioPlaybackAction.Pause:
                        if (s.Source.isPlaying) s.Source.Pause();
                        break;

                    case RadioPlaybackAction.Resume:
                        // In a shared session the track went on while this radio was off (a player who joined
                        // late, or turned the knob later): start where everyone else is, not where it stopped.
                        if (MpVolumeSync.InMultiplayerSession && hasClip && s.Source.clip.length > 0.5f)
                        {
                            float expected = (float)Math.Max(0.0, MpVolumeSync.SessionTime - s.StartSessionTime);
                            if (s.LoopTrack) expected %= s.Source.clip.length;
                            if (expected < s.Source.clip.length - 0.25f)
                                try { s.Source.time = expected; } catch { }
                        }
                        if (s.Source.time > 0.01f) s.Source.UnPause();
                        if (!s.Source.isPlaying) s.Source.Play();
                        s.HasStartedPlayback = true;
                        break;

                    case RadioPlaybackAction.RestartLoop:
                        try { s.Source.time = 0f; } catch { }
                        s.StartSessionTime = MpVolumeSync.SessionTime;
                        s.Source.Play();
                        s.HasStartedPlayback = true;
                        break;

                    case RadioPlaybackAction.AdvanceNext:
                        NextTrack(s);
                        break;

                    case RadioPlaybackAction.MarkFinished:
                        s.TrackFinished = true;
                        s.Status = "Finished: " + (s.CurrentTrack?.Title ?? "");
                        break;
                }

                s.WasPowered = powered;
            }

            for (int i = 0; i < DeadRadios.Count; i++)
                Sessions.Remove(DeadRadios[i]);
        }

        [HarmonyPatch(typeof(radioscript), nameof(radioscript.SetRadio))]
        internal static class RadioSetRadioPatch
        {
            [HarmonyPostfix]
            private static void Postfix(radioscript __instance)
            {
                if (!TryGetActiveSession(__instance, out var s) || s.Source == null)
                    return;

                if (__instance.SS != null) __instance.SS.volume = 0f;
                if (__instance.SC != null) __instance.SC.volume = 0f;
                if (__instance.SC2 != null) __instance.SC2.volume = 0f;

                float knob = __instance.Bvolume != null ? __instance.Bvolume.tunedLerp : 1f;
                float elec = __instance.electronics != null ? Mathf.Clamp01(__instance.electronics.output) : 1f;
                uint radioKey = MpVolumeSync.GetObjectKey(__instance.gameObject, __instance.tosave);
                float syncedVol = MpVolumeSync.GetRadioVolume(radioKey);
                s.Source.volume = Mathf.Clamp01(knob * elec * syncedVol);
            }
        }
    }
}
