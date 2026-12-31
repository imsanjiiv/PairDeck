<p align="center">
  <img src="windows/Assets/PairDeck.png" alt="PairDeck logo" width="112">
</p>

<h1 align="center">PairDeck</h1>

<p align="center"><strong>Your Android screen. Your Windows PC. One seamless connection.</strong></p>

<p align="center">
  <a href="https://github.com/imsanjiiv/PairDeck/releases">Download PairDeck</a> ·
  <a href="#how-to-use">How to use</a> ·
  <a href="#troubleshooting">Troubleshooting</a> ·
  <a href="https://github.com/imsanjiiv/PairDeck/issues">Report an issue</a>
</p>

<p align="center">
  <img alt="Version" src="https://img.shields.io/badge/version-6.13-2563eb">
  <img alt="Windows" src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4">
  <img alt="Android" src="https://img.shields.io/badge/Android-10%2B-3DDC84">
  <img alt="Connection" src="https://img.shields.io/badge/connection-local-0e7490">
</p>

PairDeck is an Android-to-Windows screen mirroring and remote-control application. View your phone on a PC, interact using your mouse and keyboard, and listen to supported app audio. It is designed to work without an internet connection, cloud account, subscription or router when a compatible direct Wi-Fi connection is available.

## Features

| Feature | What you can do |
| --- | --- |
| Wireless screen mirroring | Display your Android screen on a Windows PC. |
| Wi-Fi Direct | Pair compatible devices without joining the same Wi-Fi network. |
| Same-network connection | Use a shared Wi-Fi network as an alternative connection path. |
| Secure pairing | Scan the QR code on the PC or enter its one-time 9-digit code. |
| Mouse and keyboard | Tap, drag, swipe, scroll and type from the PC with Android Accessibility permission. |
| Audio | Play supported Android app audio on the PC. |
| Capture | Save screenshots and MP4 recordings locally on Windows. |
| Display options | Full-screen mode, rotate the PC view, always-on-top and adjustable quality. |
| Clipboard | Optional text clipboard sharing. |
| Watch on laptop | Dim the phone display; optional debugging helper supports full panel-off on compatible devices. |

## Download and install

