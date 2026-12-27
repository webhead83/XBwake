# XBwake

Wake a sleeping Windows PC by pressing the Xbox button on your controller, through the slim Xbox Wireless Adapter.

With Microsoft's driver, the button did not wake the PC this was made on. XBwake makes the adapter listen while the PC sleeps, and gives it back to Microsoft's driver as soon as the PC wakes, so the controller works in games as usual.

> **This is an early test version.** It has only been tried on one desktop PC. An earlier build slept there for a full night and woke with the button. Please read [What it changes](#what-it-changes-on-your-pc) before installing. It comes with no warranty.

XBwake is not made, approved or supported by Microsoft. "Xbox" is a trademark of Microsoft.

## Will it work on my PC?

You need all of these:

| | |
|---|---|
| **Adapter** | The slim Xbox Wireless Adapter, USB ID `045E:02FE`. The older, larger one is not supported. |
| **Adapter driver** | Microsoft's version 1.0.46.1. Other versions are refused. |
| **Sleep** | S3 sleep. Many laptops and some newer PCs only have Modern Standby (S0), and XBwake can't work on those. |
| **Windows** | 64-bit, on an Intel or AMD processor. Only tested on Windows 11. |

Other USB receivers, Bluetooth and cables are not supported.

To find out, download XBwake as described below and double-click **`Check my PC.cmd`**. It only reads settings and changes nothing.

## Install

1. Open the [releases](../../releases) and download the newest `XBwake-...zip`.
2. Right-click the ZIP, choose **Extract All**, and open the new folder. It doesn't work from inside the ZIP.
3. Plug the adapter in.
4. Double-click **`Install.cmd`**. It checks your PC, says what it will do and asks before it changes anything. Windows then asks for administrator rights.
5. At the end it tells you how to try it.

**If Windows shows a warning:** XBwake has no commercial signature, so Windows may say that the publisher is unknown. The files are plain text, so you can read them before you decide.

There is no ready-made program in the ZIP. The installer builds XBwake on your own PC from the source code, with the compiler that is part of Windows.

### Update

Right-click the tray icon and choose **Check for updates...**. If there is a newer version, XBwake offers to open its download page. Unpack the new ZIP and run its `Install.cmd`. Your settings are kept.

### Version numbers

A version looks like **0.9.0 (build 100)**. You can see yours in the tray icon's menu.

- The **version** says what to expect. Everything below 1.0 is a test version. The last number goes up for fixes, the middle one for new features.
- The **build** goes up by one with every release and never starts again, so the higher build is always the newer one.

What changed is in the [changelog](CHANGELOG.md).

## Use

**Sleep the PC the way you normally do**, for example with Start > Sleep or from the Game Bar. Then:

- **Wait about 90 seconds before you press the Xbox button.** After a normal sleep, XBwake briefly wakes the PC to get the adapter ready and lets it sleep again. The screen may come on for a few seconds.
- Press the Xbox button. The PC wakes, and the controller usually connects 10 to 20 seconds later.

**For a faster start**, turn the controller off (hold the Xbox button) and choose **Sleep now** from the tray icon near the clock, or press **Ctrl+Alt+S**. XBwake then gets the adapter ready first, and the button works as soon as the PC is asleep.

The tray icon is green when XBwake is ready, orange while it is working and grey when its service isn't running. To use only *Sleep now*, untick **Also after normal Windows sleep** in its menu.

## Nano mode

Microsoft's driver turns some controllers away on this adapter, such as the small **Xbox Nano**: its light goes solid, but games never see it. In Nano mode XBwake runs the controller itself.

1. If the installer or the tray icon says it is missing, install the [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases/tag/v1.22.0) driver by Nefarius Software Solutions. It creates the virtual controller that games see. The project ended in 2023, and XBwake doesn't install or remove it. Without a Nano you don't need it.
2. Choose **Nano mode** in the tray icon's menu and then one of these:
   - **Automatic**: Microsoft's driver is used until a Nano is switched on. When all controllers have been off for about 20 seconds, it goes back. After a wake-up, the controller you pressed decides.
   - **Always on**: XBwake runs every controller.
3. Turn the controller on. To pair it, press the small button on the adapter, then hold the controller's pair button.

Good to know:

- Several controllers can be connected at once, up to 8 on the adapter. Most games only see the first 4.
- Games see basic Xbox 360 controllers: vibration works, but the Share button, headset audio and trigger vibration don't. This goes for every controller on the adapter while Nano mode is on.
- The radio link to the controller is not encrypted in this mode.
- The controller switches off after 15 minutes without use.
- Switching a Nano on while another controller is in use interrupts that controller for some seconds, and games then see it as a different one. Switch the Nano on before you start the game.
- Automatic only recognises the Xbox Nano. For other controllers that need this mode, use **Always on**.
- Choose **Off** to go back to Microsoft's driver.

## Known problems

- The button can't wake the PC during the first 90 seconds or so after a normal sleep. While Nano mode is in use, XBwake listens from the start and usually skips the short wake-up; this is new and has only been tried a few times. XBwake asks Windows to wake after 20 seconds, but on the test PC it took about a minute. The cause is unknown.
- If you start using the PC during the short preparation, it may go back to sleep once.
- If another device wakes the PC early, XBwake leaves it on.
- Nano mode is new. It has been tried with one Xbox Nano and one Elite Series 2, also together. Long sessions haven't been tested.
- A Nano sometimes needs about 5 seconds more to connect. Once, after a wake-up, it took over 2 minutes. XBwake now restarts the adapter's USB port when it notices this; whether that helps is not known yet.
- Not tested: other people's Xbox controllers nearby.
- Not tested: a power cut or unplugging the adapter during sleep. XBwake is meant to repair the adapter's driver at the next start.
- A TV may not switch on by itself although the PC is awake.

If the controller doesn't come back, unplug the adapter, wait 5 seconds and plug it back in.

## What it changes on your PC

Installing XBwake needs an administrator and adds:

- **A background service** that starts with Windows and runs with full system rights (SYSTEM). It needs those rights to switch the adapter's driver. Programs run by anyone signed in at the PC can ask it to sleep the PC. It doesn't accept commands over the network.
- **A second driver entry for the adapter.** It contains no driver of its own and uses WinUSB, which is part of Windows. Microsoft's driver stays installed.
- **A trusted certificate.** Windows only accepts signed driver entries. The installer makes a signing key on your PC, uses it once and throws it away. The certificate, "XBwake local driver signing", is added to this PC's trusted root certificates and trusted publishers until you uninstall. Each PC gets its own.
- **Files** in `C:\Program Files\XBwake`, including a backup of Microsoft's adapter driver taken from your PC, shortcuts in the Start menu, and an entry in Windows' list of installed apps.

**XBwake only goes online when you choose *Check for updates...*.** It then reads the public list of releases from GitHub, which sees your internet address as with any website. It sends nothing about your PC, and it never downloads or installs anything by itself.

It doesn't change power settings, the BIOS, Secure Boot, Memory Integrity or test signing. If Smart App Control is on, the installer stops, because Windows would probably block XBwake. Please don't turn that protection off just for this.

## Uninstall

Open **Settings > Apps > Installed apps**, find XBwake and choose **Uninstall**. **XBwake - Uninstall** in the Start menu and `Uninstall.cmd` in the downloaded folder do the same. It removes the service, driver entry, certificate, shortcuts and files. Then unplug the adapter, wait 5 seconds and plug it back in.

If it stops halfway, run it again. As a last resort:

1. Unplug the adapter, wait 5 seconds and plug it back in.
2. In Device Manager, open the entry for the adapter, choose **Update driver > Browse my computer > Let me pick**, and pick the Microsoft one.

## Reporting a problem

Open an [issue](../../issues) and fill in the form. The logs are in `C:\Program Files\XBwake\logs`; the installer's are in the `logs` folder next to `Install.cmd`. The newest `service.log`, `cycle.log` and `play.log` files help most. **Look through them before you post them.** They contain times, device names, and in the installer's log your user and PC name. Please don't post `adapter-address.txt`, `nano-controllers.txt` or anything from the `backup` folder, which holds Microsoft's files.

Please also mention your motherboard or PC model, your Windows version and what `Check my PC.cmd` says. Successes are useful too.

## How it works

1. Before sleep, the service switches the adapter from Microsoft's driver to WinUSB.
2. XBwake loads Microsoft's own firmware into the adapter from the copy that is already on your PC, and takes over the radio address your controller is paired with.
3. It tells the adapter to wake the PC when it hears the controller, and puts the PC to sleep.
4. After waking, the service puts Microsoft's driver back and the controller connects.

After a normal Windows sleep there is no time for this, so XBwake sets a wake timer, does these steps during a short wake and sleeps again.

The code is in [`src`](src). `scripts\build.ps1` builds it without installing anything, and `scripts\release.ps1` tests it and makes the ZIP for a release. When XBwake is installed, `XBwake.exe check` runs its self-tests and `XBwake.exe rehearse` does everything except sleep.

## Licence and credits

GPL-2.0-or-later, see [LICENSE](LICENSE). The radio code is ported from other people's work:

- [xone](https://github.com/dlundqvist/xone), the Linux driver for Xbox controllers and adapters, by Severin von Wnuck-Lipinski and contributors.
- [xbox-nano-wireless-adapter-fix](https://github.com/zfleeman/xbox-nano-wireless-adapter-fix), which brought that code to Windows in Python.

This project contains no Microsoft files. If you contribute or share a copy, please don't add Microsoft's driver or firmware.

XBwake was written with the help of Claude, an AI model by Anthropic.
