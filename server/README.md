# scrcpy-server-redcast

The optional phone-side server for **RedCast Play**. It is scrcpy 5.1's server with a few additions for
RedMagic / nubia phones. RedCast Play starts scrcpy with `SCRCPY_SERVER_PATH` pointing at it. Without it RedCast
Play still works; only the *RedCast server* options and the clip-on cooler panel are greyed out.

What it adds while a game runs on scrcpy's new display (each switch is set in RedCast Play, which writes
`/data/local/tmp/redcast.conf` on the phone):

- **Fan while locked**: keeps the phone's fan running while the phone itself is locked.
- **Controllers connected to the phone**: game controllers connected to the phone are attached to the game's
  display, so they play the game.
- **Shoulder triggers as gamepad buttons**: a virtual gamepad for the phone's shoulder triggers.
- **Performance mode**: makes the phone treat the game like a cast game, so its performance mode applies.
- **Clip-on cooler**: power, mode and level of the RedMagic clip-on cooler.
- **Stop from a controller connected to the phone**: holding Create + Options (View + Menu) for two seconds prints
  a line that RedCast Play acts on (it stops the session the normal way). Only devices that have both buttons are
  watched. **Not tried with a real press yet.**
- **Only the game's sound**: with `audio_uid=<the game's uid>` in the config and scrcpy started with
  `--audio-source=playback`, only that app's sound is sent to the PC; every other sound keeps playing on the phone.
  If the one-app capture cannot be set up, all sound is captured as usual. Built, and on the test phone the
  capture rule for one app is accepted and removed again when scrcpy stops (seen in `dumpsys media.audio_policy`).
  **Not yet listened to in a game.**

Every phone setting it changes is written to a journal first and put back when scrcpy stops, also when the server
is killed (scrcpy's clean-up process does it then).

Tested on a RedMagic 11 Pro (NX809J, Android 16, RedMagic OS 11.5) only.

## It must match the scrcpy version

scrcpy refuses a server built for another version (`The server version (5.0.1) does not match the client (5.1)`).
The files in `src/` are made for scrcpy **5.1**. For a newer scrcpy, the four modified scrcpy files have to be
redone on top of that version's files (the added lines are marked `// redcast`), and `SCRCPY_TAG` in `build.sh`
changed.

## What is in this folder

- `src/com/genymobile/scrcpy/redcast/`: the additions (MIT, like the rest of this repository).
- `src/com/genymobile/scrcpy/Server.java`, `CleanUp.java`, `video/NewDisplayCapture.java`,
  `audio/AudioPlaybackCapture.java`: scrcpy 5.1's files with
  the calls into the additions (Apache License 2.0, see `NOTICE` and `LICENSE-scrcpy`).
- `build.sh`: lays `src/` over a scrcpy 5.1 source tree and builds it with scrcpy's own `build_without_gradle.sh`.

No built server is in the repository.

## Build

Needs a JDK, git and an Android SDK with `platforms;android-37.2` and `build-tools;37.0.0` (the versions scrcpy 5.1
builds with), and `ANDROID_HOME` pointing at that SDK.

```bash
export ANDROID_HOME=/path/to/android-sdk
server/build.sh                    # or: server/build.sh /path/to/scrcpy-5.1-source
```

The result is `bin/scrcpy-server-redcast`, where RedCast Play looks for it on Windows and on Linux.

`build.sh` is a bash script and has been run on Linux only (Fedora 45 container, OpenJDK 25). On Windows the same
files can be built by following scrcpy's `server/build_without_gradle.sh` step by step: compile `src/` together
with scrcpy's server sources, with `src/`'s four scrcpy files taking the place of the originals.