Visit the **[GitHub Releases page](https://github.com/imsanjiiv/PairDeck/releases)** and select the release matching both devices.

| Platform | File to download | Installation |
| --- | --- | --- |
| Windows | `PairDeck-Windows-v6.13.exe` | Portable EXE; open it directly. |
| Android | `PairDeck-Android-v6.13.apk` | Open the APK from the phone's Files app and follow Android's installation prompts. |

The downloads are available when the corresponding release assets have been published. The GitHub source ZIP is for developers, not an APK or EXE installer.

### System requirements

- **Windows:** Windows 10 version 2004 (build 19041) or later, or Windows 11, 64-bit (x64); Wi-Fi adapter with Wi-Fi Direct support for direct pairing; GPU capable of H.264 decoding. Windows N editions may require the Media Feature Pack.
- **Android:** Android 10 (API 29) or newer and a phone with Wi-Fi Direct support.
- Wi-Fi enabled on both devices. Internet access and a shared router are not required for a supported direct session.
- For optional full screen-off or debugging-based control, additional trusted-device setup is required.

### Installation tips

1. On Windows, download the EXE from the official repository Releases page and run it. The published build configuration is self-contained, so a separate .NET SDK is not required for ordinary use.
2. On Android, download the APK and open it. Android may require permission for the Files app or browser to install unknown apps. Only grant this for a trusted release; revoke it after installation and leave Play Protect enabled.
3. Keep the APK and EXE on matching versions.
4. If Android rejects an update because the signing certificate differs, back up any required data first. Android may require uninstalling the old app before installing the new APK; this removes app data and remembered pairings.
5. Unsigned or unfamiliar Windows executables may trigger SmartScreen. Verify the download source and your security policy before running; do not disable system protections.

## How to use

### Step 1 — Open the Windows application

Start PairDeck on your PC and keep Wi-Fi switched on. Wait for **Wi-Fi Direct is ready** or the application to show its pairing screen. The PC displays a QR code and a 9-digit pairing code.

### Step 2 — Set up the Android application

Open PairDeck on the phone and select **Start setup**. Follow the setup screens and grant the permissions appropriate for the features you want to use.

| Permission | Purpose |
| --- | --- |
| Nearby devices (Android 13+) or Location (Android 10–12) | Wi-Fi Direct discovery and connection. |
| Camera | Scan PairDeck's QR code. |
| Microphone | Required by Android for supported audio capture; PairDeck's app-audio capture is not voice recording. |
| Notifications (Android 13+) | Visible sharing status and stop control. |
| Battery / background permissions | Help prevent the phone's power manager from stopping a session. |
| Screen sharing | Explicit Android approval to capture the screen for each new session. |
| Accessibility (optional) | Enable mouse and keyboard control from the paired PC. |
| Modify system settings (optional) | Dim the display while continuing to watch on the PC. |

You can revisit missing setup steps in **Settings → Setup check**.

### Step 3 — Pair your phone and PC

**Method A: QR code (recommended)**

1. In the Android PairDeck app, tap **Scan to connect**.
2. Point the phone at the QR code shown in PairDeck on Windows.
3. If Android asks to join a Wi-Fi Direct network named `DIRECT-DC-…`, verify that it belongs to your PC before choosing **Connect**.
4. Approve the Android screen-sharing prompt and choose **Entire screen** when offered.
5. Your phone screen appears on the PC.

**Method B: 9-digit code**

1. Read the current 9-digit code on the Windows application.
2. Enter the code in PairDeck on Android.
3. Tap **Connect with code** and approve the connection and screen-sharing prompts.

Pairing codes are valid for five minutes and single-use. Once paired, remembered devices can reconnect without a new code, but Android still requires screen-sharing consent. Use **Forget** to revoke a remembered pairing.

### Step 4 — Enable remote control

1. After connecting and starting screen sharing, tap **Turn on control** in the Android app.
2. In Android Accessibility settings, enable **PairDeck control** only if you trust the application and intend to grant remote input.
3. Return to PairDeck. Click anywhere inside the mirrored display on Windows to focus it.
4. Use the mouse and keyboard to operate your phone.

Some Android versions restrict Accessibility for sideloaded apps. Follow Android's official permission flow if you intentionally trust the release. Do not bypass organizational device-management restrictions. Screen mirroring alone does not require Accessibility. Some banking and protected apps may refuse remote input; this is expected.

### Step 5 — Mouse and keyboard reference

| Windows input | Android action |
| --- | --- |
| Left click / double click | Tap / double tap |
| Hold left mouse button | Long press |
| Click and drag | Swipe or drag |
| Right click | Back |
| Middle click | Home |
| Mouse wheel | Vertical scroll |
| Shift + mouse wheel | Horizontal scroll |
| Ctrl + mouse wheel | Pinch zoom |
| Keyboard typing | Enter text in the selected field |
| Ctrl + A / C / X / V | Select all / copy / cut / paste |
| Ctrl + Z / Y | Undo / redo |
| F1 | Show controls and help |
| F2 / F3 / F4 | Home / Back / Recent apps (default shortcuts) |
| F5 | Reconnect (default) |
| F11 / Esc | Enter / leave full-screen mode |

Default shortcuts can be customized in Windows PairDeck Settings. Remote control depends on the phone, app and granted permissions.

### Step 6 — Use the Windows toolbar

- **Screenshot:** saves captured images to `Pictures\PairDeck`.
- **Record:** starts or stops local MP4 recording in `Videos\PairDeck`.
- **Quality:** choose the video mode that suits your connection.
- **Rotate view:** rotates the PC view, not the phone itself.
- **Full screen / Always on top:** customize your viewing experience.
- **Sound:** control audio playback on the PC.
- **Settings:** adjust resolution, frame rate, clipboard sharing and shortcuts.
- **Disconnect:** end the current session.

Move the mouse to the right edge in full-screen mode to reveal the toolbar.

### Step 7 — Choose performance settings

| Mode | Target | Recommended for |
| --- | --- | --- |
| Automatic | Adaptive, up to 1080p / 60 FPS | Everyday use |
| Fast | 720p / 60 FPS | Responsive mouse and keyboard |
| Balanced | 1080p / 60 FPS | General viewing and control |
| Best quality | Native resolution / 60 FPS | Fine detail on a strong connection |
| Battery saver | 480p / 30 FPS | Lower bandwidth and longer sessions |

These are configured targets, not guaranteed performance. Actual resolution, FPS and latency depend on the phone, PC, encoder, decoder and wireless conditions.

### Step 8 — Optional display and audio features

- Tap **Pause** on the phone to hide the picture without ending the session; tap **Resume** to continue.
- Tap **Sound: laptop** or **Sound: phone** to switch supported app audio.
- **Watch on laptop - dim** lowers the phone's brightness after the optional system-settings permission is granted.
- **Watch on laptop - full black** requires the optional phone helper (USB/Wireless debugging). Follow the app's helper setup on a trusted network, and do not leave debugging enabled when it is no longer needed. Use the moon button on Windows to restore the display. Pressing the phone's power button may lock it and interrupt mirroring.
- Enable **Share copied text** in Windows Settings for optional clipboard sharing. It is off by default; Android restricts background clipboard access.

To stop, click **Disconnect** on Windows, tap **Stop sharing** on Android, or use the sharing notification.

## Connection methods

| Method | Shared Wi-Fi required? | Internet required? | Notes |
| --- | --- | --- | --- |
| Direct Wi-Fi | No | No | Both devices need compatible Wi-Fi Direct hardware. A direct session may temporarily affect the phone's normal Wi-Fi connection. |
| Shared Wi-Fi | Yes | No | Use a trusted local network where devices can reach each other; avoid guest networks that isolate clients. |
| USB / debugging helper | No for USB | No | Advanced optional connection/control features; authorize only your own trusted computer. |

PairDeck attempts a direct connection first and falls back to a shared network where available.

## Privacy and security

- Local communication; no sign-in, cloud service or account required.
- Pairing uses SRP-6a, and the session uses AES-256-GCM encryption.
- Remembered credentials are stored using Android Keystore and Windows DPAPI.
- Android's screen-sharing approval remains in the user's control; stop sharing whenever needed.
- Use only trusted devices and networks. Avoid sharing payment screens, passwords or personally sensitive material, and review screenshots/recordings before sharing.
- Secure or DRM-protected content may appear black; apps can also block audio capture and remote input. PairDeck does not circumvent these protections.

## Troubleshooting

| Issue | What to try |
| --- | --- |
| QR code does not work | Scan from inside PairDeck on Android, not the regular camera app. Use the 9-digit code if scanning is unavailable. |
| Code expired or rejected | Use the fresh code on the Windows pairing screen; wait if too many attempts have been made. |
| Cannot discover or connect | Enable Wi-Fi on both devices, move closer, verify the correct PC, and check Android's Nearby devices or Location permission. |
| Wi-Fi Direct not ready | Check your Wi-Fi driver and adapter capability; close conflicting Mobile hotspot or wireless-display sessions if safe to do so. |
| Same Wi-Fi but no connection | Ensure device-to-device traffic is allowed. Check firewall/VPN policies and application permissions without disabling security controls. |
| Mouse or keyboard not responding | Verify screen sharing and PairDeck Accessibility control, then click the picture on Windows. Restricted apps may block input. |
| Lag or blurry picture | Select Fast mode, move closer and reduce wireless interference. |
| Black screen in specific apps | Protected apps may intentionally block capture. |
| No audio | Check Android audio permission, Windows volume and the Sound selection. Some apps prohibit audio capture. |
| Connection disconnects | Check Android battery/background restrictions and Wi-Fi signal strength. |
| APK will not update | Verify the source and signing certificate. If uninstalling is needed, note that app data and remembered pairings will be lost. |

To check Windows Wi-Fi Direct support, run this read-only command in Command Prompt:

```cmd
netsh wlan show wirelesscapabilities
```

Check the Wi-Fi Direct GO capability. The Windows diagnostic log is located at `%LOCALAPPDATA%\PairDeck\log.txt`. Review and redact any personal identifiers before attaching logs to a public issue.

## Developer information

### Repository layout

```text
android/      Android Java application
windows/      Windows C# / WPF application (.NET 10)
  Engine/     Video, audio, QR, capture and view math
  Net/        Pairing, connection, security and protocol
  Assets/     App icon and optional scrcpy helper
docs/         Historical user guides, architecture and QA reports
design/       Icon source assets
tests/        Windows and Android-side test programs
build.py      Build script for both applications
```

### Building from source

The build script targets Windows development environments and reads its dependencies from environment variables.

| Variable | Requirement |
| --- | --- |
| `JAVA_HOME` | JDK 17 |
| `BT` | Android build-tools 34 directory |
| `ANDROID_JAR` | Android platform API 36 android.jar |
| `ZXING` | ZXing core JAR |
| `DOTNET_ROOT` | .NET 10 SDK |
| `SIGN_DIR` | Private signing folder containing directcast.jks and password.txt |
| `OUT` | Optional output directory; defaults to out/ |

Clone the repository and run the build scripts after configuring the dependencies:

```powershell
git clone https://github.com/imsanjiiv/PairDeck.git
cd PairDeck
python build.py apk
python build.py exe
# Or build both:
python build.py
```

For a new development signing key, use:

```powershell
keytool -genkeypair -v -keystore directcast.jks -alias pairdeck -keyalg RSA -keysize 2048 -validity 10000
```

Keep the signing key and password file private and backed up; never commit them. Use the same signing key for future Android updates of an existing installation.

The older [installation guide](docs/Installation-and-User-Guide.html), [troubleshooting reference](docs/Troubleshooting-Guide.html), [technical architecture](docs/Technical-Architecture.html) and [QA report](docs/Performance-and-QA-Report.html) remain available for historical reference. Some describe earlier versions; use the v6.13 instructions above for current setup. Complete real-device compatibility and end-to-end performance for v6.13 have not been independently verified.

## Support

If you find a bug, open a [GitHub issue](https://github.com/imsanjiiv/PairDeck/issues) with:

- PairDeck version, Android version and phone model.
- Windows version and connection method.
- A description of the issue, steps to reproduce, and relevant redacted logs or screenshots.

## Third-party software and license

- [scrcpy](https://github.com/Genymobile/scrcpy) — Apache-2.0; bundled as the optional screen-off helper.
- [ZXing](https://github.com/zxing/zxing) — Apache-2.0; QR code generation/scanning dependency.
- See [NOTICE](NOTICE) for third-party attribution.

PairDeck source is publicly available. No reuse license for the PairDeck project itself has been specified; rights remain reserved unless the owner provides a license.

---

<p align="center">PairDeck · Developed by <a href="https://github.com/imsanjiiv">imsanjiiv</a></p>
