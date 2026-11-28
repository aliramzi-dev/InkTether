<p align="center">
  <img src="docs/icon.png" alt="InkTether icon" width="128">
</p>

<h1 align="center">InkTether</h1>

<p align="center"><b>Turn a Samsung Galaxy tablet or phone with an S Pen into a pen tablet for Windows, over USB or Wi-Fi.</b></p>

<p align="center">
  <img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D6?logo=windows&logoColor=white">
  <img alt="Android 10+" src="https://img.shields.io/badge/Android-10%2B-3DDC84?logo=android&logoColor=white">
  <img alt="License: MIT" src="https://img.shields.io/badge/license-MIT-blue.svg">
  <a href="../../releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/aliramzi-dev/InkTether?display_name=tag&sort=semver"></a>
</p>

<p align="center">
  <img src="docs/screenshots/main-window.png" alt="InkTether Windows app" width="780">
</p>

## What it is

InkTether has two parts:

- **InkTether for Windows** (`InkTether.exe`): a small tray app that receives pen events and replays them as a real Windows pen.
- **InkTether pad** (`InkTether.apk`): an Android app that turns the screen of a Galaxy tablet or phone into the drawing surface.

It was tested with a Galaxy Tab S7 and a Galaxy S23 Ultra. Because Windows sees a genuine pen device, pressure-aware apps (Krita, Photoshop, OneNote, Whiteboard, Samsung Notes for Windows and others) work without drivers.

## How it works

```mermaid
flowchart LR
    S["S Pen on Galaxy device"] --> P["InkTether pad (Android app)"]
    P -- "USB: adb reverse tcp:47800" --> W["InkTether.exe"]
    P -- "Wi-Fi: TCP 47802 + 4-digit code" --> W
    W -- "InjectSyntheticPointerInput (pen)" --> A["Any Windows app"]
    W -. "JPEG screen mirror" .-> P
```

1. **Connect.** Over USB, `InkTether.exe` keeps `adb reverse tcp:47800 tcp:47800` set on every authorized device, so the pad app reaches the PC through the cable. Over Wi-Fi, the PC broadcasts a UDP beacon (port 47801); the pad finds it, asks for the 4-digit pairing code shown in the Windows window, and connects to TCP port 47802.
2. **Send.** The pad sends compact 13-byte packets: in-range / contact / pen-button flags, normalized X and Y (0 to 1) inside the mapped area, and pressure. Toolbar actions and two-finger gestures travel as commands on the same connection.
3. **Inject.** Windows creates a synthetic pen device with `CreateSyntheticPointerDevice` and feeds it with `InjectSyntheticPointerInput`: hover, pressure, the pen barrel button and the inverted/eraser end. Tilt is not sent.
4. **Mirror (optional).** The selected part of the PC screen is streamed back to the pad as JPEG frames (about 15 fps) so you can draw directly on top of it.

The first pad to connect owns the pen; a second device is told the pen is busy and connects automatically when the first one leaves. With the pad app closed, the USB cable behaves exactly as before (charging and file transfer).

## Features

- Pen pressure and hover as real Windows pen input
- S Pen side button as **Eraser** (Samsung Notes), **Windows eraser** (inverted pen end for OneNote, Krita, Photoshop, Whiteboard), **Right click** or **Undo** (Ctrl+Z)
- Map the pad to an entire monitor, a single window, or a region you drag out; multi-monitor aware
- Screen mirror to the pad so you can draw on what you see
- Pad toolbar: undo, redo, latching eraser, save (Ctrl+S), mirror, presentation
- Presentation mode: the pen only points, the pen button advances slides; previous, next, laser and black-screen tools
- Two-finger scroll and pinch zoom (Ctrl + mouse wheel); single finger and palm are ignored
- Pressure curve: soft, normal or firm
- Wi-Fi mode with a 4-digit pairing code
- Mutes Samsung Air Command over adb while a USB session is active and restores it afterwards
- Live "tether map" of device, cable and monitor in the Windows window, plus a click-through pen ring on screen
- Runs from the system tray; optional start with Windows

## Requirements

- Windows 10 or 11 (x64), .NET Framework 4.x (included with Windows)
- A Samsung Galaxy tablet or phone with S Pen, Android 10 or newer
- A USB cable and USB debugging enabled, or both devices on the same Wi-Fi network

