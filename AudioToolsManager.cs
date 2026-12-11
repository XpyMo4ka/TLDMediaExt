using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using UnityEngine;
using UnityEngine.Networking;

namespace TLDMediaExt
{
    public sealed class TrackItem
    {
        public string Title;
        public string SourceUrl;   // Rebuilt YouTube watch URL, local ytsearch query, or direct audio URL
        public string VideoId;     // Strict 11-char YouTube ID
        public float DurationSec;
        public bool IsDirectAudio;
        public string LocalFile;   // Populated once downloaded/cached
    }

    /// Manages yt-dlp (unpacked yt-dlp_win.zip for Proton/Windows), Deno, and ffmpeg discovery,
    /// SHA-256 verified downloads, and async audio extraction/caching.
    internal static class AudioToolsManager
    {
        private const string YtdlpReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
        private const string YtdlpZipName = "yt-dlp_win.zip";
        private const string DenoZipUrl = "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip";
        private const string FfmpegBase = "https://github.com/BtbN/FFmpeg-Builds/releases/latest/download/";
        private const string FfmpegZipName = "ffmpeg-master-latest-win64-lgpl-shared.zip";
        private const string UblockLatestApiUrl = "https://api.github.com/repos/uBlockOrigin/uBOL-home/releases/latest";

        private static readonly ConcurrentQueue<Action> MainQueue = new ConcurrentQueue<Action>();
        private static readonly HashSet<Process> ActiveProcs = new HashSet<Process>();
        private static readonly object ProcLock = new object();

        public static string YtdlpPath { get; private set; }
        public static string DenoPath { get; private set; }
        public static string FfmpegPath { get; private set; }

        public static bool HasYtdlp => !string.IsNullOrEmpty(YtdlpPath) && File.Exists(YtdlpPath);
        public static bool HasDeno => !string.IsNullOrEmpty(DenoPath) && File.Exists(DenoPath);
        public static bool HasFfmpeg => !string.IsNullOrEmpty(FfmpegPath) && File.Exists(FfmpegPath);
        public static bool HasAllTools => HasYtdlp && HasDeno && HasFfmpeg;
        public static bool HasUblock => File.Exists(Path.Combine(Plugin.UblockDir, "manifest.json"));
        public static bool IsInstallingUblock { get; private set; }

        public static bool IsInstallingTools { get; private set; }
        public static string ToolStatus { get; private set; } = "";
        public static float ToolProgress { get; private set; } = -1f;

        private static string CurrentYtdlpFile => Path.Combine(Plugin.ToolsDir, "yt-dlp.current");

        public static void Initialize()
        {
            CleanOldYtdlp();
            RefreshToolPaths();
        }

        public static void RefreshToolPaths()
        {
            string headUnitDir = Path.Combine(Paths.ConfigPath, "HeadUnit");
            YtdlpPath = FindYtdlpExecutable(Plugin.ToolsDir, headUnitDir);

            DenoPath = FindExecutable("deno.exe", new[]
            {
                Path.Combine(Plugin.ToolsDir, "deno.exe"),
                Path.Combine(headUnitDir, "deno.exe")
            });

            FfmpegPath = FindExecutable("ffmpeg.exe", new[]
            {
                Path.Combine(Plugin.ToolsDir, "ffmpeg", "ffmpeg.exe"),
                Path.Combine(Plugin.ToolsDir, "ffmpeg.exe"),
                Path.Combine(headUnitDir, "ffmpeg", "ffmpeg.exe"),
                Path.Combine(headUnitDir, "ffmpeg.exe")
            });
        }

        private static string FindYtdlpExecutable(string toolsDir, string headUnitDir)
        {
            string unpacked = ReadCurrentYtdlp(toolsDir);
            if (!string.IsNullOrEmpty(unpacked) && File.Exists(unpacked))
                return unpacked;

            string huUnpacked = ReadCurrentYtdlp(headUnitDir);
            if (!string.IsNullOrEmpty(huUnpacked) && File.Exists(huUnpacked))
                return huUnpacked;

            // Only fall back to unpacked directories or PATH; ignore legacy single-file yt-dlp.exe in ToolsDir
            // so Proton users automatically upgrade to yt-dlp_win.zip.
            return FindExecutable("yt-dlp.exe", new[]
            {
                Path.Combine(headUnitDir, "yt-dlp.exe")
            });
        }

