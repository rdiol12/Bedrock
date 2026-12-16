using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Bedrock
{
    // Who may do what in the fleet console, install links, and sites. Everything here is plain data + pure rules so the
    // self-test can check it without a network or a second PC.
    //
    // Operators: the console is opened by a Windows account. The first account to open it becomes its owner; the owner
    // adds other accounts (teachers, a second admin) and gives each one what they may do (view / deploy / manage) and
    // where (all PCs, some sites, some classes). A PC outside an operator's scope does not even show on their console.
    // This is a guard for a shared console PC, not a wall against a local administrator of that PC, who can edit the
    // files under %ProgramData% - the PR says so.

    [Flags]
    internal enum FleetPerm
    {
        None = 0,
        View = 1,      // see the PC's tile, details and a live screen preview / full screen view (banner shows on the PC)
        Deploy = 2,    // install software, deploy / copy an image, boot to PE, wake
        Manage = 4,    // set class / site, remove from the list, make install links for its own scope
    }

    internal sealed class FleetOperator
    {
        public string User = "";                     // Windows account, "DOMAIN\name" (case-insensitive)
        public bool Owner;                           // everything, everywhere, plus managing operators
        public FleetPerm Perms = FleetPerm.View;
        // Where the permissions apply. "*" = every PC; "site:<name>" = PCs at that site; "class:<name>" = PCs in that class.
        public readonly List<string> Scopes = new List<string>();

        public bool Can(FleetPerm p) { return Owner || (Perms & p) == p; }

        public bool InScope(string site, string cls)
        {
            if (Owner) return true;
            foreach (string s in Scopes)
            {
                if (s == "*") return true;
                if (s.StartsWith("site:", StringComparison.OrdinalIgnoreCase) && site.Length > 0 &&
                    string.Equals(s.Substring(5), site, StringComparison.OrdinalIgnoreCase)) return true;
                if (s.StartsWith("class:", StringComparison.OrdinalIgnoreCase) && cls.Length > 0 &&
                    string.Equals(s.Substring(6), cls, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public bool Can(FleetPerm p, FleetPc pc) { return pc != null && Can(p) && InScope(pc.Site, pc.Group); }

        // "View + deploy" style role name for the list.
        public string RoleText
        {
            get
            {
                if (Owner) return "Owner";
                if (Can(FleetPerm.Manage) && Can(FleetPerm.Deploy)) return "Full control";
                if (Can(FleetPerm.Deploy)) return "View + deploy";
                if (Can(FleetPerm.View)) return "View only";
                return "No access";
            }
        }

        public string ScopeText
        {
            get
            {
                if (Owner || Scopes.Contains("*")) return "All PCs";
                if (Scopes.Count == 0) return "Nothing";
                List<string> l = new List<string>();
                foreach (string s in Scopes)
                    l.Add(s.StartsWith("site:", StringComparison.OrdinalIgnoreCase) ? "Site " + s.Substring(5)
                        : s.StartsWith("class:", StringComparison.OrdinalIgnoreCase) ? s.Substring(6) : s);
                return string.Join(", ", l.ToArray());
            }
        }

        public string ToLine()
        {
            return Fleet.Enc(User) + "\t" + (Owner ? "1" : "0") + "\t" + ((int)Perms).ToString(CultureInfo.InvariantCulture) + "\t" +
                   Fleet.Enc(string.Join("|", Scopes.ToArray()));
        }

        public static FleetOperator FromLine(string line)
        {
            string[] c = (line ?? "").Split('\t');
            if (c.Length < 3 || c[0].Length == 0) return null;
            FleetOperator o = new FleetOperator { User = Fleet.Dec(c[0]), Owner = c[1] == "1" };
            int p;
            if (int.TryParse(c[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out p)) o.Perms = (FleetPerm)(p & 7);
            if (c.Length >= 4)
                foreach (string s in Fleet.Dec(c[3]).Split('|'))
                    if (s.Trim().Length > 0) o.Scopes.Add(s.Trim());
            return o;
        }
    }

    // The console's operator list (fleet-server\operators.txt).
    internal sealed class FleetAccess
    {
        public readonly List<FleetOperator> Operators = new List<FleetOperator>();
        private readonly string file;

        public FleetAccess(string folder) { file = folder == null ? null : Path.Combine(folder, "operators.txt"); }

        public static string CurrentUser()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    if (id != null && !string.IsNullOrEmpty(id.Name)) return id.Name;
            }
            catch (Exception) { }
            try { return Environment.UserDomainName + "\\" + Environment.UserName; } catch (Exception) { return "user"; }
        }

        public FleetOperator Find(string user)
        {
            foreach (FleetOperator o in Operators) if (string.Equals(o.User, user, StringComparison.OrdinalIgnoreCase)) return o;
            return null;
        }

        // The operator for this Windows account. With no operators yet, the first account to open the console is made
        // its owner (and saved), so a fresh console works exactly as before for the one admin who set it up.
        public FleetOperator SignIn(string user)
        {
            if (Operators.Count == 0)
            {
                FleetOperator first = new FleetOperator { User = user, Owner = true, Perms = FleetPerm.View | FleetPerm.Deploy | FleetPerm.Manage };
                first.Scopes.Add("*");
                Operators.Add(first);
                Save();
                return first;
            }
            return Find(user);
        }

        // Adds or replaces an operator. Refuses to remove the last owner (a console must always have one).
        public bool Put(FleetOperator o, out string error)
        {
            error = null;
            if (o == null || o.User.Trim().Length == 0) { error = "Enter the Windows account (for example LAB\\teacher or PC-NAME\\name)."; return false; }
            FleetOperator old = Find(o.User);
            if (old != null && old.Owner && !o.Owner && OwnerCount() == 1) { error = "This is the only owner. Make someone else an owner first."; return false; }
            if (old != null) Operators.Remove(old);
            Operators.Add(o);
            Save();
            return true;
        }

        public bool Remove(string user, out string error)
        {
            error = null;
            FleetOperator o = Find(user);
            if (o == null) return true;
            if (o.Owner && OwnerCount() == 1) { error = "A console needs at least one owner."; return false; }
            Operators.Remove(o);
            Save();
            return true;
        }

        private int OwnerCount() { int n = 0; foreach (FleetOperator o in Operators) if (o.Owner) n++; return n; }

        public void Load()
        {
            Operators.Clear();
            try
            {
                if (file == null || !File.Exists(file)) return;
                foreach (string line in File.ReadAllLines(file))
                {
                    if (line.StartsWith(";")) continue;
                    FleetOperator o = FleetOperator.FromLine(line);
                    if (o != null && Find(o.User) == null) Operators.Add(o);
                }
            }
            catch (Exception) { }
        }

        public void Save()
        {
            if (file == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                StringBuilder sb = new StringBuilder("; Bedrock fleet console operators: account, owner, permissions (1 view, 2 deploy, 4 manage), scopes\n");
                foreach (FleetOperator o in Operators) sb.Append(o.ToLine()).Append('\n');
                File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception) { }
        }
    }

    // An install link the console hands out. Whoever runs the agent from it joins this console without typing an
    // address or token, and lands in the link's class and site. A link can expire and can be limited to N PCs.
    internal sealed class FleetInvite
    {
        public string Code = Fleet.RandomPassword(12);
        public DateTime CreatedUtc = DateTime.UtcNow;
        public DateTime ExpiresUtc = DateTime.MaxValue;   // MaxValue = never
        public int MaxUses;                               // 0 = unlimited
        public int Uses;
        public string Group = "", Site = "", Note = "", CreatedBy = "";
        public bool Revoked;

        public bool Usable(DateTime nowUtc, out string why)
        {
            why = null;
            if (Revoked) { why = "this install link was turned off on the console"; return false; }
            if (nowUtc >= ExpiresUtc) { why = "this install link has expired - ask for a new one"; return false; }
            if (MaxUses > 0 && Uses >= MaxUses) { why = "this install link has already been used for " + MaxUses + " PC(s)"; return false; }
            return true;
        }

        public string StateText(DateTime nowUtc)
        {
            string why;
            if (!Usable(nowUtc, out why))
                return Revoked ? "Turned off" : nowUtc >= ExpiresUtc ? "Expired" : "Used up";
            string left = ExpiresUtc == DateTime.MaxValue ? "never expires" : "expires " + ExpiresUtc.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture);
            return (MaxUses > 0 ? Uses + " of " + MaxUses + " used" : Uses + " used") + " · " + left;
        }

        public string ToLine()
        {
            return string.Join("\t", new string[] {
                Fleet.Enc(Code), CreatedUtc.Ticks.ToString(CultureInfo.InvariantCulture), ExpiresUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                MaxUses.ToString(CultureInfo.InvariantCulture), Uses.ToString(CultureInfo.InvariantCulture),
                Fleet.Enc(Group), Fleet.Enc(Site), Fleet.Enc(Note), Fleet.Enc(CreatedBy), Revoked ? "1" : "0" });
        }

        public static FleetInvite FromLine(string line)
        {
            string[] c = (line ?? "").Split('\t');
            if (c.Length < 10 || c[0].Length == 0) return null;
            FleetInvite i = new FleetInvite { Code = Fleet.Dec(c[0]) };
            long t;
            if (long.TryParse(c[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) i.CreatedUtc = new DateTime(t, DateTimeKind.Utc);
            if (long.TryParse(c[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out t)) i.ExpiresUtc = new DateTime(t, DateTimeKind.Utc);
            int.TryParse(c[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out i.MaxUses);
            int.TryParse(c[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out i.Uses);
            i.Group = Fleet.Dec(c[5]); i.Site = Fleet.Dec(c[6]); i.Note = Fleet.Dec(c[7]); i.CreatedBy = Fleet.Dec(c[8]);
            i.Revoked = c[9] == "1";
            return i;
        }
    }

    // How an install link reaches a PC. The console serves http://<console>:<port>/join/<code>: a small page with a
    // download of Bedrock.exe that has the console address and the code appended after the end of the program (Windows
    // ignores bytes after the PE image, so it runs as the normal app). Double-clicking it asks the person at the PC to
    // confirm, then enrols - visible agent, banner, Task Manager, exactly as a ticked enrolment. Admins can script the
    // same thing with "Bedrock.exe /join <console address> <code>".
    internal static class FleetJoin
    {
        private const string Magic = "BEDROCK-JOIN-V1 ";
        private const string End = " END\n";

        public static string LinkFor(string serverUrl, string code) { return Fleet.NormalizeServerUrl(serverUrl) + "join/" + code; }

        // Parses "http://host:port/join/CODE" (or a bare code) into the console URL and the code.
        public static bool ParseLink(string text, out string serverUrl, out string code)
        {
            serverUrl = null; code = null;
            if (string.IsNullOrEmpty(text)) return false;
            text = text.Trim();
            int j = text.IndexOf("/join/", StringComparison.OrdinalIgnoreCase);
            if (j < 0) return false;
            serverUrl = Fleet.NormalizeServerUrl(text.Substring(0, j));
            code = text.Substring(j + 6).Split('/', '?', '#')[0].Trim();
            return serverUrl.Length > 0 && code.Length > 0;
        }

        public static byte[] Trailer(string serverUrl, string code)
        {
            return Encoding.ASCII.GetBytes("\n" + Magic + Fleet.Enc(serverUrl) + " " + Fleet.Enc(code) + End);
        }

        // The program bytes without any join trailer (so a console run from a join download serves a clean copy).
        public static byte[] StripTrailer(byte[] exe)
        {
            int at = TrailerStart(exe);
            if (at < 0) return exe;
            byte[] r = new byte[at];
            Array.Copy(exe, r, at);
            return r;
        }

        public static byte[] WithTrailer(byte[] exe, string serverUrl, string code)
        {
            byte[] clean = StripTrailer(exe), t = Trailer(serverUrl, code);
            byte[] r = new byte[clean.Length + t.Length];
            Array.Copy(clean, r, clean.Length);
            Array.Copy(t, 0, r, clean.Length, t.Length);
            return r;
        }

        private static int TrailerStart(byte[] b)
        {
            if (b == null || b.Length < 32) return -1;
            byte[] end = Encoding.ASCII.GetBytes(End);
            for (int k = 0; k < end.Length; k++) if (b[b.Length - end.Length + k] != end[k]) return -1;
            int from = Math.Max(0, b.Length - 2048);
            string tail = Encoding.ASCII.GetString(b, from, b.Length - from);
            int m = tail.LastIndexOf("\n" + Magic, StringComparison.Ordinal);
            return m < 0 ? -1 : from + m;
        }

        public static bool ReadTrailer(byte[] b, out string serverUrl, out string code)
        {
            serverUrl = null; code = null;
            int at = TrailerStart(b);
            if (at < 0) return false;
            string s = Encoding.ASCII.GetString(b, at + 1 + Magic.Length, b.Length - at - 1 - Magic.Length - End.Length);
            string[] p = s.Split(' ');
            if (p.Length != 2) return false;
            serverUrl = Fleet.Dec(p[0]); code = Fleet.Dec(p[1]);
            return serverUrl.Length > 0 && code.Length > 0;
        }

        // Reads only the last 2 KB of a (large) exe for the trailer.
        public static bool ReadTrailerFromFile(string exe, out string serverUrl, out string code)
        {
            serverUrl = null; code = null;
            try
            {
                using (FileStream f = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int n = (int)Math.Min(2048, f.Length);
                    byte[] b = new byte[n];
                    f.Seek(-n, SeekOrigin.End);
                    int got = 0;
                    while (got < n) { int r = f.Read(b, got, n - got); if (r <= 0) break; got += r; }
                    return ReadTrailer(b, out serverUrl, out code);
                }
            }
            catch (Exception) { return false; }
        }

        // Copies an exe without its join trailer (the installed agent copy must not re-run the join when opened).
        public static void CopyClean(string from, string to)
        {
            File.WriteAllBytes(to, StripTrailer(File.ReadAllBytes(from)));
        }

        // Asks the console to accept this PC with the link's code. On success returns settings ready for Install.
        public static FleetSettings Redeem(string serverUrl, string code, out string error)
        {
            error = null;
            string url = Fleet.NormalizeServerUrl(serverUrl);
            string body = "code=" + Fleet.Enc(code) + "&id=" + Fleet.Enc(Fleet.MachineId()) + "&name=" + Fleet.Enc(Fleet.PcName()) +
                          "&model=" + Fleet.Enc(Fleet.PcModel()) + "&os=" + Fleet.Enc(Fleet.OsText()) + "&mac=" + Fleet.Enc(Fleet.PrimaryMac());
            string reply;
            try
            {
                using (System.Net.WebClient w = new System.Net.WebClient())
                {
                    w.Headers[System.Net.HttpRequestHeader.ContentType] = "application/x-www-form-urlencoded";
                    reply = w.UploadString(url + "api/join", "POST", body);
                }
            }
            catch (Exception ex) { error = "Could not reach the console at " + url + ": " + ex.Message; return null; }
            return ParseRedeemReply(url, reply, out error);
        }

        // "OK\ntoken=...\nid=...\nclass=...\nsite=..." or "ERR <reason>".
        public static FleetSettings ParseRedeemReply(string url, string reply, out string error)
        {
            error = null;
            reply = (reply ?? "").Replace("\r", "");
            if (!reply.StartsWith("OK")) { error = reply.StartsWith("ERR ") ? reply.Substring(4).Trim() : "The console gave an unexpected answer."; return null; }
            FleetSettings s = new FleetSettings { Enabled = true, ServerUrl = url };
            foreach (string line in reply.Split('\n'))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq), v = Fleet.Dec(line.Substring(eq + 1));
                if (k == "token") s.Token = v;
                else if (k == "id") s.PcId = v;
            }
            if (s.Token.Length == 0) { error = "The console did not hand out a token."; return null; }
            return s;
        }
    }
}
