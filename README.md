# RedCast

A low-latency PC viewer for the wired screen cast of RedMagic / nubia phones. It replaces SmartCast Studio on
the PC, so the phone's own **"game in external window"** mode (floating bubble, phone as touchpad) works,
without SmartCast's lag.

- No exe and nothing to install. `RedCast.bat` compiles `RedCast.cs` in memory with the C# compiler
  that ships with Windows. No admin rights needed.
- There is a Linux version too (`RedCast.sh`, `RedCastPlay.sh`, source in `linux/`): see [Setup on Linux](#setup-on-linux).
- Uses adb, FFmpeg and SDL3 from [scrcpy](https://github.com/Genymobile/scrcpy); they are not part of this repo.
- Built and tested with a RedMagic 11 Pro (NX809J, Android 16, RedMagic OS 11.5, cast app 16.2.17) and scrcpy 5.0.1
  on Windows 11. The move to scrcpy 5.1 has been tested on Linux only so far. Other RedMagic / nubia models are
  untested; reports welcome.
- At start the viewer prints the phone model, Android version and app versions, refuses phones without the nubia
  cast app, and greys out menu items the phone does not have (fan, fan light, liquid cooling, external window,
  game panel, separate sound). Please include those lines when you report a problem.
- The protocol was worked out from cast app 16.2.17. With another version the viewer says so at start, and it stops
  with a clear message if the phone's video does not match the known format (packet header, H.264 start codes,
  setup packet first, pictures that decode) or warns if the phone's 2-second heartbeat never arrives.

## Which phones

| | RedMagic / nubia | Other Android phones |
|---|---|---|
| `RedCast.bat` (viewer) | yes | no: it needs the nubia cast app |
| `RedCastPlay.bat` / `RedCastPlay.sh` (starts a game through scrcpy) | yes | yes (see below) |

On other phones RedCast Play uses scrcpy's own server and leaves the phone's settings alone. Everything that is not
RedMagic-specific works the same: app list, resolution, frame rate, bitrate, fullscreen, real mouse and keyboard,
PC gamepad, keeping the game open. *Cooling*, *RedCast server* and *Clip-on cooler* are greyed out.

- Tried with an OPPO CPH2603 and a realme 14 Pro 5G (both Android 16): the separate game screen works on both, and
  Warframe was played on the realme with the real mouse. Long sessions are untested; reports welcome.
- With several phones connected, *Start* and *Pick...* ask which one to use.
- Wi-Fi works too (RedMagic 11 Pro, *Wireless debugging*, connected first with `adb pair` / `adb connect`), but the picture
  is less steady than by cable: use 5 GHz, and prefer the cable for games. A phone on both counts once; the cable is used.
- If a game feels laggy, lower the resolution **in the game's own settings** first. On the realme that took Warframe
  from about 34 to 60 frames per second.
- Some games close when they are moved to the separate screen while already running (Warframe on the realme does).
  Close the game on the phone first, then press *Start*.
- On Linux the same code has only been run with one RedMagic 11 Pro so far: as itself, and shown to the panel as an
  ordinary second phone through a test stand-in for adb (the panel then wrote no settings to it, used scrcpy's own
  server, and "Which phone?" opened). No phone of another brand and no Wi-Fi connection has been tried on Linux yet.

Not affiliated with or endorsed by nubia, ZTE or the scrcpy project. RedMagic, REDMAGIC and nubia are trademarks
of their owners; they are named here only to say which phones this works with.

## Setup

1. Download the Windows 64-bit release of scrcpy **5.1**
   ([release page](https://github.com/Genymobile/scrcpy/releases/tag/v5.1),
   direct: [scrcpy-win64-v5.1.zip](https://github.com/Genymobile/scrcpy/releases/download/v5.1/scrcpy-win64-v5.1.zip))
   and unpack it. Use exactly 5.1: the real mouse and keyboard mode only works with the scrcpy version it names.
   Everything else is built into Windows 10/11; see [requirements.txt](requirements.txt) for the full list.
2. Give the viewer scrcpy's files in one of these ways:
   - copy `RedCast.bat` and `RedCast.cs` into the scrcpy folder, or
   - set the environment variable `SCRCPY_DIR` to the scrcpy folder, or
   - make a folder `bin` next to the bat and copy these from scrcpy into it:
     `adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`, `avcodec-*.dll`, `avformat-*.dll`, `avutil-*.dll`,
     `swresample-*.dll`, `libusb-1.0.dll`, `SDL3.dll`, `scrcpy-server`, `scrcpy.exe`.
3. On the phone: enable USB debugging ([how](https://developer.android.com/studio/debug/dev-options)) and plug in the cable.
4. Double-click `RedCast.bat`. Close the window to stop.

Do not run SmartCast Studio at the same time.

## Setup on Linux

The Linux version is the same viewer and the same RedCast Play panel (it starts a phone game through scrcpy and
switches the phone's cooling), built with the .NET SDK. Its source is in `linux/`, its launchers are `RedCast.sh`
and `RedCastPlay.sh`. The Windows files are not used on Linux.

Built on Bazzite (Fedora 45, KDE Plasma on Wayland) with the same phone and scrcpy 5.1. RedCast Play has been
used there for long game sessions. The viewer builds and passes `--self-test`, but has **not been run against a
phone yet**; reports welcome.

1. Install what it needs: the **.NET 10 SDK**, **SDL3**, the **FFmpeg 9** libraries (`libavcodec.so.63`,
   `libavutil.so.61`) and, for the viewer's menu, **kdialog**. [requirements.txt](requirements.txt) has the links
   and package names.
2. Download the Linux release of scrcpy **5.1**
   ([release page](https://github.com/Genymobile/scrcpy/releases/tag/v5.1),
   direct: [scrcpy-linux-x86_64-v5.1.tar.gz](https://github.com/Genymobile/scrcpy/releases/download/v5.1/scrcpy-linux-x86_64-v5.1.tar.gz)),
   unpack it, and copy its files (`scrcpy`, `scrcpy-server`, `adb`, `scrcpy.png`, `disconnected.png`) into a folder
   `bin` next to the launchers. Use exactly 5.1, as on Windows. `adb` and `scrcpy` may also come from PATH;
   `scrcpy-server` has to be in `bin`.
3. On the phone: enable USB debugging ([how](https://developer.android.com/studio/debug/dev-options)) and plug in the cable.
4. Run `./RedCast.sh` (viewer) or `./RedCastPlay.sh` (game panel). The first run builds the program, which takes a
   moment; RedCast Play's first build downloads the [Avalonia](https://avaloniaui.net) UI library from nuget.org.
   `./RedCast.sh --self-test` checks the PC without a phone.

What differs from Windows:

- The viewer has no menu bar: **F10** or **Alt+M** opens the same menus as kdialog lists.
- RedCast Play starts scrcpy with `--shortcut-mod=lsuper`, so scrcpy's own shortcuts sit on the **Windows key** only.
  Left Alt is a playing key in many games, and scrcpy's default Left Alt+Q quits it mid-game. Tap the Windows key on
  its own to free the mouse. To choose another key, put your own `--shortcut-mod=...` into *Extra scrcpy options*.
- RedCast Play keeps its settings in `~/.config/RedCastPlay`.
- RedCast Play (Linux) has a tick **Only the game's sound on this PC** in the *RedCast server* group: notifications
  and other apps keep playing on the phone, only the game started from the panel is heard on the PC. It needs a
  RedCast server built from this version of `server/`. The panel finds the game's id on the phone at *Start* (the
  first time for a game it reads the app list, a few seconds). So far: the panel part passes its self-test checks, and
  a server built with the change was accepted by the test phone with a rule for one app (checked with scrcpy alone).
  **Not yet run through the panel, and not yet listened to in a game.** The Windows RedCast Play does not have the tick.
- RedCast Play (Linux) starts scrcpy with `--disable-screensaver`: playing with a controller is no keyboard or mouse
  activity for the PC, and the desktop locked its screen in the middle of a game. Builds and passes the self-test
  checks; **not yet seen holding the lock off in a real session**.
- RedCast Play (Linux) has a **Phone over Wi-Fi...** button: it switches a plugged-in phone to Wi-Fi (`adb tcpip`, then
  `adb connect`), connects again to the last address, or pairs with the phone's six-digit code. It builds and passes
  its self-test checks but has **not been run against a phone yet**. The Windows RedCast Play does not have this.
- RedCast Play (Linux) has a tick **Play on the phone's own screen**. It shows the phone's own screen instead of a
  separate game screen, so *Stop* leaves the game exactly as it is and you can keep playing on the phone. Reason:
  with a separate screen, *Keep the game open on the phone after Stop* moves the game to the phone's screen, and
  Warframe quits and starts again when it is moved (Android rebuilds its window because the two screens differ in
  colour mode). The picture then has the phone's shape and the resolution setting is not used. Tried so far only
  with scrcpy alone and without a picture: the Warframe process stayed the same through start and stop. Not played yet.
- `./RedCastPlay.sh --app "Game name" --start` starts that game straight away with the saved settings and closes the
  panel when the game ends. This is meant for one launcher entry per game, for example a non-Steam game in Steam,
  So far only tried without a phone (it reports "no phone").
- RedCast Play (Linux) can be used with a game controller: the d-pad or the left stick moves the focus, Cross / A
  presses, Circle / B goes back, and a held direction repeats. On a drop-down or a number, left / right change the
  value. The controller is ignored while a game from the panel runs and while another program is in front, with one
  exception: **holding Create + Options (View + Menu on an Xbox pad) for two seconds is Stop**, without the question.
  With the RedCast server this also works on a controller connected to the phone (the server sees the hold and tells
  the panel). Not tried with a real press yet. Cross / A
  on a text box opens Steam's on-screen keyboard when Steam is running (Circle / B closes it); without Steam, text
  boxes need a keyboard. Tried with a DualSense over Bluetooth on the main panel (moving, drop-downs, ticks); the
  small windows (*Pick the game*, *Which phone?*, *Phone over Wi-Fi*), the left stick and typing with Steam's
  keyboard were not tried (the keyboard was only seen to open when asked for).
  The Windows RedCast Play does not have this.
- RedCast Play (Linux): when no phone is on the cable, the panel looks for phones that have *Wireless debugging*
  switched on in the same network (`adb mdns services`) and, on *Start* / *Pick*, also for the Wi-Fi address used last
  time. One phone is connected by itself, with several it asks which one. The **Phone over Wi-Fi...** window lists
  the same phones at the top, one *Connect* button each. A phone that was never paired with the PC still needs
  step 3 of that window once. It builds and passes its self-test checks but has **not been
  run against a phone yet**. The Windows RedCast Play does not have this.
- RedCast Play (Linux) has a **Fix invisible phone menus** button, the same fix as the viewer's *Phone > Fix stuck
  power menu / invisible Game Cube*: it restarts the phone's system UI. When a game stops, the panel checks for that
  phone fault by itself and offers the fix. RedMagic phones only; on other phones it does nothing. The Windows
  RedCast Play does not have this yet.

RedCast Play's *RedCast server* options and its clip-on cooler panel need the optional `bin/scrcpy-server-redcast`
(Windows and Linux). Its source and build steps are in [server/](server/README.md).

**Held keys reach the game as short taps (KDE Plasma):** that was a scrcpy 5.0.1 problem, and one more reason to
use 5.1. Plasma's on-screen keyboard service (plasma-keyboard) has a "hold a key for accented letters" popup that
takes over the keys of any window asking for text input, and scrcpy 5.0.1 always asked. A held A, S, D or E then
arrived on the phone as a press and an immediate release. scrcpy 5.1 asks for text input only when its keyboard
mode uses it, so keep *Real keyboard for the game* ticked in RedCast Play: scrcpy's normal keyboard mode still asks.

## Controls

| Input | Action |
|---|---|
| Mouse click / drag, wheel | Touch, scroll |
| Keyboard | Keys |
| Shift + right / middle / 4th / 5th click | Back / Home / app switch / notifications |
| Alt+H, Alt+B, Alt+S, Alt+N | Home, Back, app switch, notifications |
| Alt+Up, Alt+Down | Phone volume |
| Alt+F, F11 | Fullscreen |

**Real mouse and keyboard, for games:** start with `RedCast.bat --game`, or pick
*Shortcuts > Input: real mouse and keyboard*. Click the picture to grab the mouse; press Left Alt on its own to
free it. The viewer then runs scrcpy's helper on the phone (control only) and creates a USB-style mouse and
keyboard there, attached to the external window when a game runs in it.

Not every game takes a mouse. The Android port of Hades II (v1.2-beta) drops all mouse and touch input because of
a bug in the port; it can be worked around without changing the app, see the separate Hades II notes.

## Menus

- **File**: fullscreen, restart cast, launch app in the external window, exit.
  *Launch app* asks for an app name (part of it is enough, e.g. `hades`), finds it in the phone's app list (read
  once with `scrcpy --list-apps`, your own apps before system apps) and opens it in the external window. If no
  external window is open, it starts the app on the phone screen and then moves it there.
  *Move the phone-screen app to the external window* / *Take the app out of the external window* do what the phone's
  floating bubble and three-finger swipe do, with the same system command the bubble uses
  (`service call display 51 ...`; the number 51 was read from this phone's system and may differ on other phones).
  *Game Cube* takes the game out of the external window and opens the full Game Cube on the phone screen (it only
  exists there), so you can change Diablo mode, cooling and so on from the PC in touch mode. Afterwards,
  *Move the phone-screen app to the external window* puts the game back.
- **Phone > Screen-off casting** toggles the phone's own "screen off while casting" mode (also the lock icon in the
  game panel). While it is on, a cover over the phone screen catches mouse clicks meant for a game on the phone
  screen, so turn it off when you play in screen copy mode.
- When RedCast closes, it checks whether the phone hid its overlay windows (a RedMagic fault that can strike when a
  cast starts or ends) and, if so, offers to restart the phone's system UI.
- **Phone > Fix stuck power menu / invisible Game Cube** restarts the phone's system UI. Use it when the power menu
  freezes the phone or the Game Cube opens but stays invisible (a phone fault seen after casting sessions).
- **Video**: bitrate (applies at once), frame rate and resolution (restart the cast).
- **Sound**: volume of the viewer, what the phone sends, the phone's "separate sound" switch
  (the cast app plays on the PC, other apps stay on the phone), phone volume.
- **Phone**: RedMagic cooling fan, fan mode, fan light, liquid cooling, the game panel switch below, and the cast
  app's privacy mode (banner notifications, calls and similar are not shown in the cast; same switch as in the
  phone's USB cast settings).

**Game panel in the external window:** the phone has a small game panel for the external window (back, home,
floating window, screen-off casting, mouse speed, key mapping, FPS overlay, performance mode). It opens from the
bottom-left corner of the picture. The phone hides it during a PC cast; this switch makes it appear (ticking it
brings the panel back at once, also with a game already in the external window). Use the real mouse mode to click it. How: while the switch is on,
the viewer keeps the phone setting `tp_type_for_games` at 0 (the cast app writes 3 for a PC cast) and puts the old
value back when the switch goes off or the viewer closes. Start option: `--game-panel`. It is not the full
Game Cube: Diablo mode, the cooler and the other Game Cube items only appear for a game on the phone screen.
- **Shortcuts**: Home, Back and so on, and the input mode.

The title bar shows resolution, frames per second and bitrate.

## Options

`--fullscreen` `--game` `--bitrate N` (Mbit/s, default 16) `--fps N` (60/90/120/144) `--native`
`--no-audio` `--no-control` `--left-key X` `--right-key Y` (send a keyboard key for that mouse button)
`--game-panel` (game panel in the external window, see Menus)

## Before you close it

If a game is in the phone's external window, take it out on the phone first (three-finger swipe left on the
touchpad, or the bubble), then close the viewer. The viewer asks the phone's cast app to stop and waits for it;
it never force-stops that app while the external window is in use, because that can leave the phone stuck in
that mode (dead gestures, no power menu) until a restart.

## Limits

- The phone's USB cast offers two sizes only: native and 2400 on the long side.
- While the phone is locked the picture pauses; input still works.
- The picture freezes while a menu is open.
- In touch input mode with a game in the external window, the keyboard works but mouse clicks do not reach the
  game; use the real mouse and keyboard mode there.

## How it works

The phone's cast app (`cn.nubia.touping`) speaks a protocol derived from an old scrcpy version: the phone
connects to the PC three times through `adb reverse` (video, audio, control). The viewer decodes the H.264 video
with FFmpeg and draws every frame at once with SDL3, plays the raw PCM sound, and sends touch, key and settings
messages on the control connection. The phone's fan and sound switches are ordinary Android settings changed
through `adb shell settings`.

## To do

Tests still open, on Windows and Linux:

- [ ] Two different real phones at once: *Start* and *Pick...* show "Which phone?" and use the chosen one. So far only
      tested with simulated phones.
- [ ] Wi-Fi on 5 GHz. On 2.4 GHz a scrolling screen ran at about 50 frames per second, by cable at about 57, and a lower
      bitrate did not help.
- [ ] More brands: Samsung, Pixel or Xiaomi. OPPO and realme are closely related.
- [ ] Long sessions and sound on phones that are not a RedMagic.
- [ ] Linux: a real phone that is not a RedMagic, and the same phone on cable and Wi-Fi at once. So far only run with a
      RedMagic shown to the panel as a second, ordinary phone.
- [ ] Linux: *Cancel* in "Which phone?", and *Stop* on a phone that is not a RedMagic (so far that session was ended
      by closing the game window).
