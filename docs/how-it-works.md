# How DriveCloner works

Every picture and video on this page is the **real rescue USB**, booted in a virtual machine by the
`boot-test` CI job: the ISO built from this repository starts in QEMU, the test clicks through the app
(see [`ci/boot-steps.json`](../ci/boot-steps.json)) and saves a screenshot after each click. The videos
replay those same clicks, with the pointer moving to each spot the test clicked.

The VM has a 2 GB test disk with a Windows on it (Disk 1, `C:`) and an empty 64 GB disk (Disk 0), so
that is what the app shows. On the Windows desktop (not the rescue USB) the app looks the same, minus
the rescue desktop around it.

> The videos are also in the repo as MP4 (smaller, sharper): [`docs/media/videos/`](media/videos/).
> To refresh everything after a UI change, run
> `python3 ci/make-docs-media.py <shots/uefi from a boot-test run> docs/media`.

## Contents

1. [The rescue USB desktop](#1-the-rescue-usb-desktop)
2. [Home and the drive menu](#2-home-and-the-drive-menu)
3. [Back up, capture, restore, copy](#3-back-up-capture-restore-copy)
4. [Fix a Windows that won't start (offline)](#4-fix-a-windows-that-wont-start-offline)
5. [Recover deleted files](#5-recover-deleted-files)
6. [More screens](#6-more-screens)

---

## 1. The rescue USB desktop

Boot the PC from the rescue USB (on its own or from a Ventoy stick). It comes up in under a minute on
a small desktop of its own, with DriveCloner already open: desktop icons, a taskbar with a clock and
network icon, and a Start menu that holds every tool on the USB.

![Rescue USB tour](media/videos/rescue-usb-tour.gif)

| | |
|---|---|
| ![Rescue desktop](media/screens/01-rescue-desktop.png) | ![Start menu](media/screens/02-start-menu.png) |
| **Boots straight into DriveCloner.** | **Start menu:** tools by category: backup and restore, disk tools, passwords and accounts, network, repair, registry, drivers, utilities. |
| ![Start search](media/screens/03-start-search.png) | ![This PC](media/screens/04-this-pc-files.png) |
| **Type to search** any tool. | **This PC** opens a real file manager (Explorer++) to copy files by hand. |

The power button in the Start menu restarts or shuts down the PC:

![Power menu](media/screens/26-power-menu.png)

## 2. Home and the drive menu

Home shows the four main jobs (Back up, Restore, Copy drive, Boot USB), every drive with its
partitions drawn to scale, and the network status.

**Click a drive or a partition for options.** A partition offers browse and copy files, format, change
the letter, resize, set active, delete. A drive offers back up, copy, check health, open in the
partition manager, convert MBR/GPT, reset and secure wipe. The drive holding the rescue USB is
protected, and every change asks first.

![Home and the drive menu](media/videos/home-drive-menu.gif)

| | |
|---|---|
| ![Home](media/screens/05-home.png) | ![Partition menu](media/screens/06-home-partition-menu.png) |
| **Home** | **Click a partition** |
| ![Disk menu](media/screens/07-home-disk-menu.png) | ![Browse and copy files](media/screens/08-browse-and-copy-files.png) |
| **Click a drive** | **Browse and copy files** off any drive: tick files and folders, press *Copy selected...*, pick where they go. |

**All tools** lists everything the app can do, with a search box:

![All tools](media/screens/09-all-tools.png)

## 3. Back up, capture, restore, copy

Each job is one page of numbered steps. A step gets a tick when it's done, warnings show in orange
under the step, and the button at the bottom starts the job. The log (bottom bar, *Show details*)
shows what is happening, line by line.

![Backup, restore and copy](media/videos/backup-restore-copy.gif)

| | |
|---|---|
| ![Back up](media/screens/10-backup.png) | ![Back up with the log open](media/screens/11-backup-with-log.png) |
| **Back up a drive:** pick the drive, choose an exact copy (`.vhd`), one partition as a Windows image (`.wim`) or just the files, optionally encrypted (vault), then where to save it (USB, another drive, a network share). | **Show details** opens the log. |
| ![Capture this PC](media/screens/12-capture-this-pc.png) | ![Restore](media/screens/13-restore.png) |
| **Capture this PC:** the installed Windows into one `.wim` you can put on this or other PCs. | **Restore a backup:** choose the backup, then the drive to put it on. |
| ![Will it run on this PC](media/screens/14-will-it-run-on-this-pc.png) | ![Copy drive](media/screens/15-copy-drive.png) |
| **Will it run on this PC?** Checked before every restore: firmware (UEFI/BIOS), TPM, CPU, 32/64-bit/ARM, disk size, drivers. | **Copy drive to drive:** sector by sector, straight across, e.g. to move to a bigger SSD. |

Light theme (button at the bottom left, *Switch to light*):

![Light theme](media/screens/16-light-theme.png)

## 4. Fix a Windows that won't start (offline)

From the rescue USB you can change the **installed** Windows on the disk without starting it: its
registry, Group Policy, services and startup apps, plus one-click fixes. Every change is backed up
first and listed under *Changes*, where you can undo it.

**Fix a bad update** shows what changed just before the problems began (updates, drivers), removes an
update or driver, rolls back a pending update, and reads the crash dumps to name the driver that
crashed Windows.

![Fix Windows offline](media/videos/fix-windows-offline.gif)

| | |
|---|---|
| ![Group Policy](media/screens/17-group-policy.png) | ![Quick fixes](media/screens/18-quick-fixes.png) |
| **Group Policy** of the offline Windows. | **Quick fixes:** one switch each for the usual problems. |
| ![Changes](media/screens/19-changes-undo.png) | ![Services](media/screens/20-services.png) |
| **Changes:** every edit, with *Undo*. | **Services:** turn off the one that blocks startup. |
| ![Registry editor](media/screens/21-registry-editor.png) | ![Fix a bad update](media/screens/22-fix-bad-update.png) |
| **Registry editor** for the offline Windows. | **Fix a bad update:** what happened, newest first. |

![Crash culprit](media/screens/23-crash-culprit.png)

## 5. Recover deleted files

Scan a drive (NTFS, FAT32 or exFAT) for deleted files, see how likely each one is to come back,
preview it, and copy it to another drive.

![Recover deleted files](media/videos/recover-deleted-files.gif)

| | |
|---|---|
| ![Scan](media/screens/24-recover-deleted-files.png) | ![Preview](media/screens/25-recover-preview.png) |
| **Scan** finds deleted files by type. | **Preview** before recovering. |

## 6. More screens

The [README](../README.md) describes the rest: scheduled and incremental backups, encrypted vaults,
the partition manager, disk health, BitLocker unlock, boot repair, RAM test, virus scan, speed test,
network boot (PXE), the driver pack, remote access, password reset and the SID changer. All of them
are in **All tools** and the Start menu.
