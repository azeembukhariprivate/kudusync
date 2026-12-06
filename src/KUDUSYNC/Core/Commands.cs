// KUDUSYNC's commands for scripts (no window): list the pairs, and sync pairs now (or only see what would be done),
// with the same safety pause as scheduled runs. What this writes stays in English. lang.py: only Lang.T texts
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Kudusync.Core
{
    public static class Commands
    {
        /// <summary>What --help shows.</summary>
        public const string HelpText =
@"Commands for scripts (they open no window):

  kudusync --list
      The pairs: their names, how they sync, their folders and how the last run went.

  kudusync --sync <pair> [<pair>...] [--preview]
  kudusync --sync --all [--preview]
      Syncs the pairs now, by name (or id), one after another; --all syncs the pairs in ""Sync all"".
      A pair that would delete a lot pauses for safety, as scheduled runs do: open KUDUSYNC and run it yourself
      if that's right. Each run is kept in KUDUSYNC's history, with its log.
      --preview              only say what would be done; nothing is changed
      Exit code 0 when every pair synced, 1 when one had problems, conflicts or was paused or skipped,
      3 when one failed.

  kudusync --sync-folder <folder>     sync the pairs that use this folder, in a window
  kudusync --help | --version

Add --data <folder> to any command to use pairs kept in another place.";

        /// <summary>True when the command line asks for a script command rather than a window.</summary>
        public static bool IsScript(string[] args)
        {
            var first = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal) && !string.Equals(a, "--data", StringComparison.OrdinalIgnoreCase))?.ToLowerInvariant();
            return first == "--list" || first == "--sync" || first == "--help" || first == "--version" || args.Any(a => a == "-h" || a == "/?");
        }

        /// <summary>Runs a script command and returns its exit code.</summary>
        public static int Run(string[] args) => ScriptOutput.Run(() =>
        {
            if (args.Any(a => a == "-h" || a == "/?")) return ScriptOutput.Help(HelpText);
            var cmd = ScriptArgs.Parse(WithoutData(args), "preview", "all");
            switch (cmd.Command)
            {
                case "help": return ScriptOutput.Help(HelpText);
                case "version":
                    ScriptOutput.Line($"{AppInfo.Name} {AppInfo.VersionText}");
                    return ScriptExit.Done;
                case "list": return List(cmd);
                case "sync": return Sync(cmd);
                default: throw new ScriptUsageException($"Unknown command --{cmd.Command}.");
            }
        });

        /// <summary>The arguments without "--data folder" (Program.Main has already used it).</summary>
        private static IEnumerable<string> WithoutData(string[] args)
        {
            for (var i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--data", StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    continue;
                }
                yield return args[i];
            }
        }

        /// <summary>--list: every pair with its last run.</summary>
        private static int List(ScriptArgs cmd)
        {
            if (cmd.Plain.Count > 0) throw new ScriptUsageException("--list takes nothing after it.");
            cmd.NothingElse();
            var pairs = DataStore.LoadPairs();
            if (pairs.Count == 0)
            {
                ScriptOutput.Line("There are no pairs yet.");
                return ScriptExit.Done;
            }
            var runs = RunLog.All();
            foreach (var p in pairs)
            {
                var last = RunLog.Latest(runs, p.Id);
                ScriptOutput.Line($"{p.Name}  ({ModeWord(p.Mode)}{(p.InRunAll ? "" : ", not in Sync all")})");
                ScriptOutput.Line($"  {p.Left?.Path}  {(p.Mode == SyncMode.TwoWay ? "<->" : "->")}  {p.Right?.Path}");
                ScriptOutput.Line(last == null
                    ? "  Not run yet."
                    : $"  Last run {last.Started:yyyy-MM-dd HH:mm}: {StatusWord(last.Status)}, {last.Summary}");
                ScriptOutput.Line($"  id {p.Id}");
            }
            return ScriptExit.Done;
        }

        /// <summary>--sync: each pair now (or only what would be done), the worst result as the exit code.</summary>
        private static int Sync(ScriptArgs cmd)
        {
            var preview = cmd.Has("preview");
            var all = cmd.Has("all");
            cmd.NothingElse();
            var pairs = DataStore.LoadPairs();
            List<FolderPair> chosen;
            if (all)
            {
                if (cmd.Plain.Count > 0) throw new ScriptUsageException("Give pair names or --all, not both.");
                chosen = pairs.Where(p => p.InRunAll).ToList();
                if (chosen.Count == 0)
                {
                    ScriptOutput.Line("No pair is in \"Sync all\".");
                    return ScriptExit.Done;
                }
            }
            else
            {
                chosen = new List<FolderPair>();
                foreach (var name in cmd.AtLeastOne("one or more pair names, or --all"))
                {
                    var found = Find(pairs, name);
                    if (!chosen.Contains(found)) chosen.Add(found);
                }
            }

            var code = ScriptExit.Done;
            foreach (var pair in chosen)
                code = Math.Max(code, preview ? Preview(pair) : SyncOne(pair));
            return code;
        }

        /// <summary>A pair by its name (any case) or id; a name two pairs share, or none has, is a mistake.</summary>
        public static FolderPair Find(List<FolderPair> pairs, string name)
        {
            var byId = pairs.FirstOrDefault(p => string.Equals(p.Id, name, StringComparison.OrdinalIgnoreCase));
            if (byId != null) return byId;
            var named = pairs.Where(p => string.Equals(p.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 1) return named[0];
            if (named.Count > 1) throw new ScriptUsageException($"{named.Count} pairs are called \"{name}\"; use the id --list shows.");
            throw new ScriptUsageException($"There's no pair called \"{name}\". --list shows them.");
        }

        /// <summary>Syncs one pair as a scheduled run would, and says how it went.</summary>
        private static int SyncOne(FolderPair pair)
        {
            ScriptOutput.Line($"Syncing \"{pair.Name}\"...");
            var result = Runner.RunUnattended(pair, Triggers.CommandLine);
            ScriptOutput.Line($"  {StatusWord(result.Status)}: {result.Summary}");
            foreach (var problem in result.Problems.Take(20)) ScriptOutput.Line("  " + problem);
            if (result.Problems.Count > 20) ScriptOutput.Line($"  and {result.Problems.Count - 20} more problems.");
            if (!string.IsNullOrEmpty(result.LogFile)) ScriptOutput.Line("  Log: " + result.LogFile);
            switch (result.Status)
            {
                case RunStatus.Ok: return result.Conflicts > 0 ? ScriptExit.Found : ScriptExit.Done;
                case RunStatus.Failed:
                case RunStatus.Stopped: return ScriptExit.Failed;
                default: return ScriptExit.Found;
            }
        }

        /// <summary>What syncing the pair would do, changing nothing.</summary>
        private static int Preview(FolderPair pair)
        {
            ScriptOutput.Line($"\"{pair.Name}\" would:");
            try
            {
                using (var session = SyncSession.Open(pair, Triggers.CommandLine, CancellationToken.None))
                {
                    session.Scan();
                    var plan = session.BuildPlan();
                    foreach (var a in plan.Active)
                        ScriptOutput.Line($"  {ActionWord(a),-13} {(a.Target == Side.Left ? "left " : "right")}  {a.Path}" +
                                          (a.Kind == ActionKind.Rename && a.From != null ? "  (was " + a.From + ")" : string.Empty) +
                                          (a.Conflict ? "  (changed on both sides: both kept)" : string.Empty));
                    if (plan.IsEmpty) ScriptOutput.Line("  do nothing: everything is in step.");
                    var stop = session.SafetyCheck(Settings.PauseMassDeletes).FirstOrDefault(i => i.NeedsConfirmation);
                    if (stop != null)
                    {
                        ScriptOutput.Line("  It would pause for safety: " + stop.Message);
                        return ScriptExit.Found;
                    }
                    return plan.Active.Any(a => a.Conflict) ? ScriptExit.Found : ScriptExit.Done;
                }
            }
            catch (SyncProblem problem)
            {
                ScriptOutput.Line("  It can't run now: " + problem.Message);
                return problem.NotConnected ? ScriptExit.Found : ScriptExit.Failed;
            }
        }

        /// <summary>A sync kind as a word for scripts.</summary>
        public static string ModeWord(SyncMode mode)
        {
            switch (mode)
            {
                case SyncMode.Mirror: return "mirror";
                case SyncMode.Update: return "update";
                case SyncMode.TwoWay: return "two-way";
                default: return "move";
            }
        }

        private static string StatusWord(RunStatus status)
        {
            switch (status)
            {
                case RunStatus.Ok: return "Done";
                case RunStatus.Warnings: return "Done, with problems";
                case RunStatus.Failed: return "Failed";
                case RunStatus.Stopped: return "Stopped";
                default: return "Skipped";
            }
        }

        private static string ActionWord(SyncAction a)
        {
            switch (a.Kind)
            {
                case ActionKind.Copy: return "copy";
                case ActionKind.Update: return "update";
                case ActionKind.Delete: return "delete";
                case ActionKind.Rename: return "rename";
                case ActionKind.CreateFolder: return "make folder";
                default: return "delete folder";
            }
        }
    }
}
