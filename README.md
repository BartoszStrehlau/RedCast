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
| `RedCastPlay.bat` (starts a game through scrcpy) | yes | yes, on Windows (see below) |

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
- The Linux version of RedCast Play does not have these changes yet: see [To do](#to-do).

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

### 1. Bring the Linux version of RedCast Play up to date

The Windows version got two changes that `linux/` does not have yet. Port them; the Windows code is the reference:

- `53a9f48` ordinary Android phones: `git show 53a9f48 -- RedCastPlay.cs RedCast.cs`
- `be7c040` the same phone by cable and over Wi-Fi: `git show be7c040 -- RedCastPlay.cs`

`be7c040` replaces parts of `53a9f48`, so port the end result in `RedCastPlay.cs`, not one commit after the other.

- [ ] `linux/RedCastPlay/Logic.cs`: `PhoneKind`, `PhoneEntry`, `KindQuery`, `IdCommand`, `Classify`, `UseRedCastServer`,
      `ParseDevices`, `OnePerPhone`, `IsSafeSerial`, `RestoreSerial`.
- [ ] `linux/RedCastPlay/PlayWindow.cs`: `SelectPhone`, `ReadyPhones`, `ReadId`, `PhoneId`, `FindConnection`, `CanRemember`,
      `StartRemembering`, `RestoreCooling`, `UpdatePhoneKindUi`, and `ANDROID_SERIAL` for every adb and scrcpy start
      (`Adb()`, `LaunchScrcpy()`, the `--list-apps` helper).
- [ ] `linux/RedCastPlay/Dialogs.cs`: the "Which phone?" list.
- [ ] `linux/RedCastPlay/SelfTests.cs`: the matching checks from `SelfTest()` in `RedCastPlay.cs`.
- [ ] `linux/RedCast/RedCast.cs`: the refusal for phones without the nubia cast app points to RedCast Play (`RedCastPlay.sh`).
- [ ] This README: update *Which phones* once it works.

Rules to keep:

- A phone counts as "other" only when it clearly answers no to everything. A failed or unclear read keeps the RedMagic behaviour.
- Never change a tick because of the phone: the ticks are what gets saved. Only grey the controls out, with the reason.
- On other phones write no RedMagic settings and no `redcast.conf`, and use scrcpy's own server. On Linux, set
  `SCRCPY_SERVER_PATH` to the stock server the way the `--list-apps` helper does, because `scrcpy` may come from PATH.
- Cooling values go back only to the phone they came from, known by its own serial number (`ro.serialno`), not by adb's name.
- Keep what is different on Linux on purpose, such as `--shortcut-mod=lsuper`.

Check before calling it done: `./RedCastPlay.sh --self-test`; Start and Stop on a RedMagic (cooling on, then back; server
options work); Start and Stop on another phone (its settings unchanged). Liquid cooling in the phone's automatic mode
(`100`) goes back as `0`; that is intended.

### 2. Tests still open, on Windows and Linux

- [ ] Two different real phones at once: *Start* and *Pick...* show "Which phone?" and use the chosen one. So far only
      tested with simulated phones.
- [ ] Wi-Fi on 5 GHz. On 2.4 GHz a scrolling screen ran at about 50 frames per second, by cable at about 57, and a lower
      bitrate did not help.
- [ ] More brands: Samsung, Pixel or Xiaomi. OPPO and realme are closely related.
- [ ] Long sessions and sound on phones that are not a RedMagic.
