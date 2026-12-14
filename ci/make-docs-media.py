#!/usr/bin/env python3
"""Turn the boot-test VM screenshots into the docs media (docs/media/).

    python3 ci/make-docs-media.py <shots/uefi folder> docs/media

The boot-test job (ci/boot-screenshots.py + ci/boot-steps.json) boots the real rescue ISO in QEMU,
clicks through the app and saves one PNG per step. This script:

  * copies the screenshots the docs use into docs/media/screens/ (fixed, readable names), and
  * builds short walkthrough videos (MP4 + a smaller GIF for the README) in docs/media/videos/:
    each screenshot is held with a caption, then a mouse pointer glides to the spot the test clicked
    and the next screenshot follows - the same clicks the VM really got.

Needs Pillow and ffmpeg. Re-run it after a UI change, with the shots of a fresh boot-test run.
"""
import os
import shutil
import subprocess
import sys
import tempfile

from PIL import Image, ImageDraw, ImageFont

FPS = 15
HOLD = 2.2      # seconds a screen is shown with its caption
GLIDE = 0.7     # seconds the pointer moves to the next click
PRESS = 0.3     # seconds of the click ring

# Screenshots for docs/how-it-works.md: boot-test shot name -> docs name.
SCREENS = {
    "01-desktop-with-app": "01-rescue-desktop.png",
    "03-start-menu": "02-start-menu.png",
    "05-start-search": "03-start-search.png",
    "06-this-pc": "04-this-pc-files.png",
    "07-app-from-taskbar": "05-home.png",
    "home-partition-menu": "06-home-partition-menu.png",
    "home-disk-menu": "07-home-disk-menu.png",
    "home-browse-files": "08-browse-and-copy-files.png",
    "08-app-all-tools": "09-all-tools.png",
    "09-task-backup": "10-backup.png",
    "33-task-backup-log": "11-backup-with-log.png",
    "10-task-capture": "12-capture-this-pc.png",
    "11-task-restore": "13-restore.png",
    "39-pccheck": "14-will-it-run-on-this-pc.png",
    "12-task-copy": "15-copy-drive.png",
    "34-task-backup-log-light": "16-light-theme.png",
    "15-regpol-group-policy": "17-group-policy.png",
    "16-regpol-quick-fixes": "18-quick-fixes.png",
    "18-regpol-changes": "19-changes-undo.png",
    "20-regpol-services": "20-services.png",
    "22-regpol-registry": "21-registry-editor.png",
    "25-fix-what-happened": "22-fix-bad-update.png",
    "28-fix-crashes": "23-crash-culprit.png",
    "31-undelete-scanned": "24-recover-deleted-files.png",
    "32-undelete-preview": "25-recover-preview.png",
    "13-power-menu": "26-power-menu.png",
}

