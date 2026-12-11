using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;

namespace TLDMediaExt
{
    public sealed class SpotifyPlaylistInfo
    {
        public string Id;
        public string Name;
        public int TrackCount;
    }

    public sealed class SpotifyTrackInfo
    {
        public string Title;
        public string Artist;
        public float DurationSec;
        public string DisplayName => string.IsNullOrEmpty(Artist) ? Title : (Artist + " - " + Title);
    }

    /// Handles BOTH:
    /// 1) Full Spotify OAuth 2.0 PKCE login (via loopback HttpListener + browser) with token refresh,
    ///    user profile, My Playlists, Liked Songs, and Spotify Search.
    /// 2) Zero-login public Spotify link resolution via open.spotify.com/embed/{kind}/{id}.
    internal static class SpotifyAuthService
    {
        private const string Scopes = "user-read-private playlist-read-private playlist-read-collaborative user-library-read";
        private static string TokenFilePath => Path.Combine(Plugin.DataDir, "spotify_auth.json");

        public static bool IsLoggedIn => !string.IsNullOrEmpty(_accessToken);
        public static bool IsAuthorizing { get; private set; }
        public static string UserDisplayName { get; private set; } = "";
        public static string StatusMessage { get; private set; } = "";

        public static readonly List<SpotifyPlaylistInfo> Playlists = new List<SpotifyPlaylistInfo>();
        public static readonly List<SpotifyTrackInfo> SearchResults = new List<SpotifyTrackInfo>();
        public static bool IsBusy { get; private set; }

        private static string _accessToken;
        private static string _refreshToken;
        private static long _expiresAtUnix;

        private static HttpListener _listener;
        private static string _pendingVerifier;
        private static string _pendingState;
        private static string _pendingRedirectUri;

        public static string RedirectUri => $"http://127.0.0.1:{Plugin.SpotifyRedirectPort.Value}/callback";

        public static void Initialize()
        {
            LoadToken();
            if (IsLoggedIn && Plugin.Runner != null)
            {
                Plugin.Runner.StartCoroutine(EnsureValidTokenAndLoadProfile());
            }
        }

        public static void Tick()
        {
            // Lazy profile load once Runner exists
            if (IsLoggedIn && string.IsNullOrEmpty(UserDisplayName) && !IsBusy && Plugin.Runner != null)
            {
                Plugin.Runner.StartCoroutine(EnsureValidTokenAndLoadProfile());
            }
        }

        public static void StartLogin(string clientId)
        {
            if (IsAuthorizing) return;

            clientId = (clientId ?? "").Trim();
            if (clientId.Length < 10)
            {
                StatusMessage = "Enter your Spotify Client ID (create an app at developer.spotify.com/dashboard).";
                return;
            }

            Plugin.SpotifyClientId.Value = clientId;
            Plugin.Instance?.Config.Save();

            StopListener();

            try
            {
                _pendingRedirectUri = RedirectUri;
                _pendingVerifier = MediaMath.GeneratePkceVerifier(64);
                string challenge = MediaMath.ComputePkceChallenge(_pendingVerifier);
                _pendingState = Guid.NewGuid().ToString("N");

                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{Plugin.SpotifyRedirectPort.Value}/");
                _listener.Start();
                IsAuthorizing = true;
                StatusMessage = "Opened browser for Spotify login...";

                string authUrl =
                    "https://accounts.spotify.com/authorize" +
                    "?response_type=code" +
                    "&client_id=" + Uri.EscapeDataString(clientId) +
                    "&scope=" + Uri.EscapeDataString(Scopes) +
                    "&redirect_uri=" + Uri.EscapeDataString(_pendingRedirectUri) +
                    "&state=" + Uri.EscapeDataString(_pendingState) +
                    "&code_challenge_method=S256" +
                    "&code_challenge=" + Uri.EscapeDataString(challenge);

                Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

                ThreadPool.QueueUserWorkItem(_ => ListenForCallback(clientId));
            }
            catch (Exception ex)
            {
                IsAuthorizing = false;
                StatusMessage = "Failed to start local OAuth callback server: " + ex.Message;
                StopListener();
            }
        }

