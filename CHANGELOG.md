# Changelog

The build number goes up with every release and never starts again.

## 0.17.3 (build 115)

- After waking, the controller is back about 5 seconds sooner if no Xbox Nano has been used on the PC. XBwake no longer checks for one first.

## 0.17.2 (build 114)

- Fixed: after signing out with the controller on, XBwake tried to put the lock screen picture away before it was there, so it could stay.

## 0.17.1 (build 113)

- With the lock screen picture hidden, XBwake now puts it away about half a second after the controller connects when the PC starts, instead of two seconds.

## 0.17.0 (build 112)

- When you save Steam as the home app, XBwake offers to switch on Steam's **Guide button focuses Steam**, which the Xbox button needs there. It asks first, keeps a copy of Steam's settings file, and puts the setting back when you choose another home app or uninstall.

## 0.16.0 (build 111)

- With Steam as the home app, **the Xbox button now works for Steam** in full screen mode and no longer opens Game Bar there. With another home app it works as before.
- Fixed: with the lock screen picture hidden, the PIN could not be typed with the controller after a restart. The picture now shows for a moment while the PC starts, and XBwake puts it away when the controller connects.

## 0.15.0 (build 110)

- **Nano mode is now set to Automatic on a new installation**, so an Xbox Nano works without choosing anything, as long as the ViGEmBus driver is installed. Updates keep your choice.
- Fixed: Automatic on a PC without ViGEmBus could interrupt other controllers and end in an error after waking up. It now stays out of the way there.

## 0.14.0 (build 109)

- New in *Settings...*: help for PCs where Windows doesn't offer full screen mode. It says whether Windows is too old or Microsoft hasn't switched the mode on yet, and opens Windows Update. As a last resort it links to an unofficial tool, with a warning.

## 0.13.0 (build 108)

- New in *Settings...*: a link for **automatic sign-in at startup**. It is set up with Autologon, a free tool by Microsoft. XBwake explains the risk, opens the tool or its page, and never sees your password.

## 0.12.0 (build 107)

- New in *Settings...*: **Allow other home apps than XBOX**. On ordinary PCs, Windows' full screen mode only takes the XBOX app. This makes Windows treat the PC as a gaming handheld, which can choose. It needs a restart, and uninstalling undoes it.
- Fixed: when Windows refused a home app, XBwake said nothing. Saving now checks the result and tells you.

## 0.11.1 (build 106)

- Fixed: adding the Steam home app failed with "Access is denied".

## 0.11.0 (build 105)

- Steam's Big Picture can be the home app of Windows' full screen mode. Choose it in *Settings...*. It needs Windows' Developer Mode.

## 0.10.0 (build 104)

- New *Settings...* window in the tray menu: choose the home app of Windows' full screen mode, start in that mode, choose whether Windows asks for a PIN or password after the PC wakes, and hide the lock screen.
- Uninstalling puts those settings back.

## 0.9.0 (build 103)

The first public test version.

- The Xbox button wakes the PC from S3 sleep through the slim Xbox Wireless Adapter.
- Works after a normal Windows sleep, or at once with *Sleep now* (Ctrl+Alt+S).
- Nano mode for controllers Microsoft's driver turns away on the adapter, such as the Xbox Nano. Automatic mode uses it only while a Nano is on.
- Says when the virtual controller driver for Nano mode is missing, and offers to open its download page.
- Checks the PC before it installs, and can be removed from Windows' list of installed apps.
- *Check for updates...* in the tray menu.
