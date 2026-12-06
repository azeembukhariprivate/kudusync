// Network folders that come and go: telling a lost connection from other problems, how long to wait for a share to come
// back, waking a network drive (NAS) that's asleep, and drive letters that stand for a network folder.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Kudusync.Core
{
    /// <summary>Recognising a lost network connection, and how long to wait for it to come back.</summary>
    public static class Reconnect
    {
        /// <summary>
        /// Windows' error numbers for a network folder that went away: the path or name not found, the connection
        /// dropped or timed out, the network or server unreachable.
        /// </summary>
        private static readonly int[] LostCodes = { 51, 53, 59, 64, 67, 121, 1231, 1232, 1236, 1240, 1311 };

        /// <summary>True when the error says the network folder went away (not a file problem, like a locked file).</summary>
        public static bool IsConnectionLost(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (!(e is IOException)) continue;
                var hr = e.HResult;
                if ((hr & 0xFFFF0000) == 0x80070000 && LostCodes.Contains(hr & 0xFFFF)) return true;
            }
            return false;
        }

        /// <summary>
        /// How long to wait before each new try, in seconds, when nobody is watching (a scheduled run): about two
        /// minutes in all, long enough for a network drive to wake up or Wi-Fi to come back.
        /// </summary>
        public static readonly int[] PatientWaits = { 5, 10, 20, 30, 45 };

        /// <summary>The waits for a run someone is watching: a few seconds only.</summary>
        public static readonly int[] QuickWaits = { 5, 5 };

        /// <summary>
        /// The pairs to run again now that their network folder may be back: those whose last run was a scheduled one
        /// that couldn't reach it, in the last week (an older miss waits for the next scheduled time). With the folder each
        /// waits for.
        /// </summary>
        public static List<(FolderPair Pair, string Share)> Waiting(IEnumerable<FolderPair> pairs, List<RunResult> runs, DateTime now)
        {
            var list = new List<(FolderPair, string)>();
            foreach (var pair in pairs)
            {
                var last = RunLog.Latest(runs, pair.Id);
                if (last == null || string.IsNullOrEmpty(last.WaitingFor) || last.Trigger != Triggers.Scheduled) continue;
                if (last.Status != RunStatus.Failed || now - last.Started > TimeSpan.FromDays(7)) continue;
                list.Add((pair, last.WaitingFor));
            }
            return list;
        }
    }

    /// <summary>
    /// Waking a network drive that's asleep (Wake-on-LAN): its hardware address is noted while it's reachable, and a
    /// "magic packet" is sent to it on the local network when a run can't reach it. Nothing leaves the local network.
    /// </summary>
    public static class WakeOnLan
    {
        /// <summary>The packet that wakes a device: six 0xFF bytes, then its hardware address 16 times.</summary>
        public static byte[] MagicPacket(byte[] mac)
        {
            if (mac == null || mac.Length != 6) throw new ArgumentException("A hardware address has 6 bytes.");
            var packet = new byte[6 + 16 * 6];
            for (var i = 0; i < 6; i++) packet[i] = 0xFF;
            for (var i = 0; i < 16; i++) Buffer.BlockCopy(mac, 0, packet, 6 + i * 6, 6);
            return packet;
        }

        /// <summary>A hardware address from "00-11-22-AA-BB-CC" or "00:11:22:aa:bb:cc", or null.</summary>
        public static byte[] ParseMac(string text)
        {
            var parts = (text ?? string.Empty).Trim().Split('-', ':');
            if (parts.Length != 6) return null;
            var mac = new byte[6];
            for (var i = 0; i < 6; i++)
                if (parts[i].Length != 2 || !byte.TryParse(parts[i], System.Globalization.NumberStyles.HexNumber, null, out mac[i])) return null;
            return mac.All(b => b == 0) || mac.All(b => b == 0xFF) ? null : mac;
        }

        /// <summary>A hardware address as text, "00-11-22-AA-BB-CC".</summary>
        public static string MacText(byte[] mac) => string.Join("-", mac.Select(b => b.ToString("X2")));

        /// <summary>True for an address on a home or office network (the only places a device is woken).</summary>
        public static bool IsLocal(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = address.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }

        /// <summary>The server's name in a network path ("nas" in \\nas\share\folder).</summary>
        public static string ServerOf(string path)
        {
            if (!Paths.IsUnc(path)) return null;
            var rest = path.Replace('/', '\\').TrimStart('\\');
            var end = rest.IndexOf('\\');
            var server = (end < 0 ? rest : rest.Substring(0, end)).Trim();
            return server.Length == 0 ? null : server.ToLowerInvariant();
        }

        /// <summary>The file with the hardware addresses noted: a line per server, its name, a tab, the address.</summary>
        private static string StoreFile => Path.Combine(DataStore.Folder, "network-drives.txt");

        /// <summary>The hardware addresses noted, by server name.</summary>
        public static Dictionary<string, string> Known()
        {
            var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(StoreFile)) return known;
                foreach (var line in File.ReadAllLines(StoreFile))
                {
                    var tab = line.IndexOf('\t');
                    if (tab > 0 && ParseMac(line.Substring(tab + 1)) != null) known[line.Substring(0, tab)] = line.Substring(tab + 1);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return known;
        }

        /// <summary>Notes a server's hardware address (only when it changed).</summary>
        public static void Note(string server, byte[] mac)
        {
            if (string.IsNullOrEmpty(server) || mac == null) return;
            var known = Known();
            var text = MacText(mac);
            if (known.TryGetValue(server, out var old) && old == text) return;
            known[server] = text;
            try
            {
                Directory.CreateDirectory(DataStore.Folder);
                File.WriteAllLines(StoreFile, known.OrderBy(k => k.Key).Select(k => k.Key + "\t" + k.Value));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>Servers whose address was looked up in this run of the app (once is enough).</summary>
        private static readonly HashSet<string> Asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Notes the hardware address of the server behind a network path that's reachable now, when it's on the local
        /// network. Best effort: nothing happens when Windows can't say.
        /// </summary>
        public static void Remember(string path)
        {
            var server = ServerOf(path);
            if (server == null || !Paths.IsWindows) return;
            lock (Asked) if (!Asked.Add(server)) return;
            try
            {
                var address = AddressOf(server);
                if (!IsLocal(address)) return;
                var mac = new byte[6];
                var length = 6;
                var ip = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
                if (Native.SendARP(ip, 0, mac, ref length) == 0 && length == 6) Note(server, ParseMac(MacText(mac)));
            }
            catch (Exception ex) when (ex is SocketException || ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is ArgumentException) { }
        }

        /// <summary>
        /// Sends the wake-up packet to the server behind a network path, when its address was noted. Returns true when
        /// one was sent.
        /// </summary>
        public static bool Wake(string path)
        {
            var server = ServerOf(path);
            if (server == null || !Known().TryGetValue(server, out var text)) return false;
            var packet = MagicPacket(ParseMac(text));
            try
            {
                using (var udp = new UdpClient { EnableBroadcast = true })
                {
                    foreach (var port in new[] { 9, 7 }) udp.Send(packet, packet.Length, new IPEndPoint(IPAddress.Broadcast, port));
                }
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        /// <summary>The server's IPv4 address (its own name or a number like 192.168.1.20).</summary>
        private static IPAddress AddressOf(string server)
        {
            if (IPAddress.TryParse(server, out var direct)) return direct;
            var lookup = Dns.GetHostAddressesAsync(server);
            if (!lookup.Wait(TimeSpan.FromSeconds(3))) return null;
            return lookup.Result.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
    }

    /// <summary>Drive letters that stand for a network folder ("Z:" connected to \\nas\share).</summary>
    public static class MappedDrives
    {
        /// <summary>
        /// The network path a path on such a drive letter stands for ("Z:\Backup" gives "\\nas\share\Backup"), or null for
        /// any other path. Works also when the letter isn't connected right now (Windows remembers it for next time),
        /// which is what a scheduled run sees.
        /// </summary>
        public static string ToNetworkPath(string path)
        {
            if (!Paths.IsWindows || string.IsNullOrEmpty(path) || path.Length < 2 || path[1] != ':' || !char.IsLetter(path[0])) return null;
            var letter = char.ToUpperInvariant(path[0]) + ":";
            var remote = Connected(letter) ?? Remembered(letter);
            if (remote == null || !Paths.IsUnc(remote)) return null;
            var rest = path.Substring(2).TrimStart('\\', '/');
            return Paths.Normalize(rest.Length == 0 ? remote : remote.TrimEnd('\\') + "\\" + rest);
        }

        /// <summary>What a connected letter stands for.</summary>
        private static string Connected(string letter)
        {
            try
            {
                var name = new StringBuilder(1024);
                var length = name.Capacity;
                return Native.WNetGetConnection(letter, name, ref length) == 0 ? name.ToString() : null;
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { return null; }
        }

        /// <summary>What a letter Windows reconnects at sign-in stands for (kept in the registry for each user).</summary>
        private static string Remembered(string letter)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Network\" + letter.Substring(0, 1)))
                    return key?.GetValue("RemotePath") as string;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException || ex is PlatformNotSupportedException)
            {
                return null;
            }
        }
    }
}
