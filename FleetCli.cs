using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace DriveCloner
{
    // Command-line verbs for the managed-PC feature, kept out of the main Cli so this stays self-contained:
    //   DriveCloner.exe /fleet-agent                    run the visible agent (logon task, rescue USB startnet)
    //   DriveCloner.exe /fleet-server                   open the master console window
    //   DriveCloner.exe /fleet-remove                   completely remove the agent from this PC
    //   DriveCloner.exe /deploy /image:<path> /disk:<n> [/wim] [/legacy] [/index:<n>]
    //                                                   apply an image to a disk (used by the agent to run a pushed job)
    internal static class FleetCli
    {
        [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);
        private static void Say(string s) { try { Console.WriteLine(s); } catch (Exception) { } }

        public static bool Handle(string[] args, bool isAdmin, out int exitCode)
        {
            exitCode = 0;
            if (args == null || args.Length == 0) return false;
            string a0 = args[0].ToLowerInvariant().TrimStart('-', '/');

            if (a0 == "fleet-agent")
            {
                exitCode = FleetAgent.Run();
                return true;
            }

            if (a0 == "fleet-server")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try { Application.Run(new FleetServerForm()); } catch (Exception ex) { Say(ex.Message); exitCode = 1; }
                return true;
            }

            if (a0 == "fleet-remove")
            {
                try { AttachConsole(-1); } catch (Exception) { }
                FleetAgent.Uninstall(delegate(string s) { Say(s); });
                return true;
            }

            if (a0 == "deploy")
            {
                try { AttachConsole(-1); } catch (Exception) { }
                exitCode = RunDeploy(args, isAdmin);
                return true;
            }

            return false;
        }

        private static int RunDeploy(string[] args, bool isAdmin)
        {
            if (!isAdmin) { Say("/deploy needs administrator rights (it writes a whole disk)."); return 3; }
            string image = null, disk = null, index = "1";
            bool wim = false, legacy = false;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i], k = a, v = "";
                int c = a.IndexOf(':');
                if (c > 0) { k = a.Substring(0, c); v = a.Substring(c + 1).Trim('"'); }
                k = k.ToLowerInvariant().TrimStart('-', '/');
                switch (k)
                {
                    case "image": image = v; break;
                    case "disk": disk = v; break;
                    case "index": index = v; break;
                    case "wim": wim = true; break;
                    case "legacy": legacy = true; break;
                }
            }
            if (string.IsNullOrEmpty(image) || string.IsNullOrEmpty(disk))
            {
                Say("Usage: DriveCloner.exe /deploy /image:<path> /disk:<number> [/wim] [/legacy] [/index:<n>]");
                return 2;
            }
            int diskNum, idx;
            if (!int.TryParse(disk, NumberStyles.Integer, CultureInfo.InvariantCulture, out diskNum)) { Say("Bad /disk value."); return 2; }
            if (!int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx)) idx = 1;

            Say("Deploying " + image + " to disk " + diskNum + (wim ? " (.wim, index " + idx + ")" : " (raw image)") +
                (legacy ? ", Legacy/MBR boot" : ", UEFI boot") + " ...");
            try
            {
                int rc = MainForm.FleetDeploy(image, diskNum, wim, idx, legacy, delegate(string line) { Say(line); });
                Say(rc == 0 ? "Deploy finished OK." : "Deploy failed (code " + rc + ").");
                return rc;
            }
            catch (Exception ex) { Say("Deploy failed: " + ex.Message); return 1; }
        }
    }
}
