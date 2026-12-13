using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DriveCloner
{
    // A network path split into its parts: \\host\share\rest. Share and Rest may be empty.
    internal sealed class SmbPath
    {
        public string Host = "";
        public string Share = "";
        public string Rest = "";

        public string Unc { get { return Build(Host); } }

        // The same path with the host swapped (for example for its IP address).
        public string Build(string host)
        {
            string s = "\\\\" + host;
            if (Share.Length > 0) s += "\\" + Share;
            if (Rest.Length > 0) s += "\\" + Rest;
            return s;
        }

        // Accepts what people actually type: \\pc\share, \\pc, pc, pc\share, //pc/share, smb://pc/share, \\pc\share\folder.
        // Returns null when there is no usable host name in it.
        public static SmbPath Parse(string text)
        {
            string t = (text ?? "").Trim().Trim('"').Trim();
            if (t.StartsWith("smb:", StringComparison.OrdinalIgnoreCase)) t = t.Substring(4);
            t = t.Replace('/', '\\').TrimStart('\\').TrimEnd('\\');
            if (t.Length == 0) return null;
            string[] parts = t.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;
            SmbPath p = new SmbPath();
            p.Host = parts[0].Trim();
            if (p.Host.Length == 0 || p.Host.IndexOfAny(new char[] { ' ', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
            {
                // A drive path (C:\...) or junk, not a server. IPv6 literals are not supported here (use \\IPv4 or a name).
                return null;
            }
            if (parts.Length > 1) p.Share = parts[1].Trim();
            if (parts.Length > 2) p.Rest = string.Join("\\", parts, 2, parts.Length - 2);
            return p;
        }
    }

    // A PC or NAS found on the network that answers on the file-sharing port (445).
    internal sealed class SmbServer
    {
        public IPAddress Address;
        public string Name = "";     // its NetBIOS / computer name, "" when it did not say
        public string Domain = "";   // workgroup or domain, when known

        public override string ToString()
        {
            return (Name.Length > 0 ? Name + "   (" + Address + ")" : Address.ToString()) +
                   (Domain.Length > 0 && !string.Equals(Domain, Name, StringComparison.OrdinalIgnoreCase) ? "   - " + Domain : "");
        }
    }

    // Finds file servers by NAME without relying on Windows' own name lookup. In the rescue USB (WinPE) the LLMNR and
    // mDNS lookups that let a normal Windows find "\\Ron-pc" on a home network don't happen, and a home router's DNS
    // rarely knows PC names. This asks the network directly, all at once:
    //   1. Windows' own lookup (DNS, and whatever else the OS does) - the only one that knows a domain/company DNS name;
    //   2. NetBIOS name query (UDP 137 broadcast) - answered by Windows PCs with file sharing on, and by Samba/NAS boxes;
    //   3. LLMNR (UDP 5355 multicast) - answered by Windows Vista and later;
    //   4. mDNS for name.local (UDP 5353 multicast) - answered by Windows 10/11, macOS, Linux and most NAS boxes;
    // and if none answers, 5. scans this PC's subnet for port 445 and asks each server its own name over SMB itself
    // (the NTLM challenge carries the computer name), which works whenever the share could be used at all.
    internal static class SmbFinder
    {
        public sealed class Resolved
        {
            public IPAddress Address;   // null when not found
            public string Via = "";      // how it was found, for the status line
            public bool OsCanResolve;    // Windows itself resolved the name, so it can be used as-is
        }

        public static bool IsIPv4(string host)
        {
            IPAddress a;
            return IPAddress.TryParse(host, out a) && a.AddressFamily == AddressFamily.InterNetwork && host.Split('.').Length == 4;
        }

        // Finds the IPv4 address for a PC name. Never throws. Takes up to ~2 s, plus up to ~4 s more for the subnet scan.
        public static Resolved Resolve(string host)
        {
            Resolved r = new Resolved();
            host = (host ?? "").Trim();
            if (host.Length == 0) return r;
            if (IsIPv4(host)) { r.Address = IPAddress.Parse(host); r.Via = "IP address"; r.OsCanResolve = true; return r; }

            object gate = new object();
            IPAddress found = null; string via = null; bool osOk = false;
            int pending = 0;
            ManualResetEvent done = new ManualResetEvent(false);
            Action<string, Func<IPAddress>> start = delegate(string name, Func<IPAddress> f)
            {
                Interlocked.Increment(ref pending);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    IPAddress a = null;
                    try { a = f(); } catch (Exception) { }
                    lock (gate)
                    {
                        if (a != null && name == "DNS") osOk = true;
                        if (a != null && found == null) { found = a; via = name; }
                    }
                    if (a != null || Interlocked.Decrement(ref pending) == 0) done.Set();
                });
            };

            string shortName = host.Split('.')[0];
            bool dotted = host.IndexOf('.') >= 0;
            start("DNS", delegate { return OsLookup(host, 2500); });
            if (!dotted || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            {
                if (shortName.Length <= 15) start("NetBIOS", delegate { return NetBiosQuery(shortName, 1800); });
                start("LLMNR", delegate { return MulticastDnsQuery(shortName, false, 1800); });
                start("mDNS", delegate { return MulticastDnsQuery(shortName + ".local", true, 1800); });
            }
            done.WaitOne(2700);
            IPAddress hit; string hitVia; bool hitOs;
            lock (gate) { hit = found; hitVia = via; hitOs = osOk; }
            if (hit != null)
            {
                // A broadcast answered first: check whether Windows can resolve the name too. If so, the name is used
                // as-is (keeps Kerberos/domain sign-in working); if not, the IP address is used to connect.
                if (!hitOs) { try { hitOs = OsLookup(host, 300) != null; } catch (Exception) { } }
                r.Address = hit; r.Via = hitVia; r.OsCanResolve = hitOs; return r;
            }

            // Nothing answered: look for SMB servers on this subnet and ask each one its name.
            foreach (SmbServer s in FindServers(3500))
                if (string.Equals(s.Name, shortName, StringComparison.OrdinalIgnoreCase))
                { r.Address = s.Address; r.Via = "network scan"; return r; }
            return r;
        }

        // Windows' own resolver (DNS, hosts file; on a full Windows also LLMNR/NetBIOS). IPv4 only.
        private static IPAddress OsLookup(string host, int timeoutMs)
        {
            IAsyncResult ar = Dns.BeginGetHostAddresses(host, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return null;
            foreach (IPAddress a in Dns.EndGetHostAddresses(ar))
                if (a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)) return a;
            return null;
        }

        // ---- this PC's IPv4 networks ----

        internal sealed class LocalNet { public IPAddress Ip; public IPAddress Mask; public IPAddress Broadcast; }

        internal static List<LocalNet> LocalNetworks()
        {
            List<LocalNet> list = new List<LocalNet>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation u in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(u.Address)) continue;
                        byte[] ip = u.Address.GetAddressBytes();
                        if (ip[0] == 169 && ip[1] == 254) continue;   // no DHCP answer: not a real network
                        IPAddress mask = null;
                        try { mask = u.IPv4Mask; } catch (Exception) { }
                        if (mask == null || mask.Equals(IPAddress.Any)) mask = IPAddress.Parse("255.255.255.0");
                        byte[] m = mask.GetAddressBytes(), b = new byte[4];
                        for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~m[i]);
                        LocalNet n = new LocalNet(); n.Ip = u.Address; n.Mask = mask; n.Broadcast = new IPAddress(b);
                        list.Add(n);
                    }
                }
            }
            catch (Exception) { }
            return list;
        }

        // ---- NetBIOS (NBNS, RFC 1002) ----

        // First-level encoding of a NetBIOS name: 15 chars padded with spaces + a 1-byte suffix, each nibble + 'A'.
        private static byte[] NbName(string name, byte suffix)
        {
            byte[] raw = new byte[16];
            string n = name.ToUpperInvariant();
            for (int i = 0; i < 15; i++) raw[i] = (byte)(i < n.Length ? n[i] : ' ');
            if (name == "*") { for (int i = 1; i < 15; i++) raw[i] = 0; }
            raw[15] = suffix;
            byte[] enc = new byte[34];
            enc[0] = 32;
            for (int i = 0; i < 16; i++) { enc[1 + 2 * i] = (byte)('A' + (raw[i] >> 4)); enc[2 + 2 * i] = (byte)('A' + (raw[i] & 0xF)); }
            enc[33] = 0;
            return enc;
        }

        private static byte[] NbPacket(ushort id, ushort flags, byte[] encName, ushort qtype)
        {
            byte[] p = new byte[12 + 34 + 4];
            p[0] = (byte)(id >> 8); p[1] = (byte)id; p[2] = (byte)(flags >> 8); p[3] = (byte)flags;
            p[5] = 1;   // one question
            Buffer.BlockCopy(encName, 0, p, 12, 34);
            p[46] = (byte)(qtype >> 8); p[47] = (byte)qtype; p[49] = 1;   // class IN
            return p;
        }

        // Broadcast "who is NAME?" on every local network (and to the all-ones address). Returns the first IPv4 answer.
        internal static IPAddress NetBiosQuery(string name, int timeoutMs)
        {
            ushort id = (ushort)new Random().Next(1, 65535);
            using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
                s.Bind(new IPEndPoint(IPAddress.Any, 0));
                List<IPEndPoint> targets = new List<IPEndPoint>();
                foreach (LocalNet n in LocalNetworks()) targets.Add(new IPEndPoint(n.Broadcast, 137));
                targets.Add(new IPEndPoint(IPAddress.Broadcast, 137));
                // Ask for the file-server name (<20>) and the workstation name (<00>): a PC with sharing on has both.
                foreach (byte suffix in new byte[] { 0x20, 0x00 })
                {
                    byte[] q = NbPacket(id, 0x0110, NbName(name, suffix), 0x0020);   // RD + broadcast, type NB
                    foreach (IPEndPoint ep in targets) { try { s.SendTo(q, ep); } catch (Exception) { } }
                }
                DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                byte[] buf = new byte[1500];
                while (true)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return null;
                    s.ReceiveTimeout = left;
                    int got;
                    try { EndPoint from = new IPEndPoint(IPAddress.Any, 0); got = s.ReceiveFrom(buf, ref from); }
                    catch (SocketException) { return null; }
                    // Positive answer: our id, response bit, rcode 0, one answer; the address list starts at 12+34+10+2.
                    if (got < 62 || buf[0] != (byte)(id >> 8) || buf[1] != (byte)id || (buf[2] & 0x80) == 0 || (buf[3] & 0x0F) != 0) continue;
                    if (buf[7] == 0 && buf[6] == 0) continue;
                    byte[] ip = new byte[4];
                    Buffer.BlockCopy(buf, 58, ip, 0, 4);
                    IPAddress a = new IPAddress(ip);
                    if (!a.Equals(IPAddress.Any)) return a;
                }
            }
        }

        // Asks one host for its NetBIOS names (node status, "nbtstat -A"). Returns name and workgroup, or null.
        internal static string[] NetBiosNodeStatus(IPAddress host, int timeoutMs)
        {
            ushort id = (ushort)new Random().Next(1, 65535);
            using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Bind(new IPEndPoint(IPAddress.Any, 0));
                s.SendTo(NbPacket(id, 0x0000, NbName("*", 0x00), 0x0021), new IPEndPoint(host, 137));
                byte[] buf = new byte[2048];
                DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (true)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return null;
                    s.ReceiveTimeout = left;
                    int got;
                    try { EndPoint from = new IPEndPoint(IPAddress.Any, 0); got = s.ReceiveFrom(buf, ref from); }
                    catch (SocketException) { return null; }
                    if (got < 57 || buf[0] != (byte)(id >> 8) || buf[1] != (byte)id || (buf[2] & 0x80) == 0) continue;
                    int count = buf[56], pos = 57;
                    string name = "", group = "";
                    for (int i = 0; i < count && pos + 18 <= got; i++, pos += 18)
                    {
                        string n = Encoding.ASCII.GetString(buf, pos, 15).Trim(' ', '\0');
                        byte suffix = buf[pos + 15];
                        bool isGroup = (buf[pos + 16] & 0x80) != 0;
                        if (suffix == 0x00 && !isGroup && name.Length == 0) name = n;
                        if (suffix == 0x20 && !isGroup && name.Length == 0) name = n;
                        if (suffix == 0x00 && isGroup && group.Length == 0) group = n;
                    }
                    return name.Length > 0 ? new string[] { name, group } : null;
                }
            }
        }

        // ---- LLMNR (RFC 4795) and mDNS (RFC 6762) - both use DNS-format packets ----

        private static byte[] DnsQuestion(ushort id, string name, bool unicastResponse)
        {
            List<byte> p = new List<byte>();
            p.Add((byte)(id >> 8)); p.Add((byte)id); p.Add(0); p.Add(0);
            p.Add(0); p.Add(1); p.Add(0); p.Add(0); p.Add(0); p.Add(0); p.Add(0); p.Add(0);
            foreach (string label in name.Split('.'))
            {
                byte[] l = Encoding.UTF8.GetBytes(label);
                if (l.Length == 0 || l.Length > 63) continue;
                p.Add((byte)l.Length); p.AddRange(l);
            }
            p.Add(0);
            p.Add(0); p.Add(1);                                    // type A
            p.Add((byte)(unicastResponse ? 0x80 : 0)); p.Add(1);   // class IN (+ the mDNS "answer me directly" bit)
            return p.ToArray();
        }

        private static int SkipDnsName(byte[] b, int pos, int len)
        {
            while (pos < len)
            {
                int l = b[pos];
                if (l == 0) return pos + 1;
                if ((l & 0xC0) == 0xC0) return pos + 2;
                pos += l + 1;
            }
            return len;
        }

        // First A record in a DNS response, or null.
        internal static IPAddress FirstARecord(byte[] b, int len)
        {
            if (len < 12 || (b[2] & 0x80) == 0 || (b[3] & 0x0F) != 0) return null;
            int qd = (b[4] << 8) | b[5], an = (b[6] << 8) | b[7];
            int pos = 12;
            for (int i = 0; i < qd; i++) pos = SkipDnsName(b, pos, len) + 4;
            for (int i = 0; i < an && pos < len; i++)
            {
                pos = SkipDnsName(b, pos, len);
                if (pos + 10 > len) return null;
                int type = (b[pos] << 8) | b[pos + 1], rdlen = (b[pos + 8] << 8) | b[pos + 9];
                pos += 10;
                if (type == 1 && rdlen == 4 && pos + 4 <= len)
                {
                    byte[] ip = new byte[4]; Buffer.BlockCopy(b, pos, ip, 0, 4);
                    return new IPAddress(ip);
                }
                pos += rdlen;
            }
            return null;
        }

        // LLMNR: 224.0.0.252:5355. mDNS: 224.0.0.251:5353 (sent from a random port, so it is a "legacy unicast" query and
        // the answer comes straight back to us). Sent once from each local address so every network is asked.
        internal static IPAddress MulticastDnsQuery(string name, bool mdns, int timeoutMs)
        {
            IPEndPoint group = mdns ? new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353) : new IPEndPoint(IPAddress.Parse("224.0.0.252"), 5355);
            ushort id = (ushort)new Random().Next(1, 65535);
            byte[] q = DnsQuestion(id, name, mdns);
            List<Socket> socks = new List<Socket>();
            try
            {
                List<IPAddress> locals = new List<IPAddress>();
                foreach (LocalNet n in LocalNetworks()) locals.Add(n.Ip);
                if (locals.Count == 0) locals.Add(IPAddress.Any);
                foreach (IPAddress local in locals)
                {
                    try
                    {
                        Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        socks.Add(s);
                        s.Bind(new IPEndPoint(local, 0));
                        s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
                        if (!local.Equals(IPAddress.Any))
                            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                        s.SendTo(q, group);
                    }
                    catch (Exception) { }
                }
                DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                byte[] buf = new byte[4096];
                while (true)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0 || socks.Count == 0) return null;
                    List<Socket> ready = new List<Socket>(socks);
                    try { Socket.Select(ready, null, null, Math.Min(left, 2000) * 1000); } catch (Exception) { return null; }
                    foreach (Socket s in ready)
                    {
                        int got;
                        try { EndPoint from = new IPEndPoint(IPAddress.Any, 0); got = s.ReceiveFrom(buf, ref from); }
                        catch (SocketException) { continue; }
                        if (got < 12) continue;
                        if (!mdns && (buf[0] != (byte)(id >> 8) || buf[1] != (byte)id)) continue;
                        IPAddress a = FirstARecord(buf, got);
                        if (a != null) return a;
                    }
                }
            }
            finally { foreach (Socket s in socks) try { s.Close(); } catch (Exception) { } }
        }

        // ---- subnet scan for SMB servers ----

        // Lists the PCs/NAS boxes on this PC's network(s) that accept file-sharing connections, with their names.
        // Scans at most the local /23 around each address (512 hosts), so it takes a few seconds at most.
        public static List<SmbServer> FindServers(int timeoutMs)
        {
            List<IPAddress> hosts = new List<IPAddress>();
            HashSet<string> seen = new HashSet<string>();
            List<IPAddress> mine = new List<IPAddress>();
            foreach (LocalNet n in LocalNetworks())
            {
                mine.Add(n.Ip);
                uint ip = ToUInt(n.Ip), mask = ToUInt(n.Mask);
                if (mask < 0xFFFFFE00u) mask = 0xFFFFFE00u;   // never more than a /23
                uint net = ip & mask, bcast = net | ~mask;
                for (uint h = net + 1; h < bcast; h++)
                {
                    IPAddress a = FromUInt(h);
                    if (h != ip && seen.Add(a.ToString())) hosts.Add(a);
                }
            }

            // Connect to 445 on all of them at once; keep the ones that accept.
            List<IPAddress> open = new List<IPAddress>();
            List<KeyValuePair<Socket, IAsyncResult>> tries = new List<KeyValuePair<Socket, IAsyncResult>>();
            DateTime end = DateTime.UtcNow.AddMilliseconds(Math.Max(800, timeoutMs / 2));
            foreach (IPAddress a in hosts)
            {
                try
                {
                    Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    tries.Add(new KeyValuePair<Socket, IAsyncResult>(s, s.BeginConnect(new IPEndPoint(a, 445), null, null)));
                }
                catch (Exception) { }
            }
            while (DateTime.UtcNow < end)
            {
                bool all = true;
                foreach (KeyValuePair<Socket, IAsyncResult> t in tries) if (!t.Value.IsCompleted) { all = false; break; }
                if (all) break;
                Thread.Sleep(50);
            }
            foreach (KeyValuePair<Socket, IAsyncResult> t in tries)
            {
                try
                {
                    if (t.Value.IsCompleted) { t.Key.EndConnect(t.Value); open.Add(((IPEndPoint)t.Key.RemoteEndPoint).Address); }
                }
                catch (Exception) { }
                try { t.Key.Close(); } catch (Exception) { }
            }

            // Ask each one its name: over SMB itself first (any Windows/Samba that does SMB2), then NetBIOS node status.
            List<SmbServer> result = new List<SmbServer>();
            object gate = new object();
            // Not disposed: a slow server may still signal after the wait gives up.
            CountdownEvent left = new CountdownEvent(1);
            {
                foreach (IPAddress a in open)
                {
                    IPAddress addr = a;
                    left.AddCount();
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            SmbServer s = new SmbServer(); s.Address = addr;
                            string[] n = null;
                            try { n = SmbName(addr, 2000); } catch (Exception) { }
                            if (n == null) try { n = NetBiosNodeStatus(addr, 1200); } catch (Exception) { }
                            if (n != null) { s.Name = n[0] ?? ""; s.Domain = n[1] ?? ""; }
                            lock (gate) result.Add(s);
                        }
                        finally { left.Signal(); }
                    });
                }
                left.Signal();
                left.Wait(Math.Max(2500, timeoutMs));
            }
            lock (gate)
            {
                List<SmbServer> copy = new List<SmbServer>(result);
                copy.Sort(delegate(SmbServer x, SmbServer y)
                {
                    int c = (x.Name.Length == 0).CompareTo(y.Name.Length == 0);
                    return c != 0 ? c : ToUInt(x.Address).CompareTo(ToUInt(y.Address));
                });
                return copy;
            }
        }

        private static uint ToUInt(IPAddress a)
        {
            byte[] b = a.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static IPAddress FromUInt(uint v)
        {
            return new IPAddress(new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });
        }

        // ---- the server's own name, over SMB2 ----
        // SMB2 NEGOTIATE, then SESSION_SETUP with an NTLM NEGOTIATE message. The server's NTLM CHALLENGE lists its
        // NetBIOS computer name and domain/workgroup (MS-NLMP 2.2.2.1, AV pairs 1 and 2). No password is sent and no
        // session is made. Returns { name, domain } or null.
        internal static string[] SmbName(IPAddress host, int timeoutMs)
        {
            using (TcpClient c = new TcpClient(AddressFamily.InterNetwork))
            {
                IAsyncResult ar = c.BeginConnect(host, 445, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs) || !c.Connected) return null;
                c.EndConnect(ar);
                c.ReceiveTimeout = timeoutMs; c.SendTimeout = timeoutMs;
                NetworkStream ns = c.GetStream();

                // NEGOTIATE: dialects 2.0.2 and 2.1 (no 3.1.1, which would need negotiate contexts).
                byte[] neg = new byte[36 + 4];
                neg[0] = 36; neg[2] = 2; neg[4] = 1;                          // StructureSize, DialectCount, SecurityMode=signing enabled
                Buffer.BlockCopy(Guid.NewGuid().ToByteArray(), 0, neg, 12, 16);   // ClientGuid
                neg[36] = 0x02; neg[37] = 0x02; neg[38] = 0x10; neg[39] = 0x02;
                SmbSend(ns, Smb2Header(0, 0), neg);
                byte[] resp = SmbReceive(ns);
                if (resp == null || resp.Length < 64 || resp[0] != 0xFE) return null;

                // SESSION_SETUP with SPNEGO(NTLMSSP NEGOTIATE).
                byte[] ntlm = new byte[40];
                Encoding.ASCII.GetBytes("NTLMSSP\0").CopyTo(ntlm, 0);
                ntlm[8] = 1;
                BitConverter.GetBytes(0xE2088297u).CopyTo(ntlm, 12);
                byte[] ver = { 6, 1, 0xB1, 0x1D, 0, 0, 0, 0x0F };
                ver.CopyTo(ntlm, 32);
                byte[] token = Spnego(ntlm);
                byte[] ss = new byte[24 + token.Length];
                ss[0] = 25; ss[3] = 1;                                          // StructureSize, SecurityMode
                ss[12] = 64 + 24; ss[14] = (byte)token.Length; ss[15] = (byte)(token.Length >> 8);
                token.CopyTo(ss, 24);
                SmbSend(ns, Smb2Header(1, 1), ss);
                resp = SmbReceive(ns);
                if (resp == null) return null;
                return ParseChallengeNames(resp);
            }
        }

        private static byte[] Smb2Header(ushort command, ulong messageId)
        {
            byte[] h = new byte[64];
            h[0] = 0xFE; h[1] = (byte)'S'; h[2] = (byte)'M'; h[3] = (byte)'B';
            h[4] = 64;
            h[12] = (byte)command;
            h[14] = 1;   // credits requested
            BitConverter.GetBytes(messageId).CopyTo(h, 24);
            return h;
        }

        private static void SmbSend(NetworkStream ns, byte[] header, byte[] body)
        {
            int len = header.Length + body.Length;
            byte[] p = new byte[4 + len];
            p[1] = (byte)(len >> 16); p[2] = (byte)(len >> 8); p[3] = (byte)len;
            header.CopyTo(p, 4); body.CopyTo(p, 4 + header.Length);
            ns.Write(p, 0, p.Length);
        }

        private static byte[] SmbReceive(NetworkStream ns)
        {
            byte[] hdr = ReadExact(ns, 4);
            if (hdr == null || hdr[0] != 0) return null;
            int len = (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
            if (len <= 0 || len > 1 << 20) return null;
            return ReadExact(ns, len);
        }

        private static byte[] ReadExact(NetworkStream ns, int n)
        {
            byte[] b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = ns.Read(b, got, n - got);
                if (r <= 0) return null;
                got += r;
            }
            return b;
        }

        // DER length (short or long form).
        private static byte[] Der(byte tag, byte[] content)
        {
            List<byte> o = new List<byte>();
            o.Add(tag);
            int l = content.Length;
            if (l < 0x80) o.Add((byte)l);
            else if (l < 0x100) { o.Add(0x81); o.Add((byte)l); }
            else { o.Add(0x82); o.Add((byte)(l >> 8)); o.Add((byte)l); }
            o.AddRange(content);
            return o.ToArray();
        }

        private static byte[] Cat(params byte[][] parts)
        {
            List<byte> o = new List<byte>();
            foreach (byte[] p in parts) o.AddRange(p);
            return o.ToArray();
        }

        // GSS-API InitialContextToken: SPNEGO OID + NegTokenInit { mechTypes = [NTLMSSP], mechToken = ntlm }.
        private static byte[] Spnego(byte[] ntlm)
        {
            byte[] spnegoOid = { 0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02 };
            byte[] ntlmOid = { 0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A };
            byte[] mechTypes = Der(0xA0, Der(0x30, ntlmOid));
            byte[] mechToken = Der(0xA2, Der(0x04, ntlm));
            byte[] negTokenInit = Der(0xA0, Der(0x30, Cat(mechTypes, mechToken)));
            return Der(0x60, Cat(spnegoOid, negTokenInit));
        }

        // Finds the NTLM CHALLENGE inside any reply and reads the computer and domain names from its target info.
        internal static string[] ParseChallengeNames(byte[] b)
        {
            byte[] sig = Encoding.ASCII.GetBytes("NTLMSSP\0");
            for (int i = 0; i + 48 <= b.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < 8 && match; j++) if (b[i + j] != sig[j]) match = false;
                if (!match || BitConverter.ToUInt32(b, i + 8) != 2) continue;
                int tiLen = BitConverter.ToUInt16(b, i + 40);
                int tiOff = (int)BitConverter.ToUInt32(b, i + 44);
                int p = i + tiOff, end = Math.Min(b.Length, p + tiLen);
                string name = "", domain = "", dns = "";
                while (p + 4 <= end)
                {
                    int id = BitConverter.ToUInt16(b, p), len = BitConverter.ToUInt16(b, p + 2);
                    if (id == 0 || p + 4 + len > end) break;
                    string v = Encoding.Unicode.GetString(b, p + 4, len);
                    if (id == 1) name = v; else if (id == 2) domain = v; else if (id == 3) dns = v;
                    p += 4 + len;
                }
                if (name.Length == 0 && dns.Length > 0) name = dns.Split('.')[0];
                return name.Length > 0 ? new string[] { name, domain } : null;
            }
            return null;
        }

        // ---- listing a server's shares ----

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHARE_INFO_1
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string Name;
            public uint Type;
            [MarshalAs(UnmanagedType.LPWStr)] public string Remark;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetShareEnum(string server, int level, out IntPtr buf, int prefMaxLen,
            out int entriesRead, out int totalEntries, ref int resume);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buf);

        private static string NetExe { get { return Path.Combine(Environment.SystemDirectory, "net.exe"); } }

        // Signs in to the server (\\server\IPC$) with the account given, so the share list and the drive mapping that
        // follows use it. Returns null when signed in, else net.exe's own message (with its "System error NN").
        public static string SignIn(string server, string user, string password)
        {
            string args = "use \"\\\\" + server + "\\IPC$\"";
            if (!string.IsNullOrEmpty(password)) args += " \"" + password + "\"";
            if (!string.IsNullOrEmpty(user)) args += " /user:\"" + user.Trim() + "\"";
            args += " /persistent:no";
            StringBuilder o = new StringBuilder();
            int rc = Proc.Run(NetExe, args, null, null, o);
            if (rc == 0) return null;
            string text; lock (o) text = o.ToString();
            if (text.IndexOf("error 1219", StringComparison.OrdinalIgnoreCase) >= 0) return null;   // already signed in to it
            return Proc.Tail(o, 6).Trim();
        }

        public static void SignOut(string server)
        {
            try { Proc.Run(NetExe, "use \"\\\\" + server + "\\IPC$\" /delete /y", null, null, new StringBuilder()); } catch (Exception) { }
        }

        // The shared folders on a server (disk shares only; hidden admin shares like C$ are left out).
        // Call SignIn first when the server needs an account. Throws with a readable message when it can't list them.
        public static List<string> ListShares(string server)
        {
            List<string> shares = new List<string>();
            int rc = -1;
            try
            {
                IntPtr buf; int read, total, resume = 0;
                rc = NetShareEnum("\\\\" + server, 1, out buf, -1, out read, out total, ref resume);
                if (rc == 0 || rc == 234)
                {
                    try
                    {
                        int size = Marshal.SizeOf(typeof(SHARE_INFO_1));
                        for (int i = 0; i < read; i++)
                        {
                            SHARE_INFO_1 si = (SHARE_INFO_1)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + (long)i * size), typeof(SHARE_INFO_1));
                            if ((si.Type & 0xFF) == 0 && (si.Type & 0x80000000u) == 0 && !string.IsNullOrEmpty(si.Name) && !si.Name.EndsWith("$"))
                                shares.Add(si.Name);
                        }
                    }
                    finally { if (buf != IntPtr.Zero) NetApiBufferFree(buf); }
                    shares.Sort(StringComparer.OrdinalIgnoreCase);
                    return shares;
                }
            }
            catch (Exception) { rc = -1; }   // netapi32/srvcli missing in this WinPE: fall back to net view

            StringBuilder o = new StringBuilder();
            int nrc = -1;
            try { nrc = Proc.Run(NetExe, "view \"\\\\" + server + "\"", null, null, o); } catch (Exception) { }
            string text; lock (o) text = o.ToString();
            if (nrc == 0)
            {
                shares = ParseNetView(text);
                return shares;
            }
            if (rc == 5 || text.IndexOf("error 5 ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("access is denied", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("ACCESS");
            throw new IOException(Proc.Tail(o, 4).Trim().Length > 0 ? Proc.Tail(o, 4).Trim() : "could not list the shares (code " + rc + ")");
        }

        // "net view \\server" output: a dashed line, then one row per share: name, two+ spaces, Disk/Print/IPC, ...
        internal static List<string> ParseNetView(string text)
        {
            List<string> shares = new List<string>();
            bool table = false;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("---")) { table = true; continue; }
                if (!table) continue;
                Match m = Regex.Match(line, @"^(\S.*?)\s{2,}(Disk|Platte|Disque|Disco|Datenträger)\b", RegexOptions.IgnoreCase);
                if (!m.Success) m = Regex.Match(line, @"^(\S.*?)\s+Disk\b", RegexOptions.IgnoreCase);
                if (m.Success && !m.Groups[1].Value.EndsWith("$")) shares.Add(m.Groups[1].Value.Trim());
            }
            return shares;
        }
    }
}
