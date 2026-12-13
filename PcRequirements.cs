using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DriveCloner
{
    // "Will this image run on this PC?" - the checks shown before a Restore (or a deployment) writes anything.
    //
    //  ImageOs  - what is inside the backup: read from the .wim's own XML (no mounting) or, for a whole-drive image,
    //             from its partition table plus the Windows registry inside it.
    //  PcFacts  - this PC: firmware (UEFI / legacy BIOS), Secure Boot, TPM, CPU, RAM, CPU type (x64 / ARM64) and devices
    //             that have no driver. Everything is read in a way that also works in the rescue USB (WinPE).
    //  Evaluate - the checklist. Fail = the restore is blocked (it cannot work: wrong CPU type, drive too small, a
    //             layout this PC cannot start). Warn = it works but something is off (Windows 11 rules, low RAM, drivers).
    internal enum ReqState { Pass, Warn, Fail, Info }

    internal sealed class ReqItem
    {
        public ReqState State;
        public string Title = "", Value = "", Detail = "";
        public ReqItem(ReqState s, string title, string value, string detail) { State = s; Title = title; Value = value ?? ""; Detail = detail ?? ""; }
    }

    internal sealed class ImageOs
    {
        public bool IsWim;
        public string Kind = "";          // "Windows", "Linux" or "" (unknown)
        public string Name = "";          // e.g. "Windows 11 Pro"
        public string Edition = "";       // EditionID, e.g. "Professional"
        public int Major, Minor, Build;
        public string Arch = "";          // "x64", "x86", "ARM64", "ARM" or ""
        public bool Server;
        public long NeedBytes;            // space the restore needs on the drive
        public string PartStyle = "";     // whole-drive images: "GPT" / "MBR"
        public bool HasEsp;               // whole-drive images: has an EFI system partition
        public bool HasBiosBoot;          // whole-drive GPT images: has a BIOS boot partition (GRUB on GPT)

        public bool IsWindows { get { return Kind == "Windows"; } }

        // "Windows 11", "Windows 10", "Windows Server 2022", ... from the version numbers (the product name inside a
        // Windows 11 image still says "Windows 10" in many places).
        public string Family
        {
            get
            {
                if (!IsWindows) return Kind.Length > 0 ? Kind : "";
                if (Server)
                {
                    if (Build >= 26100) return "Windows Server 2025";
                    if (Build >= 20348) return "Windows Server 2022";
                    if (Build >= 17763) return "Windows Server 2019";
                    if (Build >= 14393) return "Windows Server 2016";
                    if (Major == 6 && Minor == 3) return "Windows Server 2012 R2";
                    if (Major == 6) return "Windows Server 2008/2012";
                    return "Windows Server";
                }
                if (Major == 10 && Build >= 22000) return "Windows 11";
                if (Major == 10) return "Windows 10";
                if (Major == 6 && Minor == 3) return "Windows 8.1";
                if (Major == 6 && Minor == 2) return "Windows 8";
                if (Major == 6 && Minor == 1) return "Windows 7";
                if (Major > 0) return "Windows " + Major + "." + Minor;
                return "Windows";
            }
        }

        public string Release
        {
            get
            {
                if (!IsWindows || Build <= 0) return "";
                string[] map = { "26200:25H2", "26100:24H2", "22631:23H2", "22621:22H2", "22000:21H2", "19045:22H2", "19044:21H2",
                                 "19043:21H1", "19042:20H2", "19041:2004", "18363:1909", "18362:1903", "17763:1809" };
                if (!Server)
                    foreach (string m in map)
                    {
                        string[] p = m.Split(':');
                        if (Build == int.Parse(p[0], CultureInfo.InvariantCulture)) return p[1];
                    }
                return "build " + Build;
            }
        }

        public string Title
        {
            get
            {
                if (Name.Length > 0 && IsWindows)
                {
                    string fam = Family;
                    // Prefer our family over a stale "Windows 10" in the name of a Windows 11 image.
                    if (fam == "Windows 11" && Name.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase)) return "Windows 11" + Name.Substring(10);
                    return Name;
                }
                if (IsWindows) return Family;
                if (Kind.Length > 0) return Kind;
                return "the backup";
            }
        }
    }

    internal sealed class PcFacts
    {
        public string Model = "";
        public string Firmware = "";      // "UEFI" / "BIOS" / ""
        public string SecureBoot = "";    // "on" / "off" / "not supported" / "unknown"
        public string Tpm = "";           // "2.0" / "1.2" / "none" / "" (unknown)
        public string TpmHow = "";
        public string Cpu = "";
        public int Cores, Mhz;
        public string Arch = "";          // native: "x64", "ARM64", "x86"
        public long Ram;
        public int Sse42 = -1;            // 1 yes, 0 no, -1 could not tell (needed by Windows 11 24H2 / Server 2025)
        public List<string> NoDriverStorage = new List<string>();
        public List<string> NoDriverNet = new List<string>();
        public int WorkingNics;
        public bool InRescue;
    }

    internal static class PcCheck
    {
        // ------------------------------------------------------------------------------------------------ the image

        // The .wim's XML block (UTF-16, never compressed). null when it cannot be read.
        public static string WimXml(string wim)
        {
            try
            {
                using (FileStream fs = new FileStream(wim, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (BinaryReader br = new BinaryReader(fs))
                {
                    byte[] magic = br.ReadBytes(8);
                    if (Encoding.ASCII.GetString(magic) != "MSWIM\0\0\0") return null;
                    fs.Position = 0x48;
                    byte[] raw = br.ReadBytes(8);
                    long off = br.ReadInt64();
                    raw[7] = 0;
                    long size = BitConverter.ToInt64(raw, 0);
                    if (size <= 0 || size > 32 * 1024 * 1024 || off <= 0 || off + size > fs.Length) return null;
                    fs.Position = off;
                    return Encoding.Unicode.GetString(br.ReadBytes((int)size)).TrimStart('﻿');
                }
            }
            catch (Exception) { return null; }
        }

        private static string Tag(string xml, string tag)
        {
            Match m = Regex.Match(xml, "<" + tag + ">([^<]*)</" + tag + ">", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        private static int Int(string s)
        {
            int v; return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        public static string ArchName(int a)
        {
            switch (a) { case 0: return "x86"; case 5: return "ARM"; case 9: return "x64"; case 12: return "ARM64"; default: return ""; }
        }

        // One edition (index) of a .wim / .esd, from its XML. Never throws.
        public static ImageOs FromWim(string wim, int index, long sizeHint)
        {
            ImageOs o = new ImageOs();
            o.IsWim = true;
            o.Kind = "Windows";
            string xml = WimXml(wim);
            if (xml != null) FromWimXml(o, xml, index);
            long size = sizeHint > 0 ? sizeHint : 0;
            if (size <= 0 && xml != null)
            {
                Match m = Regex.Match(xml, "<IMAGE INDEX=\"" + index + "\">(.*?)</IMAGE>", RegexOptions.Singleline);
                if (m.Success) { long v; if (long.TryParse(Tag(m.Groups[1].Value, "TOTALBYTES"), out v)) size = v; }
            }
            if (size > 0) o.NeedBytes = size + 3L * 1024 * 1024 * 1024;   // same margin ApplyWim uses (boot partitions, recovery)
            return o;
        }

        public static void FromWimXml(ImageOs o, string xml, int index)
        {
            Match m = Regex.Match(xml, "<IMAGE INDEX=\"" + index + "\">(.*?)</IMAGE>", RegexOptions.Singleline);
            string img = m.Success ? m.Groups[1].Value : xml;
            string win = Regex.Match(img, "<WINDOWS>(.*?)</WINDOWS>", RegexOptions.Singleline).Groups[1].Value;
            if (win.Length == 0) { o.Kind = ""; o.Name = Tag(img, "NAME"); return; }
            o.Arch = ArchName(Int(Tag(win, "ARCH")));
            o.Edition = Tag(win, "EDITIONID");
            string pt = Tag(win, "PRODUCTTYPE"), it = Tag(win, "INSTALLATIONTYPE");
            o.Server = pt.Equals("ServerNT", StringComparison.OrdinalIgnoreCase) || pt.Equals("LanmanNT", StringComparison.OrdinalIgnoreCase) ||
                       it.StartsWith("Server", StringComparison.OrdinalIgnoreCase);
            string ver = Regex.Match(win, "<VERSION>(.*?)</VERSION>", RegexOptions.Singleline).Groups[1].Value;
            o.Major = Int(Tag(ver, "MAJOR")); o.Minor = Int(Tag(ver, "MINOR")); o.Build = Int(Tag(ver, "BUILD"));
            o.Name = Tag(img, "DISPLAYNAME");
            if (o.Name.Length == 0) o.Name = Tag(img, "NAME");
            // DriveCloner's own captures are named "<PC>, generalized, <date>": say what Windows it is instead.
            if (o.Name.Length == 0 || !o.Name.StartsWith("Windows", StringComparison.OrdinalIgnoreCase))
            {
                string pn = Tag(win, "PRODUCTNAME");
                o.Name = pn.Length > 0 ? pn : "";
            }
        }

        // A whole-drive image (.img / fixed .vhd): its partition layout; the Windows details come from FillFromHives.
        public static ImageOs FromDiskImage(string path, long length)
        {
            ImageOs o = new ImageOs();
            o.NeedBytes = length;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] buf = new byte[512 * 34];
                    int n = fs.Read(buf, 0, buf.Length);
                    ReadLayout(o, buf, n);
                }
            }
            catch (Exception) { }
            return o;
        }

        private static readonly Guid EspType = new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
        private static readonly Guid BasicData = new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
        private static readonly Guid MsReserved = new Guid("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
        private static readonly Guid LinuxData = new Guid("0FC63DAF-8483-4772-8E79-3D69D8477DE4");
        private static readonly Guid LinuxRoot64 = new Guid("4F68BCE3-E8CD-4DB1-96E7-FBCAF984B709");
        private static readonly Guid LinuxRootArm64 = new Guid("B921B045-1DF0-41C3-AF44-4C6F280D3FAE");
        private static readonly Guid BiosBoot = new Guid("21686148-6449-6E6F-744E-656564454649");

        // Reads the MBR and, when present, the GPT (512-byte sectors) from the first sectors of an image.
        public static void ReadLayout(ImageOs o, byte[] buf, int n)
        {
            if (n < 512 || buf[510] != 0x55 || buf[511] != 0xAA) return;
            bool protective = false, linux = false, ntfs = false;
            for (int i = 0; i < 4; i++)
            {
                byte t = buf[446 + i * 16 + 4];
                if (t == 0xEE) protective = true;
                if (t == 0xEF) o.HasEsp = true;
                if (t == 0x83 || t == 0x8E) linux = true;
                if (t == 0x07 || t == 0x27) ntfs = true;
            }
            if (protective && n >= 1024 && Encoding.ASCII.GetString(buf, 512, 8) == "EFI PART")
            {
                o.PartStyle = "GPT";
                long entriesLba = BitConverter.ToInt64(buf, 512 + 72);
                int count = BitConverter.ToInt32(buf, 512 + 80), esize = BitConverter.ToInt32(buf, 512 + 84);
                if (esize < 128 || esize > 512) esize = 128;
                for (int i = 0; i < count; i++)
                {
                    long at = entriesLba * 512 + (long)i * esize;
                    if (at + 16 > n) break;
                    byte[] g = new byte[16];
                    Buffer.BlockCopy(buf, (int)at, g, 0, 16);
                    Guid type = new Guid(g);
                    if (type == Guid.Empty) continue;
                    if (type == EspType) o.HasEsp = true;
                    else if (type == BiosBoot) o.HasBiosBoot = true;
                    else if (type == BasicData || type == MsReserved) ntfs = true;
                    else if (type == LinuxData || type == LinuxRoot64 || type == LinuxRootArm64) linux = true;
                }
            }
            else o.PartStyle = "MBR";
            if (linux && !ntfs) o.Kind = "Linux";
        }

        // Windows details of a whole-drive image from its SOFTWARE / SYSTEM hives (already copied out of the image).
        public static void FillFromHives(Job job, ImageOs o, string softwareHive, string systemHive)
        {
            if (!string.IsNullOrEmpty(softwareHive) && File.Exists(softwareHive))
            {
                string mount = OfflineHive.TryLoad(job, softwareHive, "DC_RQ_SW", true);
                if (mount != null)
                {
                    try
                    {
                        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + @"\Microsoft\Windows NT\CurrentVersion"))
                            if (k != null)
                            {
                                o.Kind = "Windows";
                                o.Name = Convert.ToString(k.GetValue("ProductName") ?? "", CultureInfo.InvariantCulture);
                                o.Edition = Convert.ToString(k.GetValue("EditionID") ?? "", CultureInfo.InvariantCulture);
                                o.Server = Convert.ToString(k.GetValue("InstallationType") ?? "", CultureInfo.InvariantCulture).StartsWith("Server", StringComparison.OrdinalIgnoreCase);
                                o.Build = Int(Convert.ToString(k.GetValue("CurrentBuildNumber") ?? k.GetValue("CurrentBuild") ?? "", CultureInfo.InvariantCulture));
                                object maj = k.GetValue("CurrentMajorVersionNumber");
                                if (maj != null) { o.Major = Convert.ToInt32(maj, CultureInfo.InvariantCulture); o.Minor = Convert.ToInt32(k.GetValue("CurrentMinorVersionNumber") ?? 0, CultureInfo.InvariantCulture); }
                                else
                                {
                                    string[] v = Convert.ToString(k.GetValue("CurrentVersion") ?? "", CultureInfo.InvariantCulture).Split('.');
                                    if (v.Length == 2) { o.Major = Int(v[0]); o.Minor = Int(v[1]); }
                                }
                            }
                    }
                    catch (Exception) { }
                    finally { OfflineHive.Unload(job, mount); }
                }
            }
            if (!string.IsNullOrEmpty(systemHive) && File.Exists(systemHive))
            {
                string mount = OfflineHive.TryLoad(job, systemHive, "DC_RQ_SY", true);
                if (mount != null)
                {
                    try
                    {
                        int set = 1;
                        using (Microsoft.Win32.RegistryKey s = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(mount + @"\Select"))
                            if (s != null) set = Convert.ToInt32(s.GetValue("Current") ?? 1, CultureInfo.InvariantCulture);
                        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                               mount + @"\ControlSet" + set.ToString("000", CultureInfo.InvariantCulture) + @"\Control\Session Manager\Environment"))
                            if (k != null) o.Arch = ArchFromEnv(Convert.ToString(k.GetValue("PROCESSOR_ARCHITECTURE") ?? "", CultureInfo.InvariantCulture));
                    }
                    catch (Exception) { }
                    finally { OfflineHive.Unload(job, mount); }
                }
            }
        }

        private static string ArchFromEnv(string s)
        {
            s = (s ?? "").Trim().ToUpperInvariant();
            if (s == "AMD64") return "x64";
            if (s == "ARM64") return "ARM64";
            if (s == "X86") return "x86";
            if (s == "ARM") return "ARM";
            return "";
        }

        // ------------------------------------------------------------------------------------------------- this PC

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_INFO
        {
            public ushort wProcessorArchitecture, wReserved;
            public uint dwPageSize;
            public IntPtr lpMinimumApplicationAddress, lpMaximumApplicationAddress, dwActiveProcessorMask;
            public uint dwNumberOfProcessors, dwProcessorType, dwAllocationGranularity;
            public ushort wProcessorLevel, wProcessorRevision;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OSVERSIONINFOEX
        {
            public int dwOSVersionInfoSize, dwMajorVersion, dwMinorVersion, dwBuildNumber, dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szCSDVersion;
            public ushort wServicePackMajor, wServicePackMinor, wSuiteMask;
            public byte wProductType, wReserved;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
        [DllImport("kernel32.dll")] private static extern void GetNativeSystemInfo(out SYSTEM_INFO si);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool IsProcessorFeaturePresent(uint feature);
        [DllImport("ntdll.dll")] private static extern int RtlGetVersion(ref OSVERSIONINFOEX v);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFirmwareType(out uint type);

        private const uint PF_SSE4_2_INSTRUCTIONS_AVAILABLE = 38;

        // This machine's own CPU type, even when this program runs emulated (x64 code on an ARM64 PC).
        public static string NativeArch()
        {
            try
            {
                ushort proc, native;
                if (IsWow64Process2(GetCurrentProcess(), out proc, out native))
                {
                    if (native == 0xAA64) return "ARM64";
                    if (native == 0x8664) return "x64";
                    if (native == 0x14C) return "x86";
                }
            }
            catch (Exception) { }
            try
            {
                SYSTEM_INFO si; GetNativeSystemInfo(out si);
                switch (si.wProcessorArchitecture) { case 9: return "x64"; case 12: return "ARM64"; case 0: return "x86"; case 5: return "ARM"; }
            }
            catch (Exception) { }
            return Environment.Is64BitOperatingSystem ? "x64" : "x86";
        }

        private static int HostBuild()
        {
            try { OSVERSIONINFOEX v = new OSVERSIONINFOEX(); v.dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOEX)); if (RtlGetVersion(ref v) == 0) return v.dwBuildNumber; }
            catch (Exception) { }
            return 0;
        }

        private static List<ManagementObject> Wmi(string scope, string query)
        {
            List<ManagementObject> list = new List<ManagementObject>();
            try
            {
                using (ManagementObjectSearcher s = new ManagementObjectSearcher(scope, query))
                    foreach (ManagementObject mo in s.Get()) list.Add(mo);
            }
            catch (Exception) { }
            return list;
        }

        private static string Str(ManagementObject mo, string p)
        {
            try { object v = mo[p]; return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture).Trim(); }
            catch (Exception) { return ""; }
        }

        public static PcFacts ReadPc()
        {
            PcFacts pc = new PcFacts();
            pc.InRescue = WinPeBuilder.IsWinPe();

            foreach (ManagementObject mo in Wmi(@"root\CIMV2", "SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
            {
                string make = Str(mo, "Manufacturer"), model = Str(mo, "Model");
                pc.Model = (model.StartsWith(make, StringComparison.OrdinalIgnoreCase) ? model : (make + " " + model)).Trim();
            }

            // Firmware: the kernel call, then what WinPE records.
            try { uint t; if (GetFirmwareType(out t)) pc.Firmware = t == 2 ? "UEFI" : t == 1 ? "BIOS" : ""; } catch (Exception) { }
            if (pc.Firmware.Length == 0) pc.Firmware = HardwareInventory.Firmware();
            pc.SecureBoot = HardwareInventory.SecureBoot();
            if (pc.Firmware == "BIOS") pc.SecureBoot = "not supported";

            // TPM: Win32_Tpm (needs the WinPE-SecureStartup package in the rescue USB), else the TPM's ACPI device.
            foreach (ManagementObject mo in Wmi(@"root\CIMV2\Security\MicrosoftTpm", "SELECT * FROM Win32_Tpm"))
            {
                string spec = Str(mo, "SpecVersion");
                pc.Tpm = spec.StartsWith("2.0") ? "2.0" : spec.StartsWith("1.2") ? "1.2" : spec.Length > 0 ? spec.Split(',')[0].Trim() : "present";
                pc.TpmHow = "TPM driver";
                break;
            }
            if (pc.Tpm.Length == 0)
            {
                foreach (ManagementObject mo in Wmi(@"root\CIMV2", "SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'ACPI\\\\MSFT0101%' OR DeviceID LIKE 'ACPI\\\\PNP0C31%' OR DeviceID LIKE 'ACPI\\\\IFX0102%'"))
                {
                    string id = Str(mo, "DeviceID").ToUpperInvariant();
                    if (id.Contains("MSFT0101")) { pc.Tpm = "2.0"; break; }
                    pc.Tpm = "1.2";
                }
                if (pc.Tpm.Length > 0) pc.TpmHow = "firmware device list";
                else if (Wmi(@"root\CIMV2", "SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'ACPI\\\\%'").Count > 0) { pc.Tpm = "none"; pc.TpmHow = "firmware device list"; }
            }

            foreach (ManagementObject mo in Wmi(@"root\CIMV2", "SELECT Name, NumberOfCores, MaxClockSpeed FROM Win32_Processor"))
            {
                pc.Cpu = Regex.Replace(Str(mo, "Name"), @"\s+", " ");
                pc.Cores += Int(Str(mo, "NumberOfCores"));
                pc.Mhz = Math.Max(pc.Mhz, Int(Str(mo, "MaxClockSpeed")));
            }
            if (pc.Cores == 0) pc.Cores = Environment.ProcessorCount;
            pc.Arch = NativeArch();

            try { MEMORYSTATUSEX m = new MEMORYSTATUSEX(); m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); if (GlobalMemoryStatusEx(ref m)) pc.Ram = (long)m.ullTotalPhys; }
            catch (Exception) { }
            // Installed RAM (firmware keeps some back; the total above is a little lower than what is fitted).
            long fitted = 0;
            foreach (ManagementObject mo in Wmi(@"root\CIMV2", "SELECT Capacity FROM Win32_PhysicalMemory"))
            {
                long c; if (long.TryParse(Str(mo, "Capacity"), out c)) fitted += c;
            }
            if (fitted > pc.Ram) pc.Ram = fitted;

            // SSE4.2 / POPCNT: Windows 11 24H2 and Server 2025 do not start without them. The flag is only known to
            // Windows 11 era kernels (the rescue USB is 24H2), so on older hosts we do not guess.
            if (pc.Arch == "x64" || pc.Arch == "x86")
            {
                try { if (HostBuild() >= 22000) pc.Sse42 = IsProcessorFeaturePresent(PF_SSE4_2_INSTRUCTIONS_AVAILABLE) ? 1 : 0; } catch (Exception) { }
            }

            // Devices without a driver here (code 28), sorted by what they are: storage controllers and network.
            foreach (ManagementObject mo in Wmi(@"root\CIMV2", "SELECT Name, DeviceID, PNPClass, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE ConfigManagerErrorCode = 28 OR ConfigManagerErrorCode = 1"))
            {
                string id = Str(mo, "DeviceID").ToUpperInvariant(), cls = Str(mo, "PNPClass"), name = Str(mo, "Name");
                List<string> hw = new List<string>();
                try { string[] ids = mo["HardwareID"] as string[]; if (ids != null) hw.AddRange(ids); } catch (Exception) { }
                string all = (id + " " + string.Join(" ", hw.ToArray())).ToUpperInvariant();
                bool storage = cls == "SCSIAdapter" || cls == "HDC" || all.Contains("CC_01");
                bool net = cls == "Net" || all.Contains("CC_02") || all.Contains("CC_0D80");
                if (name.Length == 0) name = id.Length > 40 ? id.Substring(0, 40) : id;
                if (storage) pc.NoDriverStorage.Add(name);
                else if (net) pc.NoDriverNet.Add(name);
            }
            foreach (ManagementObject mo in Wmi(@"root\CIMV2", "SELECT NetConnectionStatus FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE"))
                pc.WorkingNics++;
            return pc;
        }

        // ---------------------------------------------------------------------------------------- Windows 11 CPUs

        // A best-effort reading of Microsoft's Windows 11 CPU lists: Intel 8th gen and newer, AMD Ryzen 2000 (Zen+) and
        // newer, Qualcomm Snapdragon 850 and newer. 1 = on the list, 0 = too old, -1 = cannot tell from the name.
        public static int Win11Cpu(string cpu)
        {
            string c = (cpu ?? "").ToUpperInvariant();
            if (c.Length == 0) return -1;
            if (c.Contains("CORE(TM) ULTRA") || c.Contains("CORE ULTRA")) return 1;
            Match m = Regex.Match(c, @"\bI[3579]-(\d{4,5})");
            if (m.Success)
            {
                string d = m.Groups[1].Value;
                int gen = d.Length == 5 ? int.Parse(d.Substring(0, 2), CultureInfo.InvariantCulture) : int.Parse(d.Substring(0, 1), CultureInfo.InvariantCulture);
                if (d.Length == 4 && d[0] == '1') gen = int.Parse(d.Substring(0, 2), CultureInfo.InvariantCulture);   // i5-1135G7 = 11th gen
                return gen >= 8 ? 1 : 0;
            }
            if (Regex.IsMatch(c, @"\bI[357]-\d{3}\b")) return 0;   // first generation (i7-920, i5-750)
            if (Regex.IsMatch(c, @"CORE\(TM\) [3579] \d{3}") || Regex.IsMatch(c, @"\bN(50|97|100|150|200|250|300|305)\b")) return 1;
            if (Regex.IsMatch(c, @"CORE\(TM\)2|CORE\(TM\) DUO|CORE 2|PENTIUM\(R\) (D|4|DUAL)|CELERON\(R\) [DEM]\b|ATOM\(TM\) [DNZ]\d")) return 0;
            m = Regex.Match(c, @"RYZEN(?: AI)?(?: \d)?(?: PRO)? (\d)(\d)\d\d([A-Z]*)");
            if (c.Contains("RYZEN AI")) return 1;
            if (m.Success)
            {
                int series = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                string tail = m.Groups[3].Value;
                if (series >= 3) return 1;
                if (series == 2) return tail.StartsWith("G") || tail == "U" || tail == "H" ? 0 : 1;   // 2x00G/U/H are first-gen Zen
                return 0;
            }
            if (Regex.IsMatch(c, @"THREADRIPPER(?: PRO)? (\d)"))
                return Regex.Match(c, @"THREADRIPPER(?: PRO)? (\d)").Groups[1].Value == "1" ? 0 : 1;
            if (c.Contains("SNAPDRAGON") || c.Contains("QUALCOMM"))
                return c.Contains("835") ? 0 : 1;
            if (Regex.IsMatch(c, @"\bFX-|\bA(4|6|8|10|12)-|PHENOM|ATHLON\(TM\) II|OPTERON")) return 0;
            return -1;
        }

        // ----------------------------------------------------------------------------------------- the checklist

        private const long GB = 1024L * 1024 * 1024;

        private static string Gb(long b) { return Util.Size(b); }

        // targetElsewhere: the drive is going into another PC (a USB drive), so this PC's firmware/TPM/CPU don't apply.
        // legacyLayout: for a .wim - "This is for an old PC without UEFI" is ticked (MBR + BIOS boot files).
        public static List<ReqItem> Evaluate(ImageOs img, PcFacts pc, DiskInfo disk, bool legacyLayout, bool driverSwap,
                                             OfflineLogin.SysprepInfo sysprep, bool targetElsewhere)
        {
            List<ReqItem> l = new List<ReqItem>();
            if (img == null) img = new ImageOs();
            string fam = img.Family;
            bool win11 = fam == "Windows 11";
            bool needsPopcnt = img.IsWindows && img.Build >= 26100;   // Windows 11 24H2+ / Server 2025
            string here = targetElsewhere ? "this PC (the drive is going into another one)" : "this PC";

            // ---- the drive ----
            if (disk != null)
            {
                if (img.NeedBytes > 0 && disk.Size < img.NeedBytes)
                    l.Add(new ReqItem(ReqState.Fail, "Drive size", Gb(disk.Size) + " - needs " + Gb(img.NeedBytes),
                        "The drive is too small for this backup. Restore onto a drive of at least " + Gb(img.NeedBytes) + "."));
                else
                {
                    long osMin = !img.IsWindows ? 0 : win11 ? 64 * GB : img.Server ? 32 * GB : (img.Major == 10 ? 32 * GB : img.Major == 6 ? 20 * GB : 0);
                    if (osMin > 0 && disk.Size < osMin - GB)
                        l.Add(new ReqItem(ReqState.Warn, "Drive size", Gb(disk.Size) + " - " + fam + " wants " + Gb(osMin),
                            "The backup fits, but " + fam + " needs " + Gb(osMin) + " to install updates. Use a bigger drive if you can."));
                    else
                        l.Add(new ReqItem(ReqState.Pass, "Drive size", Gb(disk.Size) + (img.NeedBytes > 0 ? " - needs " + Gb(img.NeedBytes) : ""), ""));
                }
                if (!img.IsWim && img.NeedBytes > 0 && disk.SectorSize > 512 && img.NeedBytes % disk.SectorSize != 0)
                    l.Add(new ReqItem(ReqState.Fail, "Drive sectors", disk.SectorSize + "-byte sectors",
                        "This image was made from a drive with 512-byte sectors and does not line up with this drive's " + disk.SectorSize + "-byte sectors."));
                if (img.IsWim && legacyLayout && disk.Size > 2048 * GB)
                    l.Add(new ReqItem(ReqState.Warn, "Drive layout", "old-PC layout (MBR) on " + Gb(disk.Size),
                        "MBR can only use the first 2 TB of this drive. The rest stays empty."));
            }

            // ---- CPU type: x64 / ARM64 ----
            if (img.Arch.Length > 0 && pc.Arch.Length > 0)
            {
                bool ok = img.Arch == pc.Arch || (img.Arch == "x86" && pc.Arch == "x64") || (img.Arch == "ARM" && pc.Arch == "ARM64");
                if (ok) l.Add(new ReqItem(ReqState.Pass, "Processor type", img.Arch + " Windows on an " + pc.Arch + " PC", ""));
                else if (targetElsewhere)
                    l.Add(new ReqItem(ReqState.Warn, "Processor type", img.Arch + " Windows, this PC is " + pc.Arch,
                        "This backup is for " + img.Arch + " PCs. Fine if the drive goes into one; it would not start on this PC."));
                else
                    l.Add(new ReqItem(ReqState.Fail, "Processor type", img.Arch + " Windows on an " + pc.Arch + " PC",
                        img.Arch + " Windows cannot start on " + (pc.Arch == "ARM64" ? "an ARM (Snapdragon) PC" : "an " + pc.Arch + " PC") +
                        ". Use a backup made for " + pc.Arch + " PCs."));
            }
            else if (img.IsWindows && img.Arch.Length == 0)
                l.Add(new ReqItem(ReqState.Info, "Processor type", "this PC is " + (pc.Arch.Length > 0 ? pc.Arch : "unknown"),
                    "Could not read which processor type the backup is for."));

            // ---- firmware: can this PC start what we write? ----
            if (pc.Firmware.Length > 0)
            {
                string why = null; ReqState st = ReqState.Pass; string val;
                if (img.IsWim)
                {
                    val = (legacyLayout ? "old-PC layout (BIOS/MBR)" : "UEFI layout (GPT)") + ", PC is " + (pc.Firmware == "UEFI" ? "UEFI" : "legacy BIOS");
                    if (!legacyLayout && pc.Firmware == "BIOS")
                    {
                        st = ReqState.Fail;
                        why = "This PC starts the old way (legacy BIOS) and cannot start a UEFI drive. Tick \"This is for an old PC without UEFI\" in step 3.";
                    }
                    else if (legacyLayout && pc.Firmware == "UEFI")
                    {
                        st = ReqState.Warn;
                        why = "This PC uses UEFI. The old-PC layout only starts if \"Legacy / CSM boot\" is turned on in its firmware settings" +
                              (win11 ? ", and Windows 11 wants UEFI." : ". Untick the option for a normal UEFI drive.");
                    }
                    else if (!legacyLayout && img.Arch == "x86")
                    {
                        st = ReqState.Fail;
                        why = "32-bit Windows cannot start on a 64-bit UEFI PC. Tick \"This is for an old PC without UEFI\" and turn on Legacy / CSM boot.";
                    }
                }
                else
                {
                    val = (img.PartStyle.Length > 0 ? img.PartStyle + " drive" + (img.HasEsp ? " with EFI boot" : "") : "drive layout unknown") +
                          ", PC is " + (pc.Firmware == "UEFI" ? "UEFI" : "legacy BIOS");
                    if (img.PartStyle == "GPT" && pc.Firmware == "BIOS" && !img.HasBiosBoot)
                    {
                        st = ReqState.Fail;
                        why = "This is a GPT (UEFI) drive image and this PC only starts drives the old way (legacy BIOS). It would not start here.";
                    }
                    else if (img.PartStyle == "MBR" && pc.Firmware == "UEFI" && !img.HasEsp)
                    {
                        st = ReqState.Warn;
                        why = "This drive image starts the old way (BIOS/MBR). It only starts on this PC with \"Legacy / CSM boot\" turned on in the firmware settings. " +
                              "After the restore, Tools > Repair Windows startup can convert it to UEFI (mbr2gpt).";
                    }
                }
                if (st != ReqState.Pass && targetElsewhere) { st = ReqState.Info; why = "On this PC: " + why; }
                l.Add(new ReqItem(st, "Starts on " + (targetElsewhere ? "this PC" : "this PC's firmware"), val, why));
            }

            // ---- the OS's own minimums ----
            if (img.IsWindows)
            {
                ReqState pcOnly = targetElsewhere ? ReqState.Info : ReqState.Warn;

                if (win11 || (img.Server && img.Build >= 26100))
                {
                    // TPM 2.0
                    if (pc.Tpm == "2.0") l.Add(new ReqItem(ReqState.Pass, "TPM 2.0", "found (" + pc.TpmHow + ")", ""));
                    else if (win11)
                        l.Add(new ReqItem(pcOnly, "TPM 2.0", pc.Tpm.Length == 0 ? "could not check" : pc.Tpm == "none" ? "not found" : "TPM " + pc.Tpm,
                            pc.Tpm.Length == 0 ? "The rescue USB could not read the TPM. Check in the firmware settings that TPM (Intel PTT / AMD fTPM) is on." :
                            "Windows 11 needs TPM 2.0. It still runs without, but gets no feature updates and no BitLocker/Hello on TPM. " +
                            "Most PCs from 2017 on have one: turn on Intel PTT / AMD fTPM in the firmware settings."));

                    // UEFI + Secure Boot capable
                    if (win11)
                    {
                        if (pc.Firmware == "UEFI" && pc.SecureBoot != "not supported")
                            l.Add(new ReqItem(ReqState.Pass, "UEFI, Secure Boot capable", "Secure Boot " + (pc.SecureBoot.Length > 0 ? pc.SecureBoot : "unknown"),
                                pc.SecureBoot == "off" ? "Secure Boot is off now; Windows 11 only needs the PC to be capable. Turn it on in the firmware settings for full protection." : ""));
                        else
                            l.Add(new ReqItem(pcOnly, "UEFI, Secure Boot capable", pc.Firmware == "BIOS" ? "legacy BIOS" : "Secure Boot not supported",
                                "Windows 11 wants a UEFI PC with Secure Boot. It can run without, unsupported. If the firmware has a \"CSM / Legacy\" setting, turn it off to use UEFI."));
                    }

                    // CPU on the list
                    if (win11)
                    {
                        int onList = Win11Cpu(pc.Cpu);
                        bool twoCores = pc.Cores == 0 || pc.Cores >= 2, fast = pc.Mhz == 0 || pc.Mhz >= 1000;
                        if (onList == 1 && twoCores && fast) l.Add(new ReqItem(ReqState.Pass, "Supported processor", pc.Cpu, ""));
                        else if (onList == 0)
                            l.Add(new ReqItem(pcOnly, "Supported processor", pc.Cpu,
                                "This processor is older than Windows 11 supports (Intel 8th gen / AMD Ryzen 2000 and newer). Windows 11 still runs, unsupported."));
                        else if (!twoCores || !fast)
                            l.Add(new ReqItem(pcOnly, "Supported processor", pc.Cpu, "Windows 11 needs 2 cores at 1 GHz or more."));
                        else
                            l.Add(new ReqItem(ReqState.Info, "Supported processor", pc.Cpu.Length > 0 ? pc.Cpu : "unknown",
                                "Not sure this one is on Microsoft's Windows 11 list (aka.ms/CPUlist). Windows 11 runs either way."));
                    }
                }

                if (needsPopcnt && pc.Sse42 == 0)
                    l.Add(new ReqItem(targetElsewhere ? ReqState.Info : ReqState.Fail, "Processor instructions", "no SSE4.2 / POPCNT",
                        fam + " " + img.Release + " does not start at all on processors without SSE4.2 / POPCNT (before about 2009). Use Windows 10 or Windows 11 23H2 on this PC."));

                // RAM
                long ramMin = win11 ? 4 * GB : img.Server ? 2 * GB : (img.Arch == "x86" ? 1 * GB : 2 * GB);
                if (img.Major == 6 && img.Minor <= 1) ramMin = img.Arch == "x86" ? 1 * GB : 2 * GB;
                if (pc.Ram <= 0) l.Add(new ReqItem(ReqState.Info, "Memory (RAM)", "could not check", ""));
                else if (pc.Ram + 256L * 1024 * 1024 < ramMin)
                    l.Add(new ReqItem(pcOnly, "Memory (RAM)", Gb(pc.Ram) + " - " + fam + " needs " + Gb(ramMin),
                        "Windows starts but will be very slow. Add memory if you can."));
                else l.Add(new ReqItem(ReqState.Pass, "Memory (RAM)", Gb(pc.Ram) + " - needs " + Gb(ramMin), ""));

                // Old Windows on new PCs.
                if (img.Major == 6 && img.Minor == 1 && pc.Firmware == "UEFI")
                    l.Add(new ReqItem(pcOnly, "Windows 7 on this PC", "UEFI PC",
                        "Windows 7 needs Legacy / CSM boot and has no drivers for USB 3 or NVMe on newer PCs."));
            }

            // ---- drivers ----
            if (!targetElsewhere)
            {
                if (pc.NoDriverStorage.Count > 0)
                    l.Add(new ReqItem(ReqState.Warn, "Storage driver", Join(pc.NoDriverStorage),
                        "This PC has a disk controller with no driver here. If the restored Windows lacks it too it stops with INACCESSIBLE_BOOT_DEVICE. " +
                        (driverSwap ? "Driver swap is on and adds drivers." : "Tick \"driver swap\" in step 3, or Tools > Driver pack.")));
                else if (disk != null)
                    l.Add(new ReqItem(ReqState.Pass, "Storage driver", "the drive is reachable (" + (disk.Bus.Length > 0 ? disk.Bus : "connected") + ")", ""));

                if (pc.NoDriverNet.Count > 0)
                    l.Add(new ReqItem(ReqState.Warn, "Network driver", Join(pc.NoDriverNet),
                        "No driver here for this network card. Windows may need it after the restore to get online. " +
                        (driverSwap ? "Driver swap is on and adds drivers." : "Tick \"driver swap\" in step 3 if you have the driver.")));
                else if (pc.WorkingNics > 0)
                    l.Add(new ReqItem(ReqState.Pass, "Network driver", pc.WorkingNics + " network card" + (pc.WorkingNics == 1 ? "" : "s") + " working", ""));
            }

            // ---- deployment state ----
            if (sysprep != null && sysprep.Read)
            {
                if (sysprep.Sysprepped)
                    l.Add(new ReqItem(ReqState.Pass, "Ready for any PC", "generalized (sysprepped)", "First start runs Windows setup and finds this PC's hardware."));
                else
                    l.Add(new ReqItem(ReqState.Warn, "Ready for any PC", "not generalized",
                        "This Windows is tied to the PC it came from. On different hardware expect duplicate identity (SID), driver and activation problems. Best on the same PC."));
            }
            return l;
        }

        private static string Join(List<string> names)
        {
            if (names.Count == 0) return "";
            string s = names[0];
            if (names.Count > 1) s += " (+" + (names.Count - 1) + " more)";
            return s;
        }

        public static bool Blocks(List<ReqItem> l)
        {
            foreach (ReqItem i in l) if (i.State == ReqState.Fail) return true;
            return false;
        }

        public static int Count(List<ReqItem> l, ReqState s)
        {
            int n = 0;
            foreach (ReqItem i in l) if (i.State == s) n++;
            return n;
        }

        // Plain text for the log.
        public static string Report(ImageOs img, PcFacts pc, List<ReqItem> l)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("Requirements check: ").Append(img == null ? "?" : img.Title).Append(" on ").Append(pc.Model.Length > 0 ? pc.Model : "this PC").Append("\r\n");
            foreach (ReqItem i in l)
                sb.Append("  [").Append(i.State == ReqState.Pass ? " OK " : i.State == ReqState.Warn ? "WARN" : i.State == ReqState.Fail ? "FAIL" : "info")
                  .Append("] ").Append(i.Title).Append(": ").Append(i.Value).Append(i.Detail.Length > 0 ? "  - " + i.Detail : "").Append("\r\n");
            return sb.ToString();
        }
    }
}
