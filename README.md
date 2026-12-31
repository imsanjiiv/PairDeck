# PairDeck

Share your Android screen to a Windows PC over Wi-Fi and control the phone from the PC — mouse, keyboard and clipboard. Works over Wi-Fi Direct, the same Wi-Fi network, or a direct link. Pairing is by QR code or a 9-digit code, and every session is end-to-end encrypted.

- **Phone app** (Android) — captures the screen and audio, receives input.
- **Windows app** (.NET 10 / WPF) — shows the phone, sends mouse/keyboard.

## Features

- Screen mirroring with audio, low-latency over Wi-Fi.
- Control the phone from the PC (mouse, keyboard, clipboard) via an Accessibility service.
- Pairing by QR or 9-digit code; fresh keys every session.
- End-to-end encryption: SRP-6a handshake + AES-256-GCM.
- "Watch on laptop": dim the phone backlight, or switch the panel fully off (via a wireless-debugging helper) while the PC keeps showing the screen.
- No accounts, ads, tracking or cloud. Keys are stored with Android Keystore / Windows DPAPI.

## Repository layout

```
android/      Android app (Java, no Gradle — built with aapt2 + javac + d8)
windows/      Windows app (C# / WPF, .NET 10)
  Engine/     video, audio, QR, view math
  Net/        pairing, transport, protocol
  Assets/     app icon + bundled scrcpy (screen-off helper)
docs/         installation and user guide
design/       icon sources (SVG / PNG)
tests/        pc/ (C# checks) and phone/ (Java checks)
build.py      one-file build script for both apps
```

## Building

The build script is driven entirely by environment variables — no paths or secrets are hard-coded.

Requirements:
- JDK 17 — `JAVA_HOME`
- Android build-tools 34 (aapt2, zipalign, d8.jar, apksigner.jar) — `BT`
- `android.jar` for API 36 — `ANDROID_JAR`
- ZXing core jar — `ZXING`
- .NET 10 SDK — `DOTNET_ROOT`
- Your own signing keystore — `SIGN_DIR` (see below)

Then:

```bash
python build.py apk    # builds the Android APK
python build.py exe    # builds the Windows app
python build.py        # both
```

Output goes to `out/` (and `OUT` overrides the location).

### Signing

`build.py` signs the APK with a keystore it reads from `SIGN_DIR` — that folder must contain `directcast.jks` and `password.txt`. **This repository does not include any keystore or password.** Create your own:

```bash
keytool -genkeypair -v -keystore directcast.jks -alias pairdeck -keyalg RSA -keysize 2048 -validity 10000
```

Keep that folder private and backed up — it is never committed.

## Third-party

- [scrcpy](https://github.com/Genymobile/scrcpy) (Apache-2.0) is bundled as `windows/Assets/scrcpy.zip` and used as the optional screen-off helper. See `NOTICE`.
- [ZXing](https://github.com/zxing/zxing) (Apache-2.0) is used for QR generation/scanning (supplied at build time via `ZXING`).

## License

No license is set yet, so all rights are reserved by default. Add a `LICENSE` file if you want others to reuse the code.
