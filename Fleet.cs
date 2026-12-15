using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Bedrock
{
    // "Managed PC" / fleet control. One PC runs the master console (FleetServer / FleetServerForm); any number of PCs
    // run a small visible agent (FleetAgent) that registers to the console, shows its screen on request and runs the
    // deploy / copy-WIM jobs the console pushes. The agent is deliberately NOT hidden: it shows in Task Manager, it has
    // a tray icon, enrolment is an opt-in tick, and a banner appears on the PC while its screen is being viewed. That is
    // the difference between remote help and a RAT, and the line we hold.
    //
    // Everything the agent needs lives in a "fleet" folder next to Bedrock.exe and, once installed, a copy under
    // %ProgramData%\Bedrock\fleet-agent. Config is fleet\fleet.ini. Nothing enrols a PC without the user ticking the
    // box; "Completely remove" (FleetAgent.Uninstall) takes all of it back off.
    internal sealed class FleetSettings
    {
        public bool Enabled;
        public string ServerUrl = "";   // e.g. http://192.168.1.10:47600/
        public string Token = "";       // shared enrolment secret; the console shows it
        public string PcId = "";         // stable per-PC id
        public string PcName = "";
        public string VncPassword = "";  // random, set once; the console uses it to open the screen
        public bool DropDesktopIconOnDeploy = true;
        // When false the agent runs with no tray icon - but it is STILL a normal, named Bedrock.exe process in Task
        // Manager, and the "being viewed" banner still shows while its screen is open. It is never hidden or silent.
        public bool ShowTrayIcon = true;

        public static FleetSettings Load(string folder)
        {
            FleetSettings s = new FleetSettings();
            try
            {
                string f = Path.Combine(folder, Fleet.IniName);
                if (!File.Exists(f)) return s;
                foreach (string raw in File.ReadAllLines(f))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0 || raw.TrimStart().StartsWith(";")) continue;
                    string k = raw.Substring(0, eq).Trim().ToLowerInvariant(), v = raw.Substring(eq + 1).Trim();
                    if (k == "enabled") s.Enabled = v == "1";
                    else if (k == "server") s.ServerUrl = v;
                    else if (k == "token") s.Token = v;
                    else if (k == "id") s.PcId = v;
                    else if (k == "name") s.PcName = v;
                    else if (k == "dropicon") s.DropDesktopIconOnDeploy = v != "0";
                    else if (k == "tray") s.ShowTrayIcon = v != "0";
                    else if (k == "vncpw64")
                    {
                        try { s.VncPassword = Encoding.UTF8.GetString(Convert.FromBase64String(v)); } catch (Exception) { }
                    }
                }
            }
            catch (Exception) { }
            return s;
        }

        public void Save(string folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, Fleet.IniName),
                "; Bedrock - managed PC (fleet) settings. Change them in Bedrock, not by hand.\r\n" +
                "; The agent is visible on purpose: it shows in Task Manager and the tray, and a banner shows while the\r\n" +
                "; screen is being viewed. The VNC password below is only encoded; it is used to open this PC's screen.\r\n" +
                "enabled=" + (Enabled ? "1" : "0") + "\r\n" +
                "server=" + (ServerUrl ?? "") + "\r\n" +
                "token=" + (Token ?? "") + "\r\n" +
                "id=" + (PcId ?? "") + "\r\n" +
                "name=" + (PcName ?? "") + "\r\n" +
                "dropicon=" + (DropDesktopIconOnDeploy ? "1" : "0") + "\r\n" +
                "tray=" + (ShowTrayIcon ? "1" : "0") + "\r\n" +
                "vncpw64=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(VncPassword ?? "")) + "\r\n",
                Encoding.ASCII);
        }

        // Fills in a stable id, a name and a VNC password the first time, and saves if anything was missing.
        public void EnsureIdentity(string folder)
        {
            bool changed = false;
            if (string.IsNullOrEmpty(PcId)) { PcId = Fleet.MachineId(); changed = true; }
            if (string.IsNullOrEmpty(PcName)) { PcName = Fleet.PcName(); changed = true; }
            if (string.IsNullOrEmpty(VncPassword)) { VncPassword = Fleet.RandomPassword(8); changed = true; }
            if (changed) try { Save(folder); } catch (Exception) { }
        }
    }

    internal static class Fleet
    {
        public const string FolderName = "fleet";
        public const string IniName = "fleet.ini";
        public const int DefaultPort = 47600;
        public const int VncPort = 5900;
        public const string AgentTaskName = "\\Bedrock\\Fleet agent";
        public const string AgentDirName = "fleet-agent";   // under %ProgramData%\Bedrock

        public static string FolderFor(string appExe) { return Path.Combine(Path.GetDirectoryName(appExe) ?? ".", FolderName); }
        public static string AppFolder { get { return FolderFor(Application.ExecutablePath); } }

        // %ProgramData%\Bedrock\fleet-agent - where the installed agent and its exe live (survives the USB being pulled).
        public static string InstalledDir
        {
            get
            {
                string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                return Path.Combine(Path.Combine(pd, "Bedrock"), AgentDirName);
            }
        }

        public static bool IsWinPe()
        {
            try { return WinPeBuilder.IsWinPe(); } catch (Exception) { return false; }
        }

        public static string PcName()
        {
            try { return Environment.MachineName; } catch (Exception) { return "PC"; }
        }

        // A stable id for this PC: the Windows MachineGuid when we can read it, else a random id we keep in fleet.ini.
        public static string MachineId()
        {
            try
            {
                using (RegistryKey k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                                                  .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                    if (k != null)
                    {
                        object v = k.GetValue("MachineGuid");
                        if (v != null && v.ToString().Length > 0) return v.ToString();
                    }
            }
            catch (Exception) { }
            return Guid.NewGuid().ToString("N");
        }

        public static string PcModel()
        {
            try
            {
                using (System.Management.ManagementObjectSearcher s =
                    new System.Management.ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem"))
                    foreach (System.Management.ManagementObject o in s.Get())
                    {
                        string man = (o["Manufacturer"] ?? "").ToString().Trim();
                        string mod = (o["Model"] ?? "").ToString().Trim();
                        string both = (man + " " + mod).Trim();
                        if (both.Length > 0) return both;
                    }
            }
            catch (Exception) { }
            return "";
        }

        public static string OsText()
        {
            try { return IsWinPe() ? "Rescue USB (WinPE)" : Environment.OSVersion.VersionString; }
            catch (Exception) { return ""; }
        }

        public static List<string> LocalIps()
        {
            List<string> ips = new List<string>();
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        string a = u.Address.ToString();
                        if (a.StartsWith("169.254.") || a == "127.0.0.1") continue;
                        if (!ips.Contains(a)) ips.Add(a);
                    }
                }
            }
            catch (Exception) { }
            return ips;
        }

        // The MAC of the active wired interface we would wake with Wake-on-LAN (Ethernet preferred over Wi-Fi), as
        // "AA-BB-CC-DD-EE-FF". The console stores it so it can wake this PC while it is powered off.
        public static string PrimaryMac()
        {
            string wifi = "";
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    byte[] b = n.GetPhysicalAddress().GetAddressBytes();
                    if (b == null || b.Length != 6) continue;
                    string mac = BitConverter.ToString(b);   // "AA-BB-CC-DD-EE-FF"
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet && n.OperationalStatus == OperationalStatus.Up) return mac;
                    if (wifi.Length == 0 && n.OperationalStatus == OperationalStatus.Up) wifi = mac;
                }
            }
            catch (Exception) { }
            return wifi;
        }

        private static readonly char[] PwChars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789".ToCharArray();
        public static string RandomPassword(int len)
        {
            byte[] b = new byte[len];
            using (RNGCryptoServiceProvider r = new RNGCryptoServiceProvider()) r.GetBytes(b);
            StringBuilder sb = new StringBuilder(len);
            for (int i = 0; i < len; i++) sb.Append(PwChars[b[i] % PwChars.Length]);
            return sb.ToString();
        }

        // Normalises a console address a user types ("192.168.1.10", "192.168.1.10:47600", "http://host/") into a base URL.
        public static string NormalizeServerUrl(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            if (s.IndexOf("://", StringComparison.Ordinal) < 0) s = "http://" + s;
            if (s.IndexOf(':', s.IndexOf("://", StringComparison.Ordinal) + 3) < 0) s = s.TrimEnd('/') + ":" + DefaultPort;
            if (!s.EndsWith("/")) s += "/";
            return s;
        }

        // ---- tiny form-encoding used by the agent<->console protocol (text only, no JSON dependency) ----
        public static string Enc(string s) { return Uri.EscapeDataString(s ?? ""); }
        public static string Dec(string s) { try { return Uri.UnescapeDataString(s ?? ""); } catch (Exception) { return s ?? ""; } }

        public static Dictionary<string, string> ParseForm(string body)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(body)) return d;
            foreach (string pair in body.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                if (eq < 0) d[Dec(pair)] = "";
                else d[Dec(pair.Substring(0, eq))] = Dec(pair.Substring(eq + 1));
            }
            return d;
        }

        public static string Get(Dictionary<string, string> d, string k)
        {
            string v;
            return d != null && d.TryGetValue(k, out v) ? v : "";
        }

        // The TightVNC password scheme the rescue-USB boot script already uses (verified): 8-byte plaintext, DES-ECB,
        // no padding, the well-known fixed key, zero IV. Written to HKCU/HKLM SOFTWARE\TightVNC\Server\Password.
        public static byte[] VncPasswordBlob(string p)
        {
            byte[] plain = new byte[8];
            byte[] src = Encoding.ASCII.GetBytes(p ?? "");
            Array.Copy(src, plain, Math.Min(8, src.Length));
            using (DESCryptoServiceProvider des = new DESCryptoServiceProvider())
            {
                des.Mode = CipherMode.ECB;
                des.Padding = PaddingMode.None;
                byte[] key = { 0xE8, 0x4A, 0xD6, 0x60, 0xC4, 0x72, 0x1A, 0xE0 };
                using (ICryptoTransform enc = des.CreateEncryptor(key, new byte[8]))
                    return enc.TransformFinalBlock(plain, 0, 8);
            }
        }
    }
}
