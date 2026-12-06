// The tests for network folders that come and go: a lost connection told from other problems, a sync that carries on
// when the folder comes back (and stops cleanly when it doesn't), waking a network drive, and catching up a missed backup.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using Kudusync.Core;

namespace Kudusync.Tests
{
    public static partial class Program
    {
        /// <summary>An error as Windows gives it for a network folder (or a file) problem.</summary>
        private static IOException WindowsError(int code) => new IOException("Windows error " + code, unchecked((int)0x80070000) | code);

        /// <summary>Only errors that mean the network folder went away count as a lost connection.</summary>
        private static void TestLostConnectionIsRecognised()
        {
            Check(Reconnect.IsConnectionLost(WindowsError(64)), "the network name is no longer available");
            Check(Reconnect.IsConnectionLost(WindowsError(53)), "the network path wasn't found");
            Check(Reconnect.IsConnectionLost(WindowsError(1231)), "the network can't be reached");
            Check(Reconnect.IsConnectionLost(new Exception("wrapped", WindowsError(121))), "a time-out, wrapped in another error");
            Check(!Reconnect.IsConnectionLost(WindowsError(32)), "a file in use isn't a lost connection");
            Check(!Reconnect.IsConnectionLost(WindowsError(112)), "a full disk isn't");
            Check(!Reconnect.IsConnectionLost(new UnauthorizedAccessException()), "nor is access denied");
            Check(Reconnect.PatientWaits.Sum() >= 90 && Reconnect.PatientWaits.Sum() <= 180, "a scheduled run waits about two minutes");
        }

        /// <summary>When the network folder goes away during a sync and comes back, the sync carries on as if nothing happened.</summary>
        private static void TestSyncCarriesOnWhenTheFolderComesBack()
        {
            var src = NewDir("net-src");
            var dst = NewDir("net-dst");
            for (var i = 1; i <= 5; i++) Put(src, $"Photos\\{i}.jpg", "photo " + i);
            var pair = Pair(src, dst, SyncMode.Mirror);
            var failed = 0;
            var waited = 0;
            Executor.FaultForTests = a => a.Path.EndsWith("3.jpg") && failed++ == 0 ? WindowsError(64) : null;
            SyncSession.WaitForNetworkForTests = t => { waited++; return null; };
            try
            {
                var r = Run(pair);
                Equal(RunStatus.Ok, r.Status, "the sync went well: " + string.Join("; ", r.Problems));
                Equal(1, waited, "it waited for the folder once");
                Equal(5, r.Copied, "every photo copied");
                Check(Enumerable.Range(1, 5).All(i => Read(dst, $"Photos\\{i}.jpg") == "photo " + i), "every photo arrived whole");
                Check(File.ReadAllText(r.LogFile).Contains("connected again"), "the log says it connected again");
            }
            finally
            {
                Executor.FaultForTests = null;
                SyncSession.WaitForNetworkForTests = null;
            }
        }

        /// <summary>When it doesn't come back, the rest isn't tried; the run fails and the next sync does what's left.</summary>
        private static void TestSyncStopsCleanlyWhenTheFolderStaysAway()
        {
            var src = NewDir("net2-src");
            var dst = NewDir("net2-dst");
            for (var i = 1; i <= 6; i++) Put(src, $"{i}.txt", "text " + i);
            var pair = Pair(src, dst, SyncMode.Mirror);
            var tried = new List<string>();
            var gone = false;
            Executor.FaultForTests = a =>
            {
                tried.Add(a.Path);
                if (a.Path == "3.txt") gone = true;
                return gone ? WindowsError(53) : null;
            };
            SyncSession.WaitForNetworkForTests = t => @"Couldn't reach \\nas\backup.";
            RunResult r;
            try
            {
                r = Run(pair);
            }
            finally
            {
                Executor.FaultForTests = null;
                SyncSession.WaitForNetworkForTests = null;
            }
            Equal(RunStatus.Failed, r.Status, "the run failed");
            Equal(4, r.Failed, "the file that failed and the three after it weren't done");
            Check(!tried.Contains("4.txt"), "nothing more was tried after the folder stayed away: " + string.Join(", ", tried));
            Check(r.Message != null && r.Message.Contains("went away"), "it says what happened: " + r.Message);
            Check(Has(dst, "1.txt") && Has(dst, "2.txt") && !Has(dst, "3.txt"), "what was done before is kept");
            Check(!Directory.GetFiles(dst).Any(f => f.EndsWith(".kudusync-tmp")), "no half-copied file left behind");

            var again = Run(pair);
            Equal(RunStatus.Ok, again.Status, "the next sync goes well");
            Equal(4, again.Copied, "and does what was left");
            Check(Enumerable.Range(1, 6).All(i => Read(dst, $"{i}.txt") == "text " + i), "everything is there in the end");
        }

