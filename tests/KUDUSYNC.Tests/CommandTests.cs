// The commands for scripts: listing pairs, syncing them by name or all at once, previewing, the safety pause, and
// mistakes in the command line.
using System;
using System.IO;
using System.Linq;
using Kudusync.Core;

namespace Kudusync.Tests
{
    public static partial class Program
    {
        /// <summary>Runs a command as a script would: its exit code and what it wrote.</summary>
        private static (int Code, string Output) Script(params string[] args)
        {
            var output = new StringWriter();
            ScriptOutput.Capture = output;
            try
            {
                return (Commands.Run(args), output.ToString().Replace("\r\n", "\n"));
            }
            finally
            {
                ScriptOutput.Capture = null;
            }
        }

        /// <summary>--list, --sync by name, --preview and --all, with the runs kept in the history.</summary>
        private static void TestSyncCommands()
        {
            var l1 = NewDir("cl1");
            var r1 = NewDir("cr1");
            var l2 = NewDir("cl2");
            var r2 = NewDir("cr2");
            Put(l1, "photos\\a.jpg", "aaa");
            Put(l1, "notes.txt", "n");
            Put(l2, "b.txt", "b");
            var backup = Pair(l1, r1, SyncMode.Mirror, "Photos backup");
            var twoWay = Pair(l2, r2, SyncMode.TwoWay, "Work");
            twoWay.InRunAll = false;
            DataStore.SavePairs(new[] { backup, twoWay });
            try
            {
                var list = Script("--list");
                Equal(ScriptExit.Done, list.Code, "list: 0");
                Check(list.Output.Contains("Photos backup  (mirror)\n") && list.Output.Contains("Work  (two-way, not in Sync all)\n"), "names and kinds: " + list.Output);
                Check(list.Output.Contains($"  {l1}  ->  {r1}\n") && list.Output.Contains($"  {l2}  <->  {r2}\n"), "the folders");
                Check(list.Output.Contains("  Not run yet.\n") && list.Output.Contains("  id " + backup.Id), "not run yet, and the id");

                var preview = Script("--sync", "photos BACKUP", "--preview");
                Equal(ScriptExit.Done, preview.Code, "preview: 0");
                Check(preview.Output.Contains("copy          right  photos") && preview.Output.Contains("notes.txt"), "what would be done: " + preview.Output);
                Check(!Has(r1, "notes.txt"), "a preview changes nothing");

                var sync = Script("--sync", "Photos backup");
                Equal(ScriptExit.Done, sync.Code, "synced: 0");
                Check(sync.Output.StartsWith("Syncing \"Photos backup\"...\n  Done: ") && sync.Output.Contains("  Log: "), "says how it went: " + sync.Output);
                Equal("aaa", Read(r1, "photos\\a.jpg"), "the files were copied");
                var last = RunLog.Latest(RunLog.All(), backup.Id);
                Equal(Triggers.CommandLine, last.Trigger, "kept in the history as started from the command line");
                Check(Script("--list").Output.Contains(": Done, "), "--list shows the last run");
                Check(Script("--sync", "Photos backup", "--preview").Output.Contains("do nothing: everything is in step."), "nothing left to do");

                var all = Script("--sync", "--all");
                Equal(ScriptExit.Done, all.Code, "--all: 0");
                Check(all.Output.Contains("\"Photos backup\"") && !all.Output.Contains("\"Work\""), "--all runs the pairs in Sync all only");
                Check(!Has(r2, "b.txt"), "so Work wasn't synced");
                Equal(ScriptExit.Done, Script("--sync", "Work", backup.Id).Code, "by name and by id, together");
                Equal("b", Read(r2, "b.txt"), "Work synced");

                // A mirror that would delete everything in the backup pauses, as a scheduled run does.
                foreach (var f in Directory.GetFiles(l1, "*", SearchOption.AllDirectories)) File.Delete(f);
                var paused = Script("--sync", "Photos backup");
                Equal(ScriptExit.Found, paused.Code, "paused for safety: 1");
                Check(paused.Output.Contains("Skipped: Paused for safety"), "says why: " + paused.Output);
                Equal("aaa", Read(r1, "photos\\a.jpg"), "nothing was deleted");
                Equal(ScriptExit.Found, Script("--sync", "Photos backup", "--preview").Code, "the preview says it would pause");

                // A pair whose folder is gone fails.
                Directory.Delete(l2, true);
                Equal(ScriptExit.Failed, Script("--sync", "Work").Code, "a missing folder: 3");
            }
            finally
            {
                DataStore.SavePairs(new FolderPair[0]);
            }
        }

        /// <summary>Names that don't fit and other mistakes.</summary>
        private static void TestSyncCommandMistakes()
        {
            var a = Pair(NewDir("ma"), NewDir("mb"), SyncMode.Update, "Same name");
            var b = Pair(NewDir("mc"), NewDir("md"), SyncMode.Update, "same name");
            DataStore.SavePairs(new[] { a, b });
            try
            {
                var two = Script("--sync", "Same name");
                Equal(ScriptExit.WrongUse, two.Code, "a name two pairs share");
                Check(two.Output.Contains("2 pairs are called \"Same name\"; use the id --list shows."), "says what to do");
                Equal(ScriptExit.WrongUse, Script("--sync", "Nobody").Code, "no such pair");
                Equal(ScriptExit.WrongUse, Script("--sync").Code, "no pair given");
                Equal(ScriptExit.WrongUse, Script("--sync", "x", "--all").Code, "names and --all");
                Equal(ScriptExit.WrongUse, Script("--sync", a.Id, "--force").Code, "an unknown option");
                Equal(ScriptExit.WrongUse, Script("--list", "x").Code, "--list takes nothing");
                Equal(ScriptExit.Done, Script("--sync", a.Id, "--data", "ignored-here").Code, "--data is left to Program.Main");
            }
            finally
            {
                DataStore.SavePairs(new FolderPair[0]);
            }
            Check(Script("--list").Output.Contains("There are no pairs yet."), "no pairs");
            var help = Script("--help");
            Check(help.Code == 0 && help.Output.Contains("kudusync --sync <pair>") && help.Output.Contains("Exit codes:"), "help");
            Check(Commands.IsScript(new[] { "--data", "x", "--list" }) && !Commands.IsScript(new[] { "--tray" }) && !Commands.IsScript(new[] { "--run-scheduled", "id" }), "script command lines");
        }
    }
}
