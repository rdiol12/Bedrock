# Bedrock

A Windows toolkit to **back up, restore, copy and deploy** drives, and to **repair and recover** a PC
from its own bootable **WinPE "rescue USB"**, even when its Windows won't boot.

> Bedrock was called **DriveCloner** until December 2026. Nothing you made with it is lost: at its first
> start Bedrock moves the old settings (`HKCU\Software\DriveCloner`, `%LOCALAPPDATA%\DriveCloner`,
> `%ProgramData%\DriveCloner`) to the new name and removes the tasks of the old Scheduled backups page, and it still finds
> what the old name left on drives: `DriveCloner-tools`, `DriveClonerPE.iso` on the boot USB, registry /
> SID / boot backups, the "DriveCloner Rescue" boot-menu entry, saved shares, resume files and vault
> backups. Saved passwords keep working. Rebuild the rescue ISO once to get the new name inside it.

It is a single self-contained `Bedrock.exe` (a .NET Framework 4 WinForms app). The same exe runs
both on a normal Windows desktop and inside the WinPE rescue environment it builds.

---

## How it works (screenshots and videos)

These come from the real rescue USB, booted in a VM by CI. More on
**[docs/how-it-works.md](docs/how-it-works.md)**: every page, step by step.

**The rescue USB:** boots into Bedrock on its own desktop, with a Start menu of every tool.

![Rescue USB tour](docs/media/videos/rescue-usb-tour.gif)

**Back up, capture, restore, copy:** each job is a page of numbered steps, checked before it starts.

![Backup, restore and copy](docs/media/videos/backup-restore-copy.gif)

**Click any drive on Home** to browse and copy its files, format, resize, wipe and more.

![Home and the drive menu](docs/media/videos/home-drive-menu.gif)

**Fix a Windows that won't start**, without starting it: registry, Group Policy, services, quick
fixes and bad updates, all undoable.

![Fix Windows offline](docs/media/videos/fix-windows-offline.gif)

The same videos as MP4: [docs/media/videos/](docs/media/videos/).

---

## Building

You need Windows — the build uses the C# compiler (`csc.exe`) that ships with the .NET Framework 4,
so there is nothing to install.

```cmd
Build.cmd
```

This compiles `Bedrock.cs` plus the helper files (`ImageHiveReader.cs`, `HiveHashExtractor.cs`,
`PasswordCracker.cs`, `ImagingHelpers.cs`) into `Bedrock.exe`, using `app.manifest` and `app.ico`.

