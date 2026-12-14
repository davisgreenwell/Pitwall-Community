# Pitwall installer

`build-installer.bat` publishes Pitwall (self-contained, as a folder) and compiles `Pitwall.iss` with Inno Setup 6 into `output\Pitwall-Setup.exe`, the file customers download.

## One-time setup

- .NET 10 SDK and [Inno Setup 6](https://jrsoftware.org/isdl.php). Edit `ISCC` at the top of the script if Inno Setup lives elsewhere.

## What the installer does

- Installs per-user to `%LocalAppData%\Programs\Pitwall` with no UAC prompt; the first dialog offers an all-users install instead.
- Bundles the .NET runtime, so there's nothing else to install.
- Closes a running Pitwall (with permission) instead of failing on "file in use".
- Start Menu shortcut always, desktop shortcut optional, offers to launch Pitwall at the end.
- Pitwall opens directly without a key or agreement prompt. Upgrades remove the old paid agreement from the installation folder.
- Uninstall refuses to start while Pitwall is running (it looks for the mutexes Pitwall holds, `App.RunningMutexName`), and asks for it to be closed first. Unattended, it cancels instead.
- Uninstall asks whether to delete the data in `%LocalAppData%\GreenDelta\Pitwall` (laps, settings, logs), defaulting to **keep**. Silent uninstalls keep it.
- Uninstall preserves any legacy `license.dat` for users who return to an earlier version. This build never uses it.

## Never change

`AppId` in `Pitwall.iss`. Windows uses it to recognise upgrades; a new one installs beside the old version.

## Code signing

Unsigned, Windows SmartScreen warns every customer the first time they run the installer. Once you have a code-signing certificate, supply `SIGN_CERT` and `SIGN_PASS` as environment variables (keep the certificate and password out of git). The script signs both `Pitwall.exe` and the installer.
