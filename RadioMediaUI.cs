using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace TLDMediaExt
{
    /// Handles looking at an in-game radioscript, showing the [U] prompt, and rendering
    /// the tabbed Radio Media UI (YouTube / Link, Spotify OAuth + Public Links, Settings & TV Audio).
    internal static class RadioMediaUI
    {
        public static bool IsOpen { get; private set; }
        public static radioscript LookedRadio { get; private set; }
        public static radioscript ActiveRadio { get; private set; }

        private static int _tab; // 0: YouTube/Link, 1: Spotify, 2: Settings/TV Audio
        private static string _urlInput = "";
        private static string _spotifyLinkInput = "";
        private static string _spotifyClientIdInput = "";
        private static string _spotifySearchInput = "";

        private static Vector2 _queueScroll;
        private static Vector2 _spotifyScroll;
        private static Rect _winRect = new Rect(0, 0, 620, 520);
        private static bool _posInit;

        private static GUIStyle _promptBox;
        private static GUIStyle _promptText;
        private static GUIStyle _winStyle;
        private static GUIStyle _headerStyle;
        private static GUIStyle _labelStyle;
        private static GUIStyle _subStyle;
        private static GUIStyle _btnStyle;
        private static GUIStyle _tabBtn;
        private static GUIStyle _tabBtnActive;
        private static GUIStyle _textFieldStyle;
        private static Texture2D _texBg;
        private static Texture2D _texPanel;
        private static Texture2D _texAccent;
        private static Texture2D _texBtn;
        private static bool _stylesInit;

        public static void Tick()
        {
            if (mainscript.s == null || mainscript.s.player == null)
            {
                if (IsOpen) Close();
                LookedRadio = null;
                return;
            }

            if (IsOpen)
            {
                ApplyCursorUnlock();

                if (ActiveRadio == null || Input.GetKeyDown(KeyCode.Escape))
                {
                    Close();
                    return;
                }

                var cam = mainscript.s.player.Cam;
                if (cam != null && Vector3.Distance(cam.transform.position, ActiveRadio.transform.position) > Plugin.RadioUseRange.Value + 2f)
                {
                    Close();
                }
                return;
            }

            if (TvAudioAddon.IsLookingAtOrUsingTv())
            {
                LookedRadio = null;
                return;
            }

            bool menuBlocked = false;
            try
            {
                menuBlocked = mainscript.s.pauseMenuOpen || mainscript.s.SomeMenuOpen() || mainscript.s.SomeInputSelected();
            }
            catch { }

            if (menuBlocked)
            {
                LookedRadio = null;
                return;
            }

            LookedRadio = RaycastRadio(mainscript.s.player);
            if (LookedRadio != null && Input.GetKeyDown(Plugin.RadioOpenKey.Value))
            {
                Open(LookedRadio);
            }
        }

        private static radioscript RaycastRadio(fpscontroller pl)
        {
            Camera cam = pl.Cam;
            if (cam == null) return null;

            Transform t = cam.transform;
            RaycastHit[] hits = Physics.RaycastAll(t.position, t.forward, Plugin.RadioUseRange.Value, -1, QueryTriggerInteraction.Collide);
            radioscript bestRadio = null;
            float bestRadioDist = float.MaxValue;
            float bestTvDist = float.MaxValue;

            for (int i = 0; i < hits.Length; i++)
            {
                var h = hits[i];
                if (h.collider == null) continue;
                if (h.collider.transform.IsChildOf(pl.transform)) continue;

                var tv = h.collider.GetComponentInParent<displayscript>();
                if (tv != null && h.distance < bestTvDist)
                {
                    bestTvDist = h.distance;
                    continue;
                }

                if (h.distance < bestRadioDist)
                {
                    var r = h.collider.GetComponentInParent<radioscript>();
                    if (r != null)
                    {
                        bestRadioDist = h.distance;
                        bestRadio = r;
                    }
                }
            }

            if (bestTvDist < bestRadioDist)
                return null;
            return bestRadio;
        }

        public static void Open(radioscript radio)
        {
            if (radio == null) return;
            ActiveRadio = radio;
            IsOpen = true;
            _spotifyClientIdInput = Plugin.SpotifyClientId.Value ?? "";
            RadioMediaController.GetOrCreateSession(radio);
            ApplyCursorUnlock();
        }

        public static void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            ActiveRadio = null;
            Plugin.Instance?.Config.Save();
            if (inputscript.i != null)
                inputscript.i.PressedContinue();
        }

        internal static void ApplyCursorUnlock()
        {
            if (mainscript.s != null)
                mainscript.s.crsrLocked = false;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private static void InitStyles()
        {
            if (_stylesInit) return;
            _stylesInit = true;

            _texBg = MakeTex(new Color(0.08f, 0.09f, 0.11f, 0.95f));
            _texPanel = MakeTex(new Color(0.13f, 0.15f, 0.18f, 0.95f));
            _texAccent = MakeTex(new Color(0.12f, 0.68f, 0.35f, 1f));
            _texBtn = MakeTex(new Color(0.20f, 0.23f, 0.28f, 1f));

            _promptBox = new GUIStyle(GUI.skin.box);
            _promptBox.normal.background = _texBg;

            _promptText = new GUIStyle(GUI.skin.label)
            {
                fontSize = 17,
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold
            };
            _promptText.normal.textColor = new Color(0.95f, 0.97f, 1f);

            _winStyle = new GUIStyle(GUI.skin.window);
            _winStyle.normal.background = _texBg;
            _winStyle.onNormal.background = _texBg;
            _winStyle.normal.textColor = Color.white;
            _winStyle.fontSize = 15;
            _winStyle.fontStyle = FontStyle.Bold;

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 15,
                fontStyle = FontStyle.Bold,
                wordWrap = true
            };
            _headerStyle.normal.textColor = new Color(0.95f, 0.97f, 1f);

            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                wordWrap = true
            };
            _labelStyle.normal.textColor = new Color(0.88f, 0.90f, 0.94f);

            _subStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                wordWrap = true
            };
            _subStyle.normal.textColor = new Color(0.65f, 0.70f, 0.76f);

            _btnStyle = new GUIStyle(GUI.skin.button)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                wordWrap = false,
                clipping = TextClipping.Clip
            };
            _btnStyle.normal.background = _texBtn;
            _btnStyle.normal.textColor = Color.white;

            _tabBtn = new GUIStyle(_btnStyle);
            _tabBtnActive = new GUIStyle(_btnStyle);
            _tabBtnActive.normal.background = _texAccent;

            _textFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 13,
                wordWrap = false,
                clipping = TextClipping.Clip
            };
        }

        private static Texture2D MakeTex(Color c)
        {
            var t = new Texture2D(1, 1);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        public static void Draw()
        {
            InitStyles();

            if (!IsOpen && LookedRadio != null)
            {
                if (Event.current.type == EventType.Repaint)
                {
                    float w = 360f;
                    float h = 38f;
                    var r = new Rect((Screen.width - w) * 0.5f, Screen.height - 130f, w, h);
                    GUI.Box(r, GUIContent.none, _promptBox);
                    GUI.Label(r, $"[{Plugin.RadioOpenKey.Value}] Radio: YouTube / Spotify", _promptText);
                }
                return;
            }

            if (!IsOpen || ActiveRadio == null) return;

            if (!_posInit)
            {
                _posInit = true;
                _winRect = new Rect((Screen.width - 620f) * 0.5f, (Screen.height - 540f) * 0.5f, 620f, 540f);
            }

            _winRect = GUI.Window(948271, _winRect, DrawWindow, "TLD Media — Radio (YouTube / Spotify) & TV Audio", _winStyle);
        }

        private static void DrawWindow(int id)
        {
            var session = RadioMediaController.GetOrCreateSession(ActiveRadio);

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("YouTube / Link", _tab == 0 ? _tabBtnActive : _tabBtn, GUILayout.Height(30))) _tab = 0;
            if (GUILayout.Button("Spotify", _tab == 1 ? _tabBtnActive : _tabBtn, GUILayout.Height(30))) _tab = 1;
            if (GUILayout.Button("Settings / TV Audio", _tab == 2 ? _tabBtnActive : _tabBtn, GUILayout.Height(30))) _tab = 2;
            if (GUILayout.Button("X", _btnStyle, GUILayout.Width(34), GUILayout.Height(30))) Close();
            GUILayout.EndHorizontal();

            GUILayout.Space(6);

            DrawNowPlayingBar(session);

            GUILayout.Space(6);

            if (!AudioToolsManager.HasAllTools)
            {
                GUILayout.BeginHorizontal(GUI.skin.box);
                GUILayout.Label(
                    AudioToolsManager.IsInstallingTools
                        ? AudioToolsManager.ToolStatus
                        : "YouTube & Spotify need yt-dlp + Deno + ffmpeg (1-click SHA-256 verified install).",
                    _labelStyle);
                if (!AudioToolsManager.IsInstallingTools && GUILayout.Button("Install", _tabBtnActive, GUILayout.Width(110), GUILayout.Height(26)))
                    AudioToolsManager.StartInstallTools();
                GUILayout.EndHorizontal();
                GUILayout.Space(4);
            }

            if (_tab == 0) DrawYouTubeTab(session);
            else if (_tab == 1) DrawSpotifyTab(session);
            else DrawSettingsTab();

            GUI.DragWindow(new Rect(0, 0, 10000, 26));
        }

        private static void DrawNowPlayingBar(RadioSession session)
        {
            GUILayout.BeginVertical(GUI.skin.box);
            string title = session.CustomModeActive
                ? (session.CurrentTrack != null ? session.CurrentTrack.Title : "Waiting for track...")
                : "Vanilla FM/AM Radio";

            GUILayout.Label(title, _headerStyle);
            GUILayout.Label(session.Status, _subStyle);

            if (session.CustomModeActive && session.Source != null && session.Source.clip != null && session.Source.clip.length > 0.1f)
            {
                float cur = session.Source.time;
                float len = session.Source.clip.length;
                GUILayout.BeginHorizontal();
                GUILayout.Label(MediaMath.FormatTime(cur), _subStyle, GUILayout.Width(45));
                float newTime = GUILayout.HorizontalSlider(cur, 0f, len);
                if (Mathf.Abs(newTime - cur) > 1.2f)
                {
                    RadioMediaController.SeekTo(session, newTime, broadcast: true);
                }
                GUILayout.Label(MediaMath.FormatTime(len), _subStyle, GUILayout.Width(45));
                GUILayout.EndHorizontal();
            }

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<< Prev", _btnStyle, GUILayout.Height(26))) RadioMediaController.PrevTrack(session);
            if (GUILayout.Button(session.UserPaused ? "▶ Play" : "❚❚ Pause", _btnStyle, GUILayout.Height(26))) RadioMediaController.TogglePause(session);
            if (GUILayout.Button("Next >>", _btnStyle, GUILayout.Height(26))) RadioMediaController.NextTrack(session);
            if (GUILayout.Button(session.LoopTrack ? "Loop: ON" : "Loop: OFF", _btnStyle, GUILayout.Height(26)))
            {
                RadioMediaController.SetLoop(session, !session.LoopTrack, broadcast: true);
            }
            if (GUILayout.Button("FM/AM Radio", _btnStyle, GUILayout.Height(26))) RadioMediaController.ReturnToVanillaRadio(session);
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        private static string ClipText(string s, int maxChars)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxChars) return s ?? "";
            return s.Substring(0, maxChars - 1) + "…";
        }

        private static void DrawYouTubeTab(RadioSession session)
        {
            GUILayout.Label("YouTube link, playlist, direct audio URL, or search query:", _labelStyle);
            GUILayout.BeginHorizontal();
            _urlInput = GUILayout.TextField(_urlInput, _textFieldStyle, GUILayout.Width(496), GUILayout.Height(26));
            if (GUILayout.Button("Paste", _btnStyle, GUILayout.Width(84), GUILayout.Height(26)))
                _urlInput = GUIUtility.systemCopyBuffer ?? "";
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("▶ Play Now", _tabBtnActive, GUILayout.Height(28)))
            {
                RadioMediaController.SubmitInput(session, _urlInput, playImmediately: true);
            }
            if (GUILayout.Button("+ Add to Queue", _btnStyle, GUILayout.Width(130), GUILayout.Height(28)))
            {
                RadioMediaController.SubmitInput(session, _urlInput, playImmediately: false);
            }
            if (GUILayout.Button("Clear Queue", _btnStyle, GUILayout.Width(140), GUILayout.Height(28)))
            {
                session.Queue.Clear();
                session.CurrentIndex = -1;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);
            GUILayout.Label($"Playback Queue ({session.Queue.Count}):", _labelStyle);
            _queueScroll = GUILayout.BeginScrollView(_queueScroll, GUI.skin.box, GUILayout.ExpandHeight(true));
            for (int i = 0; i < session.Queue.Count; i++)
            {
                var tr = session.Queue[i];
                bool isCurrent = i == session.CurrentIndex && session.CustomModeActive;
                GUILayout.BeginHorizontal();
                string prefix = isCurrent ? "▶ " : $"{i + 1}. ";
                if (GUILayout.Button(ClipText(prefix + tr.Title, 64), isCurrent ? _tabBtnActive : _btnStyle, GUILayout.Width(522), GUILayout.Height(24)))
                {
                    RadioMediaController.PlayIndex(session, i);
                }
                if (GUILayout.Button("X", _btnStyle, GUILayout.Width(28), GUILayout.Height(24)))
                {
                    session.Queue.RemoveAt(i);
                    if (session.CurrentIndex == i) session.CurrentIndex = -1;
                    else if (session.CurrentIndex > i) session.CurrentIndex--;
                    break;
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
        }

        private static void DrawSpotifyTab(RadioSession session)
        {
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label("Quick play from public Spotify link (no login required):", _labelStyle);
            GUILayout.BeginHorizontal();
            _spotifyLinkInput = GUILayout.TextField(_spotifyLinkInput, _textFieldStyle, GUILayout.Width(404), GUILayout.Height(25));
            if (GUILayout.Button("Paste", _btnStyle, GUILayout.Width(76), GUILayout.Height(25)))
                _spotifyLinkInput = GUIUtility.systemCopyBuffer ?? "";
            if (GUILayout.Button("▶ Play", _tabBtnActive, GUILayout.Width(86), GUILayout.Height(25)))
                RadioMediaController.SubmitInput(session, _spotifyLinkInput, playImmediately: true);
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            GUILayout.Space(6);

            GUILayout.BeginVertical(GUI.skin.box);
            if (!SpotifyAuthService.IsLoggedIn)
            {
                GUILayout.Label("Spotify Account Sign-In (OAuth PKCE):", _headerStyle);
                GUILayout.Label(
                    $"Create a free app at developer.spotify.com/dashboard, add Redirect URI: {SpotifyAuthService.RedirectUri} and paste Client ID below:",
                    _subStyle);

                GUILayout.BeginHorizontal();
                _spotifyClientIdInput = GUILayout.TextField(_spotifyClientIdInput, _textFieldStyle, GUILayout.Width(490), GUILayout.Height(25));
                if (GUILayout.Button("Paste", _btnStyle, GUILayout.Width(76), GUILayout.Height(25)))
                    _spotifyClientIdInput = GUIUtility.systemCopyBuffer ?? "";
                GUILayout.EndHorizontal();

                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                if (!SpotifyAuthService.IsAuthorizing)
                {
                    if (GUILayout.Button("Sign in to Spotify in Browser", _tabBtnActive, GUILayout.Height(28)))
                        SpotifyAuthService.StartLogin(_spotifyClientIdInput);
                }
                else
                {
                    if (GUILayout.Button("Cancel Sign-In", _btnStyle, GUILayout.Height(28)))
                        SpotifyAuthService.Logout();
                }
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label($"Spotify account: {SpotifyAuthService.UserDisplayName}", _headerStyle);
                if (GUILayout.Button("Refresh", _btnStyle, GUILayout.Width(86), GUILayout.Height(24)))
                    SpotifyAuthService.RefreshPlaylists();
                if (GUILayout.Button("Sign Out", _btnStyle, GUILayout.Width(70), GUILayout.Height(24)))
                    SpotifyAuthService.Logout();
                GUILayout.EndHorizontal();

                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                _spotifySearchInput = GUILayout.TextField(_spotifySearchInput, _textFieldStyle, GUILayout.Width(366), GUILayout.Height(25));
                if (GUILayout.Button("Search Tracks", _btnStyle, GUILayout.Width(100), GUILayout.Height(25)))
                    SpotifyAuthService.SearchSpotifyTracks(_spotifySearchInput);
                if (GUILayout.Button("♥ Liked", _tabBtnActive, GUILayout.Width(96), GUILayout.Height(25)))
                {
                    SpotifyAuthService.FetchLikedTracks((tracks, err) =>
                    {
                        if (err != null) session.Status = err;
                        else RadioMediaController.EnqueueSpotifyTracks(session, tracks, playImmediately: true);
                    });
                }
                GUILayout.EndHorizontal();
            }

            if (!string.IsNullOrEmpty(SpotifyAuthService.StatusMessage))
                GUILayout.Label(SpotifyAuthService.StatusMessage, _subStyle);
            GUILayout.EndVertical();

            if (SpotifyAuthService.IsLoggedIn)
            {
                _spotifyScroll = GUILayout.BeginScrollView(_spotifyScroll, GUI.skin.box, GUILayout.ExpandHeight(true));

                if (SpotifyAuthService.SearchResults.Count > 0)
                {
                    GUILayout.Label("Spotify Search Results:", _labelStyle);
                    for (int i = 0; i < SpotifyAuthService.SearchResults.Count; i++)
                    {
                        var tr = SpotifyAuthService.SearchResults[i];
                        if (GUILayout.Button("▶ " + tr.DisplayName, _btnStyle, GUILayout.Height(24)))
                        {
                            RadioMediaController.EnqueueSpotifyTracks(session, new List<SpotifyTrackInfo> { tr }, playImmediately: true);
                        }
                    }
                    GUILayout.Space(6);
                }

                GUILayout.Label($"My Playlists ({SpotifyAuthService.Playlists.Count}):", _labelStyle);
                for (int i = 0; i < SpotifyAuthService.Playlists.Count; i++)
                {
                    var pl = SpotifyAuthService.Playlists[i];
                    if (GUILayout.Button($"♫ {pl.Name} ({pl.TrackCount} tracks)", _btnStyle, GUILayout.Height(26)))
                    {
                        session.Status = $"Loading playlist {pl.Name}...";
                        SpotifyAuthService.FetchPlaylistTracks(pl.Id, (tracks, err) =>
                        {
                            if (err != null) session.Status = err;
                            else RadioMediaController.EnqueueSpotifyTracks(session, tracks, playImmediately: true);
                        });
                    }
                }
                GUILayout.EndScrollView();
            }
        }

        private static void DrawSettingsTab()
        {
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label("TV Browser Audio & Sync", _headerStyle);
            GUILayout.Label(
                TvAudioAddon.IsTvBrowserPresent
                    ? $"TV Browser: active (embedded) | 3D Audio: OK | Active TVs: {TvAudioAddon.ActiveAudibleTvs} | Multiplayer: {(MpVolumeSync.InMultiplayerSession ? "sync ON" : "single player")}"
                    : "TV Browser module is inactive.",
                _subStyle);

            Plugin.TvAudioEnabled.Value = GUILayout.Toggle(Plugin.TvAudioEnabled.Value, " Enable 3D TV audio");
            Plugin.TvAutoplayEnabled.Value = GUILayout.Toggle(Plugin.TvAutoplayEnabled.Value, " Allow video/audio autoplay on TV pages");
            Plugin.TvAdblockEnabled.Value = GUILayout.Toggle(Plugin.TvAdblockEnabled.Value, " Enable uBlock Origin Lite adblocker (applies on browser restart)");
            Plugin.TvMediaSyncEnabled.Value = GUILayout.Toggle(Plugin.TvMediaSyncEnabled.Value, " Sync TV video playback time & play/pause in multiplayer");

            float oldTvVol = Plugin.TvMasterVolume.Value;
            GUILayout.Label($"TV Master Volume (synced): {Mathf.RoundToInt(oldTvVol * 100f)}%   (or [ / ] while looking at TV)", _labelStyle);
            float newTvVol = GUILayout.HorizontalSlider(oldTvVol, 0f, 1f);
            if (Mathf.Abs(newTvVol - oldTvVol) >= 0.005f)
            {
                MpVolumeSync.SetTvVolume(0u, newTvVol, broadcast: true);
            }

            GUILayout.Label($"TV Audible Range: {Plugin.TvMaxAudioDistance.Value:0} m", _labelStyle);
            Plugin.TvMaxAudioDistance.Value = GUILayout.HorizontalSlider(Plugin.TvMaxAudioDistance.Value, 4f, 60f);
            GUILayout.EndVertical();

            GUILayout.Space(6);

            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label("Custom Radio Volume (synced)", _headerStyle);
            uint radioKey = ActiveRadio != null ? MpVolumeSync.GetObjectKey(ActiveRadio.gameObject, ActiveRadio.tosave) : 0u;
            float oldRadioVol = MpVolumeSync.GetRadioVolume(radioKey);
            GUILayout.Label($"This Radio Volume (multiplied by knob): {Mathf.RoundToInt(oldRadioVol * 100f)}%", _labelStyle);
            float newRadioVol = GUILayout.HorizontalSlider(oldRadioVol, 0f, 1.5f);
            if (Mathf.Abs(newRadioVol - oldRadioVol) >= 0.005f)
            {
                MpVolumeSync.SetRadioVolume(radioKey, newRadioVol, broadcast: true);
                if (radioKey == 0u) Plugin.RadioMasterVolume.Value = newRadioVol;
            }
            GUILayout.EndVertical();

            GUILayout.Space(6);

            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label("Audio Downloader Tools (yt-dlp + Deno + ffmpeg)", _headerStyle);
            GUILayout.Label($"yt-dlp: {(AudioToolsManager.HasYtdlp ? "Installed" : "Missing")} | Deno: {(AudioToolsManager.HasDeno ? "Installed" : "Missing")} | ffmpeg: {(AudioToolsManager.HasFfmpeg ? "Installed" : "Missing")}", _subStyle);
            if (!string.IsNullOrEmpty(AudioToolsManager.ToolStatus))
                GUILayout.Label(AudioToolsManager.ToolStatus, _labelStyle);

            GUILayout.BeginHorizontal();
            if (!AudioToolsManager.IsInstallingTools && GUILayout.Button("Install / Verify yt-dlp + Deno + ffmpeg", _tabBtnActive, GUILayout.Height(28)))
                AudioToolsManager.StartInstallTools();
            if (GUILayout.Button("Rescan", _btnStyle, GUILayout.Width(100), GUILayout.Height(28)))
                AudioToolsManager.RefreshToolPaths();
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
        }

        [HarmonyPatch(typeof(mainscript), nameof(mainscript.SetCursorVisible))]
        internal static class CursorUnlockPatch
        {
            [HarmonyPrefix]
            private static void Prefix(mainscript __instance, ref bool _state)
            {
                if (IsOpen)
                {
                    __instance.crsrLocked = false;
                    _state = true;
                }
            }
        }

        [HarmonyPatch(typeof(mainscript), nameof(mainscript.SomeInputSelected))]
        internal static class BlockInputPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ref bool __result)
            {
                if (IsOpen) __result = true;
            }
        }

        [HarmonyPatch(typeof(mainscript), nameof(mainscript.SomeMenuOpen))]
        internal static class BlockMenuPatch
        {
            [HarmonyPostfix]
            private static void Postfix(ref bool __result)
            {
                if (IsOpen) __result = true;
            }
        }
    }
}
