<p align="center"><img src="assets/LandMark.png" width="128" alt="LandMark icon"></p>

<h1 align="center">LandMark</h1>
<p align="center"><b>Bookmark your clients. Land at zero every launch.</b><br>A multi-monitor window manager for EVE Online multiboxers, on Windows, macOS and Linux.</p>

<p align="center"><img src="docs/images/main-window.png" width="820" alt="LandMark's main window with a PvP Layout: three monitors, a stack of two characters, and the character list"></p>

LandMark remembers where each of your characters' EVE windows belongs and puts it there every time that character logs in. Save as many layouts as you like (a PvP Layout, a Mining Layout, a Trade Hub Layout) and switch between them with a simple click, a hotkey of its own, or a [Macro Deck 3](https://github.com/Macro-Deck-App/Macro-Deck) plugin button.

## Who it's for

LandMark is built first for multiboxers who spread their clients across **two or more displays**. Each character gets its own spot on a monitor, and stacks let several characters share a spot when you run more clients than you have room for. It doesn't show live thumbnails of your clients. If you play on a single display with many clients, a preview tool such as [EVE-MultiPreview](https://github.com/CJKondur/EVE-MultiPreview) may suit you better.

## What it does

- **Layouts** – Drag characters onto your monitors: corners give quarters, edges give halves, the center gives full screen. Or click **Save Client Positions** to keep where your windows are right now. Each layout is saved and applied with a simple click, or its own hotkey.
- **Placement on login** – When a character logs in, its window moves to its spot in the active layout. Pause it any time from the tray.
- **Stacks** – Put several characters on the same spot and switch between them with the **Cycle Stacked Clients** hotkey, in the order you choose. Everyone's name shows along the top, always in the same place, while you switch or all the time, and says when a client behind changes systems. Stacks side by side on one monitor can cycle together.
- **Nicknames** – Give each character a nickname ("Scout", "Logi") to show in your layouts, in stack tags and alerts, and in the tray, for example while recording without showing character names.
- **Show All / Hide All** – Bring every client to the front or tuck them all away, with per-layout choices for who's included.
- **Client audio** (optional) – Set each client's balance (left ear, both or right) and pitch by the monitor it's on, per character, or per character in each layout, so you can tell by ear which client is taking fire or warping. Mute a character, or make background clients quieter or silent.
- **Combat alerts** (optional) – A colored border lights up around a client when that character is under attack: damage, warp scrams, warp disruption, ECM jams, and energy neutralizers and nosferatu (neuts / nos) each have their own color and edge, so you know which client needs you without switching to it. Each effect has its own times for the client you're in and for the others.
- **Macro Deck 3 and the command line** – Apply layouts, show or hide clients, cycle stacks and more from a [Macro Deck 3](https://github.com/Macro-Deck-App/Macro-Deck) button deck, or from your own shortcuts and scripts with the [command line](#command-line). The [LandMark Macro Deck plugin](https://github.com/JaredC01/LandMark-Macro-Deck-Plugin) is a separate download.

## Screenshots

| | |
|:---:|:---:|
| <img src="docs/images/mining-layout.png" width="400" alt="A Mining Layout"><br>A Mining Layout, sorted by monitor | <img src="docs/images/combat-settings.png" width="400" alt="Combat alert settings"><br>Combat Alerts: colors, edges, times and a color-blindness check |
| <img src="docs/images/client-audio.png" width="400" alt="Client audio settings"><br>Client Audio | <img src="docs/images/hotkeys.png" width="400" alt="Hotkey settings"><br>Hotkeys: Reapply Layout and Cycle Stacked Clients |

<sub>Screenshots use made-up characters and layouts.</sub>

## Windows, macOS and Linux

LandMark looks and works the same on all three, except for the taskbar:

- **Windows:** each monitor has a **Show taskbar / Hide taskbar** button, and each character a **Taskbar** setting (Default, Show or Hide), so a client can sit above the taskbar or cover it.
- **macOS:** there's no Taskbar column and no monitor button, because macOS always keeps windows above the Dock. A **Menu bar and Dock** note under the character list explains it; turn on Dock auto-hide to give windowed clients the full height. EVE's Fixed Window clients always fill their whole display.
- **Linux:** the same as Windows, but called the **panel**: **Show panel / Hide panel** on each monitor and a **Panel** setting for each character.

## EVE's Fullscreen mode

LandMark moves and sizes clients in EVE's **Windowed** and **Fixed Window** modes. **Clients in Fullscreen mode are left where EVE puts them**, on every system, and the character list marks them "not moved".

- **Which display:** EVE opens a Fullscreen client on the display picked in EVE's own display settings, so choose it there.
- **Windows:** EVE's Fullscreen is exclusive: the client minimizes every time you click out of it, and combat alerts can't show on its display while it's in front.
- **Linux:** the client also minimizes when you click out of it, but combat alerts still show over it.
- **macOS:** the client gets its own full-screen Space, and combat alerts still show over it.

For several clients across several displays, use **Fixed Window**: it fills a display, or the part you give it, without these limits.

## Is it allowed?

LandMark only does what you could do by hand with your mouse. It moves, shows and hides windows through the operating system, and it never touches the game: it doesn't read EVE's memory or files, send keystrokes or clicks to a client, or broadcast input. Combat alerts read the combat log text files that EVE writes for you in your Documents folder; nothing from them is sent anywhere. Third-party tools are used at your own risk under the rules of Fenris Creations (EVE Online's developer, formerly CCP Games), and LandMark isn't made or endorsed by Fenris Creations.

## Download

Get the latest release from the [Releases](https://github.com/JaredC01/LandMark/releases) page.

### Windows

**Needs:** Windows 11 (64-bit). Client audio also needs [VB-Cable](https://vb-audio.com/Cable/), a free virtual audio cable (Settings links to it).

Run `LandMark-<version>-setup.exe`. It installs for your account only, with no administrator prompt. The installer isn't code-signed, so Windows may say "Windows protected your PC": choose **More info**, then **Run anyway**.

Prefer no installer? `LandMark-<version>-windows-x64.zip` holds the same LandMark: unzip it anywhere and run `LandMark.exe`. Keep `SoundTouchDLL_x64.dll` beside it (it changes pitch for client audio).

Why VB-Cable: Windows lets LandMark capture each EVE client's sound, but not stop the client playing it on your speakers at the same time, so you'd hear everything twice. LandMark sends EVE's output to VB-Cable, a device nobody listens to, and plays its own mix on your real speakers. Turning client audio off puts EVE back on your normal output.

### macOS

**Needs:** macOS 14 or later on Apple silicon (M1 or newer). Client audio needs macOS 14.2 or later, and no extra software.

Open `LandMark-<version>.dmg` and drag LandMark to Applications. The app isn't notarized by Apple, so the first time:

1. Open LandMark. macOS says it can't verify the app; click **Done** (or **OK**).
2. Open **System Settings › Privacy & Security**, scroll to **Security**, and click **Open Anyway** next to the LandMark message. Enter your password if asked, then click **Open**.
3. LandMark asks for **Accessibility** permission, which macOS requires before one app can move another's windows. Turn LandMark on in **System Settings › Privacy & Security › Accessibility**.
4. The first time you turn on client audio, macOS asks for **System Audio Recording** permission.

After installing a newer version, allow Accessibility again: macOS treats each unsigned build as a new app. If you installed it by hand, remove LandMark from that list first, then add it back.

### Linux

**Needs:**

- **KDE Plasma 6** in a **Wayland** session (Plasma 6's default). Other desktops, such as GNOME, and X11 sessions aren't supported.
- A **64-bit (x86-64)** distribution. Any distribution with Plasma 6 should work; LandMark is tested on CachyOS.
- **EVE through Steam with Proton.**
- Client audio needs no extra software.

**Easy install:** paste this into a terminal. It downloads the newest release and runs its installer:

```
curl -fsSL https://raw.githubusercontent.com/JaredC01/LandMark/main/installer/linux/get.sh | bash
```

**Manual install:** download `LandMark-<version>-linux-x64.tar.gz` from the [Releases](https://github.com/JaredC01/LandMark/releases) page, then:

```
tar xzf LandMark-<version>-linux-x64.tar.gz
cd LandMark-<version>-linux-x64
./install.sh
```

Either way, LandMark installs for your account only, with no sudo. The installer asks whether to add a desktop shortcut, start LandMark when you log in, and start it now, then adds LandMark to your application menu. To update, use **Settings › About** or do the same again; your layouts and settings are kept. To remove LandMark, run `~/.local/share/LandMark/install.sh --uninstall`.

## Updates

LandMark checks for a newer version when it starts and once a day, and never pops up about it: a line appears in its tray menu and window, and **Settings › About** downloads and installs it when you say so. Downloads are signed, and one that isn't signed by LandMark's developer is deleted. Versions before 0.7.0 don't have this yet, so install 0.7.0 by hand once.

The check is the only time LandMark uses the network. It contacts only GitHub (`api.github.com`, `github.com` and its download servers) to read the newest release, and sends nothing about you, your computer or your characters. To turn it off, untick **Check for updates automatically**.

## Quick start

1. Start LandMark. It lives in the system tray (the menu bar on a Mac).
2. Log in to your characters. Each one appears in LandMark's character list.
3. Drag each character onto a monitor, then click **Apply Layout**.
4. From now on, each character lands in its spot when it logs in. Make more layouts with **+ New Layout**.

LandMark recognizes each client by the character name EVE puts in its window title ("EVE - Name") once a character logs in; no EVE setting is needed.

Not sure what something does? Hover over it for a moment and a tooltip explains it.

## Command line

Use these for your own shortcuts, scripts or button decks, with or without Macro Deck 3. If LandMark is running, the command goes to it. If not, LandMark starts in the tray (the menu bar on a Mac, the panel on Linux) and then runs it. A command that fails, such as a misspelled layout name, shows a notification.

| Option | What it does |
|---|---|
| `--apply-layout "Mining Fleet"` | Switches to that layout and applies it. Names aren't case-sensitive. |
| `--reapply` | Reapplies the active layout. |
| `--pause` / `--resume` / `--toggle-pause` | Pauses or resumes auto-placement. |
| `--show-all` / `--hide-all` / `--toggle-clients` | Show All or Hide All (included characters only). Toggle hides when every client is in front; otherwise it shows. |
| `--cycle-stack` | Cycle Stacked Clients, like the hotkey. |
| `--hide-stack` | Hides the stack of the client you're in (or that client alone if it isn't stacked); with no client focused, the stack or client under the mouse pointer. Stacks that cycle together are hidden together. Included characters only. Show All or Reapply brings them back. |

To run one, put the option after LandMark's command:

- **Windows:** `"%LOCALAPPDATA%\Programs\LandMark\LandMark.exe" <option>`
- **macOS:** `/Applications/LandMark.app/Contents/MacOS/LandMark <option>`
- **Linux:** `landmark <option>`, or `~/.local/share/LandMark/LandMark <option>` if `landmark` isn't found

For example, on Windows: `"%LOCALAPPDATA%\Programs\LandMark\LandMark.exe" --apply-layout "Mining Fleet"`

## Build from source

### Windows

You need:

- [Git](https://git-scm.com/download/win) (or download the repository as a ZIP from GitHub's **Code** button)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (Windows **x64** installer under **SDK**)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php), required for the default installer build

Then, in a terminal:

```powershell
git clone https://github.com/JaredC01/LandMark.git
cd LandMark
.\build.bat
```

`build.bat` publishes a standalone `LandMark.exe` (it runs without .NET installed), packs it with SoundTouch's library and license into `LandMark-<version>-windows-x64.zip`, and builds `LandMark-<version>-setup.exe`. Use `build.bat portable` for the zip alone without Inno Setup. The first build downloads packages from nuget.org, so it needs an internet connection.

When it's done, the files are in **`output\windows`** inside the `LandMark` folder.

### macOS (Apple silicon)

You need:

- Xcode Command Line Tools, for Git: `xcode-select --install`
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (macOS **Arm64** installer), or with [Homebrew](https://brew.sh): `brew install --cask dotnet-sdk`

Then, in Terminal:

```bash
git clone https://github.com/JaredC01/LandMark.git
cd LandMark
./LandMark.App/build.sh
```

`build.sh` publishes LandMark for Apple silicon, builds `LandMark.app` with its icon, signs it for your own Mac (an ad-hoc signature, not an Apple certificate), and packs it into `LandMark-<version>.dmg` and `LandMark-<version>.app.zip`. Everything else it uses (`sips`, `iconutil`, `codesign`, `hdiutil`, `ditto`) comes with macOS.

When it's done, the files are in **`output/macos`** inside the `LandMark` folder.

`build.sh` also builds the Linux package (see below), so a release's files all come from the same source.

### Linux

You need:

- Git and `python3`, from your distribution's packages (most distributions already have `python3`)
- The latest .NET 10 SDK, from Microsoft's install script. It needs no sudo and installs to `~/.dotnet`, where `build-linux.sh` finds it. Distribution packages of .NET can lag behind the security updates LandMark's build requires.

Then, in a terminal:

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
git clone https://github.com/JaredC01/LandMark.git
cd LandMark
./LandMark.App/build-linux.sh
```

`build-linux.sh` publishes LandMark as one file (it runs without .NET installed) and packs it with `install.sh` and the menu icons into `LandMark-<version>-linux-x64.tar.gz`, the same package as a release.

When it's done, the package is in **`output/linux`** inside the `LandMark` folder. To install your build:

```bash
tar xzf output/linux/LandMark-*-linux-x64.tar.gz -C /tmp
/tmp/LandMark-*-linux-x64/install.sh
```

### How the code is organized

Windows, macOS and Linux share one C# / [Avalonia](https://avaloniaui.net/) app, with a small layer for each operating system:

- `LandMark.App` and `LandMark.Core`: the app, its windows and its rules, shared by all three systems
- `LandMark.Platform.Windows`, `LandMark.Platform.Mac` and `LandMark.Platform.Linux`: the parts that talk to each operating system

## License

[MIT](LICENSE). Created by JaredC01 with tokens of help from Claude Code.

Client audio's pitch uses [SoundTouch](https://www.surina.net/soundtouch/) by Olli Parviainen, under the [GNU LGPL 2.1](native/soundtouch/COPYING.TXT). It ships as a separate library beside LandMark that you can replace with your own build. Its complete source is in [native/soundtouch](native/soundtouch/README.md) (and attached to every release), with how each file was built.

EVE Online and the EVE logo are the registered trademarks of Fenris Creations ehf. (formerly CCP hf.). All rights are reserved worldwide. LandMark isn't affiliated with or endorsed by Fenris Creations. All other trademarks are the property of their respective owners.