        private static string ReadCurrentYtdlp(string baseDir)
        {
            try
            {
                string ptr = Path.Combine(baseDir, "yt-dlp.current");
                if (!File.Exists(ptr)) return null;
                string folder = File.ReadAllText(ptr, Encoding.ASCII).Trim();
                if (!Regex.IsMatch(folder, @"^yt-dlp-[0-9a-f]{12}$")) return null;
                string exe = Path.Combine(baseDir, folder, "yt-dlp.exe");
                return File.Exists(exe) ? exe : null;
            }
            catch
            {
                return null;
            }
        }

        private static void CleanOldYtdlp()
        {
            try
            {
                if (!Directory.Exists(Plugin.ToolsDir)) return;
                string keepExe = ReadCurrentYtdlp(Plugin.ToolsDir);
                string keepDir = !string.IsNullOrEmpty(keepExe) ? Path.GetFullPath(Path.GetDirectoryName(keepExe)) : null;

                foreach (string d in Directory.GetDirectories(Plugin.ToolsDir, "yt-dlp-*"))
                {
                    if (keepDir == null || !string.Equals(Path.GetFullPath(d), keepDir, StringComparison.OrdinalIgnoreCase))
                    {
                        try { Directory.Delete(d, true); } catch { }
                    }
                }

                // Remove legacy one-file yt-dlp.exe (broken on Linux/Proton) if present
                string legacyExe = Path.Combine(Plugin.ToolsDir, "yt-dlp.exe");
                if (File.Exists(legacyExe))
                {
                    try { File.Delete(legacyExe); } catch { }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Old yt-dlp cleanup skipped: " + ex.Message);
            }
        }

        private static string FindExecutable(string exeName, string[] candidates)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                    return candidates[i];
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                char sep = Path.PathSeparator;
                string[] dirs = pathEnv.Split(sep);
                for (int i = 0; i < dirs.Length; i++)
                {
                    try
                    {
                        string p = Path.Combine(dirs[i].Trim(), exeName);
                        if (File.Exists(p)) return p;
                    }
                    catch { }
                }
            }
            return null;
        }

        public static void OnMain(Action action)
        {
            if (action != null)
                MainQueue.Enqueue(action);
        }

        public static void PumpMainThread()
        {
            int budget = 16;
            while (budget-- > 0 && MainQueue.TryDequeue(out var act))
            {
                try { act(); }
                catch (Exception ex) { Plugin.Log.LogError("TLDMediaExt main-queue error: " + ex); }
            }
        }

        public static void StartInstallTools()
        {
            if (IsInstallingTools || Plugin.Runner == null)
                return;
            Plugin.Runner.StartCoroutine(InstallToolsCoroutine());
        }

        private static IEnumerator InstallToolsCoroutine()
        {
            IsInstallingTools = true;
            ToolProgress = 0f;

            try
            {
                Directory.CreateDirectory(Plugin.ToolsDir);

                if (!HasYtdlp)
                {
                    yield return DownloadAndInstallYtdlp();
                    if (!HasYtdlp) yield break;
                }

                if (!HasDeno)
                {
                    yield return DownloadAndInstallDeno();
                    if (!HasDeno) yield break;
                }

                if (!HasFfmpeg)
                {
                    yield return DownloadAndInstallFfmpeg();
                    if (!HasFfmpeg) yield break;
                }

                ToolStatus = "Ready! yt-dlp, Deno, and ffmpeg verified and installed.";
                ToolProgress = 1f;
            }
            finally
            {
                IsInstallingTools = false;
            }
        }

        private static IEnumerator DownloadAndInstallYtdlp()
        {
            ToolStatus = "Checking yt-dlp SHA-256 checksums...";
            string sumsText = null;
            using (var req = UnityWebRequest.Get(YtdlpReleaseBase + "SHA2-256SUMS"))
            {
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    ToolStatus = "Failed to fetch yt-dlp checksums: " + req.error;
                    yield break;
                }
                sumsText = req.downloadHandler.text;
            }

