using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Bedrock
{
    // Remote boot into the Bedrock rescue PE, driven from the console with no one at the machine. The console pushes a
    // "peboot" job to a PC that is in running Windows; the agent stages the PE boot files locally, drops a fleet.ini
    // carrying THIS PC's identity so the PE re-registers to the same console (keeping it viewable and deployable from
    // afar), sets a one-time boot entry and reboots into the PE. For PCs that are powered off there is no agent to ask,
    // so the console can send a Wake-on-LAN packet (full-bare-metal network boot is the separate PXE / Network boot
    // feature). Nothing here is hidden: it is the same visible agent, and screen view keeps its on-screen banner.
    //
    // The pure parts here (the Wake-on-LAN packet, the BCD command lines, the PE identity file, the PE config-drop
    // location) are unit-tested. The staging itself (copying boot files, bcdedit, the reboot) needs real Windows and is
    // not hardware-tested in CI - it is written plainly and logs each step, and fails loudly rather than half-booting.
    internal static class FleetPeBoot
    {
        // Where the remote-boot payload is staged on the target, on the system drive so the firmware can reach it at
        // boot. The PE, once up, looks here (on every fixed drive) for its fleet.ini - see FleetAgent config lookup.
        public const string StageDirName = "pe";          // under <SystemDrive>\Bedrock\pe
        public const string IniName = "fleet.ini";
        public const string BootWim = "boot.wim";
        public const string BootSdi = "boot.sdi";

        // The fleet.ini written into the PE payload: the PE agent reads it and registers under THIS PC's identity, so
        // the console sees the same PC across Windows -> PE -> Windows. Tray off, no desktop icon (it is the rescue PE).
        public static string PeIni(FleetSettings s)
        {
            return "; Bedrock managed-PC (fleet) settings, staged for a remote rescue-PE boot. Identity is pinned so the\r\n" +
                   "; PE registers to the console as the same PC. The agent is visible; screen view shows a banner.\r\n" +
                   "enabled=1\r\n" +
                   "server=" + (s.ServerUrl ?? "") + "\r\n" +
                   "token=" + (s.Token ?? "") + "\r\n" +
                   "id=" + (s.PcId ?? "") + "\r\n" +
                   "name=" + (s.PcName ?? "") + "\r\n" +
                   "dropicon=0\r\n" +
                   "tray=0\r\n" +
                   "vncpw64=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(s.VncPassword ?? "")) + "\r\n";
        }

        // The Wake-on-LAN "magic packet" for a MAC address: 6 bytes of 0xFF then the 6-byte MAC repeated 16 times
        // (102 bytes). Accepts "AA-BB-CC-DD-EE-FF", "AA:BB:...", "AABBCCDDEEFF" or with spaces. Returns null if the MAC
        // is not 6 bytes.
        public static byte[] WolPacket(string mac)
        {
            byte[] m = ParseMac(mac);
            if (m == null) return null;
            byte[] p = new byte[6 + 16 * 6];
            for (int i = 0; i < 6; i++) p[i] = 0xFF;
            for (int r = 0; r < 16; r++) Array.Copy(m, 0, p, 6 + r * 6, 6);
            return p;
        }

        public static byte[] ParseMac(string mac)
        {
            if (string.IsNullOrEmpty(mac)) return null;
            string hex = mac.Replace("-", "").Replace(":", "").Replace(" ", "").Replace(".", "");
            if (hex.Length != 12) return null;
            byte[] m = new byte[6];
            for (int i = 0; i < 6; i++)
            {
                int b;
                if (!int.TryParse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return null;
                m[i] = (byte)b;
            }
            return m;
        }

        // The bcdedit command lines (arguments only, the exe is bcdedit.exe) that register a one-time boot into a
        // ramdisk WinPE staged at <drive>\<peDir>\boot.wim. {ramdiskoptions} is bcdedit's well-known alias; {guid} is the
        // loader entry bcdedit hands back from the /create. uefi picks winload.efi vs winload.exe. Pure, so it is tested.
        public static string[] RamdiskSetup(string drive, string peDir)
        {
            string letter = drive.TrimEnd('\\', ':');   // "C"
            string sdi = "\\" + peDir.Trim('\\') + "\\" + BootSdi;
            return new string[]
            {
                "/create {ramdiskoptions} /d \"Bedrock PE ramdisk\"",
                "/set {ramdiskoptions} ramdisksdidevice partition=" + letter + ":",
                "/set {ramdiskoptions} ramdisksdipath " + sdi
            };
        }

        public static string[] LoaderSetup(string guid, string drive, string peDir, bool uefi)
        {
            string letter = drive.TrimEnd('\\', ':');
            string wim = "ramdisk=[" + letter + ":]\\" + peDir.Trim('\\') + "\\" + BootWim + ",{ramdiskoptions}";
            string winload = uefi ? "\\windows\\system32\\boot\\winload.efi" : "\\windows\\system32\\boot\\winload.exe";
            return new string[]
            {
                "/set " + guid + " device " + wim,
                "/set " + guid + " osdevice " + wim,
                "/set " + guid + " path " + winload,
                "/set " + guid + " systemroot \\windows",
                "/set " + guid + " detecthal yes",
                "/set " + guid + " winpe yes",
                "/bootsequence " + guid     // one-time: the firmware boots this next, then reverts to normal Windows
            };
        }

        // ------------------------------------------------------------------ agent side (hardware-untested) ----

        public static string StageDir()
        {
            string sysDrive = Environment.GetEnvironmentVariable("SystemDrive");
            if (string.IsNullOrEmpty(sysDrive)) sysDrive = Path.GetPathRoot(Environment.SystemDirectory).TrimEnd('\\');
            return Path.Combine(Path.Combine(sysDrive + "\\", "Bedrock"), StageDirName);
        }

        [DllImport("kernel32.dll")] private static extern bool GetFirmwareType(out uint firmwareType);
        public static bool IsUefi()
        {
            try { uint t; return GetFirmwareType(out t) && t == 2; }   // 1 = BIOS, 2 = UEFI
            catch (Exception) { return true; }                          // default to UEFI (the common case today)
        }

        // Stages the PE from "source" (a folder, or a mounted/extracted Bedrock rescue ISO, that holds boot.wim and
        // boot.sdi), pins this PC's identity into it, registers the one-time boot and reboots. Returns true if the boot
        // was set and the reboot was issued. Best-effort and logged; needs admin and real Windows.
        public static bool StageAndReboot(FleetSettings s, string source, Action<string> log)
        {
            try
            {
                string stage = StageDir();
                Directory.CreateDirectory(stage);

                string wimSrc = FindFile(source, BootWim, log);
                string sdiSrc = FindFile(source, BootSdi, log);
                if (wimSrc == null) { log("Rescue PE boot.wim not found under " + source + " - cannot boot to PE."); return false; }
                if (sdiSrc == null) log("boot.sdi not found under " + source + " - the ramdisk may not boot without it.");

                log("Staging the rescue PE to " + stage + " ...");
                File.Copy(wimSrc, Path.Combine(stage, BootWim), true);
                if (sdiSrc != null) File.Copy(sdiSrc, Path.Combine(stage, BootSdi), true);

                // Pin this PC's identity so the PE re-registers to the same console.
                File.WriteAllText(Path.Combine(stage, IniName), PeIni(s), Encoding.ASCII);

                string bcdedit = Path.Combine(Environment.SystemDirectory, "bcdedit.exe");
                string drive = Path.GetPathRoot(stage).TrimEnd('\\');     // "C:"
                foreach (string c in RamdiskSetup(drive, StageDirName)) Run(bcdedit, c, log);

                string guid = CreateLoader(bcdedit, log);
                if (guid == null) { log("bcdedit did not return a boot entry id - cannot set the PE boot."); return false; }
                bool uefi = IsUefi();
                log("Firmware: " + (uefi ? "UEFI" : "BIOS/Legacy") + "; boot entry " + guid);
                foreach (string c in LoaderSetup(guid, drive, StageDirName, uefi)) Run(bcdedit, c, log);

                log("One-time boot into the rescue PE is set. Rebooting now; the PC will come back in Bedrock PE and " +
                    "re-register to the console.");
                Run(Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    "/r /t 15 /c \"Bedrock: starting the rescue environment for remote management.\"", log);
                return true;
            }
            catch (Exception ex) { log("Boot to PE failed: " + ex.Message); return false; }
        }

        // Finds boot.wim / boot.sdi under a folder; if "source" is a .iso, mounts it first (PowerShell) and searches the
        // mounted volume. Returns the file path or null.
        private static string FindFile(string source, string name, Action<string> log)
        {
            try
            {
                if (string.IsNullOrEmpty(source)) return null;
                if (Directory.Exists(source))
                {
                    string[] hit = Directory.GetFiles(source, name, SearchOption.AllDirectories);
                    return hit.Length > 0 ? hit[0] : null;
                }
                if (File.Exists(source) && source.ToLowerInvariant().EndsWith(".iso"))
                {
                    string drive = MountIso(source, log);
                    if (drive == null) return null;
                    string[] hit = Directory.GetFiles(drive + "\\", name, SearchOption.AllDirectories);
                    return hit.Length > 0 ? hit[0] : null;
                }
            }
            catch (Exception ex) { log(name + ": " + ex.Message); }
            return null;
        }

        private static string MountIso(string iso, Action<string> log)
        {
            try
            {
                string ps = "$v = Mount-DiskImage -ImagePath '" + iso.Replace("'", "''") +
                            "' -PassThru | Get-Volume; $v.DriveLetter";
                string outp;
                Run(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell\\v1.0\\powershell.exe"),
                    "-NonInteractive -NoProfile -Command \"" + ps + "\"", log, out outp);
                string letter = (outp ?? "").Trim();
                if (letter.Length >= 1 && char.IsLetter(letter[0])) return letter.Substring(0, 1) + ":";
            }
            catch (Exception ex) { log("Mounting " + iso + ": " + ex.Message); }
            return null;
        }

        private static string CreateLoader(string bcdedit, Action<string> log)
        {
            string outp;
            Run(bcdedit, "/create /d \"Bedrock Rescue PE\" /application osloader", log, out outp);
            // bcdedit prints: The entry {xxxxxxxx-....} was successfully created.
            int a = (outp ?? "").IndexOf('{'), b = (outp ?? "").IndexOf('}');
            return a >= 0 && b > a ? outp.Substring(a, b - a + 1) : null;
        }

        private static void Run(string exe, string args, Action<string> log) { string o; Run(exe, args, log, out o); }

        private static void Run(string exe, string args, Action<string> log, out string stdout)
        {
            stdout = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                using (Process p = Process.Start(psi))
                {
                    stdout = p.StandardOutput.ReadToEnd();
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit(120000);
                    if (p.HasExited && p.ExitCode != 0)
                        log(Path.GetFileName(exe) + " " + Short(args) + " -> exit " + p.ExitCode +
                            (err.Trim().Length > 0 ? " (" + err.Trim() + ")" : ""));
                }
            }
            catch (Exception ex) { log(Path.GetFileName(exe) + ": " + ex.Message); }
        }

        private static string Short(string s) { return s == null ? "" : (s.Length > 60 ? s.Substring(0, 60) + "..." : s); }

        // ------------------------------------------------------------------ Wake-on-LAN send (server side) ----

        // Sends the magic packet for "mac" as a broadcast on the usual WoL ports. Best-effort; returns a short result.
        public static string SendWol(string mac)
        {
            byte[] packet = WolPacket(mac);
            if (packet == null) return "no usable MAC address for this PC";
            int sent = 0;
            foreach (int port in new int[] { 9, 7 })
            {
                try
                {
                    using (UdpClient u = new UdpClient())
                    {
                        u.EnableBroadcast = true;
                        u.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, port));
                        sent++;
                    }
                }
                catch (Exception) { }
            }
            return sent > 0 ? "Wake-on-LAN sent" : "could not send the Wake-on-LAN packet";
        }
    }
}
