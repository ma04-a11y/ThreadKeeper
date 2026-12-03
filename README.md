# Thread Keeper

A Windows app that saves 4chan threads to your PC and lets you read them offline.

**Install:** run `publish\ThreadKeeper-Setup-1.0.0.exe` (about 18 MB). Or skip installing: `publish\ThreadKeeper.exe` is a single standalone file (about 28 MB) that includes .NET, so you can copy it anywhere and run it on its own. Either way it only needs the Microsoft Edge WebView2 Runtime, which comes with Windows 10 and 11.

## Saving threads
- Paste a thread link into the box and press **Save** (or Enter). Any of these work:
  `https://boards.4chan.org/g/thread/123456789`, `boards.4channel.org/...`, `>>>/g/123456789`, `g/123456789`.
  Several links at once are fine.
- Other ways: **Ctrl+V** anywhere outside a text box, drag a link from your browser onto the window,
  or press **Save** on the "Copied link" bar that appears when you switch to the app with a thread link on the clipboard.
- What gets saved: every post (the raw JSON from 4chan's read-only API), every full image/video, country/board flags,
  and the board's spoiler images. No thumbnails: the viewer and the list scale the full files down instead.
- **Watching:** with *Keep checking new saves for replies* ticked, a new save is re-checked every 5 minutes
  (⚙ → *Check watched threads every*) while the app is open, until the thread is archived or deleted.
  Toggle per thread with **Watch**. **Check now** (F5) fetches new posts and retries any missing files.
- **Nothing is lost when 4chan deletes things.** Posts deleted on 4chan after you saved them stay in your copy, marked
  *Deleted on 4chan*. Files 4chan removes stay too (*deleted on 4chan*). Dead `>>123` links to posts you still have work again.
  A thread that 404s keeps its saved copy and is marked *404*.
- **Deleted threads come back from archive sites.** If a thread is already gone from 4chan when you save it, it is
  saved from an archive instead. Links to archived threads (e.g. `https://desuarchive.org/g/thread/123456789/`) can be pasted too.
  When a thread you saved goes 404, the archives are checked once for posts made since your last check and files you're missing.
  For any thread, right-click → *Look for missing posts on archive sites*; on a 404 thread **Check archives** (F5) does the same.
  Your own copy always wins; the archive only adds posts you never had (tagged *via desuarchive* etc. when mixed with
  4chan's own posts) and files you lack (MD5-checked against 4chan's hashes). Turn it off in ⚙ → *Look up deleted threads on archive sites*.
- Archive sites used, in order (each one is asked only about boards it actually archives; that's discovered automatically):

  | Site | Posts | Files |
  |---|---|---|
  | desuarchive.org | ✓ | ✓ |
  | archive.4plebs.org | ✓ | ✗ image server blocks apps (Cloudflare check) |
  | arch.b4k.dev | ✓ | ✓ |
  | archived.moe, thebarchive.com, archiveofsins.com | ✗ Cloudflare check blocks apps | ✗ |

  The blocked ones are still tried, so they start working if they drop the check. Warosu (/diy/, /ck/, /jp/, /sci/ …) has
  no API and isn't supported. To change the list, add to `settings.json`:
  `"archives": [ { "name": "desuarchive", "url": "https://desuarchive.org" }, ... ]` (any FoolFuuka archive works).
- **Packing finished threads.** Once a thread is archived or 404 (it can't change any more), its folder is packed in
  the background into a single `thread.zip`, which the app reads directly (images, videos with seeking, the list
  thumbnail, the gallery). Files are stored byte-for-byte, so every one still matches 4chan's MD5; only `thread.json`
  is compressed. Each file is read back and checked before the loose copies are deleted. The pack is an ordinary zip:
  any zip tool opens it, and unzipping it in place gives the normal folder back. If an archive check finds new posts
  or files, the thread is unpacked first and packed again later. Turn off in ⚙ → *Pack archived and 404 threads
  into one file*.
- **Original files.** Earlier versions re-encoded images of finished threads to save a few percent, which changed their
  MD5. On start, those threads are checked file by file; each file that doesn't match 4chan's MD5 is downloaded again
  (from 4chan, or from an archive site once the thread is gone) and replaced only if the download matches. Busy
  archive servers are waited out, and anything they still refuse is tried again on the next start. Files that can't
  be found anywhere keep the re-encoded copy (same pixels, different MD5).
- **Files from links.** Files that posts link to are saved too: catbox, litterbox, vocaroo, imgur, pomf, uguu, qu.ax,
  pixeldrain, streamable, and any direct link to a picture, video or sound (up to 200 MB each, with or without
  `https://`). They show under the post (pictures and videos open in the viewer, sounds get a player) and in the
  gallery. Links whose file is already gone are noted and not tried again; ones that fail are retried on later checks.
  Threads saved earlier get one pass on the next start. YouTube and similar sites aren't downloaded.
  Turn off in ⚙ → *Save files from links*.
- 4chan's API rules are respected: at most one API request per second, `If-Modified-Since` so unchanged threads cost nothing,
  3 parallel file downloads, MD5 check on every full file.

## Reading
- Left: saved threads with search (subject, first post, board, number) and filters *Watching*, *New posts*, *Archived / 404*.
  "+N new" shows posts that arrived since you last opened a thread; they're tagged **new** and **N** jumps to the first one.
- **Reading position is remembered** per thread.
- Quote links: hover for a preview, click to jump (**↩ Back** or Backspace returns). Backlinks are shown in each post header.
  Links to other saved threads open them here, at the quoted post: cross-thread quotes, dead links (`>>123` whose
  thread 4chan has pruned, `>>>/co/123`), and thread or post links to 4chan or an archive site. Links to unsaved
  threads offer to save them or open them on 4chan.
- Images show at 4chan's thumbnail size, drawn from the full file as you scroll; videos and GIFs show their
  first frame. Spoilered files show the board's own spoiler image (e.g. /co/'s), like on 4chan.
- Click an image/video to open the viewer (← → to step through, click image for 100%, Esc to close).
  Click a file name to open it in your default app (Shift+click: show in Explorer).
- **Gallery** (G): every file in the thread as a grid. **With files**: only posts that have one.
  **Filter posts** (Ctrl+F in the viewer): show only posts containing some text.
- Poster IDs are coloured; click one to highlight all posts by that ID. Click `No.123` to copy `>>123`.
- Themes: Blue, Tan, Dark (⚙ → Theme). Ctrl+mouse wheel zooms the thread view.

## Files
Default library: `Documents\4chan Threads` (change with ⚙ → *Library folder…*).
```
4chan Threads\
  g\123456789\
    thread.json   posts as returned by a.4cdn.org, merged across checks (+ "_deleted", "_filedeleted",
                  and "_source" for posts recovered from an archive site, converted to the same format)
    meta.json     list info: subject, counts, status, watching, last check
    view.json     your reading position / what you've seen
    media\        <tim>.<ext>  (full images, webm, mp4)
    thumbs\       only from older versions, for files whose full version was never available
    links\        files from links in posts (catbox-<id>.png, vocaroo-<id>.mp3, …)
    links.json    which link became which file (or that it was gone)
    thread.zip    instead of thread.json/media/thumbs/links once the thread is packed (meta.json and view.json stay outside)
  _flags\         flag images shared by all threads
    spoilers\     spoiler-<board><n>.png / spoiler.png
```
Everything is plain files (or standard zips), so you can back up or move the folder freely. **Delete** moves a thread folder to the Recycle Bin.
Settings live in `%APPDATA%\ThreadKeeper\settings.json`.

`ThreadKeeper.exe --library "D:\Some folder"` uses another library for one run without changing the setting.

## Shortcuts
| Key | Action |
|---|---|
| Ctrl+L | Focus the link box |
| Ctrl+V | Save the thread link(s) on the clipboard |
| F5 | Check the open thread for new posts |
| Ctrl+F | Search saved threads (list) / filter posts (viewer) |
| Del | Delete the selected thread (list focused) |
| G / N / Backspace | Gallery / first new post / back (viewer) |
| ← → Esc | Previous / next / close (image viewer) |

## Sharing
Send people `ThreadKeeper-Setup-1.0.0.exe`. It:
- installs just for them, with no admin prompt, into `%LOCALAPPDATA%\Programs\Thread Keeper` (the first screen also offers "Install for all users", which needs admin);
- adds a Start menu shortcut (desktop shortcut optional) and an entry in Settings > Apps for uninstalling;
- offers Microsoft's download page if the PC is missing the WebView2 Runtime;
- when run again with a newer version, closes Thread Keeper if it's open and updates it in place.

Uninstalling removes only the program: saved threads and settings (`%APPDATA%\ThreadKeeper`) stay.

The installer isn't code-signed, so Windows SmartScreen may say "Windows protected your PC" the first time someone runs it. They can click **More info**, then **Run anyway**. Signing it with a code-signing certificate (and, over time, download reputation) stops that warning.

## Build
Builds both the standalone exe and the installer (needs [Inno Setup 6](https://jrsoftware.org/isinfo.php)):
```powershell
powershell -ExecutionPolicy Bypass -File installer\build.ps1
```
Only the standalone exe:
```powershell
dotnet publish -p:PublishProfile=Standalone
```
The profile (`Properties\PublishProfiles\Standalone.pubxml`) builds one self-contained, compressed `publish\ThreadKeeper.exe` for 64-bit Windows. To keep it small it trims unused parts of .NET, leaves out debugging files, old Windows themes and other translations, and stores WPF as plain IL. Add `-p:TkPlainIL=false` to keep WPF's precompiled code instead: about 35 MB, and the window opens roughly 0.7 s sooner.

The installer (`installer\ThreadKeeper.iss`) carries an uncompressed build of the same exe, because the installer's own compression does better than .NET's: about 18 MB to download instead of 24. Installed, it takes about 60 MB. To release a new version, raise `<Version>` in `ThreadKeeper.csproj` and rebuild. Never change the installer's `AppId`: that's how a new installer finds the old installation.
