# Additive customization

Everything in this folder is compiled automatically by the SDK-style project. No
official FufuLauncher source file, project file, XAML file, or resource file needs
to be edited.

The extension performs three tasks at runtime:

1. Hides the original floating notification center and injects a persistent card
   above the home-page content, limited to the left half of the page.
2. Adds a button that checks in the active mainland-China miHoYo account for
   Genshin Impact and Zenless Zone Zero, and a separately linked Skland account
   for Arknights: Endfield. Either provider can run independently of the other.
   The miHoYo workflow reuses upstream's game check-in service, including its
   login-expiry detection and regional cookie renewal.
3. Attempts check-in on the first home-page visit of the day. Endfield tracks
   successful runs separately using the Asia/Shanghai calendar date, so a failed
   run can be retried on the next launch.

Use **签到设置 → 终末地登录** to sign in with a mainland-China Hypergryph
passport and an SMS code. The launcher saves only a Windows-user-encrypted
Skland session locally. It does not save the phone number or SMS code. If the
session is rejected during the initial role lookup, the launcher attempts a
single renewal. Sign in again if Skland rejects the renewal. Complete any additional verification through
the official Skland app; the launcher does not attempt to bypass verification.
The Skland service calls are not a published integration contract; if they
change, use the official Skland sign-in tool.

`Update-AdditiveCustom.ps1` merges `upstream/master`, builds the app and native
launcher components, recreates the desktop shortcut, pushes `additive-custom` to
the fork, and optionally starts the app.