        private static void ListenForCallback(string clientId)
        {
            try
            {
                var ctx = _listener.GetContext();
                string code = ctx.Request.QueryString["code"];
                string state = ctx.Request.QueryString["state"];
                string error = ctx.Request.QueryString["error"];

                string html = string.IsNullOrEmpty(error) && !string.IsNullOrEmpty(code)
                    ? "<html><body style='background:#121212;color:#1DB954;font-family:sans-serif;text-align:center;padding:60px'><h2>Spotify connected to The Long Drive!</h2><p style='color:#ccc'>You can close this tab and return to the game.</p></body></html>"
                    : "<html><body style='background:#121212;color:#ff5555;font-family:sans-serif;text-align:center;padding:60px'><h2>Spotify Authorization Error</h2><p style='color:#ccc'>" + WebUtility.HtmlEncode(error ?? "Unknown error") + "</p></body></html>";

                byte[] buf = Encoding.UTF8.GetBytes(html);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = buf.Length;
                ctx.Response.OutputStream.Write(buf, 0, buf.Length);
                ctx.Response.OutputStream.Close();

                StopListener();

                if (!string.IsNullOrEmpty(error))
                {
                    AudioToolsManager.OnMain(() =>
                    {
                        IsAuthorizing = false;
                        StatusMessage = "Login cancelled: " + error;
                    });
                    return;
                }

                if (state != _pendingState || string.IsNullOrEmpty(code))
                {
                    AudioToolsManager.OnMain(() =>
                    {
                        IsAuthorizing = false;
                        StatusMessage = "Spotify OAuth state/code mismatch.";
                    });
                    return;
                }

                AudioToolsManager.OnMain(() =>
                {
                    StatusMessage = "Exchanging Spotify authorization code...";
                    if (Plugin.Runner != null)
                        Plugin.Runner.StartCoroutine(ExchangeCodeForToken(clientId, code, _pendingVerifier, _pendingRedirectUri));
                });
            }
            catch (Exception ex)
            {
                AudioToolsManager.OnMain(() =>
                {
                    if (IsAuthorizing)
                    {
                        IsAuthorizing = false;
                        StatusMessage = "Login listener stopped: " + ex.Message;
                    }
                });
            }
        }

        public static void StopListener()
        {
            try
            {
                if (_listener != null)
                {
                    if (_listener.IsListening) _listener.Stop();
                    _listener.Close();
                }
            }
            catch { }
            _listener = null;
        }

        public static void Logout()
        {
            StopListener();
            IsAuthorizing = false;
            _accessToken = null;
            _refreshToken = null;
            _expiresAtUnix = 0;
            UserDisplayName = "";
            Playlists.Clear();
            SearchResults.Clear();
            StatusMessage = "Signed out of Spotify.";
            try { if (File.Exists(TokenFilePath)) File.Delete(TokenFilePath); } catch { }
        }

        private static IEnumerator ExchangeCodeForToken(string clientId, string code, string verifier, string redirectUri)
        {
            var form = new WWWForm();
            form.AddField("client_id", clientId);
            form.AddField("grant_type", "authorization_code");
            form.AddField("code", code);
            form.AddField("redirect_uri", redirectUri);
            form.AddField("code_verifier", verifier);

            using (var req = UnityWebRequest.Post("https://accounts.spotify.com/api/token", form))
            {
                yield return req.SendWebRequest();
                IsAuthorizing = false;

                if (req.result != UnityWebRequest.Result.Success)
                {
                    StatusMessage = "Spotify token exchange failed: " + req.error;
                    yield break;
                }

                if (ApplyTokenJson(req.downloadHandler.text))
                {
                    StatusMessage = "Signed in to Spotify!";
                    yield return EnsureValidTokenAndLoadProfile();
                }
                else
                {
                    StatusMessage = "Failed to parse Spotify token response.";
                }
            }
        }

        private static IEnumerator RefreshAccessToken()
        {
            string clientId = (Plugin.SpotifyClientId.Value ?? "").Trim();
            if (string.IsNullOrEmpty(_refreshToken) || string.IsNullOrEmpty(clientId))
                yield break;

            var form = new WWWForm();
            form.AddField("client_id", clientId);
            form.AddField("grant_type", "refresh_token");
            form.AddField("refresh_token", _refreshToken);

            using (var req = UnityWebRequest.Post("https://accounts.spotify.com/api/token", form))
            {
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success)
                    ApplyTokenJson(req.downloadHandler.text);
            }
        }

        private static bool ApplyTokenJson(string json)
        {
            var dict = MiniJson.Parse(json) as Dictionary<string, object>;
            if (dict == null) return false;
            string access = MiniJson.GetStr(dict, "access_token");
            if (string.IsNullOrEmpty(access)) return false;

            _accessToken = access;
            string refresh = MiniJson.GetStr(dict, "refresh_token");
            if (!string.IsNullOrEmpty(refresh)) _refreshToken = refresh;
            int expiresIn = (int)MiniJson.GetNum(dict, "expires_in", 3600);
            _expiresAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Max(60, expiresIn - 60);
            SaveToken();
            return true;
        }

