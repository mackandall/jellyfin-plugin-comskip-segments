# Comskip Commercial Segments (Jellyfin plugin)

Detects commercials in DVR recordings (and, on demand, existing library files) with an
external Comskip binary, and exposes the breaks as native Jellyfin **Commercial** media
segments so the built-in skip UI handles them. Modeled on how Emby's DVR does it, but
wired for Jellyfin's media-segment system.

## How it fits together

- **One detection queue, two triggers.** `RecordingWatcher` enqueues new recordings;
  `LibraryScanTask` enqueues whitelisted existing files. Both feed the same
  `DetectionManager`, which runs Comskip with a capped worker pool.
- **Detection is out of band.** `ComskipSegmentProvider` (the `IMediaSegmentProvider`)
  never runs Comskip during a scan — it only serves segments already computed and stored
  by the manager, so the Media Segment Scan stays fast. When a job finishes, the manager
  re-runs providers for that one item so results publish immediately.
- **Crash ≠ empty.** `DetectionStore` records "no commercials found" and "detection
  failed" differently, so a corrupt/truncated `.ts` is retried later instead of being
  marked done forever.
- **Recordings in progress.** With live scanning on, and *Store the breaks found so far as
  segments* (off by default), the breaks the live Comskip has found so far are stored as Commercial segments while the recording is still being
  written (`LiveSegmentPublisher`), so any client that reads Jellyfin's own segments can
  skip them while catching up on a programme still being recorded, not only the web and
  TV forks that ask `/ComskipSegments/Live`. The final result replaces them once the
  recording settles. Comskip's own live list only finds breaks that contain black
  frames; a Comskip built with the `live_master_interval` change
  ([kontell/Comskip](https://github.com/kontell/Comskip), branch `comseg`, on its way
  upstream) also runs its full analysis every so many seconds of content, one at a
  time, and writes it to `<base>.master.edl`, which is the answer when it exists: a
  break is stored once two consecutive passes report it, its end follows the latest
  pass, it is withdrawn only after two passes without it, and the full scan after the
  recording settles is the final word. The live scan alone is given the key, through
  a copy of the ini written for it ("Full analysis every" in the live-scan settings);
  stock Comskip ignores it.
- **Read recordings, write a work dir.** Comskip is always invoked with an explicit
  `--output` work directory the service account owns; the read-only recordings folder is
  never written to.
- **Audio-format trim is the deliberate exception to that.** Some broadcast recordings
  open (and/or close) with a different audio channel layout than the movie itself — e.g.
  a network preview/bumper block in 2.0 stereo before a movie broadcast in 5.1 — which
  makes the whole file read as 2.0 even though the movie is 5.1, because Jellyfin probes
  audio format from the start of the file. `AudioTrim/AudioChannelScanner.cs` decodes the
  primary audio stream's per-frame channel count across the whole file via `ffprobe` and
  groups it into contiguous runs; the run containing the recording's own temporal midpoint
  is treated as the movie (this is what correctly survives DVR pre-roll padding that
  starts mid-way through a differently-formatted previous program, rather than just
  trusting whatever's at t=0). `AudioTrim/RecordingTrimmer.cs` then cuts everything
  outside that run with `ffmpeg -c copy` in the work directory first, and only once that
  output passes a sanity check does it swap the result into the recording's own path —
  the one place this plugin does write into the recordings folder, and only when this
  feature is explicitly turned on. Off by default; see "Audio format trim" below.

## Build

Requires the .NET SDK matching your server (net10.0 for the Jellyfin 12.0.x line).

```
dotnet publish -c Release
```

The tests (xUnit) run with

```
dotnet test tests/Jellyfin.Plugin.ComskipSegments.Tests
```

and the *Build and test* workflow runs both on every pull request and push to `main`.

The build output DLL is `Jellyfin.Plugin.ComskipSegments.dll` under
`bin/Release/net10.0/`.

> Pin the `Jellyfin.Controller` / `Jellyfin.Model` versions in the `.csproj` to your
> exact server version (Dashboard → About) before building. A mismatch is the usual
> cause of the plugin failing to load.

## Install

### Option A: via a plugin repository (no build needed)

1. Dashboard → Plugins → **Repositories** → add:
   ```
   https://raw.githubusercontent.com/mackandall/jellyfin-plugin-comskip-segments/main/manifest.json
   ```
2. Dashboard → Plugins → **Catalog** → **Comskip Commercial Segments** → Install.
3. Restart Jellyfin.

The JellyDVR plugin repository lists Comskip Commercial Segments too, beside the other JellyDVR
plugins (Episode History, JellyDVR Space, Schedule and Live, XMLTV Guide Cleaner):
`https://raw.githubusercontent.com/mackandall/jdvr-client/main/plugins/manifest.json`. Add one or the other, not both.

### Option B: build and install manually

1. Find your Jellyfin plugins folder. On a Linux package install it's typically
   `/var/lib/jellyfin/plugins`, owned by the `jellyfin` service account — installing
   requires `sudo` (or write access as that user).
2. Create a subfolder named like the catalog's (`Comskip Commercial Segments_<version>`) and
   drop the DLL, `icon.png`, and `meta.json` in (or run `sudo ./install.sh`, which does this,
   removes other installed versions and restarts Jellyfin):
   ```
   sudo mkdir -p "/var/lib/jellyfin/plugins/Comskip Commercial Segments_1.3.4.0"
   sudo cp bin/Release/net10.0/Jellyfin.Plugin.ComskipSegments.dll icon.png meta.json "/var/lib/jellyfin/plugins/Comskip Commercial Segments_1.3.4.0/"
   ```
3. Restart Jellyfin.

The plugin keeps its state (scan results, edited breaks, cuts, trim backups) in Jellyfin's data
folder, `<data>/comskip-segments` (`/var/lib/jellyfin/data/comskip-segments` on Linux), not in
the plugin folder, so updating from the catalog never touches it. Versions before 1.3.3.0 kept
it in `<plugins>/ComskipSegments`, which Jellyfin deleted along with a manually installed copy
when the catalog update replaced it; 1.3.3.0 copies the files from there on its first start.

### Either way: Comskip itself

Dashboard → Plugins → **Comskip Commercial Segments** → **Install Comskip**. On a Linux
server (x86-64 or arm64) this downloads a self-contained Comskip 0.83.001 built from the
open-source [Comskip](https://github.com/erikkaashoek/Comskip) (GPL-2.0; all the former
"donator" features, H.264/HEVC and multi-threading, included), checks its SHA-256, puts it
with a default `comskip.ini` and a work folder in Jellyfin's data folder
(`<data>/comskip`), and fills in the three paths. How it's built: `comskip/README.md`.

Elsewhere (Windows, other processors), or to use your own Comskip, set the paths and click
**Test paths**. This checks them *as the service account*, which catches the
`/home` traversal and systemd-sandbox (`ProtectHome`) cases the browser can't see.

### Browser overlay & item-menu buttons (optional, separate step)

The seek-bar commercial-marker overlay and the two item-details `...` menu entries
("Scan for commercials" and "Fix opening/closing audio format") are browser-side scripts
that jellyfin-web's `index.html` has to load. Jellyfin's own skip prompt works without them.

**Easiest:** Dashboard → Plugins → **Comskip Commercial Segments** → **Web overlay** →
**Install web overlay**. That works wherever Jellyfin may write `index.html` (Docker and
Windows usually). On a Linux package install the file belongs to root: the page then shows
a one-time `chown` to run (on Docker, inside the container), after which the button works. With
"Put it back by itself on startup" on (the default), the plugin re-adds it after a jellyfin-web
update wherever it may write the file.

**Or** run the script with sudo:

```
sudo Web/install-overlay.sh
# or, if your web root isn't the default /usr/share/jellyfin/web:
sudo Web/install-overlay.sh /path/to/jellyfin-web/index.html
```

Safe to re-run any time (each patch checks its own marker comment and only inserts if
missing). **Re-run it after every `jellyfin-web` package upgrade** — that package
overwrites `index.html` wholesale, silently dropping the patch. If that happens, the
plugin's own startup log will warn with "web patch is missing at ...". Hard-refresh the
browser tab after (re)running it.

Both menu entries only ever appear for users with the administrator role — regular
accounts never see them, regardless of this patch. "Fix opening/closing audio format"
also always appears once the patch is applied, even when **Enable audio-format trim**
is off in settings; clicking it just returns a "disabled in plugin settings" message in
that case rather than being hidden outright.

## Use

- **DVR:** leave "Automatically detect commercials on new recordings" on. New recordings
  in the recordings folders are queued automatically. With "Recordings folders" left
  empty, those are the folders Jellyfin's own DVR records into (Live TV settings: the
  recording path, and the separate movie and series paths if set); the settings page shows
  which. To use others, list them one per line; folders below each one are included.
- **Existing files:** add absolute folders to "Extra scan folders", then run
  Dashboard → Scheduled Tasks → **Scan library for commercials (Comskip)** on demand.
  Comskip only runs automatically on files in the recordings folders and those extra
  folders; any other library (e.g. archives on a NAS) is never scanned unless you ask for
  it from an item's "..." menu.
- **A library that shouldn't have commercial segments:** turn the provider off in the
  library's settings (Disabled media segment providers: Comskip Commercial Segments).
  Jellyfin then shows none of its segments there, and the plugin leaves that library's
  recordings alone: no automatic scan, no live scan, no breaks stored while recording. A
  recording in another library that keeps the provider is scanned as usual, and a scan you
  ask for from the dashboard or an item's "..." menu still runs.
- **Archives with an .edl already:** when a video has an `.edl` beside it (same name,
  `.edl` extension) written by another program — SageTV, Channels DVR, Emby, a standalone
  Comskip — the plugin uses it instead of running Comskip, automatically (on Jellyfin's
  Media Segment Scan) and for folder rescans. Both EDL styles are understood:
  Comskip's `0` (cut) and Kodi/Channels-style `3` (commercial break). Such a file is never
  overwritten; "Also place a copy of the .edl next to the recording" only replaces `.edl`
  files this plugin wrote itself. A forced rescan of **one** recording (dashboard, item menu)
  runs Comskip anyway and renames that `.edl` to `<name>.edl.old` (not deleted; setting "A
  rescan I ask for runs Comskip even if another program's .edl is there", on by default). That
  also covers `.edl` files written by versions before 1.3.3.0, which the plugin no longer
  recognises as its own after the 1.3.2.0 catalog update lost its list of them.
  Jellyfin's library scan doesn't ask for segments, so after adding a library (or files)
  that come with `.edl`s, run Dashboard → Scheduled Tasks → **Media Segment Scan** once
  rather than wait for it; until then those videos show no commercials.
- **Channel lists and a recording's channel:** a finished recording carries no channel, so
  the plugin notes it from the recording's timer while it records and keeps it for as long as
  the recording exists; a recording moved to another folder takes it along. A video saved
  without a timer (from an IPTV catchup archive, say) can name its channel in its own nfo
  (`<channel>`, and `<channelnumber>` if wanted). Otherwise the channel lists go by a guide
  lookup of the show's name, and a recording whose channel can't be found is skipped by
  either list. Admins can see and set a recording's channel:
  `GET /ComskipSegments/Recording/{itemId}`, and
  `POST /ComskipSegments/Recording/{itemId}/Channel` with `{"ChannelName": "..."}` (empty
  forgets it).
- **Library renamed or its folders edited:** Jellyfin deletes and re-creates every item
  of the library, which also deletes their segments. The plugin notices each re-added
  item that it has breaks for and publishes them again about 15 seconds later.

Skip behavior (Auto vs Ask) is Jellyfin's own setting, per user, under playback
preferences — this plugin only supplies the segments.

### Break edges: Comskip's clock, the junction's picture, and the 15-second check

- **Comskip's clock.** Comskip counts time from the first picture it can decode, while
  Jellyfin counts from the start of the file. A recording that starts partway through a group of
  pictures has nothing to decode until the next keyframe, so every break Comskip reports is early
  by that gap: 1.95 s on one FBI recording, 0.64 s on an Elsbeth one. The skip then cut the end
  of each act and came back during the last second of the ad. Each scan now reads where the
  first picture is and moves Comskip's breaks (and its pieces, which the repeat-ad check uses)
  onto the file's clock. Setting: *Line up Comskip's times with the recording* (on). This applies
  to new scans. To fix older results, run **Re-run Comskip** on a recording, or press
  **Re-scan old Comskip results** in Settings (under the break-length check), which queues all of
  them at once. Each keeps its breaks until its new ones are in, results set by hand or from
  another program's `.edl` are left alone, and the batch waits behind every other scan, so a new
  recording never waits for it. The same button stops the batch while it is queued.
- **The junction's picture.** Then the frames around every edge are decoded (a second or two
  each) and the edge goes onto the junction: the start to the first black frame between show and
  ad, the end to the first picture after the black, so the black belongs to the break and no show
  is lost. With no black there, the edge goes to the nearest hard cut. The nearest, not the
  strongest: cuts inside an ad are sharper than the one at its edge. An edge with neither within
  half a second stays put. Settings: *Put break edges on the junction's own picture* (on),
  *Largest edge move* (0.5 s; an edge already inside a black run follows it to its end).
- **Break-length check** (Settings, *Check break lengths*). Ads are sold in 15-second units,
  15.015 s on 29.97 fps TV, so a break whose edges are both right is usually a whole number of
  them long. Detection never uses that fact, so it works as an independent ruler that needs
  nothing marked by hand. Each scan stores the ads' own stretch inside every break (black left
  out), and the check reports the share of breaks on the grid for each group (lined-up scans,
  older scans, hand-edited, other programs' `.edl`) and for each show, beside the share a random
  length would get by luck. A break with an odd-length promo in it is right and still off the
  grid: compare the groups, not single breaks. The idea and the method come from
  [SmartCut](https://github.com/DeepRegular/SmartCut)'s commercial-detection notes.

- **The recording's early start.** A DVR starts recording a minute before the program, so a
  recording opens with the end of whatever aired before it. Comskip takes that for show: of 349
  Comskip results, 262 marked nothing in the first minute or only its first few seconds, while every hand edit
  starts with a break from 0 to the program's first picture. Each scan now marks from the start
  of the file to the end of the first black at the program's scheduled start (within 10 s before
  to 90 s after), and joins a Comskip break that begins within 20 s of it; with no black there, to
  the scheduled start itself. How early the recording started is noted while it records (the
  timer's program start against the file's birth time). For older files it is known only from a
  Channels DVR file name's start time, or a length of whole half hours plus both paddings. On
  the 8 hand-edited recordings it could test it matched the edit to within about 3 s on 3,
  stopped short on 4 (a channel that runs a promo or two after the scheduled start, or a black
  inside the end of the show before), and went 18 s past it on 1, an episode that opens with a
  cut and no black. Recordings with their start trimmed or their program start
  marked are left alone. Setting: *Mark the minute a recording starts early* (on).

### Comskip's frame data (optional)

Settings → **Keep Comskip's frame data, to try ini changes on past recordings** (off by default).
After each scan the plugin keeps what Comskip wrote about every frame (the `.csv` that
`output_framearray` produces), its logo file, the ini it ran with and its own `.edl`, in
`<data>/comskip-segments/frames/<recording>-<hash>/`: about 16 MB per hour of recording. A
re-scan replaces the folder, and the folder goes once its recording does.

Given the `.csv` instead of the video, Comskip analyses the recording again without decoding it:
under a second for 43 minutes of 720p that took 54 s to scan, with the same breaks. Copy the
folder's `comskip.ini`, change it, and run

```
comskip --ini=/path/to/changed.ini --output=/tmp/try <folder>/<recording>.csv
```

to see what a setting does to a recording's breaks before changing it for every scan.

### Manual re-detect / clearing a bad result

The config page's "Manual re-detect" section (item ID + buttons) covers three cases for
one item at a time:

- **Run detection**, Force checked: clears any existing result and segments, then
  re-scans — bypassing the show/channel allow/block lists, same as a forced action
  everywhere else in this plugin.
- **Check status**: shows the stored result without changing anything.
- **Clear result (no re-scan)**: wipes the published segments and stored record only —
  no re-scan is queued. Use this when a result was produced by something that shouldn't
  have run in the first place (for example, a recording whose channel was not known when
  an automatic pass picked it up), where a forced re-run would just reproduce the same
  unwanted result.

### Audio format trim

Off by default (**Enable audio-format trim** in plugin settings). Once on, you can run
it two ways:

- **Automatically:** turn on **Apply automatically as recordings finish** too. Runs as
  part of the normal post-recording pipeline, before Comskip, so break timestamps come
  out correct against the final file from the start.
- **Per item, manually:** leave automatic apply off and either click **"Fix
  opening/closing audio format"** in an item's `...` action-sheet menu, or use the "Audio
  format trim" section's item-ID field and buttons on the plugin's config page. Good way
  to build confidence in the detector against your own channels before trusting it
  unattended. If Comskip had already published commercial-skip segments for that item,
  a trim that cuts anything off the front invalidates their timestamps — this is detected
  and handled automatically (segments cleared, then a normal, gate-respecting Comskip
  re-detect is queued — so a block-listed channel that a trim just touched stays
  block-listed rather than getting silently re-scanned as a side effect).

**Kept originals.** A trim or cut keeps the untouched original as a hidden file beside the
recording (`.<name>.original<ext>`; Jellyfin doesn't list hidden files) so it can be undone.
By default it's kept for **7 days** (*Otherwise, keep it for undo (days)*) and then deleted;
**Keep the original file as a backup** keeps it for good instead (it was on by default before
1.3.1.0 — while an original is kept, a cut saves no space). The dashboard shows how much
space the kept originals take, with **Delete all originals** and a Delete original button per
cut recording. An original whose recording was deleted or moved without it can't be undone
to, so it's deleted a day after it's found that way (the plugin looks once a day; setting
*Delete originals left without their recording*, on by default).

### Commercial segments dashboard

Dashboard → **Commercial segments** (admins) lists the recordings with their breaks, with
filters, search and a bar per recording showing where the breaks fall. Open one to fix
its breaks frame by frame and, if you like, cut them out of the file.

- **Moving around:** the timeline shows every break; point at it to see that moment's
  picture, drag along it to scrub, or open the **Overview** grid of the whole recording
  (one picture per keyframe, made in the background the first time a recording is
  opened, a few seconds per episode, kept in the plugin's folder until the file changes
  or 30 days unopened). The row of frames under the picture scrolls: drag it (or its scroll
  bar) to look along it, click a frame to go there; the frame you're on is outlined in yellow.
- **Playing:** **Play ▶** and **◀ Reverse** at 1×, 2×, 4×, 8×, 16× or 32× (J/K/L as in
  editing programs: again = faster; Space plays/stops). Up to 8× shows real frames decoded on
  the server (on Jellyfin's GPU when it has a VAAPI/QSV one), 16× and 32× the overview's
  keyframes; sound plays forwards up to 4×.
- **Stepping:** ←/→ or the mouse wheel step one frame, Shift one second, ↑/↓ (or Ctrl +
  wheel) the previous/next keyframe, `,`/`.` the previous/next black frames.
- **Fixing breaks:** `[` and `]` (or the Start/End buttons) move the edge of the break
  you're in, or mark a new break's start and end anywhere else. Save writes the breaks
  (and the `.edl` beside the recording when that setting is on); only commercial
  segments are edited, intro/recap segments from other plugins are left alone.
- **Cut commercials out:** removes the breaks from the file with a fast stream copy (no
  re-encode), in the background with progress. Cuts land on keyframes; **Cut rounding**
  in settings picks whether a split second of ad or of show is kept at each edge. Not
  while the recording is still recording or someone is watching it. Resume positions
  and the program start move with the cut, and **Undo cut** puts the original back for
  as long as it's kept (the audio-trim backup settings).
- **Checking a cut:** open a cut recording and the places where the cut joined what it
  kept are marked green on the timeline; **‹ Join** / **Join ›** land a few seconds before
  each, with how much was taken out there, so you can play across it.
- **Delete original:** frees the kept original's space before its time is up (in the Cut
  list and the editor); the recording stays cut but can't be undone after. Another
  program's `.edl` that no longer matched the cut file is kept beside the original and
  goes with it. With JellyDVR Space, moving or deleting a recording takes its kept
  original along, and Undo still works after a move.
- **Picture size:** **Fit the window** (default) keeps the frames, controls and timeline
  in view below the picture; or Small, Medium, Large, or drag the picture's corner.

The **Queue** tab shows what Comskip is doing:

- **Now scanning:** one card per worker with the recording, its stage (audio check, program
  start, the smaller copy made with **Analysis height**, Comskip), how far Comskip or the copy has
  read the file, the time so far and a guess at the time left, and why it was queued. **Pause**
  freezes Comskip or the copy where it is and **Resume** lets it carry on (paused time doesn't
  count towards the per-file timeout); **Cancel scan** ends it, and the
  recording keeps the breaks it had: a re-scan replaces them only when it finishes.
- **Pause the queue:** nothing new starts until you resume it, also after a server restart; the
  scans running at the time carry on unless you pause them too.
- **Waiting:** the queue in order, with why each one is there (started by you, new recording,
  library check, Media Segment Scan, after a trim), **Scan next** to move one to the top,
  **Remove**, **Remove those you started** and **Clear the queue**. Recordings still being
  recorded are listed too; they join the queue when the recording ends. The queue is saved in
  the plugin's data folder (`scan-queue.json`): after a restart it carries on in the same order,
  and a scan the restart cut off starts again first.
- **Recently finished:** the last 200 scans with their result (breaks, none, failed and why,
  stopped), how long each took, **Open in editor** or **Scan again**.

#### Screenshots

The recordings list, each with a bar showing where its breaks are:

![The recordings list](docs/screenshots/recordings-list.jpg)

The editor, inside a break: the picture at the playhead, the row of frames around it (the
yellow one is where you are; drag the row to look along it), stepping and play controls:

![The editor](docs/screenshots/editor.jpg)

The timeline and the list of breaks, with their exact start and end:

![Timeline and breaks](docs/screenshots/editor-breaks.jpg)

Playing at 2× through the break:

![Playing](docs/screenshots/playing.jpg)

Cutting the commercials out: what it will do, the cut running, and done (with Undo):

![Before cutting](docs/screenshots/cut-confirm.jpg)

![The cut running](docs/screenshots/cut-running.jpg)

![Cut done](docs/screenshots/cut-done.jpg)

### Repeated ads (optional)

Settings → **Repeated ads**. The repeat-ad check and learning are off by default.

**Add ads heard in other shows to the breaks.** After each Comskip scan, the plugin makes an
audio fingerprint of the recording (Chromaprint, through Jellyfin's own ffmpeg, about 15 s, done
while Comskip runs) and compares it with your other recent recordings. A stretch that also aired
in a *different* show is an ad, so it's added to the breaks even when Comskip called it show. That
happens a lot on FAST channels such as Crunchyroll's, which have no logo and no clean black frames
between ads. When most of one of Comskip's pieces (the stretch between two of its cut points) is
repeated ads, the whole piece becomes ad, so the break ends where Comskip's cut is.

- Only *other* shows count. A show's own opening and credits repeat every week and would otherwise
  be cut.
- Fingerprints take about 115 KB per hour of recording and are kept for 30 days (adjustable). The
  settings page shows how many there are.
- *Also update older recordings* gives an older recording the ads it shares with a new one, but
  only when its breaks are still Comskip's (never ones you edited, cut, or from another program).

In a test on 50 recordings, 61 of 61 stretches added this way were real ads, recovering about a
minute per Crunchyroll-channel episode.

**Learn from episodes I've edited by hand.** Once a show has two or more episodes whose breaks you
set by hand on the segments dashboard, its new scans learn from them:

- **Ads you marked:** found again when they air in another episode.
- **Show you kept:** stretches heard there (openings, endings) are given back to the show when
  Comskip calls them ads.
- **Show time:** checked against your episodes' (only for recordings of about the same length).
  When it comes out well short, Comskip's ad pieces that nothing backs up are given back.
- **Padding:** the padding you always mark at both ends is marked.

Each hand-edited episode is fingerprinted once and kept for as long as your edit. An episode you
edited and then cut keeps teaching: its breaks from before the cut are used with a fingerprint of
the kept original (made while the original is kept, then kept for good).

**Follow the show's break pattern** (on by default; needs learning on). Once three or more of a
show's edited episodes of about the same length have the same number of breaks, its new scans get
that many breaks:

- **Where and how long:** each break is looked for near where your episodes have it (from the start
  of the recording, between your earliest and latest start, widening by up to 2 minutes) and as long
  as yours (±15 s), with its edges on Comskip's cut points (black frames, silence, scene changes).
  Of those, the one taking in the most ad and least show wins; ad heard elsewhere counts more than
  ad only Comskip saw.
- **Anchored edges:** the few seconds either side of each edge you marked (an eyecatch, the first
  notes after a break, a channel's "we'll be back" countdown) are looked for in the new recording;
  when most of your episodes agree on the spot to within a second, that edge is used as is.
- **A break where your episodes have none** is dropped. When one of the pattern's breaks can't be
  placed (a finale or special laid out differently), what Comskip found there is kept.

Turn it off for shows whose breaks move around from week to week.

Tested on Witchblade with eight hand-edited episodes, seven of them each predicted from the others:
Comskip alone got 60–85% of each episode right; learning without the pattern 89–99% (96% on
average); with the pattern and anchors 96.5–99.9% (98.4% on average). Eleven unedited episodes were
then checked frame by frame at every break edge: all but three edges right, and those within 15 s.

### AI captions (Whisper)

Captions for recordings that come without any, such as HDMI capture cards and some
streaming channels. After a recording finishes, [faster-whisper](https://github.com/SYSTRAN/faster-whisper)
listens to it and writes `<name>.en.srt` beside it, which players list as
"English – SUBRIP – External". Off by default.

1. **Install Whisper** in the *AI captions* section of the plugin's settings. It installs
   faster-whisper into a Python environment in Jellyfin's data folder and downloads the
   model (large-v3-turbo, about 1.6 GB). Needs python3 with venv on the server
   (Debian/Ubuntu: `sudo apt install python3-venv`).
2. Turn on **Write captions for recordings that have none**.

What gets captioned:

- Recordings without captions of their own. One with CC1 in the video, a subtitle track or a
  subtitle file beside it is left alone. *Channels never captioned* skips channels you don't
  want (music channels, say).
- Comskip's show and channel filters don't apply, so commercial-free channels get captions
  too. On channels Comskip scans, captioning waits for Comskip. The whole recording is captioned,
  ads included; *Leave commercials out of captions* skips Comskip's breaks instead (faster, but a
  break marked over the show leaves that dialogue uncaptioned).
  Cutting commercials out or trimming the start moves the captions to match.
- **Write captions** in a recording's or show's `…` menu (web, and the JDVR client) does one
  recording or a whole show now. **Caption older recordings** queues the recordings from
  before captions were on, newest first; new recordings always go ahead of them.

Captions are broadcast style: up to two lines of 42 characters, one sentence a caption, split
at pauses. A two-hour movie takes about 11 minutes on 8 threads of an i5-13600K. The
recording badges show a captions mark beside the commercials badge (writing, waiting, done, failed;
*Show the AI captions badge* in the badge settings).

**Caption engine (optional).** *Caption engine address* points the plugin at a Whisper
engine on another device, such as BroadcastHub's `caption_engine.py` on an Intel Arc card
(OpenVINO): a two-hour movie in about 7 minutes with almost no processor time. Pieces the
engine doesn't answer for are written on the processor. **Also caption recordings that have
live AI captions** and **Wait while live captions are being written** are for BroadcastHub's
live captions, which write CC1 into a capture as it happens.

**Mark speaker changes** (on by default): when another voice starts, the caption begins with
"- ", and two short lines from different speakers can share one caption, as broadcast
captions do. Voices are told apart, not named, by a small voice model through
[sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx), both fetched into the Whisper folder on
first use (26 MB). If they can't be had, captions are written without the dashes.

## The one file to watch

`ComskipSegmentProvider.cs` is the only file touching the version-sensitive
media-segment API. If it doesn't compile against your server, match its three members to
`MediaBrowser.Controller/MediaSegments/IMediaSegmentProvider.cs` at your server's tag.
Everything else is plain .NET.

## Cutting a release

The repository manifest (`manifest.json`) and the GitHub Release it points to have to
be updated together, or Option A installs above break:

1. Bump `AssemblyVersion`/`FileVersion` in the `.csproj`, `dotnet build -c Release`.
2. Zip just the DLL + `icon.png` (not `meta.json` — the server writes its own from the
   manifest on a repository install) as
   `jellyfin-plugin-comskip-segments_<version>.zip`.
3. `gh release create v<version> <zip>` and note the asset's download URL.
4. In `manifest.json`, append a new entry to `versions` with that `sourceUrl`, the new
   `version`, and the zip's MD5 (`md5sum <zip>`) as `checksum`.
5. Add a line to Revision History below.

## Revision History

| Version | Date | Notes |
|---|---|---|
| 1.4.1.0 | 2026-12-23 | **Comskip no longer crashes on HEVC recordings with closed captions** (exit code 139, no commercial marks, e.g. recordings with BroadcastHub's live captions): Install Comskip now installs a fixed build (0.83.001-a140b6a-r2), and the plugin replaces the crashing build it installed earlier on its own. **Mark speaker changes** for AI captions (dialogue dashes, on by default). |
| 1.4.0.0 | 2026-12-23 | **AI captions** (Whisper, optional, Settings › AI captions): `.srt` captions for recordings that have none, after Comskip and without the breaks; Install Whisper button; Write captions in item menus; Caption older recordings; captions badge beside the scissors; optional caption engine address (e.g. Whisper on an Intel Arc); settings for BroadcastHub's live AI captions. |
| 1.3.4.0 | 2026-11-02 | **Repeated ads** (optional, Settings): ads heard in other shows are added to the breaks (audio fingerprints, kept 30 days), also to older recordings; **learn from episodes you edited by hand** (also after you cut them): your ads, the show you kept, show time, padding; **follow the show's break pattern**, with edges pinned by eyecatches and countdowns. Queue tab shows live scans; a live scan that ends with the recording is used instead of discarded; fingerprinting waits for Jellyfin's ffmpeg at startup. A forced rescan of one recording runs Comskip even if another program's `.edl` is beside it (renamed `.edl.old`; setting). |
| 1.3.3.0 | 2026-11-01 | Each scan of a finished recording is about a minute faster: it no longer waits at the end of the file for more to arrive (`live_tv=0` for finished files; live scans keep `live_tv=1`), with the same breaks. **Queue** tab on the Commercial segments dashboard: the scans running now (progress, time left, Stop), the ones waiting in order (why each is queued, Scan next, Remove, Clear) and the last 200 finished; pause the queue or a single scan, cancel a scan. A re-scan keeps the old breaks until the new ones are in. The queue is kept across restarts (it was in memory only: a restart lost every waiting scan). The plugin's state moves to `<data>/comskip-segments` (copied from `<plugins>/ComskipSegments` on first start). Updating a manually installed copy from the catalog deleted that folder and every stored result with it. `install.sh` installs into a versioned folder like the catalog does. |
| 1.3.2.0 | 2026-10-31 | Fixes: a live scan no longer shows an earlier scan's breaks for the same file name; a recording Jellyfin restarted part-way ("Name - 1.ts") gets its live scan and live skip; the web overlay asks for live breaks with the recording being played. The `.edl` beside a moved or newly added video (and its other versions) is imported when it's added, not at the next Media Segment Scan; a folder left with no video once its kept original is deleted is removed. |
| 1.3.1.0 | 2026-10-21 | Check a cut: its joins are marked on the timeline, with **‹ Join / Join ›**. **Delete original** per cut recording and **Delete all originals** with the space they take; originals left without their recording are deleted after a day. Kept originals now go after 7 days by default (*Keep the original file as a backup* is off for new installs; an existing setting is kept). Another program's `.edl` stays with the original after a cut. The editor's picture fits the window (or Small/Medium/Large/drag), with the timeline under the controls. Fixes: frames follow quick jumps; the start lands on the first frame. With JellyDVR Space, a moved recording keeps its Undo. |
| 1.3.0.0 | 2026-10-21 | **Commercial segments dashboard** (admins): list of recordings with their breaks, and an editor to fix breaks frame by frame (wheel/keys, keyframes, previous/next black, mark-in/out), with timeline hover and scrubbing, an overview grid of every keyframe and fast forward/rewind. **Cut commercials out** of a recording with a fast stream copy, in the background, with Undo; resume positions and program start follow the cut. New setting: Cut rounding. Edited breaks survive Jellyfin re-reading the file. |
| 1.2.0.2 | 2026-10-20 | Web overlay works behind a Base URL (it used absolute /ComskipSegments/ paths); **Install web overlay** button and status on the settings page, with the one-time permission command when Jellyfin can't change index.html; the plugin puts the overlay back by itself after a jellyfin-web update when it may (setting, on by default). Older patches show as "older version": press Update web overlay or re-run Web/install-overlay.sh. |
| 1.2.0.1 | 2026-10-19 | Fix: Jellyfin could crash while Comskip ran (its output and error output were written into one buffer from two threads at once). Same fix for live scans and audio trims. |
| 1.2.0.0 | 2026-10-10 | **Install Comskip** button (self-contained Comskip 0.83.001 for Linux x86-64/arm64, built from the GPL-2.0 source) and a clear "Comskip isn't installed" message instead of a silent failure; program start from remembered channel cards (skip marker or trim, in the background with progress, Undo trim for 7 days); recording edits limited to chosen users with a confirmation step; Remove commercials keeps them removed; web item menu follows the item's state. Re-run Web/install-overlay.sh for the web features. |
| 1.1.0.0 | 2026-09-28 | Skip commercials in recordings still in progress (web + TV forks), web commercial badges, "Watch from start" for programmes being recorded, use existing .edl files, AudioTrim writes MPEG-TS for .mpg, menu and live-scan fixes. Re-run Web/install-overlay.sh for the web features. |
| 1.0.1.0 | 2026-09-12 | Version bump only, no code changes. |
| 1.0.0.0 | 2026-09-12 | Initial public release. |

## Known follow-ups (not yet built)

- Duration sanity check (compare EDL end vs. `ffprobe` duration) to flag truncated
  recordings distinctly from clean short ones.
- Retry backoff/scheduling for `Failed` items.

## Repo metadata

GitHub's description and topics aren't stored in this repo, so they drift silently
after a rename/fork. Current canonical values, kept here so they can be diffed against
reality (`gh repo view --json description,repositoryTopics`):

- **Description:** Detect commercials in Jellyfin DVR recordings with Comskip and
  expose them as native MediaSegments
- **Topics:** `jellyfin`, `jellyfin-plugin`, `comskip`, `dvr`, `commercial-detection`,
  `media-segments`, `livetv`

## License

GPL-2.0-or-later: you can redistribute and change it under the terms of the GNU General Public
License, version 2 or (at your option) any later version. See [LICENSE](LICENSE).

The official source and releases are at <https://github.com/mackandall/jellyfin-plugin-comskip-segments>.
Releases up to 1.3.1.0 were published under the MIT licence.
