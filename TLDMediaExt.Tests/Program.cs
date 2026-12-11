using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using TLDMediaExt;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static void Assert(bool cond, string name)
    {
        if (cond)
        {
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name}");
        }
    }

    private static string FindGameDir()
    {
        string env = Environment.GetEnvironmentVariable("TLD_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TheLongDrive_Data", "Managed", "Assembly-CSharp.dll")))
                return dir.FullName;
            dir = dir.Parent;
        }
        string[] candidates =
        {
            @"C:\Program Files (x86)\Steam\steamapps\common\The Long Drive",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Steam", "steamapps", "common", "The Long Drive")
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    private static int Main()
    {
        Console.WriteLine("=== TLDMediaExt Unit & Harmony/IL Verification ===");

        // 1. CEF args unmuting & uBlock tests
        string origArgs = "--remote-debugging-address=127.0.0.1 --lang=en-US --mute-audio --hide-scrollbars --disable-extensions --autoplay-policy=user-gesture-required";
        string patched = MediaMath.PatchCefArgs(origArgs, unmuteAudio: true, allowAutoplay: true);
        Assert(!patched.Contains("--mute-audio"), "PatchCefArgs removes --mute-audio");
        Assert(patched.Contains("--autoplay-policy=no-user-gesture-required"), "PatchCefArgs relaxes autoplay policy");
        Assert(MediaMath.PatchCefArgs(origArgs, unmuteAudio: false, allowAutoplay: false).Contains("--mute-audio"), "PatchCefArgs preserves --mute-audio when disabled");

        string patchedUb = MediaMath.PatchCefArgs(origArgs, unmuteAudio: true, allowAutoplay: true, ublockExtensionDir: @"C:\cfg\TLDMediaExt\ublock");
        Assert(!patchedUb.Contains("--disable-extensions "), "PatchCefArgs removes --disable-extensions when uBlock enabled");
        Assert(patchedUb.Contains("--load-extension=\"C:\\cfg\\TLDMediaExt\\ublock\""), "PatchCefArgs adds --load-extension for uBlock");
        Assert(patchedUb.Contains("--disable-extensions-except=\"C:\\cfg\\TLDMediaExt\\ublock\""), "PatchCefArgs adds --disable-extensions-except for uBlock");

        // 1b. TV media sync math tests
        Assert(MediaMath.ExtractMediaPageKey("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=42s") == "yt:dQw4w9WgXcQ", "ExtractMediaPageKey normalizes YouTube watch URL");
        Assert(MediaMath.ExtractMediaPageKey("https://youtu.be/dQw4w9WgXcQ") == "yt:dQw4w9WgXcQ", "ExtractMediaPageKey normalizes youtu.be URL");
        Assert(MediaMath.ExtractMediaPageKey("https://example.com/Video#part2") == "https://example.com/video", "ExtractMediaPageKey strips hash & lowercases");
        Assert(Math.Abs(MediaMath.ComputeSyncedMediaTime(10f, false, 1f, 100.0, 102.5) - 12.5f) < 0.01f, "ComputeSyncedMediaTime advances while playing");
        Assert(Math.Abs(MediaMath.ComputeSyncedMediaTime(10f, true, 1f, 100.0, 105.0) - 10.0f) < 0.01f, "ComputeSyncedMediaTime holds while paused");
        Assert(Math.Abs(MediaMath.ComputeSyncedMediaTime(10f, false, 2f, 100.0, 103.0) - 16.0f) < 0.01f, "ComputeSyncedMediaTime scales by playbackRate");

        // 2. Spatial gain & directional 3D panning tests
        Assert(Math.Abs(MediaMath.ComputeSpatialGain(0.5f, 22f, 0.8f, true) - 0.8f) < 0.001f, "Spatial gain full volume within 2m");
        Assert(MediaMath.ComputeSpatialGain(25f, 22f, 0.8f, true) == 0f, "Spatial gain zero beyond maxDistance");
        Assert(MediaMath.ComputeSpatialGain(1f, 22f, 0.8f, false) == 0f, "Spatial gain zero when TV is OFF");
        float mid = MediaMath.ComputeSpatialGain(12f, 22f, 1.0f, true);
        Assert(mid > 0.1f && mid < 0.5f, $"Spatial gain smooth falloff at 12m ({mid:0.00})");

        var spRight = MediaMath.ComputeDirectionalAudio(0, 0, 0, 0, 0, 1, 1, 0, 0, 5, 0, 0, 22f, 1f, true);
        Assert(spRight.Pan > 0.95f && spRight.LowpassHz > 19000f, $"Directional right ear pan={spRight.Pan:0.00}");
        var spLeft = MediaMath.ComputeDirectionalAudio(0, 0, 0, 0, 0, 1, 1, 0, 0, -5, 0, 0, 22f, 1f, true);
        Assert(spLeft.Pan < -0.95f && spLeft.LowpassHz > 19000f, $"Directional left ear pan={spLeft.Pan:0.00}");
        var spFront = MediaMath.ComputeDirectionalAudio(0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 5, 22f, 1f, true);
        var spBehind = MediaMath.ComputeDirectionalAudio(0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, -5, 22f, 1f, true);
        Assert(Math.Abs(spFront.Pan) < 0.01f && spFront.LowpassHz > 19900f, "Directional front centered and full bandwidth");
        Assert(Math.Abs(spBehind.Pan) < 0.01f && spBehind.LowpassHz <= 4600f && spBehind.Gain < spFront.Gain, "Directional behind has head-shadow lowpass and softer gain");

        // 3. URL parsing tests
        var yt1 = MediaMath.ParseInput("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=12");
        Assert(yt1.Kind == MediaInputKind.YouTubeVideo && yt1.Id == "dQw4w9WgXcQ", "Parse standard YouTube watch URL");
        var yt2 = MediaMath.ParseInput("https://youtu.be/MV_3Dpw-BRY");
        Assert(yt2.Kind == MediaInputKind.YouTubeVideo && yt2.Id == "MV_3Dpw-BRY", "Parse short youtu.be URL");
        var ytRawId = MediaMath.ParseInput("dQw4w9WgXcQ");
        Assert(ytRawId.Kind == MediaInputKind.YouTubeVideo && ytRawId.Id == "dQw4w9WgXcQ", "Parse raw 11-char YouTube ID");
        var ytPl = MediaMath.ParseInput("https://www.youtube.com/playlist?list=PLFgquLnL59alCl_2TQvOiD5Vgm1hCaGSI");
        Assert(ytPl.Kind == MediaInputKind.YouTubePlaylist && ytPl.Id == "PLFgquLnL59alCl_2TQvOiD5Vgm1hCaGSI", "Parse YouTube playlist URL");
        var spTr = MediaMath.ParseInput("https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT?si=123");
        Assert(spTr.Kind == MediaInputKind.SpotifyLink && spTr.SubKind == "track" && spTr.Id == "4cOdK2wGLETKBW3PvgPWqT", "Parse Spotify track URL");
        var spPl = MediaMath.ParseInput("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M");
        Assert(spPl.Kind == MediaInputKind.SpotifyLink && spPl.SubKind == "playlist", "Parse Spotify playlist URL");
        var direct = MediaMath.ParseInput("https://stream.example.com/synthwave.mp3");
        Assert(direct.Kind == MediaInputKind.DirectAudioUrl, "Parse direct MP3 stream URL");
        var query = MediaMath.ParseInput("Kavinsky Nightcall");
        Assert(query.Kind == MediaInputKind.SearchQuery, "Parse plain search query");

        // 3b. Security validation tests (preventing yt-dlp command injection & SSRF)
        Assert(MediaMath.IsValidYouTubeId("dQw4w9WgXcQ"), "IsValidYouTubeId accepts valid 11-char ID");
        Assert(!MediaMath.IsValidYouTubeId("dQw4w9WgXcQ\" --exec calc"), "IsValidYouTubeId rejects quote/option injection");
        Assert(!MediaMath.IsValidYouTubeId("-exec=calc1"), "IsValidYouTubeId rejects 10-char or option-like strings");
        Assert(!MediaMath.IsValidYouTubeId("short"), "IsValidYouTubeId rejects short ID");
        Assert(MediaMath.BuildSafeYouTubeUrl("dQw4w9WgXcQ") == "https://www.youtube.com/watch?v=dQw4w9WgXcQ", "BuildSafeYouTubeUrl rebuilds canonical URL");
        Assert(MediaMath.BuildSafeYouTubeUrl("bad\" --exec calc") == null, "BuildSafeYouTubeUrl returns null on malicious ID");
        Assert(MediaMath.BuildSafeYouTubePlaylistUrl("PLFgquLnL59alCl_2TQvOiD5Vgm1hCaGSI") == "https://www.youtube.com/playlist?list=PLFgquLnL59alCl_2TQvOiD5Vgm1hCaGSI", "BuildSafeYouTubePlaylistUrl rebuilds playlist URL");
        Assert(MediaMath.BuildSafeYouTubePlaylistUrl("bad\" --exec calc") == null, "BuildSafeYouTubePlaylistUrl rejects injection");
        Assert(MediaMath.SanitizeSearchQuery("--exec \"calc.exe\" Nightcall") == "exec calc.exe Nightcall", "SanitizeSearchQuery strips quotes and leading dashes");
        Assert(MediaMath.IsSafeRemoteDirectAudioUrl("https://cdn.example.com/radio/stream.mp3"), "IsSafeRemoteDirectAudioUrl accepts public HTTPS stream");
        Assert(!MediaMath.IsSafeRemoteDirectAudioUrl("file:///etc/passwd"), "IsSafeRemoteDirectAudioUrl rejects file://");
        Assert(!MediaMath.IsSafeRemoteDirectAudioUrl("http://127.0.0.1:8080/test.mp3"), "IsSafeRemoteDirectAudioUrl rejects loopback IPv4");
        Assert(!MediaMath.IsSafeRemoteDirectAudioUrl("http://192." + "168.1.10/test.mp3"), "IsSafeRemoteDirectAudioUrl rejects LAN IPv4");
        Assert(!MediaMath.IsSafeRemoteDirectAudioUrl("http://localhost/test.mp3"), "IsSafeRemoteDirectAudioUrl rejects localhost");
        Assert(!MediaMath.IsSafeRemoteDirectAudioUrl("https://example.com/a.mp3\" --exec calc"), "IsSafeRemoteDirectAudioUrl rejects quotes/spaces");

        // 3c. Checksum parser tests
        string sampleSums = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  yt-dlp.exe\n" +
                            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  yt-dlp_win.zip\n";
        Assert(MediaMath.ParseChecksumFile(sampleSums, "yt-dlp_win.zip") == "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "ParseChecksumFile extracts yt-dlp_win.zip hash");
        // Deno's real .sha256sum file: PowerShell's Get-FileHash list, CRLF (as published for Deno 2.x)
        string denoSum = "\r\nAlgorithm : SHA256\r\nHash      : ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789\r\nPath      : C:\\a\\deno\\deno\\target\\release\\deno-x86_64-pc-windows-msvc.zip\r\n\r\n";
        Assert(MediaMath.ParseChecksumFile(denoSum, "deno-x86_64-pc-windows-msvc.zip") == "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", "ParseChecksumFile lowercases Deno hash");
        Assert(MediaMath.ParseChecksumFile("not-a-hash  yt-dlp_win.zip", "yt-dlp_win.zip") == null, "ParseChecksumFile rejects malformed hash");

        // 3d. Radio playback state machine tests (failed track & end-of-track after seeking)
        Assert(MediaMath.EvaluateRadioTick(false, true, true, false, false, true, false, false, false, 1) == RadioPlaybackAction.None, "EvaluateRadioTick does not play when trackFailed");
        Assert(MediaMath.EvaluateRadioTick(false, true, true, false, false, false, true, true, false, 1) == RadioPlaybackAction.None, "EvaluateRadioTick does not replay when trackFinished");
        Assert(MediaMath.EvaluateRadioTick(false, true, true, false, false, false, false, true, false, 1) == RadioPlaybackAction.MarkFinished, "EvaluateRadioTick marks finished on natural end (single track, even at time=0)");
        Assert(MediaMath.EvaluateRadioTick(false, true, true, false, false, false, false, true, true, 1) == RadioPlaybackAction.RestartLoop, "EvaluateRadioTick restarts loop when LoopTrack=true");
        Assert(MediaMath.EvaluateRadioTick(false, true, true, false, false, false, false, true, false, 3) == RadioPlaybackAction.AdvanceNext, "EvaluateRadioTick advances queue when Queue.Count > 1");
        Assert(MediaMath.EvaluateRadioTick(false, true, false, false, false, false, false, true, false, 1) == RadioPlaybackAction.Resume, "EvaluateRadioTick resumes when radio power turns back on");

        // 4. PKCE challenge test
        string verifier = MediaMath.GeneratePkceVerifier(64);
        string challenge = MediaMath.ComputePkceChallenge(verifier);
        Assert(verifier.Length == 64 && !string.IsNullOrEmpty(challenge) && !challenge.Contains('=') && !challenge.Contains('+'), "PKCE verifier & S256 base64url challenge valid");

        // 5. Spotify embed __NEXT_DATA__ parsing test
        string fakeEmbed = "<html><script id=\"__NEXT_DATA__\" type=\"application/json\">{\"props\":{\"pageProps\":{\"state\":{\"data\":{\"entity\":{\"trackList\":[{\"title\":\"Nightcall\",\"subtitle\":\"Kavinsky\"},{\"title\":\"Resonance\",\"subtitle\":\"HOME\"}]}}}}}}</script></html>";
        var parsedTracks = MediaMath.ParseSpotifyEmbedTracks(fakeEmbed);
        Assert(parsedTracks.Count == 2 && parsedTracks[0].title == "Nightcall" && parsedTracks[0].artist == "Kavinsky", "Parse Spotify embed trackList JSON");

        // 6. Mono.Cecil verification against Assembly-CSharp.dll
        string gameDir = FindGameDir();
        string asmPath = Path.Combine(gameDir, @"TheLongDrive_Data\Managed\Assembly-CSharp.dll");
        using (var asm = AssemblyDefinition.ReadAssembly(asmPath))
        {
            var radioType = asm.MainModule.Types.FirstOrDefault(t => t.Name == "radioscript");
            Assert(radioType != null, "Assembly-CSharp has radioscript");
            Assert(radioType?.Methods.Any(m => m.Name == "SetRadio") == true, "radioscript.SetRadio exists");
            Assert(radioType?.Fields.Any(f => f.Name == "SS") == true && radioType?.Fields.Any(f => f.Name == "SC") == true && radioType?.Fields.Any(f => f.Name == "Bvolume") == true, "radioscript fields SS/SC/Bvolume exist");

            var mainType = asm.MainModule.Types.FirstOrDefault(t => t.Name == "mainscript");
            Assert(mainType?.Methods.Any(m => m.Name == "SetCursorVisible") == true, "mainscript.SetCursorVisible exists");
            Assert(mainType?.Methods.Any(m => m.Name == "SomeInputSelected") == true, "mainscript.SomeInputSelected exists");
            Assert(mainType?.Methods.Any(m => m.Name == "SomeMenuOpen") == true, "mainscript.SomeMenuOpen exists");
        }

        // 7. Mono.Cecil verification against compiled TLDMediaExt.dll (clean GPL-3.0 embedded TvBrowser)
        string modPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bin", "Release", "net472", "TLDMediaExt.dll"));
        Assert(File.Exists(modPath), "Compiled TLDMediaExt.dll exists");
        if (File.Exists(modPath))
        {
            using var tvAsm = AssemblyDefinition.ReadAssembly(modPath);
            Assert(tvAsm.MainModule.Resources.Any(r => r.Name == "host.tvbrowser-host.dll"), "TLDMediaExt.dll embeds host.tvbrowser-host.dll");
            Assert(tvAsm.MainModule.Resources.Any(r => r.Name == "host.tvbrowser-host"), "TLDMediaExt.dll embeds host.tvbrowser-host");
            Assert(tvAsm.MainModule.Resources.Any(r => r.Name == "host.libatk-bridge-2.0.so.0"), "TLDMediaExt.dll embeds host.libatk-bridge-2.0.so.0");
            Assert(tvAsm.MainModule.Resources.Any(r => r.Name == "host.libatspi.so.0"), "TLDMediaExt.dll embeds host.libatspi.so.0");

            var browserType = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.Browser");
            var startHost = browserType?.Methods.FirstOrDefault(m => m.Name == "StartHost");
            Assert(startHost != null, "Embedded TvBrowser.Browser.StartHost exists");
            bool callsTransform = startHost != null && startHost.Body.Instructions.Any(
                i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "TransformCefArgs");
            Assert(callsTransform, "Embedded TvBrowser.Browser.StartHost calls TransformCefArgs directly");

            var tabType = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.Tab");
            Assert(tabType?.Methods.Any(m => m.Name == "Setup") == true, "Embedded TvBrowser.Tab.Setup exists");
            Assert(tabType?.Methods.Any(m => m.Name == "Send") == true, "Embedded TvBrowser.Tab.Send exists");
            Assert(tabType?.Fields.Any(f => f.Name == "Url") == true, "Embedded TvBrowser.Tab.Url exists");

            var cdpType = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.Cdp");
            var cdpMsgType = cdpType?.NestedTypes.FirstOrDefault(t => t.Name == "Message");
            Assert(cdpMsgType?.Fields.Any(f => f.Name == "Result") == true, "Embedded TvBrowser.Cdp+Message.Result exists");

            var screenType = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.TvScreen");
            Assert(screenType?.Fields.Any(f => f.Name == "All") == true && screenType?.Fields.Any(f => f.Name == "Tab") == true, "Embedded TvBrowser.TvScreen.All & Tab exist");
            Assert(screenType?.Fields.Any(f => f.Name == "Speaker") == true && screenType?.Methods.Any(m => m.Name == "Key") == true, "Embedded TvBrowser.TvScreen.Speaker & Key() exist");
            Assert(screenType?.Properties.Any(p => p.Name == "State") == true && screenType?.Fields.Any(f => f.Name == "StateObj") == true, "Embedded TvBrowser.TvScreen.State & StateObj exist");

            var tvStateType = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.TvState");
            Assert(tvStateType?.Fields.Any(f => f.Name == "Driver") == true, "Embedded TvBrowser.TvState.Driver exists");

            var tvSoundType = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.TvSound");
            Assert(tvSoundType != null && tvSoundType.Methods.Any(m => m.Name == "Settings") && tvSoundType.Fields.Any(f => f.Name == "Src"), "Embedded TvBrowser.TvSound.Settings & Src exist");

            var kbType = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.Keyboard");
            Assert(kbType?.Fields.Any(f => f.Name == "Focused") == true && kbType?.Fields.Any(f => f.Name == "Looked") == true, "Embedded TvBrowser.Keyboard.Focused & Looked exist");

            // Ensure TvBrowser.Plugin does NOT hold a [BepInPlugin] attribute or hardcode "tvbrowser" RegisterMod
            var tvPlugin = tvAsm.MainModule.Types.FirstOrDefault(t => t.FullName == "TvBrowser.Plugin");
            Assert(tvPlugin != null && !tvPlugin.CustomAttributes.Any(a => a.AttributeType.Name == "BepInPlugin"), "TvBrowser.Plugin is not a duplicate BepInPlugin");
        }

        Console.WriteLine($"\nResult: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }
}