`InkTether.exe` bundles adb, so you do not need to install the Android SDK.

## Installation

1. Download `InkTether.exe` and `InkTether.apk` from the [Releases](../../releases) page.
2. On the device: **Settings > About > Software information**, tap **Build number** seven times, then enable **Developer options > USB debugging**.
3. Plug the device into the PC and accept **Allow USB debugging?** (choose **Always allow**).
4. Run `InkTether.exe`. Your device appears under **Devices**; click **Install app** to install the APK for you (or install `InkTether.apk` manually).
5. Open **InkTether** on the device. It is now your pen tablet.

**Wi-Fi instead of a cable:** turn on **Wi-Fi connection** in the Windows window, open the app on the device (same network) and enter the 4-digit code shown next to the switch. Windows may ask once for firewall permission.

## Usage tips

- **Eraser modes:** pick the S Pen button action in the Windows window. Use *Eraser* with Samsung Notes, *Windows eraser* with OneNote, Krita, Photoshop or Whiteboard, *Right click* for context menus, *Undo* for Ctrl+Z on each press.
- **Mapping:** *Entire monitor*, *Pick window* (click the window you want within 10 seconds) or *Drag region*. The drawing area on the pad takes the shape of the target, so every point on the pad is the same point on the PC.
- **Mirror:** turn on *Mirror the PC screen to the device* to see the mapped area on the pad.
- **Presentation:** turn on *Presentation mode*; the pen moves the pointer and the pen button goes to the next slide. The toolbar adds previous, next, laser (Ctrl+L) and black screen.
- **Gestures:** two fingers scroll, pinch zooms.
- **Closing** the window keeps InkTether running in the tray; right-click the tray icon to exit.

## Build from source

Prerequisites: .NET Framework 4 `csc` (ships with Windows), JDK 17, Gradle 8.9 and the Android SDK (platform-tools for the bundled adb; Gradle needs `ANDROID_HOME` or `android/local.properties`).

```bat
set JAVA_HOME=C:\path\to\jdk-17
set GRADLE=C:\path\to\gradle-8.9\bin\gradle.bat
build.cmd
```

`build.cmd` generates the icon (`tools\MakeIcon.cs`), builds the APK (`android\`, package `com.inktether.pad`), copies it to `InkTether.apk`, and compiles `windows\InkTether.cs` into `build\InkTether.exe` with adb, the APK and the icon embedded. `InkTether.exe --selftest` runs the built-in self-test.

## Troubleshooting

- **The S Pen button opens Air Command instead of acting as eraser.** InkTether turns Air Command off over adb while a USB session is running and turns it back on afterwards (if a cable was pulled mid-session, it is restored on the next connection). Over Wi-Fi it cannot do this; turn off Air Command (S Pen settings) on the device.
- **Windows SmartScreen warns about `InkTether.exe`.** The executable is not code-signed. Click **More info > Run anyway** if you trust the source, or build it yourself.
- **"adb not found" / no device listed.** `InkTether.exe` extracts its own adb to `%LOCALAPPDATA%\InkTether`. Use a data cable, make sure USB debugging is on and that you accepted the prompt on the device. When building from source, make sure the SDK platform-tools exist in `%LOCALAPPDATA%\Android\Sdk\platform-tools`.
- **"Allow USB debugging on the device".** Unlock the device and accept the dialog.
- **Wi-Fi does not find the PC.** Both devices must be on the same subnet, Wi-Fi connection must be on in InkTether, and the firewall must allow it. Some routers block traffic between wireless clients.
- **"The pen is in use on another device".** Close the app on the other device; this one connects automatically.

## Security

USB mode is the recommended connection: traffic goes through `adb` on the cable and never touches the network.

Wi-Fi mode is **off by default** and is meant for a trusted home network only. Know its current limits before you turn it on:

- Pairing uses a 4-digit code, so it is not strong authentication.
- The session (pen input and the mirrored screen image) is not encrypted.
- The pad recognises a PC by the name in its discovery beacon, which another device on the same network could imitate.

Don't use Wi-Fi mode on public or shared networks. Encrypted, key-pinned pairing is on the roadmap.
## Roadmap

- Tilt support
- Code-signed releases

## License

[MIT](LICENSE) (c) 2026 Ali Ramzi
