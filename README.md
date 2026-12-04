# Thread Keeper

A Windows app that saves 4chan threads to your PC and lets you read them offline: every post and full-size file,
files linked from posts (catbox, vocaroo, …), and threads that were already deleted, recovered from archive sites.

## Install
Download **`ThreadKeeper-Setup-<version>.exe`** from the [latest release](https://github.com/ma04-a11y/ThreadKeeper/releases/latest)
and run it. Needs 64-bit Windows 10 or 11.

- It installs just for you, with no admin prompt, and adds a Start menu shortcut.
- To update, run a newer setup; it closes Thread Keeper if it's open.
- To remove it, go to Settings → Apps → Thread Keeper → Uninstall. Your saved threads and settings are kept.

Nothing else needs installing: .NET is built in, and the other requirement, Microsoft Edge WebView2, comes with Windows
10 and 11. If a PC lacks it, the setup offers Microsoft's download page.

The setup isn't code-signed, so the first time you run it, Windows may say *"Windows protected your PC"*.
Click **More info**, then **Run anyway**.

## Saving threads
- Paste a thread link into the box and press **Save** (or Enter). Any of these work:
  `https://boards.4chan.org/g/thread/123456789`, `boards.4channel.org/...`, `>>>/g/123456789`, `g/123456789`.
  Several links at once are fine.
- Other ways: **Ctrl+V** anywhere outside a text box, drag a link from your browser onto the window,
  or press **Save** on the "Copied link" bar that appears when you switch to the app with a thread link on the clipboard.
- What gets saved: every post (the raw JSON from 4chan's read-only API), every full image/video, country/board flags,
  and the board's spoiler images. No thumbnails: the viewer and the list scale the full files down instead.
- **Watching:** with *Keep checking new saves for replies* ticked (under the link box), threads you save are watched:
  checked for new posts every 5 minutes (⚙ → *Check watched threads every*) while the app is open, until the thread
  is archived or deleted.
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
- **Files from links.** Files that posts link to are saved too: catbox, litterbox, vocaroo, imgur, pomf, uguu, qu.ax,
  pixeldrain, streamable, and any direct link to a picture, video or sound (up to 200 MB each, with or without
  `https://`). They show under the post (pictures and videos open in the viewer, sounds get a player) and in the
  gallery. Links whose file is already gone are noted and not tried again; ones that fail are retried on later checks.
  YouTube and similar sites aren't downloaded.
  Turn off in ⚙ → *Save files from links*.
- 4chan's API rules are respected: at most one API request per second, `If-Modified-Since` so unchanged threads cost nothing,
  3 parallel file downloads, MD5 check on every full file.

## Reading
- Left: saved threads with search (subject, first post, board, number) and filters *Watching*, *New posts*, *Archived / 404*.
  "+N new" shows posts that arrived since you last opened a thread; they're tagged **new** and **N** jumps to the first one.
- **Sort** (under the list): date saved, last new posts, thread started, replies, files or title (A–Z), each with
  *Reverse order*. **Group by board** puts each board's threads under its own heading, with the boards in the order of
  4chan's front page (Japanese Culture, Video Games, Interests, Creative, Other, Misc., Adult) and the threads inside
  each one in the chosen order. The list keeps itself in order as threads get new posts.
- **Reading position is remembered** per thread.
- Quote links: hover for a preview, click to jump (**↩ Back** or Backspace returns). Backlinks are shown in each post header.
  Links to other saved threads open them here, at the quoted post: cross-thread quotes, dead links (`>>123` whose
  thread 4chan has pruned, `>>>/co/123`), and thread or post links to 4chan or an archive site. Links to unsaved
  threads offer to save them or open them on 4chan.
- Images show at 4chan's thumbnail size, drawn from the full file as you scroll; videos and GIFs show their
  first frame. Spoilered files show the board's own spoiler image (e.g. /co/'s), like on 4chan.
- Click an image or video to expand it in place, at its own resolution but no wider than the post has room for
  (videos get controls). Click the picture again, or *Close* under a video, to shrink it back.
- In the **Gallery**, clicking a file opens the viewer instead (← → to step through, click image for 100%, Esc to close).
- **Full-size picture on hover** (⚙ → *Show full-size picture on hover*): hovering over a picture or video in a thread
  shows it at its own resolution, or as tall as the viewer if that's smaller, so the whole picture is always in view (a
  very wide one is also kept within the viewer's width). Videos play muted. Not used in the gallery.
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
    links\        files from links in posts (catbox-<id>.png, vocaroo-<id>.mp3, …)
    links.json    which link became which file (or that it was gone)
    thread.zip    replaces thread.json, media\, links\ and links.json once the thread is packed
                  (meta.json and view.json stay outside it)
  _flags\         flag images shared by all threads
    spoilers\     spoiler-<board><n>.png / spoiler.png
```
Everything is plain files (or standard zips), so you can back up or move the folder freely. **Delete** moves a thread folder to the Recycle Bin.
Settings live in `%APPDATA%\ThreadKeeper\settings.json`.

To use another library for one run without changing the setting, start it with `--library`:
`"%LOCALAPPDATA%\Programs\Thread Keeper\ThreadKeeper.exe" --library "D:\Some folder"`.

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

## Building from source
Needs the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows. To run it straight from the source:
```powershell
dotnet run
```
To build the release files (the installer step also needs [Inno Setup 6](https://jrsoftware.org/isinfo.php)):
```powershell
powershell -ExecutionPolicy Bypass -File installer\build.ps1
```
This writes `ThreadKeeper-Setup-<version>.exe` (the setup, about 18 MB) to the `publish` folder, along with
`ThreadKeeper.exe`, a portable copy (about 28 MB) that runs without installing. For just the portable exe, without
Inno Setup:
```powershell
dotnet publish -p:PublishProfile=Standalone
```
How they're kept small:
- **Portable exe.** The publish profile (`Properties\PublishProfiles\Standalone.pubxml`) bundles .NET into the one
  file. It trims unused parts of .NET and leaves out debugging files, old Windows themes and other languages. It also
  stores WPF as plain IL rather than precompiled code. Add `-p:TkPlainIL=false` to keep the precompiled code instead:
  the file is about 35 MB, and the window opens about 0.7 s sooner.
- **Installer.** `installer\ThreadKeeper.iss` carries an uncompressed copy of the same exe, because the installer's own
  compression does better (18 MB to download instead of 24; about 60 MB once installed).

**Releasing a new version:**
1. Raise `<Version>` in `ThreadKeeper.csproj`.
2. Run `installer\build.ps1`.
3. Attach `publish\ThreadKeeper-Setup-<version>.exe` to a new GitHub release.

Never change the `AppId` in the installer script: it's how a new installer finds and updates the old installation.

## License
[GPL-3.0](LICENSE). Thread Keeper is an independent project, not affiliated with 4chan or any archive site.
