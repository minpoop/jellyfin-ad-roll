# Ad Roll: a Jellyfin plugin

Plays short ads that you supply:

- **Pre-roll:** before movies and/or TV episodes.
- **Mid-roll:** halfway through each TV episode, and every 30 minutes in movies
  (the interval can be changed).

Ads rotate in a shuffled order, and every ad plays once before any ad repeats.

## 1. Prepare your ads

- Put the video files (.mp4, .mkv, .webm, .mov, .m4v, .avi or .ts) directly in
  one folder on the server, e.g. `/media/ads`.
- Make each ad 10 seconds long. To trim a clip with ffmpeg:

      ffmpeg -i input.mp4 -t 10 -c:v libx264 -c:a aac ad01.mp4

## 2. Add the ad folder as a library (needed for mid-rolls)

Mid-roll ads are sent to the player as library items, so Jellyfin has to know
about them:

1. Dashboard → Libraries → Add Media Library.
2. Content type: **Home Videos and Photos**. Folder: your ad folder. Name it "Ads".
3. Give every user access to it (Dashboard → Users → user → Access).
4. To keep it off the home screen, each user can untick it under
   Settings → Home → "Display in home screen".

Don't use the Movies or Shows type for this library.

After adding new ads, run a library scan so mid-rolls can use them.

## 3. Build

Built for **Jellyfin 12.4** (.NET 10 SDK).

    dotnet publish -c Release -o out

## 4. Install from your own plugin repository (recommended)

This project includes a GitHub Actions workflow that builds the plugin for you.

1. Create a **public** repository on GitHub (e.g. `jellyfin-ad-roll`) and push
   this folder to it on the `main` branch. Only the code goes up: your ads
   stay on your server.
2. Make a release by pushing a version tag:

       git tag v1.0.0
       git push origin v1.0.0

   Watch the **Actions** tab. When it finishes, there's a release with the zip,
   and `manifest.json` on `main` lists the new version.
3. In Jellyfin: Dashboard → Plugins → Repositories → New Repository.
   - Name: `Ad Roll`
   - URL: `https://raw.githubusercontent.com/<your-user>/<your-repo>/main/manifest.json`
4. Dashboard → Plugins → Catalog → Ad Roll → Install, then restart Jellyfin.

For updates, push a new tag (`v1.0.1`, …) and Jellyfin will offer the update.
If the build fails in Actions, the log shows the compiler errors.

## 4b. Install by hand (alternative)

1. Create a folder in Jellyfin's plugin directory, e.g.
   - Linux: `/var/lib/jellyfin/plugins/AdRoll_1.0.0.0/`
   - Docker: `/config/plugins/AdRoll_1.0.0.0/`
   - Windows: `%ProgramData%\Jellyfin\Server\plugins\AdRoll_1.0.0.0\`
2. Copy `out/Jellyfin.Plugin.AdRoll.dll` into it.
3. Restart Jellyfin.
4. Dashboard → Plugins → Ad Roll: set the ad folder and the other options, then save.

## How it works

**Pre-roll** uses Jellyfin's intro system, which only runs when **Cinema Mode**
is on in the client (web app: Settings → Playback → Cinema mode).

**Mid-roll** doesn't need Cinema Mode. The server watches each viewer's
playback. When they pass a break point, the server tells their player to play
the ad and then the same video again. When the video restarts, the server
seeks it back to where the viewer was.

- Breaks fire within about 10 seconds of the break point, because that's how
  often players report their position.
- If a viewer resumes a video past a break point, that break is skipped.
  Seeking past one or more breaks plays a single break.
- No movie break starts in the last 5 minutes.

## Your own ads, played more often

Put your own ads in a folder called `mine` inside the ad folder (e.g.
`\\TOWER\jellyfin\ads\mine`, which Jellyfin sees as `/data/ads/mine`).
Each ad slot has a set chance of playing one of yours: 10% (1 in 10) by
default, changeable in the settings. Your ads rotate among themselves, so
each one plays before any repeats. Run a library scan after adding files.

## Ad-free accounts

In the plugin settings, tick any user under **Ad-free accounts**. They get no
pre-rolls, mid-rolls or ad markers, on every app. Everyone else is unchanged.

## Ads library stays off the home screen

The plugin hides the ads library from every user's **My Media** row and
**Recently Added** (checked at startup and every hour, so new users are
covered). Users keep access to it, which mid-roll ads need. Turn this off in
the plugin settings if you want the library visible.

## Overlay ads (web and desktop apps)

With **"Play ads as an overlay"** on (the default), the web and desktop apps
pause the show and play the ad in a layer on top of it. The show never
reloads, so going back to it is instant, and each ad is downloaded a few
seconds early so it starts instantly too.

- Ads must be in a format browsers can play: MP4 (H.264 video, AAC audio).
  Others are skipped. The ffmpeg command below converts a folder.
- Pre-rolls work without Cinema Mode here. You can turn Cinema Mode off in
  the browser; if it's on, the normal pre-roll plays instead (never both).
- TV and phone apps keep working the old way.

Convert every ad in the folder to browser-friendly MP4 (Windows cmd):

    pushd \\TOWER\jellyfin\ads
    mkdir fixed
    for %f in (*.*) do ffmpeg -i "%f" -c:v libx264 -preset veryfast -crf 20 -c:a aac -b:a 160k -movflags +faststart "fixed\%~nf.mp4"

## YouTube-style ad display (web and desktop apps)

On startup the plugin adds a small script to Jellyfin's web app. In the
browser and the desktop app it shows:

- **"Ad · 0:07"** in the corner while an ad plays.
- **"Skip in 5"**, which turns into a **Skip Ad** button. The player's own
  Next/Previous buttons and seeking are hidden during ads. Change the delay
  (or set it to 0) in the plugin settings.
- **Yellow markers** on the timeline where mid-roll breaks are.
- **"Ad in 5"** just before a mid-roll break, which then starts right on time.

After installing or updating the plugin, hard-refresh the web app
(Ctrl+F5). If the server log says Ad Roll "couldn't edit" index.html, install
the JavaScript Injector plugin and add the line the log shows.

TV and phone apps don't get this display: they still play the ads, skippable
with Next.

## Limitations

- Mid-rolls only work on clients that accept remote control from the server.
  The web app, desktop app and official Android apps do. Clients that don't
  just play on without ads (the server log will show a warning).
- After a mid-roll, the web and desktop apps go straight back to the right
  spot. Other apps restart the video briefly at 0:00 and then jump back.
- A mid-roll replaces the player's queue with [ad, video]. With some clients,
  autoplay of the next episode after a break may not work.
- Skipping: viewers press **Next** to skip an ad. Pressing **Stop** during an
  ad stops playback.
- No "Skip ad in 5…" countdown button. A server plugin can't draw on the
  player screen. That would need a change in each client app.
