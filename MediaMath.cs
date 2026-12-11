using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TLDMediaExt
{
    public enum MediaInputKind
    {
        Invalid,
        YouTubeVideo,
        YouTubePlaylist,
        SpotifyLink,
        DirectAudioUrl,
        SearchQuery
    }

    public sealed class ParsedMediaInput
    {
        public MediaInputKind Kind;
        public string Raw;
        public string Id;
        public string SubKind; // For Spotify: "track", "playlist", "album"
        public string NormalizedUrl;
    }

    public struct SpatialAudioParams
    {
        public float Gain;      // 0..1
        public float Pan;       // -1 (left ear) .. +1 (right ear)
        public float LowpassHz; // 4500..20000 Hz (head-shadow muffling when behind listener)
    }

    public enum RadioPlaybackAction
    {
        None,
        Pause,
        Resume,
        RestartLoop,
        AdvanceNext,
        MarkFinished
    }

    /// Pure Unity-free math, URL parsing, security validators, PKCE crypto, and minimal JSON helpers.
    /// Compiled by both TLDMediaExt and TLDMediaExt.Tests.
    public static class MediaMath
    {
        private static readonly Regex RxYtStrictId = new Regex(@"^[A-Za-z0-9_-]{11}$", RegexOptions.Compiled);
        private static readonly Regex RxYtStrictPlaylistId = new Regex(@"^[A-Za-z0-9_-]{10,128}$", RegexOptions.Compiled);
        private static readonly Regex RxSha256Hex = new Regex(@"^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

        private static readonly Regex RxYtId = new Regex(
            @"(?:youtube\.com/(?:watch\?(?:[^#&]*&)*v=|embed/|shorts/|live/)|youtu\.be/|music\.youtube\.com/watch\?(?:[^#&]*&)*v=)([A-Za-z0-9_-]{11})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxYtList = new Regex(
            @"(?:youtube\.com|music\.youtube\.com)/.*[?&]list=([A-Za-z0-9_-]{10,128})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxSpotify = new Regex(
            @"open\.spotify\.com/(?:intl-[a-z-]+/)?(?:embed/)?(track|playlist|album)/([A-Za-z0-9]{10,32})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxSpotifyUri = new Regex(
            @"^spotify:(track|playlist|album):([A-Za-z0-9]{10,32})$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxDirectAudio = new Regex(
            @"^https?://.+\.(mp3|ogg|oga|wav|m3u8|aac|flac)(\?.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsValidYouTubeId(string id) =>
            !string.IsNullOrEmpty(id) && id.Length == 11 && RxYtStrictId.IsMatch(id);

        public static bool IsValidYouTubePlaylistId(string id) =>
            !string.IsNullOrEmpty(id) && RxYtStrictPlaylistId.IsMatch(id);

        public static string BuildSafeYouTubeUrl(string videoId) =>
            IsValidYouTubeId(videoId) ? "https://www.youtube.com/watch?v=" + videoId : null;

        public static string BuildSafeYouTubePlaylistUrl(string listId) =>
            IsValidYouTubePlaylistId(listId) ? "https://www.youtube.com/playlist?list=" + listId : null;

        public static string SanitizeSearchQuery(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            bool prevSpace = true;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c < ' ' || c == '"' || c == '`' || c == '\\' || c == '$' || c == '|' || c == '&' || c == ';')
                    c = ' ';
                if (char.IsWhiteSpace(c))
                {
                    if (!prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
                if (sb.Length >= 120) break;
            }
            string cleaned = sb.ToString().Trim().TrimStart('-').Trim();
            return cleaned;
        }

        public static bool IsSafeRemoteDirectAudioUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 1024) return false;
            string trimmed = url.Trim();
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c <= ' ' || c == 0x7f || c == '"' || c == '\'' || c == '\\') return false;
            }
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var u)) return false;
            if (!string.Equals(u.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(u.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrEmpty(u.UserInfo)) return false;
            if (IsPrivateOrLocalHost(u.Host)) return false;
            return true;
        }

        public static bool IsPrivateOrLocalHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return true;
            host = host.Trim('[', ']').ToLowerInvariant();
            if (host == "localhost" || host.EndsWith(".localhost") || host.EndsWith(".local") ||
                host.EndsWith(".internal") || host.EndsWith(".lan") ||
                (host.IndexOf('.') < 0 && host.IndexOf(':') < 0))
                return true;

            if (System.Net.IPAddress.TryParse(host, out var ip))
            {
                if (System.Net.IPAddress.IsLoopback(ip)) return true;
                byte[] b = ip.GetAddressBytes();
                if (b.Length == 4)
                {
                    return b[0] == 0 || b[0] == 10 || b[0] == 127 ||
                           (b[0] == 169 && b[1] == 254) ||
                           (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                           (b[0] == 192 && b[1] == 168) ||
                           (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                           b[0] >= 224;
                }
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast ||
                    ip.Equals(System.Net.IPAddress.IPv6None))
                    return true;
                if (b.Length == 16 && (b[0] == 0xfc || b[0] == 0xfd)) return true;
                if (ip.IsIPv4MappedToIPv6) return IsPrivateOrLocalHost(ip.MapToIPv4().ToString());
            }
            return false;
        }

        public static string ParseChecksumFile(string content, string targetFileName)
        {
            if (string.IsNullOrWhiteSpace(content)) return null;
            string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    string hash = parts[0].Trim();
                    string file = parts[parts.Length - 1].Trim().TrimStart('*');
                    if (RxSha256Hex.IsMatch(hash) &&
                        (string.IsNullOrEmpty(targetFileName) ||
                         string.Equals(file, targetFileName, StringComparison.OrdinalIgnoreCase) ||
                         file.EndsWith("/" + targetFileName, StringComparison.OrdinalIgnoreCase) ||
                         file.EndsWith("\\" + targetFileName, StringComparison.OrdinalIgnoreCase)))
                    {
                        return hash.ToLowerInvariant();
                    }
                }
                else if (parts.Length == 1 && string.IsNullOrEmpty(targetFileName) && RxSha256Hex.IsMatch(parts[0]))
                {
                    return parts[0].ToLowerInvariant();
                }
            }
            // PowerShell's Get-FileHash list, which Deno publishes:
            //   Algorithm : SHA256 / Hash      : EFDE... / Path      : C:\...\deno-x86_64-pc-windows-msvc.zip
            string psHash = null, psPath = null;
            for (int i = 0; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string key = lines[i].Substring(0, colon).Trim(), value = lines[i].Substring(colon + 1).Trim();
                if (string.Equals(key, "Hash", StringComparison.OrdinalIgnoreCase)) psHash = value;
                else if (string.Equals(key, "Path", StringComparison.OrdinalIgnoreCase)) psPath = value;
            }
            if (psHash != null && RxSha256Hex.IsMatch(psHash) &&
                (string.IsNullOrEmpty(targetFileName) || psPath == null ||
                 psPath.EndsWith("\\" + targetFileName, StringComparison.OrdinalIgnoreCase) ||
                 psPath.EndsWith("/" + targetFileName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(psPath, targetFileName, StringComparison.OrdinalIgnoreCase)))
                return psHash.ToLowerInvariant();
            return null;
        }

        public static RadioPlaybackAction EvaluateRadioTick(
            bool isPlaying,
            bool isPowered,
            bool wasPowered,
            bool userPaused,
            bool isLoading,
            bool trackFailed,
            bool trackFinished,
            bool hasStarted,
            bool loopTrack,
            int queueCount)
        {
            if (!isPowered)
                return isPlaying ? RadioPlaybackAction.Pause : RadioPlaybackAction.None;

            if (userPaused || isLoading || trackFailed || trackFinished)
                return RadioPlaybackAction.None;

            if (isPlaying)
                return RadioPlaybackAction.None;

            if (!wasPowered && hasStarted)
                return RadioPlaybackAction.Resume;

            if (hasStarted)
            {
                if (loopTrack) return RadioPlaybackAction.RestartLoop;
                if (queueCount > 1) return RadioPlaybackAction.AdvanceNext;
                return RadioPlaybackAction.MarkFinished;
            }

            return RadioPlaybackAction.Resume;
        }

        public static float ComputeSpatialGain(float distance, float maxDistance, float masterVolume, bool isOn)
        {
            if (!isOn || masterVolume <= 0.001f || maxDistance <= 0.1f)
                return 0f;
            if (float.IsNaN(distance) || float.IsInfinity(distance) || distance >= maxDistance)
                return 0f;
            if (distance <= 2.0f)
                return Clamp01(masterVolume);

            float t = (distance - 2.0f) / Math.Max(0.5f, maxDistance - 2.0f);
            t = Clamp01(t);
            // Smooth quadratic falloff matching natural room/outdoor attenuation
            float atten = (1f - t) * (1f - t);
            return Clamp01(atten * masterVolume);
        }

        /// Computes full directional 3D audio parameters (gain, stereo pan -1..+1, rear head-shadow lowpass Hz)
        /// from listener camera basis and world source position.
        public static SpatialAudioParams ComputeDirectionalAudio(
            float camX, float camY, float camZ,
            float fwdX, float fwdY, float fwdZ,
            float rightX, float rightY, float rightZ,
            float srcX, float srcY, float srcZ,
            float maxDistance, float volume, bool isOn)
        {
            float dx = srcX - camX;
            float dy = srcY - camY;
            float dz = srcZ - camZ;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);

            float baseGain = ComputeSpatialGain(dist, maxDistance, volume, isOn);
            if (baseGain <= 0.0005f)
            {
                return new SpatialAudioParams { Gain = 0f, Pan = 0f, LowpassHz = 20000f };
            }

            if (dist < 0.001f)
            {
                return new SpatialAudioParams { Gain = baseGain, Pan = 0f, LowpassHz = 20000f };
            }

            float inv = 1f / dist;
            float nx = dx * inv;
            float ny = dy * inv;
            float nz = dz * inv;

            // Stereo pan: +1 right ear, -1 left ear. Smoothly narrow near face (< 0.7m) to avoid harsh jumps.
            float rawPan = nx * rightX + ny * rightY + nz * rightZ;
            float closeBlend = Clamp01(dist / 0.7f);
            float pan = Clamp(rawPan * closeBlend, -1f, 1f);

            // Head-shadow occlusion when source is behind listener
            float frontDot = nx * fwdX + ny * fwdY + nz * fwdZ;
            float rearFactor = Clamp01(-frontDot); // 0 in front/sides, 1 directly behind
            float gain = Clamp01(baseGain * (1f - 0.22f * rearFactor));
            float lowpassHz = 20000f - (15500f * rearFactor); // 20000 Hz front -> 4500 Hz directly behind

            return new SpatialAudioParams
            {
                Gain = gain,
                Pan = pan,
                LowpassHz = lowpassHz
            };
        }

        public static string PatchCefArgs(string args, bool unmuteAudio, bool allowAutoplay)
        {
            return PatchCefArgs(args, unmuteAudio, allowAutoplay, null);
        }

        public static string PatchCefArgs(string args, bool unmuteAudio, bool allowAutoplay, string ublockExtensionDir)
        {
            if (string.IsNullOrEmpty(args))
                return args;

            string result = args;
            if (unmuteAudio)
            {
                result = result.Replace(" --mute-audio", "");
                result = result.Replace("--mute-audio ", "");
                if (result == "--mute-audio") result = "";
            }
            if (allowAutoplay)
            {
                result = result.Replace("--autoplay-policy=user-gesture-required", "--autoplay-policy=no-user-gesture-required");
            }
            if (!string.IsNullOrWhiteSpace(ublockExtensionDir))
            {
                result = result.Replace(" --disable-extensions", "");
                result = result.Replace("--disable-extensions ", "");
                if (result == "--disable-extensions") result = "";
                string quoted = "\"" + ublockExtensionDir.Trim('"') + "\"";
                if (!result.Contains("--load-extension="))
                {
                    result += " --load-extension=" + quoted + " --disable-extensions-except=" + quoted;
                }
            }
            return result;
        }

        /// Normalizes a browser page URL to a stable media sync key (e.g. "yt:<videoId>" for YouTube,
        /// or scheme+host+path+query without fragment for other sites) so players only sync when on the same video/page.
        public static string ExtractMediaPageKey(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return "";

            string trimmed = url.Trim();
            var yt = RxYtId.Match(trimmed);
            if (yt.Success)
                return "yt:" + yt.Groups[1].Value;

            int hashIdx = trimmed.IndexOf('#');
            if (hashIdx >= 0)
                trimmed = trimmed.Substring(0, hashIdx);

            if (trimmed.Length > 256)
                trimmed = trimmed.Substring(0, 256);

            return trimmed.ToLowerInvariant();
        }

        /// Computes the expected media playback timestamp at `nowSessionTime` from an authority snapshot.
        public static float ComputeSyncedMediaTime(float mediaTime, bool paused, float playbackRate, double sentSessionTime, double nowSessionTime)
        {
            if (float.IsNaN(mediaTime) || float.IsInfinity(mediaTime) || mediaTime < 0f)
                return 0f;
            if (paused)
                return mediaTime;

            float rate = (float.IsNaN(playbackRate) || float.IsInfinity(playbackRate) || playbackRate <= 0.05f || playbackRate > 4f)
                ? 1f
                : playbackRate;

            double elapsed = nowSessionTime - sentSessionTime;
            if (double.IsNaN(elapsed) || double.IsInfinity(elapsed) || elapsed < 0.0)
                elapsed = 0.0;
            if (elapsed > 15.0)
                elapsed = 15.0; // Clamp stale heartbeats to avoid wild jumps

            return mediaTime + (float)(elapsed * rate);
        }

        public static ParsedMediaInput ParseInput(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return new ParsedMediaInput { Kind = MediaInputKind.Invalid, Raw = "" };

            string trimmed = raw.Trim();
            if (IsValidYouTubeId(trimmed))
            {
                return new ParsedMediaInput
                {
                    Kind = MediaInputKind.YouTubeVideo,
                    Raw = trimmed,
                    Id = trimmed,
                    NormalizedUrl = BuildSafeYouTubeUrl(trimmed)
                };
            }

            var spUri = RxSpotifyUri.Match(trimmed);
            if (spUri.Success)
            {
                string sub = spUri.Groups[1].Value.ToLowerInvariant();
                string id = spUri.Groups[2].Value;
                return new ParsedMediaInput
                {
                    Kind = MediaInputKind.SpotifyLink,
                    Raw = trimmed,
                    SubKind = sub,
                    Id = id,
                    NormalizedUrl = "https://open.spotify.com/" + sub + "/" + id
                };
            }

            var sp = RxSpotify.Match(trimmed);
            if (sp.Success)
            {
                string sub = sp.Groups[1].Value.ToLowerInvariant();
                string id = sp.Groups[2].Value;
                return new ParsedMediaInput
                {
                    Kind = MediaInputKind.SpotifyLink,
                    Raw = trimmed,
                    SubKind = sub,
                    Id = id,
                    NormalizedUrl = "https://open.spotify.com/" + sub + "/" + id
                };
            }

            var yt = RxYtId.Match(trimmed);
            var ytList = RxYtList.Match(trimmed);

            // Pure playlist URL without a specific video id
            if (ytList.Success && !yt.Success)
            {
                string listId = ytList.Groups[1].Value;
                return new ParsedMediaInput
                {
                    Kind = MediaInputKind.YouTubePlaylist,
                    Raw = trimmed,
                    Id = listId,
                    NormalizedUrl = "https://www.youtube.com/playlist?list=" + listId
                };
            }

            if (yt.Success)
            {
                string vid = yt.Groups[1].Value;
                return new ParsedMediaInput
                {
                    Kind = MediaInputKind.YouTubeVideo,
                    Raw = trimmed,
                    Id = vid,
                    NormalizedUrl = "https://www.youtube.com/watch?v=" + vid
                };
            }

            if (RxDirectAudio.IsMatch(trimmed))
            {
                return new ParsedMediaInput
                {
                    Kind = MediaInputKind.DirectAudioUrl,
                    Raw = trimmed,
                    NormalizedUrl = trimmed
                };
            }

            // Any other http/https URL that isn't YouTube/Spotify -> treat as direct audio stream URL
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return new ParsedMediaInput
                {
                    Kind = MediaInputKind.DirectAudioUrl,
                    Raw = trimmed,
                    NormalizedUrl = trimmed
                };
            }

            return new ParsedMediaInput
            {
                Kind = MediaInputKind.SearchQuery,
                Raw = trimmed,
                NormalizedUrl = trimmed
            };
        }

        public static string FormatTime(float seconds)
        {
            if (float.IsNaN(seconds) || float.IsInfinity(seconds) || seconds < 0f)
                return "0:00";
            int total = (int)seconds;
            int h = total / 3600;
            int m = (total % 3600) / 60;
            int s = total % 60;
            return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m}:{s:00}";
        }

        public static string GeneratePkceVerifier(int length = 64)
        {
            const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
            byte[] data = new byte[length];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(data);

            var sb = new StringBuilder(length);
            for (int i = 0; i < length; i++)
                sb.Append(chars[data[i] % chars.Length]);
            return sb.ToString();
        }

        public static string ComputePkceChallenge(string verifier)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(verifier));
                return Convert.ToBase64String(hash)
                    .Replace('+', '-')
                    .Replace('/', '_')
                    .TrimEnd('=');
            }
        }

        public static string SanitizeFileKey(string input)
        {
            if (string.IsNullOrEmpty(input))
                return "track";
            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    sb.Append(c);
            }
            if (sb.Length == 0) return "track";
            return sb.Length > 48 ? sb.ToString(0, 48) : sb.ToString();
        }

        public static string ComputeShortHash(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static List<(string title, string artist)> ParseSpotifyEmbedTracks(string html)
        {
            var result = new List<(string, string)>();
            if (string.IsNullOrEmpty(html))
                return result;

            int marker = html.IndexOf("__NEXT_DATA__", StringComparison.Ordinal);
            if (marker < 0)
                return result;

            int jsonStart = html.IndexOf('>', marker);
            if (jsonStart < 0)
                return result;
            jsonStart++;

            int jsonEnd = html.IndexOf("</script>", jsonStart, StringComparison.OrdinalIgnoreCase);
            if (jsonEnd <= jsonStart)
                return result;

            string jsonText = html.Substring(jsonStart, jsonEnd - jsonStart);
            object root = MiniJson.Parse(jsonText);
            if (root == null)
                return result;

            var entity = MiniJson.FindPath(root, "props", "pageProps", "state", "data", "entity") as Dictionary<string, object>;
            if (entity == null)
                return result;

            // Playlist or album: trackList array
            if (entity.TryGetValue("trackList", out object tlObj) && tlObj is List<object> trackList)
            {
                foreach (object item in trackList)
                {
                    if (item is Dictionary<string, object> td)
                    {
                        string title = MiniJson.GetStr(td, "title");
                        string sub = MiniJson.GetStr(td, "subtitle") ?? "";
                        if (!string.IsNullOrWhiteSpace(title))
                            result.Add((title.Trim(), sub.Trim()));
                    }
                }
            }
            else
            {
                // Single track embed
                string name = MiniJson.GetStr(entity, "name") ?? MiniJson.GetStr(entity, "title");
                string artist = "";
                if (entity.TryGetValue("artists", out object artistsObj) && artistsObj is List<object> artists && artists.Count > 0)
                {
                    var names = new List<string>();
                    foreach (object a in artists)
                    {
                        if (a is Dictionary<string, object> ad)
                        {
                            string an = MiniJson.GetStr(ad, "name");
                            if (!string.IsNullOrWhiteSpace(an)) names.Add(an.Trim());
                        }
                    }
                    artist = string.Join(", ", names);
                }
                else
                {
                    artist = MiniJson.GetStr(entity, "subtitle") ?? "";
                }

                if (!string.IsNullOrWhiteSpace(name))
                    result.Add((name.Trim(), artist.Trim()));
            }

            return result;
        }

        private static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

        private static float Clamp(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }

    /// Tiny zero-dependency JSON parser & serializer for net472 / net8.0.
    public static class MiniJson
    {
        public static object Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            int idx = 0;
            try { return ParseValue(json, ref idx); }
            catch { return null; }
        }

        public static string GetStr(Dictionary<string, object> obj, string key)
        {
            if (obj != null && obj.TryGetValue(key, out object v) && v != null)
                return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
            return null;
        }

        public static double GetNum(Dictionary<string, object> obj, string key, double fallback = 0)
        {
            if (obj != null && obj.TryGetValue(key, out object v) && v != null)
            {
                if (v is double d) return d;
                if (v is long l) return l;
                if (v is int i) return i;
                if (double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double parsed))
                    return parsed;
            }
            return fallback;
        }

        public static object FindPath(object root, params string[] keys)
        {
            object cur = root;
            for (int i = 0; i < keys.Length; i++)
            {
                if (cur is Dictionary<string, object> dict && dict.TryGetValue(keys[i], out object next))
                    cur = next;
                else
                    return null;
            }
            return cur;
        }

        public static string Serialize(object obj)
        {
            var sb = new StringBuilder();
            WriteValue(sb, obj);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object obj)
        {
            if (obj == null) { sb.Append("null"); return; }
            if (obj is string s) { WriteString(sb, s); return; }
            if (obj is bool b) { sb.Append(b ? "true" : "false"); return; }
            if (obj is int || obj is long || obj is float || obj is double)
            {
                sb.Append(Convert.ToString(obj, CultureInfo.InvariantCulture));
                return;
            }
            if (obj is Dictionary<string, object> dict)
            {
                sb.Append('{');
                bool first = true;
                foreach (var kv in dict)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, kv.Key);
                    sb.Append(':');
                    WriteValue(sb, kv.Value);
                }
                sb.Append('}');
                return;
            }
            if (obj is IList<object> list)
            {
                sb.Append('[');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteValue(sb, list[i]);
                }
                sb.Append(']');
                return;
            }
            WriteString(sb, obj.ToString());
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object ParseValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) return null;
            char c = s[i];
            if (c == '{') return ParseObject(s, ref i);
            if (c == '[') return ParseArray(s, ref i);
            if (c == '"') return ParseString(s, ref i);
            if (c == 't' && i + 4 <= s.Length && s.Substring(i, 4) == "true") { i += 4; return true; }
            if (c == 'f' && i + 5 <= s.Length && s.Substring(i, 5) == "false") { i += 5; return false; }
            if (c == 'n' && i + 4 <= s.Length && s.Substring(i, 4) == "null") { i += 4; return null; }
            return ParseNumber(s, ref i);
        }

        private static Dictionary<string, object> ParseObject(string s, ref int i)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            i++; // '{'
            while (true)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) break;
                if (s[i] == '}') { i++; break; }
                string key = ParseString(s, ref i);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ':') i++;
                object val = ParseValue(s, ref i);
                if (key != null) dict[key] = val;
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; break; }
                break;
            }
            return dict;
        }

        private static List<object> ParseArray(string s, ref int i)
        {
            var list = new List<object>();
            i++; // '['
            while (true)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) break;
                if (s[i] == ']') { i++; break; }
                list.Add(ParseValue(s, ref i));
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; break; }
                break;
            }
            return list;
        }

        private static string ParseString(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') return null;
            i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c == '\\' && i < s.Length)
                {
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (i + 4 <= s.Length && int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                            {
                                sb.Append((char)code);
                                i += 4;
                            }
                            break;
                        default: sb.Append(e); break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static object ParseNumber(string s, ref int i)
        {
            int start = i;
            while (i < s.Length && "0123456789+-.eE".IndexOf(s[i]) >= 0) i++;
            string tok = s.Substring(start, i - start);
            if (double.TryParse(tok, NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                return d;
            return 0.0;
        }
    }
}