# Walkthroughs: (shot, caption, how we got here). "how" is a click [x, y] (pointer glides there
# on the previous screen), "type:<text>" (typed), "key:<name>" or None (first screen).
WALKS = {
    "rescue-usb-tour": [
        ("01-desktop-with-app", "The rescue USB boots straight into DriveCloner on its own desktop", None),
        ("02-desktop", "Minimise it: desktop icons, taskbar and clock, like normal Windows", [590, 776]),
        ("03-start-menu", "Start menu: every tool on the USB, by category", [542, 776]),
        ("04-start-disk-tools", "Pick a category to narrow the list", [344, 262]),
        ("05-start-search", "Or just type to search (here: \"pass\" for password tools)", "type:pass"),
        ("06-this-pc", "\"This PC\" opens a real file manager for the PC's drives", [46, 140]),
        ("07-app-from-taskbar", "Back to DriveCloner from the taskbar", [590, 776]),
        ("08-app-all-tools", "All tools: backup, restore, repair, passwords, network and more", [214, 145]),
    ],
    "backup-restore-copy": [
        ("07-app-from-taskbar", "Home: your drives, the network, and the four main jobs", None),
        ("09-task-backup", "Back up a drive: pick the drive, what to save, and where (3 steps)", [233, 185]),
        ("33-task-backup-log", "Every step is written to the log: open it any time", [743, 720]),
        ("10-task-capture", "Capture this PC: the installed Windows to one .wim file", [236, 225]),
        ("11-task-restore", "Restore a backup: choose the backup and the drive to put it on", [238, 305]),
        ("39-pccheck", "Before a restore: \"will it run on this PC?\" (firmware, TPM, CPU, size, drivers)", "type:run on this"),
        ("12-task-copy", "Copy drive to drive: sector by sector, straight across", [243, 345]),
    ],
    "home-drive-menu": [
        ("07-app-from-taskbar", "Home lists every drive and its partitions", None),
        ("home-partition-menu", "Click a partition: browse files, format, letter, resize, delete...", [480, 302]),
        ("home-disk-menu", "Click a drive: back it up, copy it, check health, convert, wipe...", [420, 227]),
        ("home-browse-files", "Browse and copy files off any drive, even when Windows won't start", "key:Enter"),
    ],
    "fix-windows-offline": [
        ("14-regpol-start-search", "Fix the installed Windows without starting it: search \"group policy\"", None),
        ("15-regpol-group-policy", "Group Policy of the Windows on the disk, edited offline", "key:Enter"),
        ("16-regpol-quick-fixes", "Quick fixes: one switch each for the usual problems", [120, 132]),
        ("17-regpol-quick-fix-toggled", "Turn one on...", [1202, 249]),
        ("18-regpol-changes", "...and every change is listed, with the saved copy of the registry", [120, 372]),
        ("19-regpol-undone", "Undo all changes in one click", [869, 66]),
        ("20-regpol-services", "Services: switch off the one that stops Windows from starting", [120, 212]),
        ("22-regpol-registry", "Full registry editor for the offline Windows", [120, 292]),
        ("25-fix-what-happened", "Fix a bad update: what changed just before the problems began", "type:bad update"),
        ("26-fix-updates", "Remove an update...", [120, 172]),
        ("27-fix-drivers", "...or a driver...", [120, 212]),
        ("28-fix-crashes", "...and see which driver the crash dumps blame", [120, 252]),
    ],
    "recover-deleted-files": [
        ("30-undelete-open", "Recover deleted files: pick the drive", None),
        ("31-undelete-scanned", "Scan finds deleted files (NTFS, FAT, exFAT) and rates how recoverable", [1201, 63]),
        ("32-undelete-preview", "Preview a file before you recover it", [420, 205]),
    ],
}

FONT_PATHS = [
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
    "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
]


SHOT = {}   # shot name without its "NN-" step number -> file


def load_shots(folder):
    import re
    for fn in sorted(os.listdir(folder)):
        if fn.endswith(".png"):
            SHOT[re.sub(r"^\d+-", "", fn[:-4])] = os.path.join(folder, fn)


def shot_path(name):
    import re
    return SHOT.get(re.sub(r"^\d+-", "", name))


def font(size):
    for p in FONT_PATHS:
        if os.path.exists(p):
            return ImageFont.truetype(p, size)
    return ImageFont.load_default()


def caption(img, text, n, total):
    """The screenshot with a caption strip added under it (nothing of the screen is covered)."""
    img = img.convert("RGB")
    w, h = img.size
    out = Image.new("RGB", (w, h + 56), (16, 20, 28))
    out.paste(img, (0, 0))
    d = ImageDraw.Draw(out)
    f = font(22)
    num = f"{n}/{total}"
    d.text((24, h + 15), num, font=f, fill=(255, 200, 40))
    d.text((24 + d.textlength(num, font=f) + 16, h + 15), text, font=f, fill=(255, 255, 255))
    return out


