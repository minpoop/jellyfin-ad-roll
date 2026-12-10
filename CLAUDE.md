# Ad Roll: Jellyfin ad plugin (handoff notes)

Personal Jellyfin server plugin that plays the owner's own short ads. Not for
public distribution. Not yet compiled or tested: expect to fix build errors on
the first `dotnet publish -c Release -o out`.

## What it does
- **Pre-roll** (`AdIntroProvider.cs`): an `IIntroProvider`, so it only runs when
  the client has Cinema Mode on. Before Movies/Episodes.
- **Mid-roll** (`MidRollService.cs`): an `IHostedService` registered in
  `PluginServiceRegistrator.cs`. Watches `ISessionManager.PlaybackProgress`.
  Break points: halfway through episodes; every N minutes in movies (default 30,
  none in the last 5 min). At a break it sends `PlayNow [ad(s), same video]`,
  then on PlaybackStart of that video it seeks back with `PlaystateCommand.Seek`.
  Resuming past a break skips it; seeking past several plays one break.
- **Rotation** (`AdRotation.cs`): shuffled queue shared by both, so no repeats
  until every ad has played. `IsAd()` keeps ads from getting ads.
- **Settings** (`Configuration/`): ad folder, ads per pre-roll, movie/episode
  toggles, mid-roll toggles, movie interval, ads per break.

## Decisions / constraints
- Ads are ~10 s clips the owner supplies in one folder. Skipping = the player's
  Next button. A "Skip in 5…" overlay needs client changes (not done).
- Mid-rolls need the ad folder added as a **Home Videos** library with user access,
  because PlayRequest needs item IDs (`ILibraryManager.FindByPath`).
- Targets Jellyfin 12.4 (owner's server, runs on a NAS): net10.0, packages
  12.4.*, Hosting 10.0.*, TARGET_ABI 12.4.0.0. v1.0.0 was built for 10.10 and
  showed NotSupported.
- Known rough edges: brief jump to 0:00 before the seek-back; only clients that
  accept remote control get mid-rolls; next-episode autoplay may break after a
  mid-roll; Stop during an ad stops playback.
- Don't download or bundle copyrighted ads (e.g. brand commercials, TV network
  bumps). The owner adds their own files to the ad folder.

## Web ad UI (v1.1)
- `Web/client.js` (embedded, served at `/AdRoll/client.js`) is injected into
  jellyfin-web's index.html by `WebClientInjector` at startup.
- `Api/AdRollController.cs`: GET State, POST Break, POST Skip, all keyed by
  deviceId + signed-in user (claim `Jellyfin-UserId`). MidRollService is a
  singleton shared by the hosted service and the controller.
- Client uses `window.ApiClient` (ajax/getUrl/deviceId), the `.osdPositionSlider`
  value for position, and hides `.btnNextTrack/.btnPreviousTrack` during ads.
  These jellyfin-web selectors/globals are the fragile part.

## Overlay ads (v1.5)
- WebOverlayAds (default on): client.js pauses the jellyfin-web <video>, plays
  ads in its own full-screen #adroll-video (blobs fetched from
  /Videos/{id}/stream?static=true, prefetched ~warning+10 s early), resumes.
- State?overlay=true marks the session; TryStartBreak then never sends
  PlayNow for it (6 s heartbeat). Client calls /AdRoll/BreakDone, /NextAds.
- Overlay pre-roll fires on a new non-ad item starting near 0 unless the
  previous item was a server ad (Cinema Mode intro).

## Roku support (v1.7)
- State/BreakDone take optional itemId (Roku asks about the video it loads).
- State?selfManaged=true heartbeat (8 s) marks a session whose app runs its
  own breaks (custom Roku app, repo jellyfin-roku-adroll); TryStartBreak then
  never sends PlayNow to it, regardless of WebOverlayAds.

## Ad-free accounts (v1.6)
- Config.AdFreeUsers (string[] of user ids, no dashes). AdRotation.IsAdFree
  checked in AdIntroProvider, TryStartBreak (session.UserId) and
  GetClientState (no breaks, no pre-roll). Settings page lists users via
  ApiClient.getUsers().

## Smooth mid-roll resume (v1.4)
- client.js POSTs /AdRoll/AdEnding ~0.5 s before an ad ends; Skip does the
  same. If it's the last ad of the break (state.BreakAdIds), the server sends
  PlayNow [video] with StartPositionTicks and claims ResumeSent so the old
  seek-after-restart fallback (still used by TV/phone apps) doesn't fire.

## Featured "mine" ads (v1.3)
- `AdRotation`: two shuffled pools (main = files directly in AdFolder,
  featured = FeaturedAdFolder or AdFolder/mine). Each slot picks featured
  with FeaturedChancePercent. IsAd = path inside either folder.

## Hide ads library (v1.2)
- `HideAdsLibraryService`: finds the library whose location is the ad folder
  (`GetVirtualFolders`) and adds its id to each user's MyMediaExcludes and
  LatestItemExcludes (`Jellyfin.Data` SetPreference, `IUserManager.GetUsers`).

## Releases / plugin repo
- `.github/workflows/release.yml`: on tag `v*`, builds, zips the dll, makes a
  GitHub release, and runs `.github/update_manifest.py` to add the version to
  `manifest.json` on main (MD5 checksum, targetAbi from TARGET_ABI env).
- Jellyfin repo URL: raw.githubusercontent.com/<user>/<repo>/main/manifest.json
  (repo must be public).

## Ideas not built yet
- Generator for original text-on-black bump clips (ffmpeg) from typed lines.