            string expectedHash = MediaMath.ParseChecksumFile(sumsText, YtdlpZipName);
            if (string.IsNullOrEmpty(expectedHash))
            {
                ToolStatus = "Could not find SHA-256 checksum for " + YtdlpZipName;
                yield break;
            }

            string zipPart = Path.Combine(Plugin.ToolsDir, "yt-dlp_win.zip.part");
            yield return DownloadFileVerified(YtdlpReleaseBase + YtdlpZipName, "yt-dlp (Proton-safe zip)", zipPart, expectedHash, ok =>
            {
                if (!ok) zipPart = null;
            });
            if (zipPart == null) yield break;

            ToolStatus = "Unpacking yt-dlp...";
            ToolProgress = -1f;
            string folderName = "yt-dlp-" + expectedHash.Substring(0, 12);
            string destDir = Path.Combine(Plugin.ToolsDir, folderName);
            string tmpDir = destDir + ".part";

            bool done = false;
            string err = null;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
                    Directory.CreateDirectory(tmpDir);
                    string root = Path.GetFullPath(tmpDir) + Path.DirectorySeparatorChar;

                    using (var zip = ZipFile.OpenRead(zipPart))
                    {
                        string prefix = null;
                        foreach (var e in zip.Entries)
                        {
                            string n = e.FullName.Replace('\\', '/');
                            if (n == "yt-dlp.exe" || n.EndsWith("/yt-dlp.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                prefix = n.Substring(0, n.Length - "yt-dlp.exe".Length);
                                break;
                            }
                        }
                        if (prefix == null)
                            throw new IOException("yt-dlp.exe missing from yt-dlp_win.zip");

                        foreach (var e in zip.Entries)
                        {
                            string n = e.FullName.Replace('\\', '/');
                            if (!n.StartsWith(prefix, StringComparison.Ordinal) || n.Length == prefix.Length)
                                continue;

                            string rel = n.Substring(prefix.Length);
                            string outPath = Path.GetFullPath(Path.Combine(tmpDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                            if (!outPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                                throw new IOException("Unsafe path in yt-dlp archive: " + n);

                            if (rel.EndsWith("/", StringComparison.Ordinal))
                            {
                                Directory.CreateDirectory(outPath);
                                continue;
                            }

                            Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                            e.ExtractToFile(outPath, true);
                        }
                    }

                    if (!File.Exists(Path.Combine(tmpDir, "yt-dlp.exe")))
                        throw new IOException("yt-dlp.exe missing after unpack");

                    if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
                    Directory.Move(tmpDir, destDir);
                    File.WriteAllText(CurrentYtdlpFile, folderName, Encoding.ASCII);
                    Plugin.Log.LogInfo($"yt-dlp verified (sha256 {expectedHash.Substring(0, 12)}) and unpacked to {destDir}");
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
                }
                finally
                {
                    TryDelete(zipPart);
                    done = true;
                }
            });

            while (!done) yield return null;

            if (err != null)
            {
                ToolStatus = "yt-dlp unpack error: " + err;
                yield break;
            }
            RefreshToolPaths();
        }

        private static IEnumerator DownloadAndInstallDeno()
        {
            ToolStatus = "Checking Deno SHA-256 checksum...";
            string sumText = null;
            using (var req = UnityWebRequest.Get(DenoZipUrl + ".sha256sum"))
            {
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    ToolStatus = "Failed to fetch Deno checksum: " + req.error;
                    yield break;
                }
                sumText = req.downloadHandler.text;
            }

            string expectedHash = MediaMath.ParseChecksumFile(sumText, "deno-x86_64-pc-windows-msvc.zip")
                                  ?? MediaMath.ParseChecksumFile(sumText, null);
            if (string.IsNullOrEmpty(expectedHash))
            {
                ToolStatus = "Could not parse Deno SHA-256 checksum.";
                yield break;
            }

