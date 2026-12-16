using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Bedrock
{
    // Command-line verbs for the managed-PC feature, kept out of the main Cli so this stays self-contained:
    //   Bedrock.exe /fleet-agent                    run the visible agent (logon task, rescue USB startnet)
    //   Bedrock.exe /fleet-server                   open the master console window
    //   Bedrock.exe /fleet-remove                   completely remove the agent from this PC
    //   Bedrock.exe /join <console> <code> [/quiet] [/notray]   join a console with an install link's code
    //   Bedrock.exe /deploy /image:<path> /disk:<n> [/wim] [/legacy] [/index:<n>]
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

            if (a0 == "join")
            {
                try { AttachConsole(-1); } catch (Exception) { }
                exitCode = RunJoin(args, isAdmin);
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

        // "Bedrock.exe /join <console address> <code> [/quiet] [/notray]", "Bedrock.exe /join <install link>", or a plain
        // double-click on a Bedrock-Join.exe downloaded from an install link (the address and code ride on the exe).
        // Without /quiet the person at the PC sees what is going to happen and has to say yes. /quiet is for an admin
        // running it from a script or a pushed install; the agent is exactly as visible either way.
        private static int RunJoin(string[] args, bool isAdmin)
        {
            string url = null, code = null;
            bool quiet = false, tray = true;
            List<string> plain = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                string k = a.ToLowerInvariant();
                if (k == "/quiet" || k == "-quiet") quiet = true;
                else if (k == "/notray" || k == "-notray") tray = false;
                else plain.Add(a);
            }
            if (plain.Count == 1) FleetJoin.ParseLink(plain[0], out url, out code);
            else if (plain.Count >= 2) { url = Fleet.NormalizeServerUrl(plain[0]); code = plain[1]; }
            if (url == null || code == null) FleetJoin.ReadTrailerFromFile(Application.ExecutablePath, out url, out code);
            if (url == null || code == null)
            {
                Tell(quiet, "Usage: Bedrock.exe /join <console address> <code>   (or open the install link the console made)");
                return 2;
            }

            if (!isAdmin)
            {
                // Installing the agent writes %ProgramData% and a logon task, so it needs admin rights. Ask once (UAC).
                try
                {
                    StringBuilder a = new StringBuilder("/join \"" + url + "\" \"" + code + "\"");
                    if (quiet) a.Append(" /quiet");
                    if (!tray) a.Append(" /notray");
                    Process.Start(new ProcessStartInfo(Application.ExecutablePath, a.ToString()) { UseShellExecute = true, Verb = "runas" });
                    return 0;
                }
                catch (Exception) { Tell(quiet, "Adding this PC needs administrator rights."); return 3; }
            }

            FleetSettings cur = FleetAgent.LoadConfig();
            if (cur.Enabled && string.Equals(Fleet.NormalizeServerUrl(cur.ServerUrl), url, StringComparison.OrdinalIgnoreCase))
            {
                Tell(quiet, "This PC is already managed by " + url + ". Nothing to do.");
                return 0;
            }

            bool dropIcon = true;
            if (!quiet)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (FleetJoinDialog d = new FleetJoinDialog(url, cur.Enabled ? cur.ServerUrl : null))
                {
                    if (d.ShowDialog() != DialogResult.OK) return 4;
                    tray = d.ShowTray; dropIcon = d.DropIcon;
                }
            }

            string err;
            FleetSettings s = FleetJoin.Redeem(url, code, out err);
            if (s == null) { Tell(quiet, "This PC could not join: " + err); return 1; }
            s.ShowTrayIcon = tray;
            s.DropDesktopIconOnDeploy = dropIcon;
            StringBuilder log = new StringBuilder();
            FleetAgent.Install(s, delegate(string line) { log.AppendLine(line); Say(line); });
            Tell(quiet, "This PC now belongs to the managed fleet at " + url + ".\r\n\r\n" +
                 "The agent runs as Bedrock.exe (you can see it in Task Manager)" + (tray ? " with a tray icon" : "") +
                 ", and a red banner shows on this screen whenever it is previewed or viewed from the console. " +
                 "To remove it, use the tray menu or Bedrock > This PC: managed fleet > Completely remove.");
            return 0;
        }

        private static void Tell(bool quiet, string text)
        {
            Say(text);
            if (!quiet) try { MessageBox.Show(text, "Bedrock - managed fleet", MessageBoxButtons.OK, MessageBoxIcon.Information); } catch (Exception) { }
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
                Say("Usage: Bedrock.exe /deploy /image:<path> /disk:<number> [/wim] [/legacy] [/index:<n>]");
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