def pointer(img, x, y, ring=0.0):
    d = ImageDraw.Draw(img, "RGBA")
    if ring > 0:
        r = 8 + 22 * ring
        a = int(220 * (1 - ring))
        d.ellipse([x - r, y - r, x + r, y + r], outline=(255, 200, 40, a), width=4)
    pts = [(0, 0), (0, 24), (6, 18), (10, 28), (14, 26), (10, 17), (18, 17)]
    d.polygon([(x + px + 1, y + py + 2) for px, py in pts], fill=(0, 0, 0, 90))
    d.polygon([(x + px, y + py) for px, py in pts], fill=(255, 255, 255), outline=(0, 0, 0))


def frames_for(walk, shots):
    out = []
    total = len(walk)
    pos = None
    for i, (shot, text, how) in enumerate(walk):
        img = caption(Image.open(shot_path(shot)), text, i + 1, total)
        nxt = walk[i + 1][2] if i + 1 < total else None
        # The VM screenshot already shows the real mouse pointer where the last click was,
        # so ours is only drawn while it moves to the next click.
        out += [img] * int(HOLD * FPS)
        if isinstance(nxt, list):
            start = pos or (img.size[0] * 0.5, img.size[1] * 0.45)
            n = int(GLIDE * FPS)
            for k in range(1, n + 1):
                t = k / n
                t = t * t * (3 - 2 * t)
                f = img.copy()
                pointer(f, start[0] + (nxt[0] - start[0]) * t, start[1] + (nxt[1] - start[1]) * t)
                out.append(f)
            for k in range(int(PRESS * FPS)):
                f = img.copy()
                pointer(f, nxt[0], nxt[1], ring=(k + 1) / (PRESS * FPS))
                out.append(f)
            pos = tuple(nxt)
        elif isinstance(nxt, str):
            kind, _, what = nxt.partition(":")
            f = img.copy()
            d = ImageDraw.Draw(f, "RGBA")
            lab = ("Typing  " if kind == "type" else "Key  ") + what
            fo = font(26)
            tw = d.textlength(lab, font=fo)
            d.rounded_rectangle([40, 40, 40 + tw + 36, 96], radius=12, fill=(255, 200, 40, 235))
            d.text((58, 52), lab, font=fo, fill=(20, 20, 20))
            out += [f] * int(0.9 * FPS)
    out += [out[-1]] * int(1.0 * FPS)
    return out


def encode(frames, mp4, gif, gif_width=960, gif_fps=8):
    tmp = tempfile.mkdtemp()
    try:
        for i, f in enumerate(frames):
            f.save(os.path.join(tmp, f"f{i:05d}.png"), compress_level=1)
        src = ["-framerate", str(FPS), "-i", os.path.join(tmp, "f%05d.png")]
        subprocess.check_call(["ffmpeg", "-loglevel", "error", "-y", *src, "-c:v", "libx264",
                               "-pix_fmt", "yuv420p", "-crf", "30", "-preset", "slow",
                               "-movflags", "+faststart", "-tune", "stillimage", mp4])
        vf = (f"fps={gif_fps},scale={gif_width}:-1:flags=lanczos,split[a][b];"
              "[a]palettegen=max_colors=128:stats_mode=diff[p];[b][p]paletteuse=dither=none:diff_mode=rectangle")
        subprocess.check_call(["ffmpeg", "-loglevel", "error", "-y", *src, "-vf", vf, gif])
    finally:
        shutil.rmtree(tmp)


def main():
    shots, out = sys.argv[1], sys.argv[2]
    only = sys.argv[3:]
    load_shots(shots)
    os.makedirs(os.path.join(out, "screens"), exist_ok=True)
    os.makedirs(os.path.join(out, "videos"), exist_ok=True)
    for src, dst in SCREENS.items():
        p = shot_path(src)
        if p:
            shutil.copyfile(p, os.path.join(out, "screens", dst))
        else:
            print("missing screenshot:", src)
    for name, walk in WALKS.items():
        if only and name not in only:
            continue
        if not all(shot_path(s) for s, _, _ in walk):
            print("skipping video (missing screenshots):", name)
            continue
        encode(frames_for(walk, shots), os.path.join(out, "videos", name + ".mp4"),
               os.path.join(out, "videos", name + ".gif"))
        print("made", name)


if __name__ == "__main__":
    main()