The built exe is **not** committed to the repo — it is produced by the build. See
[Releases](#releases) for prebuilt binaries.

---

## Encrypted vault backups

On the **Back up a drive** tab, choose *Exact copy of the drive* and tick **Encrypt with a password, only store what
changed (vault)**. *Save to* becomes a folder (a USB drive, second disk or network share). The backup is made by
[restic](https://restic.net) (BSD-2-Clause, free to redistribute):

- **Encrypted** with AES-256 under your password. Bedrock never stores the password; without it the vault cannot
  be opened by anyone.
- **Compressed** (zstd) and **incremental**: each run reads the whole drive again, but only chunks that changed are
  stored, so many dated versions fit in little space.
- **Restore**: *Restore a backup* tab, Browse..., open the vault folder and pick its `config` file, press Restore,
  type the password and pick a dated version. **Check this backup** reads back and decrypts everything in the vault.

`restic.exe` is looked for next to `Bedrock.exe`; when it is missing Bedrock downloads the latest release for
the PC's processor (amd64 / arm64) from GitHub, checks its SHA-256 and saves it there. The rescue USB builders (in-app
and `build-winpe.cmd`) copy a `restic.exe` that sits next to them into the image, so vaults work offline in WinPE.
For an ARM64 rescue USB, put the arm64 `restic.exe` there.

---

## The rescue USB (WinPE)

The rescue USB is a minimal bootable WinPE that auto-launches Bedrock, so you can back up or
restore a drive on a PC that can't boot its own Windows. It's designed to be dropped onto a
[Ventoy](https://www.ventoy.net) USB drive.

### Building the ISO

Two ways, both producing `BedrockPE.iso`:

- **From the app:** *Build rescue ISO* — answer the prompts (capture this PC's network drivers,
  add Wi-Fi, etc.).
- **From the command line:** run `build-winpe.cmd` as Administrator.

Either way needs the **Windows ADK** and the **Windows PE add-on**; they're downloaded and installed
silently the first time (a couple of GB) and reused afterwards. ~8 GB free is recommended.

Then copy `BedrockPE.iso` onto your Ventoy drive and boot it. It starts to a Windows 11-style desktop
(desktop icons, taskbar, a Start menu with the tools by category, Restart / Shut down) with Bedrock
open on it. **This PC** opens [Explorer++](https://explorerplusplus.com) (free, GPL v3), which
`build-winpe.cmd` downloads; set `NOEXPLORERPP=1` to leave it out. Every CI build also boots the ISO in a
virtual machine and saves screenshots (the `boot-screenshots` artifact).

### Windows-desktop rescue USB (Win10XPE)

The normal ISO above already has Bedrock's own Windows-style desktop. For Microsoft's real Explorer instead
(taskbar, Start menu,
Wi-Fi, sound, browser and your tools, in the spirit of Sergei Strelec's WinPE), build it with
**[Win10XPE](https://win10xpe.sourceforge.io)** and add Bedrock as a plugin. Win10XPE is a free,
long-running PE builder that supports Windows 11; it builds from **your own** Windows ISO, so nothing
unlicensed is shipped.

1. Download Win10XPE and unpack it (e.g. `C:\Win10XPE`). For extra tools also unpack the
   **Win10XPE Addon** pack into it.
2. Run `pe-builder\Win10XPE\install-plugin.cmd "C:\Win10XPE"`. It copies the plugin
   (`Bedrock_XPE.Script`), `Bedrock.exe` and `net-drivers` into `Projects\Win10XPE\Apps\Backup`.
3. Open `Win10XPE.exe`, point **Source** at a mounted Windows 11 ISO.
4. Tick **Apps > Backup > Bedrock** (desktop icon, Start, taskbar pin, opens at startup; it adds
   .NET by itself) and **Components > MS PowerShell** (from the Addon pack; Bedrock needs it).
5. Recommended free plugins from the Addon pack: **Snappy Driver Installer** (driver packs for
   almost any PC), **TestDisk** (lost partitions / PhotoRec), **Notepad++**, **WinDirStat**, **HxD**,
   **Process Explorer**, **BGInfo**. The Addon pack also has plugins for commercial programs; only
   tick those if you own a licence.
6. Press **Build**, then copy the ISO onto your Ventoy USB.

**Tools menu.** At boot, `Bedrock.exe /startmenu` fills Start with category folders (Backup & Restore,
Disk Tools, Passwords & Accounts, Network & Remote, Boot & Recovery, Drivers, Utilities) holding Bedrock's
own features and every free tool it finds. The app has the same list on its **All tools** page (on full
Windows too). Add your own tools by putting them in `extra-tools\<Category>\` or listing them in
`tools-menu.txt` next to `Bedrock.exe` (`Category | Name | program | arguments | hint`).

**Generalize for imaging** (All tools > Backup & Restore) runs Sysprep on a Windows and shuts it down. Boot
the USB again and Bedrock offers to capture it into a `.wim` on a USB stick or network share.

The plain ADK rescue ISO (above) still works and stays the quick option.
### ARM laptops (experimental)

Windows-on-ARM laptops (Snapdragon HP, Lenovo, Surface ...) cannot boot the normal x64 rescue image.
In normal Windows on such a laptop `Bedrock.exe` runs as it is. For the rescue USB, build a
separate ARM64 image from the command line (on any PC, x64 is fine):

```
build-winpe.cmd arm64
```

This produces `BedrockPE-arm64.iso`. **It has not been tested on real ARM hardware yet.**

- **ADK:** needs a recent Windows ADK + WinPE add-on (early 2025 or newer). Older ones lack
  the `WinPE-x64-Support` component (x64 emulation inside ARM64 WinPE); the script warns and builds
  without it.
- **Drivers:** ARM laptops need their maker's **ARM64** drivers for the disk, network and USB ports.
  Put them (unpacked, `.inf`-based) in `drivers-arm64` next to the script, and network drivers in
  `net-drivers-arm64`. The x64 `drivers` / `net-drivers` folders are not used for this image.
- **Booting:** Ventoy's ARM64 support is experimental and does not work with Secure Boot, which
  these laptops ship with enabled. Write the ISO to its own USB stick (e.g. with Rufus) instead.
- **If the app does not start:** run `Build.cmd x64` to make `Bedrock-x64.exe`, keep it next to
  the script and rebuild. The image then also tries that x64-only exe under emulation.
- **Not included yet:** Wi-Fi (use Ethernet or a USB network adapter with an ARM64 driver), and the
  in-app *Build rescue ISO* button, which still makes the x64 image only.

### Wired networking

WinPE needs a driver for the PC's network card before the "internet line" (wired Ethernet) or an
SMB network backup/restore will work. Bedrock handles this in layers:

1. **WinPE's built-in drivers** cover many common Ethernet chipsets, so `wpeinit` often brings the
   line up at boot with nothing extra.
2. **Borrowed drivers** — on boot the app loads the booted machine's own network drivers from an
   installed Windows (including a `Windows.old`) on any attached disk.
3. **The `net-drivers` folder** (see below) — a fallback for machines with no installed Windows to
   borrow from, e.g. a bare-metal restore onto an erased disk.

After loading drivers it verifies the adapter actually got an IP and reports either
`Network ready (wired x.x.x.x)` or exactly what to try next (cable/link light, `net-drivers`,
USB-Ethernet / phone tether).

### Network shares by PC name

The **Network (SMB)...** dialogs (backup, restore) take a PC name as well as an IP:
`\\Ron-pc`, `\\Ron-pc\Backups`, `Ron-pc`, `//Ron-pc/Backups` or `smb://Ron-pc/Backups`. With just the
PC name, *Test connection* signs in and lists that PC's shared folders to pick from. *Find PCs...* lists
the PCs and NAS boxes on the network that share files.

WinPE's own name lookup often can't find home PCs by name (the LLMNR/mDNS lookups a normal Windows
uses aren't there, and home routers' DNS rarely knows PC names). Bedrock looks the name up itself, all at once: Windows' own lookup (DNS), a
NetBIOS broadcast, LLMNR, mDNS (`name.local`), and if none answers, a scan of the local network for
port 445 that asks each server its name over SMB. It then connects by the IP it found. No extra WinPE
packages are needed. Errors such as "System error 67" are shown as a plain sentence (wrong share
name, PC not answering, wrong password) with Windows' own text underneath.

### The `net-drivers` folder

To guarantee wired networking on hardware whose NIC isn't covered above, drop your network card's
driver (its `.inf` tree, any subfolders) into a folder named **`net-drivers`** next to
`Bedrock.exe` / `build-winpe.cmd` **before building the ISO**. Those drivers are:

- **injected into WinPE**, so `wpeinit` brings the line up at boot, and
- **copied into the ISO** for the app to load as a runtime fallback.

(You can export a PC's drivers from the app and point this folder at them.)

### Full driver pack (Snappy Driver Installer Origin)

**Tools → Driver pack** puts [Snappy Driver Installer Origin](https://www.glenn.delahoy.com/snappy-driver-installer-origin/)
(free, GPL) and its driver packs on the USB stick, in `Bedrock-tools\SDIO` — nothing is committed
to git or baked into the ISO, so it works with the app's own ISO and the Win10XPE build alike. Pick
*Network, disk and chipset drivers* (tick LAN, WLAN-WiFi, MassStorage, Chipset, USB, CardReader and
Touchpad in SDIO's update list; a few GB) or *Every driver pack* (tens of GB). Bedrock then reads
the packs once and writes a small hardware-ID index next to them.

At start-up the rescue USB lists the devices that have **no driver**, looks their hardware IDs up in
that index, unpacks only the matching drivers and loads them with `drvload` — disk controllers
(Intel RST/VMD, RAID), network and Wi-Fi cards, chipset, USB and input. Graphics, sound and printer
drivers are never loaded. The restore-to-different-PC step also adds the matching drivers to the
restored Windows.

### Adding Wi-Fi (experimental)

WinPE has **no Wi-Fi support by default** — wired Ethernet or USB tethering is always the reliable
option. Bedrock can *graft* a WLAN stack into the rescue image so the app's **Connect to Wi-Fi**
button can work, but it's hardware-dependent and best-effort.

To add it, choose **Build rescue ISO → Add Wi-Fi support**. For Wi-Fi that loads on *every* PC, the
rescue needs WLAN files matching its own build (Windows 11 24H2); when asked, point it at a
Windows 11 24H2 installation ISO and it extracts the Wi-Fi-capable recovery image (WinRE) once and
reuses it. Supported: open and WPA2-Personal networks. Not supported here: WPA3-only, enterprise
(802.1X), captive portals and hidden SSIDs — use a cable or tether for those.

If a rescue USB was built without Wi-Fi, the app says so plainly instead of failing cryptically.

### Remote access (when the screen doesn't work)

The rescue USB can be reached over the network from another PC: **see and control its screen** and
open **cmd or PowerShell** on it. It starts by itself at boot, so a broken screen or no keyboard
doesn't matter. Real Remote Desktop (RDP) doesn't exist inside WinPE, so it uses two proven free tools:

| What | Tool | Licence |
|------|------|---------|
| Screen | [TightVNC](https://www.tightvnc.com/) 2.8 server (port 5900) | GPL v2 |
| cmd / PowerShell (and file copy over SFTP) | [OpenSSH for Windows](https://github.com/PowerShell/Win32-OpenSSH) (port 22) | BSD-style |

**Turn it on:** in the app, **Boot USB → Remote access...** → tick *Start remote access*, pick a PC
name and a password → **Save**. That downloads TightVNC and OpenSSH from their official sites into a
`remote-tools` folder next to `Bedrock.exe`. Then build the rescue ISO (in the app, or with
`build-winpe.cmd`, which picks up the same folder).

**At boot** (no screen needed) the rescue PC turns the WinPE firewall off, starts both servers, sets
the password for the `administrator` account, and waits to be found. If no network address appears
within ~90 seconds it also loads the bundled `net-drivers`. Its log is `X:\Windows\Temp\Bedrock-remote.log`.

**Connect from another PC** on the same network: open **Boot USB → Remote access...** there. It lists
every rescue PC that answers (name, IP, model) with buttons for **See screen** (TightVNC viewer) and
**Command line** (`ssh administrator@<ip>`; type `powershell` for PowerShell). Any VNC viewer or SSH
client works too, using the IP the list or your router shows.

Notes: the screen password uses only its first 8 characters (a VNC limit), and the password is
stored on the USB stick, so use one just for this. Optional: put SSH public keys in
`remote-tools\authorized_keys` to log in with a key. Use it on a network you trust: VNC itself is not
encrypted (SSH is). Not added to ARM64 images built without x64 emulation.
### Network boot (PXE)

Boot USB > **Network boot (PXE)...** starts other PCs on the same network from the rescue ISO with no USB stick. Pick the ISO (ours or a Win10XPE build), press Start, then pick network/PXE boot in the other PC's boot menu. This PC only answers PCs that ask to network boot (proxyDHCP, like pixiecore and dnsmasq's proxy mode), and the router keeps handing out addresses. The boot itself uses [iPXE](https://ipxe.org)'s Microsoft-signed build and [wimboot](https://ipxe.org/wimboot), downloaded the first time, so it works on UEFI with Secure Boot on and on legacy BIOS. It needs a normal Windows PC as the server, a cable on the PC that boots, and the window kept open.

## New machine SID (without Sysprep)

**Recovery & Accounts > New Machine SID...** gives a cloned Windows its own machine SID while it is not
running (boot the rescue USB). Since the 2025 updates, PCs with the same SID can't sign in to each other.
It works like the old NewSID: the SID is rewritten in the registry (SAM, SECURITY, SYSTEM, SOFTWARE, every
user's hives, keys named after the SID) and in the permissions of every file, so programs, accounts, the
computer name and the domain stay as they are. Not supported by Microsoft. Each user loses saved passwords
(Credential Manager, browser logins, EFS) and the Windows Hello PIN. The registry is copied to
`Bedrock-SidBackup` on that drive first, and the dialog offers **Undo**. A Windows that is hibernated
or was shut down with Fast Startup is refused.

## Restoring single files and folders

On the *Restore a backup* page pick the backup and press **Restore files...**. The backup is opened
read-only with Windows' own tools (DISM mounts a `.wim`; diskpart attaches a `.vhd` or Hyper-V
`.vhdx` through a throw-away child disk, so the backup file never changes). A built-in browser
(folders, ticked files, search by name) then copies what you tick with **robocopy** (backup mode,
timestamps kept). It works the same in the rescue USB, which has no Explorer, and in normal Windows,
where *Open in Explorer* is also offered. Raw `.img` backups open in 7-Zip File Manager when
`7zFM.exe` is in a `7-Zip` folder next to `Bedrock.exe` or in `\Tools\7-Zip` on the USB.

## Recovering deleted files

**Start > Backup & Restore > Recover deleted files** finds files deleted from a drive or USB stick and copies them to
another drive. Pick the drive, press **Scan**, tick the files (filter by Pictures, Documents, Videos, ... or search),
look at the preview, and press **Recover**. The files go into a "Recovered from D: <date>" folder, in their old
folders. The scanned drive is only read: nothing on it changes.

- **NTFS**: every file record in the master file table that is no longer in use, with its folder rebuilt from the
  parent records. Small files (under about 700 bytes) live in the record itself.
- **FAT32 / FAT16 and exFAT** (USB sticks, SD cards): deleted folder entries. On FAT a name that had no long name
  loses its first letter (`_ideo.mp4`); this is how FAT deletes.
- The **Chance** column says whether the file's space was reused since: *Good* (nothing written over it),
  *Partly overwritten* (some of it), *Overwritten*. **Hide overwritten files** is on by default.
- Files still in the drive's **Recycle Bin** are listed too, under their old folder.
- Not covered: files deleted with Shift+Delete long ago on a busy drive, files on an SSD after TRIM has wiped them,
  compressed or EFS-encrypted NTFS files, and a drive that was formatted. PhotoRec (if found) is listed in the Start
  menu for carving files out of a formatted drive.
- Recover to another drive. Saving to the same drive can overwrite the files you are trying to get back, so the
  window warns first.

CI checks it on real Windows: an NTFS, a FAT32 and an exFAT drive get files that are then deleted, and
`Bedrock.exe /undelete-selftest <drive> <expected> <log>` must find each one and get it back byte for byte.

## Capture this PC (a .wim to put on this or other PCs)

Start the PC from the Bedrock boot USB and open **Capture this PC** (left menu, or All tools > Back up). It finds the
Windows installed on the PC's drives by itself and shows its edition, version, PC name and whether it is generalized
(sysprepped). Then:

1. **Choose the Windows** (internal drives first; the running Windows is never listed, its files are in use).
2. **Name the image**: the name is what *Restore a backup* lists in its Edition box; a description is saved with it.
3. **Choose where to save it**: your boot USB (picked first), any other drive, or a network share with
   **Network (SMB)...** (PC name or `\\server\share`, user name and password). Pick a folder in the tree, make one with
   **New folder** (type its name right away), and type the file name.
4. **Options**: faster or smaller compression, and a checksum next to the file so Restore can check it in a second.

The image is tagged with its edition (`/Flags`), so Windows Setup and *Restore a backup* (with its "will it run on this PC?"
check) read it like a Microsoft image. If the file is already there you can add this capture to it as a new image.
A Windows that is not generalized restores best to the same PC or model; **Generalize first...** runs Sysprep on its next
start, and the next boot of the USB offers to capture it.

## Will it run on this PC? (checked before every restore)

Before **Restore** writes anything, Bedrock reads what is in the backup and what this PC has, and shows a
checklist (green = fine, yellow = read this, red = blocked):

- **The backup:** a `.wim`/`.esd` is read from its own XML (edition, Windows version, x64/ARM64, size) without
  mounting; a whole-drive `.img`/`.vhd` from its partition table (GPT/MBR, EFI partition, Linux) and the registry
  inside it (Windows version, CPU type).
- **This PC:** firmware (UEFI or legacy BIOS), Secure Boot, TPM (Win32_Tpm, or the TPM's ACPI device when the rescue
  USB has no TPM driver), CPU and its type (x64 / ARM64, also when the app runs emulated), RAM, SSE4.2/POPCNT, and
  storage/network devices that have no driver.
- **Rules:** Windows 11 (TPM 2.0, UEFI + Secure Boot capable, a CPU on Microsoft's list, 4 GB RAM, 64 GB drive),
  Windows 10 / Server / 7 minimums, 24H2 and Server 2025 need SSE4.2/POPCNT, and the drive must fit the backup.
- **Blocked (red):** wrong CPU type (x64 Windows on an ARM PC or the other way round), drive too small, a layout this
  PC's firmware cannot start (a UEFI/GPT drive on a legacy-BIOS PC, 32-bit Windows on UEFI), 24H2 on a CPU without
  POPCNT. Windows 11's own rules (TPM, Secure Boot, CPU list, RAM) are yellow: Windows runs, unsupported.
- A target drive on USB / SD / a virtual disk file is going into another PC, so this PC's firmware/TPM/CPU are only
  shown, not enforced; the size still is.

**Restore > Check this PC** (and *All tools > Will it run on this PC?*) shows the same list without restoring; with no
backup chosen it checks this PC for Windows 11.

## Restoring to a different PC (driver swap)

A Windows restored or cloned from another PC often stops with **INACCESSIBLE_BOOT_DEVICE** on new
hardware. Tick **"Going into a different PC"** on the *Restore a backup* page (works for `.wim`,
`.vhd` and `.img` restores), or use **Tools → Make Windows bootable on new hardware** for a Windows
that is already on a drive. It uses Windows' own tools, in the rescue USB and in normal Windows:

- **DISM `/Add-Driver`** adds, offline: the model's pack from `DriverPacks\<Manufacturer>\<Model>`,
  a shared `DriverPacks\Common` pack (good place for Intel RST/VMD), the third-party drivers the
  running system loaded for this PC, and any folders you pick.
- **reg.exe** sets Windows' own disk controller drivers (AHCI, NVMe, Intel RST/VMD, RAID, IDE,
  Hyper-V) to start at boot and removes their `StartOverride` — Microsoft's fix for switching a PC
  between IDE/RAID/AHCI. Only drivers whose `.sys` is present are touched.

`DriverPacks` is looked for next to `Bedrock.exe`, next to the image, and in the root of every
drive. *Tools → Save this PC's drivers as a driver pack* fills it from a running PC.

## Repairing Windows startup

**Tools → Repair Windows startup** (best from the rescue USB) finds every Windows on every drive,
checks each disk's EFI or active partition and boot menu, and shows the exact steps before it runs.
It uses Windows' own tools: `chkdsk /f`, `diskpart` (re-format a damaged EFI partition, or re-create
a missing one in free space or 300 MB shrunk off Windows, only after you tick a box), `bcdboot` for
every Windows found (the chosen one becomes the default), `bootsect /nt60 /mbr` on Legacy disks, and
optionally DISM `/RevertPendingActions` and offline `sfc`. The old boot menu is saved first to
`Bedrock-BootBackup` on the Windows drive. The rescue USB build adds the ADK's `bootsect.exe`.

## Registry, Group Policy and services of the installed Windows

From the rescue USB, **Start → Registry & Settings** (or All tools) edits the Windows on the PC's drive while it is
not running. One window, seven pages:

- **Quick fixes**: one switch each for common repairs and settings: detailed startup messages, Fast Startup,
  hibernation, restart after a crash, clearing stuck "pending file operations", UAC, automatic device encryption,
  Remote Desktop (and its firewall rules), the Windows 11 upgrade on unsupported PCs, update restarts and driver
  updates, suggested apps, diagnostic data, OneDrive, file extensions, hidden files and the classic right-click menu.
- **Group Policy**: the Local Group Policy Editor (gpedit) for that Windows, built from its own
  `Windows\PolicyDefinitions` (`.admx` / `.adml`), so it lists exactly what gpedit would, with search, a "set only"
  filter, every option type and Microsoft's help text. Settings are stored the way gpedit stores them
  (`Registry.pol`, `gpt.ini`), so they show in gpedit later, and computer settings also go straight into the
  registry. Works on Windows Home, which has the definitions but no gpedit.
- **Services**: every service and driver with its startup type and publisher; set Automatic / Delayed / Manual /
  Disabled (Boot / System for drivers). Disabling a driver Windows needs asks first.
- **Startup apps**: Run / RunOnce keys and Startup folders of all accounts, enabled and disabled the way Task
  Manager does it, plus a warning for the places malware hides: a changed Winlogon shell or Userinit, and
  "debugger" redirects (the `sethc.exe` / `utilman.exe` trick).
- **Registry editor**: SYSTEM, SOFTWARE, .DEFAULT and every account's NTUSER.DAT and UsrClass.dat; edit, add,
  rename and delete keys and values, an address box that takes `HKLM\SYSTEM\CurrentControlSet\...` paths, and
  `.reg` export / import. Search goes through every hive and lists all keys, value names and text data that match;
  select a result to open it.
- **Network**: the hosts file (entries that block or redirect Microsoft, Windows Update or antivirus sites are
  flagged), the proxy of every account and of Windows services (WinHTTP), and each adapter's fixed address, gateway
  and DNS. Remove one, reset the hosts file, or reset all of it in one step (hosts as Windows comes, no proxy,
  automatic address and DNS), which fixes most "connected, no internet" problems left by malware.
- **Changes**: every change can be undone while the window is open. Before the first change to a hive, the whole
  hive is saved to `Bedrock-RegBackup\<date>` on that Windows drive. A saved copy can be compared with the
  registry now (every key and value added, removed or changed since, by you, Windows or a program) and single
  differences put back, or the whole copy put back.

The hives are loaded with `RegLoadKey` and unloaded when the window closes. CI runs
`Bedrock.exe /offreg-selftest <folder> <log>` against a copy of the build machine's registry, and the VM boot
test opens the window in the rescue USB on a disk with that copy.

## Fix a bad update, and why it crashed

**Start → Boot & Recovery → Fix a bad update** (or "Why did it crash?") looks at the Windows on the PC's drive
while it is not running, and nothing changes until you choose a fix. Four pages:

- **What happened**: the last 30 days in one list: updates and drivers installed, crashes, unexpected shutdowns,
  failed updates, services and drivers that failed at startup, drive errors. Above it, the likely cause and its fix:
  an update left half installed (roll it back), problems that started right after an update or driver was installed
  (remove it), crash dumps that keep naming the same non-Microsoft driver (turn it off), or drive errors.
- **Updates**: installed updates from Component Based Servicing, newest first, named from Windows Update's own log
  where it has the title. Remove one (DISM `/Remove-Package`), roll back unfinished updates
  (`/Cleanup-Image /RevertPendingActions`), clear Windows Update's download folder (renamed, not deleted), and
  pause updates for 5 weeks so a removed update does not come straight back.
- **Drivers**: drivers added after Windows was installed (`Windows\INF\oem*.inf`), with maker, type, version and
  date; remove one (DISM `/Remove-Driver`) and Windows goes back to the driver it had before.
- **Crashes**: every dump in `Windows\Minidump` (and `MEMORY.DMP`): stop code, what it means in plain words, and
  the driver it points to, found like BlueScreenView does from the dump's driver list, bug check parameters and
  stack.

Events are read from the `.evtx` files with their own data, so no message files of that Windows are needed. CI runs
`Bedrock.exe /updatefix-selftest <folder> <log>` on a copy of the build machine (registry, added drivers,
filtered event logs and a kernel triage dump that Windows writes without crashing), and the VM boot test opens the
window in the rescue USB.

---

## Partition manager

Tools > **Partition manager** shows every drive's partitions as a map and a list, and can create, format, resize (shrink / grow), re-letter and delete partitions, erase or initialize a disk, and switch a disk between MBR and GPT. Windows' own `diskpart` does every change, each only after you confirm it (deleting, formatting and erasing ask you to type a word). The disk is read again just before a change and nothing happens if it was swapped. Partitions of the running Windows and the drive Bedrock runs from can't be deleted or formatted. MBR to GPT keeping the files uses `mbr2gpt` (disks with Windows on them only); any other conversion erases the disk, because Windows has no tool that keeps the data.

**From Home:** click a drive (or one partition in its bar) on the Home page for a menu: browse and copy files out (an in-app file browser, since the rescue USB has no Explorer), open in File Explorer, format, change drive letter, resize, set active (MBR), delete, create a partition in free space, back up, copy to another drive, check health, convert MBR/GPT, reset (erase) the disk, or wipe it securely (`clean all` writes zeros over every sector). Every disk change opens the partition manager on that drive with the same confirmations. Locked actions stay in the menu greyed out with the reason: the disk with this PC's running Windows and, in the rescue USB, the stick it started from (it holds `BedrockPE.iso`) are never erased, formatted or deleted.
## RAM test

Boot USB > **RAM test...** puts [MemTest86+](https://memtest.org/) (free, GPL v2) on the Ventoy boot USB as an ISO, after checking it against memtest.org's SHA-256 list. Boot any PC from the USB and pick it from the menu. It works in UEFI and Legacy mode, though you may need to turn Secure Boot off for the test. On a normal Windows the same window starts Windows Memory Diagnostic (`mdsched`) and shows its last result.
## BitLocker drives

*Tools → Unlock BitLocker drives* lists every BitLocker drive (with the **Key ID** to look up the
right recovery key) and unlocks it with its 48-digit recovery key, its password, or its `.BEK` key
file. Nothing gets around the encryption: without one of those the drive stays locked. A drive stays
unlocked until the PC restarts. Before a backup or a drive copy reads a disk with a locked drive on it,
Bedrock offers to unlock it (file-level backups need it; exact copies work either way).

It uses Windows' own BitLocker WMI provider. On the rescue USB that needs the `WinPE-SecureStartup`
package, which *Build rescue ISO* and `build-winpe.cmd` add when the ADK has it.

---
## Virus scan

Tools > **Scan a drive for viruses...** checks a Windows drive while that Windows is not running, so its malware cannot hide or stop the scan. It uses [ClamAV](https://www.clamav.net) (free, GPL; works on the rescue USB) or, on a normal Windows, that PC's own Microsoft Defender. The first time, **Download** fetches ClamAV and its definitions (about 500 MB) into a `Bedrock-tools` folder on the drive you pick: pick the USB stick and the rescue USB finds it too. Nothing is deleted: found files are listed, and only the ones you tick are moved to `\Bedrock-Quarantine` on that drive, with a list of where each came from.

## Backups

### Resume after a failure

Exact-copy backups (`.vhd` / `.img`) and their restores survive a dropped connection:

- **Same run:** if the USB drive or network share holding the image drops out, the job pauses and waits (up to
  30 minutes) for it to come back. Plug it back in or reconnect the network and it carries on from the last point
  that was safely flushed (at most ~30 s of work is redone).
- **Later run:** every ~30 s the copy saves a small resume file next to the image (`<image>.resume`, or
  `<image>.restore-resume` for a restore). Start the same backup (same drive, same file) or the same restore (same
  image, same drive) again and Bedrock offers to continue from there. An unfinished backup is refused by Restore.
- A backup taken from a running Windows (through a snapshot) always starts over, because a new snapshot would not
  match the part saved earlier. "Just the files" backups already skip files copied before. `.wim` backups are made
  by DISM, which cannot continue a half-written file; a failed *add to existing .wim* leaves the earlier images intact.

Works the same in full Windows and in the rescue USB (plain Win32 file I/O, no extra tools).

---

## Command-line backups

`Bedrock.exe /backup` makes the same backup as the **Back up a drive** page, with no window. It works in
Windows and in the rescue USB, so it fits a script, a startup script on the USB, or a task you set up
yourself in Windows Task Scheduler (run it as administrator / SYSTEM).

- **What:** an exact copy of the whole drive (`.vhd`/`.img`, uses a shadow copy, so it works for the
  running Windows) or one partition as `.wim` (`/wim:<letter>`).
- **Where:** a folder on another drive, or a network share that is already connected.
- **How many:** `/keep:N` keeps the newest N backups (`<name> yyyy-MM-dd HHmm.vhd`) and deletes older
  ones, only after the new backup has succeeded.

```cmd
Bedrock.exe /backup /disk:0 /to:E:\Backups /keep:3          exact copy of disk 0
Bedrock.exe /backup /disk:S5GXNF0R123456 /to:E:\Backups /wim:D   partition D: as .wim (disk by serial)
```

Exit codes: 0 OK, 1 failed, 2 bad command, 3 not administrator, 4 another command-line backup
is running, 5 cancelled. From the command line the report is also saved next to the backup. In a
batch file use `start /wait "" Bedrock.exe /backup ...` so the script waits and `%ERRORLEVEL%` is set.

---

## Speed test

Tools > **Speed test...** measures a drive and the processor with proven free tools: Microsoft [DiskSpd](https://github.com/microsoft/diskspd) (the engine behind CrystalDiskMark) for sequential and 4 KB random read/write, and 7-Zip's built-in benchmark for one core and all cores (in MIPS, comparable with 7-Zip's published results). A drive letter is tested with a 1 GB file that is deleted afterwards; a whole disk is tested read-only, so nothing is written to a drive you want to recover data from. Both tools are downloaded the first time into a `Bedrock-tools` folder and work on the rescue USB too.

## Disk health

*Tools → Disk health* shows what a drive reports about itself (SMART): a Good / Caution / Bad verdict,
temperature, hours powered on, SSD life left, and the sector and error counters that predict a dying
drive. Before a drive copy or a backup the same check runs on the drives involved. A failing source
gets a warning and the "keep going past unreadable sectors" option. *Surface scan* reads every sector
(it writes nothing) and lists the unreadable ones.

It uses `smartctl` from [smartmontools](https://www.smartmontools.org) (GPL-2.0). When it is not next to
`Bedrock.exe`, the official 7.5 installer is downloaded once, checked against its SHA-256, and only
`smartctl.exe` + `drivedb.h` are unpacked. The rescue USB builders copy them along with a notice that
says where the source is. Without smartctl, Windows' own storage health is used, with fewer details.

## Managed PCs (fleet)

Enrol a PC into a fleet you run from one **master console**, so you can see its screen (including when it is
booted into the rescue USB / WinPE) and push **deploy-image** / **copy-WIM** jobs to it over the network.

- **Opt-in enrolment.** On the *Back up a drive* page, tick *"Also add this PC to the managed fleet"*. You are
  asked once for the console's address and enrolment token (the console window shows both) — or paste an install
  link instead. Nothing is enrolled silently.
- **Install links.** In the console, **Add PCs** makes a link (`http://<console>:47600/join/<code>`) with the class
  and site new PCs should land in, an expiry (1 hour … never) and an optional PC limit. Opening it on a PC shows a
  short page and a **Bedrock-Join.exe** download: the normal program with the console address and code appended
  after its end. Running it asks the person at the PC to confirm (it lists what the PC gets: visible agent, banner,
  removable), then enrols it — no address or token to type. Admins can script the same thing with
  `Bedrock.exe /join <console address> <code> [/quiet] [/notray]` (for example as an *Install software* push to
  PCs that already run an older agent). Links can be turned off at any time; the token itself is never in the link.
- **The console.** *All tools → Managed PCs (console)* (or `Bedrock.exe /fleet-server`) opens the master
  window: every enrolled PC with live status, **View screen**, **Install software…**, **Deploy image…**,
  **Copy WIM…**, **Jobs…** and remove.
- **The agent is visible on purpose.** It keeps a tray icon **and** shows in Task Manager as a normal
  `Bedrock.exe` process — it is **not** hidden. A red **"This PC's screen is being viewed remotely"** banner
  appears on the PC whenever its screen is open from the console, and it cannot be turned off from the console.
  That visibility is what separates remote help from a RAT; the hidden/tray-only variant was deliberately not
  built.
- **Click a PC to preview it.** Clicking a PC opens a panel on the right with a **live preview of its screen**
  (about one small frame every 1.5 s, 640 px wide), the PC's details and *Full screen view* / *Pause preview* /
  *Jobs*. The PC's tile shows the same picture while it is open. The agent puts its **"being viewed" banner** on
  screen *before* it grabs a frame and checks that it is still up before every frame; if it cannot show the banner
  (no desktop) it sends nothing and the console says why. Only the PC you clicked is previewed, it stops when you
  click away (or by itself after 5 minutes), and frames are kept only in the console's memory. There is no
  always-on wall of screens and nothing hidden.
- **Screen view** reuses the same TightVNC (GPL) tooling as *Remote access*; the agent starts it only while you
  are viewing and stops it after.
- **Who can use the console.** The first Windows account to open a console becomes its **owner**. *Who can use this*
  (owner only) adds other accounts — a teacher, a second admin — with **View only** (see PCs, preview screens),
  **View + deploy** (also install, deploy, boot to PE, wake) or **Full control** (also classes/sites, remove, install
  links), limited to **all PCs** or to chosen **sites and classes**. PCs outside someone's scope don't appear on their
  console at all. This guards a shared console PC; it is not a wall against a local administrator of that PC, who
  can edit `%ProgramData%\Bedrock\fleet-server`.
- **Sites.** Besides a class, each PC can have a **site** (a building or campus). The console groups PCs by site and
  class, has a site picker and a search box, and install links can drop new PCs straight into a site and class.
- **Deploy / copy-WIM.** The console queues a job; the agent applies the image to the chosen disk on that PC
  (`/deploy /image:<path> /disk:<n> [/wim] [/legacy] [/index:<n>]`) and reports the result. After each deploy it
  can drop a Bedrock shortcut on the PC's desktop.
- **Non-disruptive software deployment.** **Install software…** pushes an installer or script to a PC and the agent
  runs it **silently in the background** — no window, no stolen focus, below-normal priority — so whoever is studying
  on the PC is not interrupted. For each job you choose *when it may start*:
  - **Run now** (realtime push);
  - **At a time you pick** (a date/time — e.g. after hours);
  - **Only once the PC has had no keyboard/mouse for N minutes** (idle gating); or
  - **During a maintenance window** (e.g. 02:00–05:00) **and only when the PC is not in use**.

  If a job needs a **reboot**, the reboot is **never done while the PC is in use** — it is held until the same quiet
  moment (idle or the window). Silent switches are filled in automatically by type (`.msi` → `msiexec /qn /norestart`,
  `.msu` → `wusa /quiet /norestart`, `.cab` → DISM, `.ps1`/`.cmd` run hidden; for an `.exe` you type the vendor's quiet
  switch). Exit code **3010** is understood as "installed, reboot needed".
- **By name, by class, in bulk.** The console lists each PC by its **Windows name**. Tag PCs with a **class** (e.g.
  *Lab 2*); they group under it, and a deploy or install can target the **whole class** (or any multi-selection) at once.
- **Remote boot into the rescue PE.** **Boot to PE…** tells the marked PCs' agents to reboot into the Bedrock rescue
  PE over the network, with no one at the machine: the agent stages the PE, pins the PC's identity so it **re-registers
  to the console as the same PC**, sets a one-time boot entry and reboots. In PE you keep viewing it and can push a
  deploy/copy-WIM to it, then it comes back to Windows — all from the console. PCs that are **powered off** can be woken
  with **Wake** (Wake-on-LAN, using the MAC they reported while online); a bare PC that was never enrolled uses
  **Network boot (PXE)** instead.
- **Jobs…** shows a PC's **pending / waiting / running / applied / failed** jobs with the time each was queued,
  started and finished, and lets you cancel one that has not started yet.
- **Light on the PC, quick to answer.** The agent keeps one idle connection open to the console (a *held poll*: the
  console answers the moment it has something for that PC, or after ~25 s), so a preview, screen view or job reaches
  the PC in about a second without frequent check-ins. Against an older console it falls back to ~30-second
  check-ins. It uses CPU/network only while it is actually previewing, running or reporting a job; a gated job waits by sleeping, never by busy-looping, and runs below normal
  priority so the student's foreground work always comes first.
- **Rescue USB.** When a PC with a fleet config boots the rescue USB, the app re-registers to the console so you
  still see it (and its screen) while it is in WinPE.
- **Completely remove.** The tick (or *All tools → This PC: managed fleet*, or the tray menu, or
  `Bedrock.exe /fleet-remove`) takes everything back off: the logon task, the installed files, the desktop
  shortcut, the VNC keys and all settings.

## Releases

Every merge to `main` triggers a GitHub Actions workflow
([`.github/workflows/build.yml`](.github/workflows/build.yml)) that builds `Bedrock.exe` on a
Windows runner and publishes it as a **GitHub Release** tagged `build-<date>-<run#>`, with the exe
attached (and uploaded as a build artifact on every run). The workflow can also be run on demand
from the Actions tab.

Grab the latest build from the repo's **Releases** page.

---

## Incremental backups

On the **Back up a drive** tab, choose *Windows only (.wim)* and tick **Only save what changed since last time**.
The file gets a fixed name (`<drive>-incremental.wim`) so every run finds it: the first run saves everything, each
later run adds a new dated version with DISM `/Append-Image`. WIM stores each file's data once, so a new version only
takes space for files that changed, and every version stays restorable (pick it by date in the *Edition* list on the
Restore tab). DISM ships with both full Windows and WinPE, so this works the same on the rescue USB.

---

## Repository layout

| File | Purpose |
|------|---------|
| `Bedrock.cs` | Main application (UI, backup/restore/clone, WinPE builder, Wi-Fi, drivers). |
| `ImagingHelpers.cs` | Disk imaging / capture / apply helpers. |
| `BackupCli.cs` | The `/backup` command line (no window). |
| `DriverPack.cs`, `DriverPackForm.cs` | Full driver pack: SDIO download, hardware-ID index, load-at-boot, Tools → Driver pack. |
| `Resume.cs` | Resume after failure: reconnect-and-continue file I/O and resume journals for image backups/restores. |
| `ImageHiveReader.cs`, `HiveHashExtractor.cs`, `PasswordCracker.cs` | Offline registry-hive reading and local-account tools. |
| `Build.cmd` | Builds `Bedrock.exe` with the in-box .NET Framework compiler. |
| `build-winpe.cmd` | Builds the WinPE rescue ISO from the command line. |
| `ci/boot-screenshots.py`, `ci/boot-steps.json` | CI boot test: boots the rescue ISO in QEMU, clicks through the app, saves screenshots. |
| `ci/make-docs-media.py`, `docs/` | Turns those screenshots into [docs/how-it-works.md](docs/how-it-works.md)'s pictures and walkthrough videos. |
| `pe-builder/Win10XPE/` | Bedrock plugin + installer for a Win10XPE (real Explorer) rescue USB. |
| `app.manifest`, `app.ico` | Application manifest and icon. |
| `PartitionManager.cs`, `PartitionManagerForm.cs` | Partition manager: disk layout from Storage WMI, changes through diskpart. |
| `MainFormHomeDrives.cs` | Home > click a drive: runs the menu's actions (partition manager, file browser, backup/copy pages, health). |
| `MemTest.cs` | RAM test: MemTest86+ on the boot USB, Windows Memory Diagnostic. |
| `Vault.cs`, `MainFormVault.cs` | Encrypted vault backups/restores through restic. |
| `OfflineRegistry.cs`, `RegFile.cs` | Offline registry: hive loading, journaled writes with undo, hive backups, `.reg` files. |
| `GroupPolicy.cs` | ADMX/ADML reader, `Registry.pol` / `gpt.ini`, policy state and apply (offline gpedit). |
| `OfflineTweaks.cs` | Quick fixes, services and drivers, startup apps for an offline Windows. |
| `OfflineEditorForm.cs`, `OfflineEditorControls.cs`, `OfflineEditorDialogs.cs` | The Registry & policies window. |
| `OfflineNetwork.cs`, `RegCompare.cs`, `OfflineEditorNetwork.cs` | Network page (hosts, proxy, adapters), comparing a saved registry copy with now, search results. |
| `OfflineSelfTest.cs` | `/offreg-selftest`, the end-to-end check CI runs on a real registry copy. |
| `UpdateFix.cs`, `UpdateFixForm.cs` | Fix a bad update: installed updates, added drivers, crash dumps, event logs, fixes. |
| `UpdateFixSelfTest.cs` | `/updatefix-selftest`, the check CI runs on a copy of the build machine. |
| `Undelete.cs`, `UndeleteForm.cs` | Recover deleted files: NTFS / FAT / exFAT readers, Recycle Bin, the window. |
| `UndeleteSelfTest.cs` | `/undelete-selftest`, the check CI runs on NTFS, FAT32 and exFAT drives. |
| `Fleet.cs` | Managed-PC fleet: settings, PC identity, the agent↔console text protocol, TightVNC password helper. |
| `FleetJobs.cs` | Shared job model: deploy/install/command/peboot, the timing policy (now/at-a-time/idle/window), the pure quiet-moment gate, silent-switch and launch-command helpers. |
| `FleetPeBoot.cs` | Remote boot into the rescue PE (stage PE, pin identity, one-time BCD boot entry, reboot) and Wake-on-LAN; pure helpers (magic packet, BCD lines, PE identity file) are self-tested. |
| `FleetServer.cs`, `FleetServerForm.cs` | The master console: HTTP roster/job server and its window (view screen, install software, deploy, copy-WIM, jobs, remove). |
| `FleetConsoleDeploy.cs` | Console UI for non-disruptive deployment: the "Install software" dialog and the per-PC Jobs window. |
| `FleetConsoleLook.cs` | The console's look: PC tiles grouped by site and class (status dot, last check-in, the live preview of the PC that is open), totals chips, the shared dialog frame (header, cards, footer) and the Jobs list. |
| `FleetConsoleUx.cs` | The console's PC panel (live preview + details), *Add PCs* (install links), *Who can use this* (operators) and the join confirmation on the PC. |
| `FleetAccess.cs` | Operators and permissions by site/class, install links, and the join info carried by a downloaded installer. |
| `FleetPreview.cs` | The agent's banner host and preview sender: no frame leaves the PC unless the "being viewed" banner is up. |
| `FleetConsoleSelfTest.cs` | `/fleet-console-selftest [log] [live]`: permissions, install links, sites, and a live console + agent run (join, held polls, previews only with the banner) (CI). |
| `FleetAgent.cs`, `FleetBanner.cs` | The visible, lightweight agent (tray, register, poll, on-demand VNC, silent gated installs, deferred reboot, install/uninstall) and the "being viewed" banner. |
| `FleetCli.cs`, `MainFormFleet.cs` | `/fleet-agent`, `/fleet-server`, `/fleet-remove`, `/join`, `/deploy`; the Backup-page enrol tick and headless deploy. |
| `FleetDeploySelfTest.cs` | `/fleet-deploy-selftest`: checks the quiet-moment gate, deferred reboot, job round trip, silent switches and launch commands (CI). |
