// Bedrock - back up, restore, copy and deploy Windows drives, and repair or recover a PC from its own rescue USB.
// (Called DriveCloner until December 2026; see Legacy.cs for what still works under the old name.)
//
// Needs:  Windows 10 / 11 (.NET Framework 4.5 or later, which is part of Windows).
// Build:  csc /target:winexe /optimize+ /win32icon:app.ico /win32manifest:app.manifest
//             /r:System.Management.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll
//             /r:System.Windows.Forms.dll /r:System.Drawing.dll Bedrock.cs
//
// Written for the C# 5 compiler in .NET Framework 4.x, so no newer language features are used.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

[assembly: System.Reflection.AssemblyTitle("Bedrock")]
[assembly: System.Reflection.AssemblyProduct("Bedrock")]
[assembly: System.Reflection.AssemblyDescription("Back up, restore, copy and deploy Windows drives; repair and recover PCs from a rescue USB")]
[assembly: System.Reflection.AssemblyVersion("1.5.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.5.0.0")]

namespace Bedrock
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static bool IsAdmin()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception) { return false; }
        }

        private static void RelaunchAsAdmin(string[] args)
        {
            StringBuilder a = new StringBuilder();
            foreach (string x in args) a.Append(a.Length > 0 ? " " : "").Append(x.IndexOf(' ') >= 0 ? "\"" + x + "\"" : x);
            ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, a.ToString());
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            Process.Start(psi);
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                try { SetProcessDPIAware(); } catch (Exception) { }
            }
            Legacy.MigrateUser();                    // settings saved under the app's old name (DriveCloner)
            if (IsAdmin()) Legacy.MigrateMachine();  // %ProgramData%, and removes the old scheduled-backup tasks
            Theme.PrepareFonts();
            // A Bedrock-Join.exe downloaded from a console's install link carries the console address + code after the
            // program; opened with no arguments it runs the (confirmed, visible) join instead of the app.
            if (args.Length == 0)
            {
                string joinUrl, joinCode;
                if (FleetJoin.ReadTrailerFromFile(Application.ExecutablePath, out joinUrl, out joinCode)) args = new string[] { "/join" };
            }
            // Command line (scripts, the rescue USB): Bedrock.exe /backup ... No window.
            if (Cli.Wants(args)) return Cli.Run(args, IsAdmin());
            // Managed fleet: /fleet-agent (the visible agent), /fleet-server (the console), /fleet-remove, /deploy ...
            int fleetCode;
            if (FleetCli.Handle(args, IsAdmin(), out fleetCode)) return fleetCode;
            // "/startmenu": write the rescue USB's categorized Start menu (ToolCatalog) and exit. No window.
            if (Array.Exists(args, delegate(string a) { return a.Equals("/startmenu", StringComparison.OrdinalIgnoreCase); }))
            {
                try { ToolCatalog.BuildStartMenu(null); return 0; } catch (Exception) { return 1; }
            }

            // "/updatefix-selftest <Windows root> <log>": the "Fix a bad update" reader on a copy of a real Windows (CI).
            if (Array.Exists(args, delegate(string a) { return a.Equals("/updatefix-selftest", StringComparison.OrdinalIgnoreCase); }))
                return UpdateFixSelfTest.RunCli(args);

            // "/undelete-selftest <drive> <expected.txt> <log>": "Recover deleted files" on a drive whose files were just deleted (CI).
            if (Array.Exists(args, delegate(string a) { return a.Equals("/undelete-selftest", StringComparison.OrdinalIgnoreCase); }))
                return UndeleteSelfTest.RunCli(args);

            // "/disktools-selftest <work folder> <log> [partitions] [boot] [bitlocker]": the disk-writing tools on real VHDs (CI).
            if (Array.Exists(args, delegate(string a) { return a.Equals("/disktools-selftest", StringComparison.OrdinalIgnoreCase); }))
                return DiskToolsSelfTest.RunCli(args);

            // "/offreg-selftest <Windows root> <log>": end-to-end check of the offline registry & policy editor (CI).
            if (Array.Exists(args, delegate(string a) { return a.Equals("/offreg-selftest", StringComparison.OrdinalIgnoreCase); }))
                return OfflineSelfTest.RunCli(args);

            // "/setpw-selftest <work folder> <log>": offline "Set password" on a real SAM (CI, elevated).
            if (Array.Exists(args, delegate(string a) { return a.Equals("/setpw-selftest", StringComparison.OrdinalIgnoreCase); }))
                return SetPwSelfTest.RunCli(args);

            // "/fleet-deploy-selftest [log]": the non-disruptive deployment logic (quiet-moment gate, deferred reboot,
            // job policy round trip, silent switches, launch commands). Pure logic - runs anywhere (CI).
            if (Array.Exists(args, delegate(string a) { return a.Equals("/fleet-deploy-selftest", StringComparison.OrdinalIgnoreCase); }))
                return FleetDeploySelfTest.RunCli(args);

            // "/fleet-console-selftest [log] [live]": operator permissions, install links, sites; with "live", a real console
            // + agent on this machine (join by link, held polls, previews only while the banner is up). CI runs it.
            if (Array.Exists(args, delegate(string x) { return x.Equals("/fleet-console-selftest", StringComparison.OrdinalIgnoreCase); }))
                return FleetConsoleSelfTest.RunCli(args);

            // "/setpw-boottest": in the booted rescue USB, run the offline Set/remove-admin flow against an attached
            // disk that carries the DC_SETPW_BOOTTEST.flag marker (CI PE boot test). No flag -> does nothing.
            if (Array.Exists(args, delegate(string a) { return a.Equals("/setpw-boottest", StringComparison.OrdinalIgnoreCase); }))
            {
                try { Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false); SetPwBootTest.RunIfFlagged(); } catch (Exception) { }
                return 0;
            }

            // "/desktop": the rescue USB's Windows-style desktop (taskbar, Start menu, icons). startnet.cmd starts it.
            if (Array.Exists(args, delegate(string a) { return a.Equals("/desktop", StringComparison.OrdinalIgnoreCase); }))
                return RescueDesktop.Run(args);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // .NET Framework 4.x defaults to old TLS/SSL that Microsoft's download servers reject. Enable TLS 1.2/1.3
            // globally so the ADK, Ventoy and Rescuezilla downloads can build a secure channel.
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072 | (SecurityProtocolType)12288; } catch (Exception) { }
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch (Exception) { }

            if (!IsAdmin())
            {
                try
                {
                    RelaunchAsAdmin(args);
                    return 0;
                }
                catch (Win32Exception)
                {
                    MessageBox.Show("Bedrock needs administrator rights so it can read and write drives directly.",
                        "Bedrock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }
            }

            // The registry & policy tools, "Fix a bad update" and "Recover deleted files" from the Start menu open on their own, without the main window.
            foreach (string a in args)
            {
                if (!a.StartsWith("/open:", StringComparison.OrdinalIgnoreCase)) continue;
                int editorPage = OfflineEditorForm.PageFor(a.Substring(6).Trim('"'));
                if (editorPage >= 0) { Application.Run(new OfflineEditorForm(editorPage)); return 0; }
                int fixPage = UpdateFixForm.PageFor(a.Substring(6).Trim('"'));
                if (fixPage >= 0) { Application.Run(new UpdateFixForm(fixPage)); return 0; }
                if (a.Substring(6).Trim('"').Equals("action:undelete", StringComparison.OrdinalIgnoreCase)) { Application.Run(new UndeleteForm()); return 0; }
            }

            MainForm main = new MainForm();
            foreach (string a in args)   // "/open:<target>" from a Start menu shortcut, e.g. /open:"page:Back up a drive"
                if (a.StartsWith("/open:", StringComparison.OrdinalIgnoreCase)) main.OpenOnStart = a.Substring(6).Trim('"');
            Application.Run(main);
            return 0;
        }
    }
}