            string zipPart = Path.Combine(Plugin.ToolsDir, "deno.zip.part");
            yield return DownloadFileVerified(DenoZipUrl, "Deno", zipPart, expectedHash, ok =>
            {
                if (!ok) zipPart = null;
            });
            if (zipPart == null) yield break;

            ToolStatus = "Unpacking Deno...";
            ToolProgress = -1f;
            string target = Path.Combine(Plugin.ToolsDir, "deno.exe");
            string tmp = target + ".part";
            bool done = false;
            string err = null;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using (var zip = ZipFile.OpenRead(zipPart))
                    {
                        var entry = zip.GetEntry("deno.exe");
                        if (entry == null)
                            throw new IOException("deno.exe missing from archive");
                        entry.ExtractToFile(tmp, true);
                    }
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(tmp, target);
                    Plugin.Log.LogInfo($"Deno verified (sha256 {expectedHash.Substring(0, 12)}) and installed to {target}");
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    TryDelete(tmp);
                }
                finally
                {
                    TryDelete(zipPart);
                    done = true;
                }
            });

            while (!done) yield return null;

            if (err != null)
            {
                ToolStatus = "Deno unpack error: " + err;
                yield break;
            }
            RefreshToolPaths();
        }

        private static IEnumerator DownloadAndInstallFfmpeg()
        {
            ToolStatus = "Checking ffmpeg SHA-256 checksums...";
            string sumsText = null;
            using (var req = UnityWebRequest.Get(FfmpegBase + "checksums.sha256"))
            {
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    ToolStatus = "Failed to fetch ffmpeg checksums: " + req.error;
                    yield break;
                }
                sumsText = req.downloadHandler.text;
            }

            string expectedHash = MediaMath.ParseChecksumFile(sumsText, FfmpegZipName);
            if (string.IsNullOrEmpty(expectedHash))
            {
                ToolStatus = "Could not find SHA-256 checksum for " + FfmpegZipName;
                yield break;
            }

            string zipPart = Path.Combine(Plugin.ToolsDir, "ffmpeg.zip.part");
            yield return DownloadFileVerified(FfmpegBase + FfmpegZipName, "ffmpeg", zipPart, expectedHash, ok =>
            {
                if (!ok) zipPart = null;
            });
            if (zipPart == null) yield break;

            ToolStatus = "Unpacking ffmpeg...";
            ToolProgress = -1f;
            bool done = false;
            string err = null;
            string ffmpegDir = Path.Combine(Plugin.ToolsDir, "ffmpeg");

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string tmpDir = ffmpegDir + ".part";
                try
                {
                    if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
                    Directory.CreateDirectory(tmpDir);
                    string root = Path.GetFullPath(tmpDir) + Path.DirectorySeparatorChar;

                    using (var zip = ZipFile.OpenRead(zipPart))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            string[] parts = entry.FullName.Replace('\\', '/').Split('/');
                            if (parts.Length == 3 && parts[1] == "bin" &&
                                (parts[2].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                                 parts[2].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) &&
                                !parts[2].Equals("ffplay.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                string destFile = Path.GetFullPath(Path.Combine(tmpDir, parts[2]));
                                if (!destFile.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("Unsafe path in ffmpeg archive: " + entry.FullName);
                                entry.ExtractToFile(destFile, true);
                            }
                        }
                    }

                    if (!File.Exists(Path.Combine(tmpDir, "ffmpeg.exe")))
                        throw new IOException("ffmpeg.exe missing from archive");

                    if (Directory.Exists(ffmpegDir)) Directory.Delete(ffmpegDir, true);
                    Directory.Move(tmpDir, ffmpegDir);
                    Plugin.Log.LogInfo($"ffmpeg verified (sha256 {expectedHash.Substring(0, 12)}) and unpacked to {ffmpegDir}");
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
                }
                finally
                {
                    TryDelete(zipPart);
                    done = true;
                }
            });

            while (!done) yield return null;

            if (err != null)
            {
                ToolStatus = "ffmpeg unpack error: " + err;
                yield break;
            }
            RefreshToolPaths();
        }

        private static IEnumerator DownloadFileVerified(string url, string label, string destPart, string expectedSha256, Action<bool> done)
        {
            using (var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET, new DownloadHandlerFile(destPart) { removeFileOnAbort = true }, null))
            {
                req.timeout = 300;
                var op = req.SendWebRequest();
                while (!op.isDone)
                {
                    ToolProgress = Mathf.Clamp01(op.progress);
                    ToolStatus = $"Downloading {label}... {req.downloadedBytes / 1048576f:0.0} MB";
                    yield return null;
                }
                if (req.result != UnityWebRequest.Result.Success)
                {
                    ToolStatus = $"Failed to download {label}: {req.error}";
                    TryDelete(destPart);
                    done(false);
                    yield break;
                }
            }

            ToolStatus = $"Verifying {label} SHA-256 checksum...";
            ToolProgress = -1f;
            bool hashDone = false;
            bool hashOk = false;
            string hashErr = null;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string actual = ComputeFileSha256(destPart);
                    hashOk = string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex)
                {
                    hashErr = ex.Message;
                }
                finally
                {
                    hashDone = true;
                }
            });

            while (!hashDone) yield return null;

            if (!hashOk)
            {
                ToolStatus = hashErr != null
                    ? $"Checksum error for {label}: {hashErr}"
                    : $"{label} SHA-256 checksum mismatch! File rejected.";
                TryDelete(destPart);
                done(false);
                yield break;
            }

            done(true);
        }

        private static string ComputeFileSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string DenoArg() =>
            HasDeno ? $"--js-runtimes \"deno:{DenoPath}\" " : "";

        /// Resolves a YouTube playlist URL into a list of TrackItems with validated 11-char VideoIds.
        public static void ResolveYouTubePlaylist(string playlistUrl, Action<List<TrackItem>, string> callback)
        {
            if (!HasYtdlp)
            {
                OnMain(() => callback(null, "Install yt-dlp first (Settings tab)."));
                return;
            }

            var parsed = MediaMath.ParseInput(playlistUrl);
            string safeUrl = parsed.Kind == MediaInputKind.YouTubePlaylist
                ? MediaMath.BuildSafeYouTubePlaylistUrl(parsed.Id)
                : null;
            if (string.IsNullOrEmpty(safeUrl))
            {
                OnMain(() => callback(null, "Invalid YouTube playlist link."));
                return;
            }

            string args = $"--encoding utf-8 --ignore-config --flat-playlist --no-warnings --no-update --ignore-errors --playlist-end 40 {DenoArg()}--print \"%(id)s\t%(title)s\t%(duration)s\" -- \"{safeUrl}\"";
            RunProcess(YtdlpPath, args, 60000, (code, stdout, stderr) =>
            {
                var list = new List<TrackItem>();
                if (!string.IsNullOrEmpty(stdout))
                {
                    string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string[] cols = lines[i].Split('\t');
                        if (cols.Length >= 2 && MediaMath.IsValidYouTubeId(cols[0]))
                        {
                            float dur = 0f;
                            if (cols.Length >= 3)
                                float.TryParse(cols[2], NumberStyles.Any, CultureInfo.InvariantCulture, out dur);
                            list.Add(new TrackItem
                            {
                                VideoId = cols[0],
                                Title = cols[1].Trim(),
                                DurationSec = dur,
                                SourceUrl = MediaMath.BuildSafeYouTubeUrl(cols[0])
                            });
                        }
                    }
                }
                string err = list.Count == 0 ? ("Failed to load playlist: " + FirstLine(stderr)) : null;
                OnMain(() => callback(list, err));
            });
        }

        /// Resolves a search query (e.g. from search bar or Spotify) to a validated 11-char YouTube VideoId BEFORE syncing.
        public static void ResolveSearchToVideoId(string query, Action<string, string, string> callback)
        {
            if (!HasYtdlp)
            {
                OnMain(() => callback(null, null, "yt-dlp is not installed! Click 'Install yt-dlp + Deno + ffmpeg'."));
                return;
            }

            string clean = MediaMath.SanitizeSearchQuery(query);
            if (string.IsNullOrEmpty(clean))
            {
                OnMain(() => callback(null, null, "Empty search query."));
                return;
            }

            string args = $"--encoding utf-8 --ignore-config --flat-playlist --no-warnings --no-update --playlist-end 1 {DenoArg()}--print \"%(id)s\t%(title)s\" -- \"ytsearch1:{clean}\"";
            RunProcess(YtdlpPath, args, 60000, (code, stdout, stderr) =>
            {
                string videoId = null;
                string title = null;
                if (!string.IsNullOrEmpty(stdout))
                {
                    string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string[] cols = lines[i].Split('\t');
                        if (cols.Length >= 1 && MediaMath.IsValidYouTubeId(cols[0]))
                        {
                            videoId = cols[0];
                            if (cols.Length >= 2) title = cols[1].Trim();
                            break;
                        }
                    }
                }

                if (videoId == null)
                {
                    string why = FirstLine(stderr);
                    OnMain(() => callback(null, null, string.IsNullOrEmpty(why) ? "No YouTube results found." : "yt-dlp search error: " + why));
                }
                else
                {
                    OnMain(() => callback(videoId, title, null));
                }
            });
        }

        /// Downloads audio ONLY for a validated 11-char YouTube VideoId (rebuilding the URL locally),
        /// or validates and passes through a direct remote HTTP/HTTPS audio stream URL.
        public static void DownloadTrackAudio(TrackItem track, Action<string, string> callback)
        {
            if (track == null)
            {
                OnMain(() => callback(null, "Empty track."));
                return;
            }

            if (track.IsDirectAudio)
            {
                if (!MediaMath.IsSafeRemoteDirectAudioUrl(track.SourceUrl))
                {
                    OnMain(() => callback(null, "Blocked unsafe or local direct audio URL."));
                    return;
                }
                OnMain(() => callback(track.SourceUrl, null));
                return;
            }

            if (!MediaMath.IsValidYouTubeId(track.VideoId))
            {
                OnMain(() => callback(null, "Invalid or missing YouTube video ID."));
                return;
            }

            if (!HasYtdlp)
            {
                OnMain(() => callback(null, "yt-dlp is not installed! Click 'Install yt-dlp + Deno + ffmpeg'."));
                return;
            }

            string videoId = track.VideoId;
            string safeWatchUrl = MediaMath.BuildSafeYouTubeUrl(videoId);
            string key = MediaMath.SanitizeFileKey(videoId);

            string cachedMp3 = Path.Combine(Plugin.CacheDir, key + ".mp3");
            string cachedOgg = Path.Combine(Plugin.CacheDir, key + ".ogg");
            if (File.Exists(cachedMp3))
            {
                track.LocalFile = cachedMp3;
                OnMain(() => callback(cachedMp3, null));
                return;
            }
            if (File.Exists(cachedOgg))
            {
                track.LocalFile = cachedOgg;
                OnMain(() => callback(cachedOgg, null));
                return;
            }

            string outTemplate = Path.Combine(Plugin.CacheDir, key + ".%(ext)s").Replace("%", "%%");
            // Restore %(ext)s token after escaping % in directory path
            outTemplate = Path.Combine(Plugin.CacheDir.Replace("%", "%%"), key + ".%(ext)s");

            string ffmpegArg = HasFfmpeg
                ? $"--ffmpeg-location \"{Path.GetDirectoryName(FfmpegPath)}\" -x --audio-format mp3 --audio-quality 128K "
                : "-f \"bestaudio[ext=mp3]/bestaudio[ext=ogg]/bestaudio\" ";

            string args = $"--encoding utf-8 --ignore-config --no-playlist --no-warnings --no-update {DenoArg()}--print after_move:title {ffmpegArg}-o \"{outTemplate}\" -- \"{safeWatchUrl}\"";

            RunProcess(YtdlpPath, args, 180000, (code, stdout, stderr) =>
            {
                string resolvedTitle = FirstLine(stdout);
                if (!string.IsNullOrEmpty(resolvedTitle) &&
                    (string.IsNullOrEmpty(track.Title) ||
                     track.Title.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
                     track.Title.StartsWith("YouTube: ", StringComparison.Ordinal)))
                {
                    track.Title = resolvedTitle;
                }

                string foundFile = null;
                if (File.Exists(cachedMp3)) foundFile = cachedMp3;
                else if (File.Exists(cachedOgg)) foundFile = cachedOgg;
                else
                {
                    string[] matches = Directory.GetFiles(Plugin.CacheDir, key + ".*");
                    for (int i = 0; i < matches.Length; i++)
                    {
                        string ext = Path.GetExtension(matches[i]).ToLowerInvariant();
                        if (ext == ".mp3" || ext == ".ogg" || ext == ".wav")
                        {
                            foundFile = matches[i];
                            break;
                        }
                    }
                }

                if (foundFile != null)
                {
                    track.LocalFile = foundFile;
                    TrimCache();
                    OnMain(() => callback(foundFile, null));
                }
                else
                {
                    string err = HasFfmpeg
                        ? ("yt-dlp error: " + FirstLine(stderr))
                        : "Install ffmpeg (Settings tab) to convert YouTube audio to MP3.";
                    OnMain(() => callback(null, err));
                }
            });
        }

        private static void TrimCache()
        {
            try
            {
                var files = new DirectoryInfo(Plugin.CacheDir).GetFiles();
                if (files.Length <= 25) return;
                Array.Sort(files, (a, b) => a.LastAccessTimeUtc.CompareTo(b.LastAccessTimeUtc));
                int toDelete = files.Length - 25;
                for (int i = 0; i < toDelete; i++)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
            catch { }
        }

        private static void RunProcess(string exe, string args, int timeoutMs, Action<int, string, string> done)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int code = -1;
                var outSb = new StringBuilder();
                var errSb = new StringBuilder();
                Process proc = null;

                try
                {
                    var psi = new ProcessStartInfo(exe, args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                        WorkingDirectory = Path.GetDirectoryName(exe) ?? Plugin.ToolsDir
                    };
                    psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                    psi.EnvironmentVariables["PYTHONUTF8"] = "1";

                    proc = new Process { StartInfo = psi };
                    proc.OutputDataReceived += (s, e) => { if (e.Data != null) outSb.AppendLine(e.Data); };
                    proc.ErrorDataReceived += (s, e) => { if (e.Data != null) errSb.AppendLine(e.Data); };

                    lock (ProcLock) ActiveProcs.Add(proc);

                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    if (!proc.WaitForExit(timeoutMs))
                    {
                        KillTree(proc);
                        errSb.AppendLine("Timeout");
                    }
                    else
                    {
                        proc.WaitForExit();
                        code = proc.ExitCode;
                    }
                }
                catch (Exception ex)
                {
                    errSb.AppendLine(ex.Message);
                }
                finally
                {
                    if (proc != null)
                    {
                        lock (ProcLock) ActiveProcs.Remove(proc);
                        try { proc.Dispose(); } catch { }
                    }
                }

                done?.Invoke(code, outSb.ToString(), errSb.ToString());
            });
        }

        private static void KillTree(Process p)
        {
            try
            {
                using (var k = Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {p.Id}")
                { UseShellExecute = false, CreateNoWindow = true }))
                    k?.WaitForExit(3000);
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        public static void KillAllProcesses()
        {
            lock (ProcLock)
            {
                foreach (var p in ActiveProcs)
                    KillTree(p);
                ActiveProcs.Clear();
            }
        }

        private static string FirstLine(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            string first = null;
            string[] lines = s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string t = lines[i].Trim();
                if (t.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
                    return t;
                if (first == null)
                    first = t;
            }
            return first ?? "";
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        public static void EnsureUblockInstalled()
        {
            if (Plugin.TvAdblockEnabled == null || !Plugin.TvAdblockEnabled.Value)
                return;
            if (HasUblock || IsInstallingUblock || Plugin.Runner == null)
                return;
            Plugin.Runner.StartCoroutine(InstallUblockCoroutine());
        }

        private static IEnumerator InstallUblockCoroutine()
        {
            IsInstallingUblock = true;
            string zipPart = Path.Combine(Plugin.DataDir, "ublock.zip.part");
            string tmpDir = Plugin.UblockDir + ".tmp";
            try
            {
                Directory.CreateDirectory(Plugin.DataDir);
                Plugin.Log.LogInfo("uBlock: checking latest uBlock Origin Lite release...");

                string downloadUrl = null;
                using (var metaReq = UnityWebRequest.Get(UblockLatestApiUrl))
                {
                    metaReq.SetRequestHeader("User-Agent", "TLDMediaExt");
                    metaReq.timeout = 20;
                    yield return metaReq.SendWebRequest();
                    if (metaReq.result != UnityWebRequest.Result.Success)
                    {
                        Plugin.Log.LogWarning("uBlock: failed to query GitHub release metadata: " + metaReq.error);
                        yield break;
                    }

                    var root = MiniJson.Parse(metaReq.downloadHandler.text) as Dictionary<string, object>;
                    if (root != null && root.TryGetValue("assets", out var assetsObj) && assetsObj is List<object> assets)
                    {
                        foreach (var a in assets)
                        {
                            if (a is Dictionary<string, object> ad)
                            {
                                string name = MiniJson.GetStr(ad, "name") ?? "";
                                if (name.IndexOf("chromium", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                                {
                                    downloadUrl = MiniJson.GetStr(ad, "browser_download_url");
                                    break;
                                }
                            }
                        }
                    }
                }

                if (string.IsNullOrEmpty(downloadUrl))
                {
                    Plugin.Log.LogWarning("uBlock: could not locate Chromium zip asset in latest release.");
                    yield break;
                }

                Plugin.Log.LogInfo("uBlock: downloading " + downloadUrl);
                using (var dlReq = new UnityWebRequest(downloadUrl, UnityWebRequest.kHttpVerbGET,
                    new DownloadHandlerFile(zipPart) { removeFileOnAbort = true }, null))
                {
                    dlReq.SetRequestHeader("User-Agent", "TLDMediaExt");
                    dlReq.timeout = 180;
                    yield return dlReq.SendWebRequest();
                    if (dlReq.result != UnityWebRequest.Result.Success)
                    {
                        Plugin.Log.LogWarning("uBlock: download failed: " + dlReq.error);
                        TryDelete(zipPart);
                        yield break;
                    }
                }

                bool extractOk = false;
                string extractErr = null;
                bool extractDone = false;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
                        Directory.CreateDirectory(tmpDir);
                        string root = Path.GetFullPath(tmpDir) + Path.DirectorySeparatorChar;
                        using (var zip = ZipFile.OpenRead(zipPart))
                        {
                            foreach (var e in zip.Entries)
                            {
                                string rel = e.FullName.Replace('\\', '/');
                                string outPath = Path.GetFullPath(Path.Combine(tmpDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                                if (!outPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("Unsafe path in uBlock archive: " + rel);
                                if (rel.EndsWith("/", StringComparison.Ordinal))
                                {
                                    Directory.CreateDirectory(outPath);
                                    continue;
                                }
                                Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                                e.ExtractToFile(outPath, true);
                            }
                        }
                        if (!File.Exists(Path.Combine(tmpDir, "manifest.json")))
                            throw new IOException("manifest.json missing from archive");
                        if (Directory.Exists(Plugin.UblockDir)) Directory.Delete(Plugin.UblockDir, true);
                        Directory.Move(tmpDir, Plugin.UblockDir);
                        extractOk = true;
                    }
                    catch (Exception ex)
                    {
                        extractErr = ex.Message;
                        try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
                    }
                    finally
                    {
                        TryDelete(zipPart);
                        extractDone = true;
                    }
                });

                while (!extractDone)
                    yield return null;

                if (extractOk)
                    Plugin.Log.LogInfo("uBlock Origin Lite installed cleanly to " + Plugin.UblockDir);
                else
                    Plugin.Log.LogWarning("uBlock: extraction failed: " + extractErr);
            }
            finally
            {
                IsInstallingUblock = false;
            }
        }
    }
}