        /// <summary>Waking a network drive: the packet, the addresses it may go to, and the addresses kept.</summary>
        private static void TestWakingANetworkDrive()
        {
            var mac = WakeOnLan.ParseMac("00:11:32:aB:cD:eF");
            Check(mac != null && mac.SequenceEqual(new byte[] { 0x00, 0x11, 0x32, 0xAB, 0xCD, 0xEF }), "a hardware address read");
            Equal("00-11-32-AB-CD-EF", WakeOnLan.MacText(mac), "and written");
            Check(WakeOnLan.ParseMac("00-11-22-33-44") == null && WakeOnLan.ParseMac("00-00-00-00-00-00") == null && WakeOnLan.ParseMac("zz-11-22-33-44-55") == null, "bad ones refused");
            var packet = WakeOnLan.MagicPacket(mac);
            Equal(102, packet.Length, "the packet's size");
            Check(packet.Take(6).All(b => b == 0xFF), "it starts with six 0xFF");
            Check(Enumerable.Range(0, 16).All(i => packet.Skip(6 + i * 6).Take(6).SequenceEqual(mac)), "then the address 16 times");

            Check(WakeOnLan.IsLocal(IPAddress.Parse("192.168.1.20")) && WakeOnLan.IsLocal(IPAddress.Parse("10.0.0.5")) &&
                  WakeOnLan.IsLocal(IPAddress.Parse("172.20.1.1")), "home and office addresses");
            Check(!WakeOnLan.IsLocal(IPAddress.Parse("8.8.8.8")) && !WakeOnLan.IsLocal(IPAddress.Parse("172.32.0.1")) && !WakeOnLan.IsLocal(IPAddress.IPv6Loopback),
                "never an address out on the internet");
            Equal("nas", WakeOnLan.ServerOf(@"\\NAS\Backup\Photos"), "the server in a network path");
            Equal(null, WakeOnLan.ServerOf(@"C:\Backup"), "none in a path on this PC");

            WakeOnLan.Note("nas", mac);
            WakeOnLan.Note("other", WakeOnLan.ParseMac("AA-BB-CC-DD-EE-01"));
            Equal("00-11-32-AB-CD-EF", WakeOnLan.Known()["NAS"], "the address kept, whatever the case of the name");
            Equal(2, WakeOnLan.Known().Count, "one line per server");
        }

        /// <summary>A scheduled backup that couldn't reach its network folder is done again once the folder is back.</summary>
        private static void TestMissedNetworkBackupsAreCaughtUp()
        {
            var now = new DateTime(2026, 12, 6, 10, 0, 0);
            var pairs = new List<FolderPair> { Daily("n1"), Daily("n2"), Daily("n3"), Daily("n4"), Daily("n5") };
            RunResult Failed(string id, DateTime when, string trigger = Triggers.Scheduled)
            {
                var r = Ran(id, when, RunStatus.Failed, trigger, @"Folder 2: Couldn't reach \\nas\backup.");
                r.WaitingFor = @"\\nas\backup";
                return r;
            }
            var runs = new List<RunResult>
            {
                Failed("n1", now.AddHours(-3)),                                  // waiting
                Failed("n2", now.AddHours(-5)), Ran("n2", now.AddHours(-1), RunStatus.Ok), // already done since
                Failed("n3", now.AddDays(-9)),                                   // too long ago: the next scheduled time does it
                Failed("n4", now.AddHours(-2), Triggers.NetworkBack),            // a catch-up that failed: not again and again
                Ran("n5", now.AddHours(-2), RunStatus.Failed, message: "Couldn't sign in to \\\\nas\\backup.")  // a login problem: no folder to wait for
            };
            var waiting = Reconnect.Waiting(pairs, runs, now);
            Equal("n1", string.Join(",", waiting.Select(w => w.Pair.Id)), "only the backup still waiting for its folder");
            Equal(@"\\nas\backup", waiting[0].Share, "with the folder it waits for");
        }
    }
}