        private static IEnumerator EnsureTokenFresh()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!string.IsNullOrEmpty(_refreshToken) && now >= _expiresAtUnix)
                yield return RefreshAccessToken();
        }

        private static IEnumerator EnsureValidTokenAndLoadProfile()
        {
            if (IsBusy) yield break;
            IsBusy = true;
            try
            {
                yield return EnsureTokenFresh();
                if (!IsLoggedIn) yield break;

                using (var req = UnityWebRequest.Get("https://api.spotify.com/v1/me"))
                {
                    req.SetRequestHeader("Authorization", "Bearer " + _accessToken);
                    yield return req.SendWebRequest();
                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        var dict = MiniJson.Parse(req.downloadHandler.text) as Dictionary<string, object>;
                        UserDisplayName = MiniJson.GetStr(dict, "display_name") ?? MiniJson.GetStr(dict, "id") ?? "Spotify User";
                    }
                }

                yield return FetchUserPlaylistsInternal();
            }
            finally
            {
                IsBusy = false;
            }
        }

        public static void RefreshPlaylists()
        {
            if (!IsLoggedIn || IsBusy || Plugin.Runner == null) return;
            Plugin.Runner.StartCoroutine(RefreshPlaylistsRoutine());
        }

        private static IEnumerator RefreshPlaylistsRoutine()
        {
            IsBusy = true;
            try
            {
                yield return EnsureTokenFresh();
                yield return FetchUserPlaylistsInternal();
            }
            finally { IsBusy = false; }
        }

        private static IEnumerator FetchUserPlaylistsInternal()
        {
            using (var req = UnityWebRequest.Get("https://api.spotify.com/v1/me/playlists?limit=30"))
            {
                req.SetRequestHeader("Authorization", "Bearer " + _accessToken);
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    StatusMessage = "Failed to load playlists: " + req.error;
                    yield break;
                }

                Playlists.Clear();
                var root = MiniJson.Parse(req.downloadHandler.text) as Dictionary<string, object>;
                if (root != null && root.TryGetValue("items", out object itemsObj) && itemsObj is List<object> items)
                {
                    foreach (object o in items)
                    {
                        if (o is Dictionary<string, object> pd)
                        {
                            string id = MiniJson.GetStr(pd, "id");
                            string name = MiniJson.GetStr(pd, "name");
                            int count = 0;
                            if (pd.TryGetValue("tracks", out object trObj) && trObj is Dictionary<string, object> td)
                                count = (int)MiniJson.GetNum(td, "total", 0);
                            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                                Playlists.Add(new SpotifyPlaylistInfo { Id = id, Name = name, TrackCount = count });
                        }
                    }
                }
                StatusMessage = $"Loaded {Playlists.Count} playlist(s)";
            }
        }

        public static void FetchPlaylistTracks(string playlistId, Action<List<SpotifyTrackInfo>, string> done)
        {
            if (!IsLoggedIn || Plugin.Runner == null) { done?.Invoke(null, "Not signed in"); return; }
            Plugin.Runner.StartCoroutine(FetchTracksCoroutine($"https://api.spotify.com/v1/playlists/{playlistId}/tracks?limit=40", true, done));
        }

        public static void FetchLikedTracks(Action<List<SpotifyTrackInfo>, string> done)
        {
            if (!IsLoggedIn || Plugin.Runner == null) { done?.Invoke(null, "Not signed in"); return; }
            Plugin.Runner.StartCoroutine(FetchTracksCoroutine("https://api.spotify.com/v1/me/tracks?limit=40", true, done));
        }

        public static void SearchSpotifyTracks(string query)
        {
            if (!IsLoggedIn || string.IsNullOrWhiteSpace(query) || Plugin.Runner == null) return;
            Plugin.Runner.StartCoroutine(SearchCoroutine(query.Trim()));
        }

        private static IEnumerator SearchCoroutine(string query)
        {
            IsBusy = true;
            try
            {
                yield return EnsureTokenFresh();
                string url = "https://api.spotify.com/v1/search?type=track&limit=15&q=" + Uri.EscapeDataString(query);
                using (var req = UnityWebRequest.Get(url))
                {
                    req.SetRequestHeader("Authorization", "Bearer " + _accessToken);
                    yield return req.SendWebRequest();
                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        StatusMessage = "Spotify search error: " + req.error;
                        yield break;
                    }

                    SearchResults.Clear();
                    var root = MiniJson.Parse(req.downloadHandler.text);
                    if (MiniJson.FindPath(root, "tracks", "items") is List<object> items)
                    {
                        foreach (object o in items)
                        {
                            var tr = ParseApiTrack(o as Dictionary<string, object>);
                            if (tr != null) SearchResults.Add(tr);
                        }
                    }
                    StatusMessage = $"Found {SearchResults.Count} track(s)";
                }
            }
            finally { IsBusy = false; }
        }

        private static IEnumerator FetchTracksCoroutine(string url, bool wrappedInTrackProp, Action<List<SpotifyTrackInfo>, string> done)
        {
            IsBusy = true;
            try
            {
                yield return EnsureTokenFresh();
                using (var req = UnityWebRequest.Get(url))
                {
                    req.SetRequestHeader("Authorization", "Bearer " + _accessToken);
                    yield return req.SendWebRequest();
                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        done?.Invoke(null, "Spotify API error: " + req.error);
                        yield break;
                    }

                    var list = new List<SpotifyTrackInfo>();
                    var root = MiniJson.Parse(req.downloadHandler.text) as Dictionary<string, object>;
                    if (root != null && root.TryGetValue("items", out object itemsObj) && itemsObj is List<object> items)
                    {
                        foreach (object o in items)
                        {
                            var itemDict = o as Dictionary<string, object>;
                            var trackDict = wrappedInTrackProp && itemDict != null && itemDict.TryGetValue("track", out object t)
                                ? t as Dictionary<string, object>
                                : itemDict;
                            var tr = ParseApiTrack(trackDict);
                            if (tr != null) list.Add(tr);
                        }
                    }
                    done?.Invoke(list, list.Count == 0 ? "No tracks found." : null);
                }
            }
            finally { IsBusy = false; }
        }

        /// Zero-login public Spotify link resolver via Spotify's embed page (__NEXT_DATA__).
        public static void ResolvePublicSpotifyLink(string subKind, string id, Action<List<SpotifyTrackInfo>, string> done)
        {
            if (Plugin.Runner == null) { done?.Invoke(null, "Runner unavailable"); return; }
            Plugin.Runner.StartCoroutine(ResolvePublicEmbedCoroutine(subKind, id, done));
        }

        private static IEnumerator ResolvePublicEmbedCoroutine(string subKind, string id, Action<List<SpotifyTrackInfo>, string> done)
        {
            string url = $"https://open.spotify.com/embed/{subKind}/{id}";
            using (var req = UnityWebRequest.Get(url))
            {
                req.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    done?.Invoke(null, "Failed to open Spotify: " + req.error);
                    yield break;
                }

                var parsed = MediaMath.ParseSpotifyEmbedTracks(req.downloadHandler.text);
                var list = new List<SpotifyTrackInfo>(parsed.Count);
                for (int i = 0; i < parsed.Count; i++)
                {
                    list.Add(new SpotifyTrackInfo { Title = parsed[i].title, Artist = parsed[i].artist });
                }

                if (list.Count == 0)
                    done?.Invoke(null, "No tracks found at this link (it may be private — sign in to Spotify).");
                else
                    done?.Invoke(list, null);
            }
        }

        private static SpotifyTrackInfo ParseApiTrack(Dictionary<string, object> td)
        {
            if (td == null) return null;
            string title = MiniJson.GetStr(td, "name");
            if (string.IsNullOrWhiteSpace(title)) return null;

            string artist = "";
            if (td.TryGetValue("artists", out object ao) && ao is List<object> artists)
            {
                var names = new List<string>();
                foreach (object a in artists)
                {
                    if (a is Dictionary<string, object> ad)
                    {
                        string n = MiniJson.GetStr(ad, "name");
                        if (!string.IsNullOrWhiteSpace(n)) names.Add(n);
                    }
                }
                artist = string.Join(", ", names);
            }

            float durSec = (float)(MiniJson.GetNum(td, "duration_ms", 0) / 1000.0);
            return new SpotifyTrackInfo { Title = title, Artist = artist, DurationSec = durSec };
        }

        private static void SaveToken()
        {
            try
            {
                var obj = new Dictionary<string, object>
                {
                    { "access_token", _accessToken ?? "" },
                    { "refresh_token", _refreshToken ?? "" },
                    { "expires_at", _expiresAtUnix }
                };
                File.WriteAllText(TokenFilePath, MiniJson.Serialize(obj), Encoding.UTF8);
            }
            catch { }
        }

        private static void LoadToken()
        {
            try
            {
                if (!File.Exists(TokenFilePath)) return;
                var dict = MiniJson.Parse(File.ReadAllText(TokenFilePath, Encoding.UTF8)) as Dictionary<string, object>;
                if (dict == null) return;
                _accessToken = MiniJson.GetStr(dict, "access_token");
                _refreshToken = MiniJson.GetStr(dict, "refresh_token");
                _expiresAtUnix = (long)MiniJson.GetNum(dict, "expires_at", 0);
            }
            catch { }
        }
    }
}
