# TLD Media & TV Browser (`TLDMediaExt`)

A standalone media and TV overhaul mod for **The Long Drive (Beta + BepInEx 5 + TLD-RevaMP)** that bundles:

1. **Embedded TV Browser (no external dependency)** — based on [Normal99's TV Browser](https://github.com/TLD-RevaMP/TLD-Mods/tree/main/mods/TvBrowser) (GPL-3.0), automatically yielding if standalone `tldrevamp.tvbrowser` is already installed.
   - Auto-installs **uBlock Origin Lite (MV3)** and enables HTML5 video/audio autoplay.
   - Syncs per-TV volume (`[` / `]` or `Numpad -/+`) and HTML5 `<video>`/`<audio>` playback position & play/pause state across all multiplayer players.
   - Uses native Unity 3D spatial audio (`SoundSource`) with zero A/V drift.
2. **Custom In-Game Radio (`U` key)** — play YouTube videos, YouTube playlists, search queries, direct HTTP/HTTPS audio streams, public Spotify links, or your Spotify library/playlists (OAuth PKCE) through any in-game car or portable radio with true 3D speaker positioning and physical volume knob integration.
3. **Hardened Multiplayer Sync (`TLD-RevaMP MpApi`)** — only validated 11-character YouTube video IDs (or validated remote direct audio URLs) are transmitted over the network; every peer rebuilds the URL locally and keeps playback synced, including for late joiners.
4. **Linux/Proton Ready & Verified Downloads** — uses unpacked `yt-dlp_win.zip` + `deno.exe` + `ffmpeg`, all verified against their official upstream SHA-256 checksums before installation.

---

## Requirements

- **The Long Drive (Beta branch)**
- **BepInEx 5.4.23.5+**
- **TLD-RevaMP** *(optional / recommended for multiplayer sync; single-player works standalone)*

---

## Installation

1. Extract `TLDMediaExt-2.1.0.zip` into your `The Long Drive` game folder so the DLL sits at `BepInEx/plugins/TLDMediaExt/TLDMediaExt.dll` (or install directly from TLD-RevaMP's in-game **Mods** menu).
2. Aim at any in-game radio and press **`U`** to open the Radio Media menu.
3. Click **Install** to download and SHA-256 verify `yt-dlp`, `Deno`, and `ffmpeg` in one click.

## Controls

- **Looking at a TV**:
  - `U` — Take/release TV keyboard & mouse (`Esc` to exit)
  - `[` / `]` or `Numpad -` / `Numpad +` — Adjust synced TV volume for all players
- **Looking at a Radio**:
  - `U` — Open YouTube / Spotify / TV Audio Settings menu (`Esc` to close)

## Building from Source

```sh
dotnet build TLDMediaExt.csproj -c Release -p:GameDir="/path/to/The Long Drive"
```

## License

Licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE).
Includes embedded TV Browser source and host code derived from [TLD-RevaMP/TLD-Mods](https://github.com/TLD-RevaMP/TLD-Mods) (GPL-3.0, Normal99).
