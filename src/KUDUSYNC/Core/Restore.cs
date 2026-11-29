// Restoring everything from a backup, for when a PC died or a folder was lost: the backup as it is now, or as it was just
// before an earlier run (from the kept versions), copied back to where it came from or into another folder. Nothing
// there is replaced without being kept first: files that are already the same are left, files that are different are put
// aside into "_KUDUSYNC Put aside\<time>\" in the folder restored to, then the backup's copy is put in their place.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace Kudusync.Core
{
    /// <summary>What happens to one file when restoring.</summary>
    public enum RestoreAction
    {
        /// <summary>Not in the folder restored to: copied there.</summary>
        Copy,
        /// <summary>Already there and the same (size and time): left as it is.</summary>
        Same,
        /// <summary>There, but different: the one there now is put aside first, then the backup's copy goes in.</summary>
        PutAside
    }

    /// <summary>One file to restore.</summary>
    public sealed class RestoreFile
    {
        /// <summary>Its place in the folder, e.g. "Photos\2024\beach.jpg".</summary>
        public string Relative { get; set; }
        /// <summary>The copy in the backup (or an earlier version of it).</summary>
        public string From { get; set; }
        /// <summary>Its size.</summary>
        public long Size { get; set; }
        /// <summary>What happens to it.</summary>
        public RestoreAction Action { get; set; }
    }

    /// <summary>Everything a restore will do, worked out before anything is copied.</summary>
    public sealed class RestorePlan
    {
        /// <summary>The folder restored to.</summary>
        public string Target { get; set; }
        /// <summary>The files.</summary>
        public List<RestoreFile> Files { get; } = new List<RestoreFile>();
        /// <summary>Files that are copied (new ones and the ones put aside first).</summary>
        public int ToCopy => Files.Count(f => f.Action != RestoreAction.Same);
        /// <summary>The bytes copied.</summary>
        public long BytesToCopy => Files.Where(f => f.Action != RestoreAction.Same).Sum(f => f.Size);
        /// <summary>Files already the same, left as they are.</summary>
        public int AlreadyThere => Files.Count(f => f.Action == RestoreAction.Same);
        /// <summary>Files there now that are different (put aside first).</summary>
        public int Different => Files.Count(f => f.Action == RestoreAction.PutAside);
    }

    /// <summary>What a restore did.</summary>
    public sealed class RestoreResult
    {
        /// <summary>Files copied back.</summary>
        public int Copied { get; set; }
        /// <summary>Files put aside first.</summary>
        public int PutAside { get; set; }
        /// <summary>Where they were put aside (null when none were).</summary>
        public string PutAsideFolder { get; set; }
        /// <summary>Files that couldn't be restored, with why.</summary>
        public List<string> Problems { get; } = new List<string>();
    }

    public static class Restore
    {
        /// <summary>The folder files there now are put aside in, inside the folder restored to.</summary>
        public const string PutAsideName = "_KUDUSYNC Put aside";

        /// <summary>
        /// Why a backup can't be restored into a folder, or null when it can: the folder must be outside the backup and its
        /// kept versions (and not hold them).
        /// </summary>
        public static string CheckTarget(string target, string backupRoot, string historyFolder)
        {
            if (string.IsNullOrWhiteSpace(target)) return "Choose where to put the files back.";
            if (string.IsNullOrWhiteSpace(backupRoot) || !Directory.Exists(Paths.Long(backupRoot))) return "The backup can't be found. Plug in the drive it's on, or choose the backup folder.";
            string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var t = Norm(target);
            var b = Norm(backupRoot);
            if (t.StartsWith(b, Paths.Comparison) || b.StartsWith(t, Paths.Comparison))
                return "Choose a folder outside the backup, so the backup itself stays as it is.";
            if (!string.IsNullOrEmpty(historyFolder))
            {
                var h = Norm(historyFolder);
                if (t.StartsWith(h, Paths.Comparison) || h.StartsWith(t, Paths.Comparison)) return "Choose a folder outside the kept versions.";
            }
            return null;
        }

        /// <summary>
        /// The files to restore: the backup as it is now (<paramref name="asItWasBefore"/> null), or as it was just before
        /// the run at that time, taken from the kept versions. Each is compared with what's in the folder restored to.
        /// </summary>
        public static RestorePlan Plan(string backupRoot, string historyFolder, DateTime? asItWasBefore, string target, CancellationToken cancel = default)
        {
            var current = Versions.CurrentFiles(backupRoot, cancel);
            List<(string Relative, string From)> files;
            if (asItWasBefore == null) files = current.OrderBy(r => r, Paths.Comparer).Select(r => (r, Paths.Full(backupRoot, r))).ToList();
            else files = Versions.Read(historyFolder, cancel).AsItWas(asItWasBefore.Value, current, r => Paths.Full(backupRoot, r));
            var plan = new RestorePlan { Target = target };
            foreach (var (relative, from) in files)
            {
                cancel.ThrowIfCancellationRequested();
                FileInfo source;
                try
                {
                    source = new FileInfo(from);
                    if (!source.Exists) continue;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { continue; }
                var there = new FileInfo(Paths.Full(target, relative));
                var action = RestoreAction.Copy;
                if (there.Exists)
                    action = there.Length == source.Length && Math.Abs((there.LastWriteTimeUtc - source.LastWriteTimeUtc).TotalSeconds) <= 2
                        ? RestoreAction.Same : RestoreAction.PutAside;
                plan.Files.Add(new RestoreFile { Relative = relative, From = from, Size = source.Length, Action = action });
            }
            return plan;
        }

        /// <summary>
        /// Restores the plan. Files there now that are different are moved into "_KUDUSYNC Put aside\&lt;time&gt;\" first;
        /// each copy is written under a temporary name, then put in place, with the backup's own time.
        /// <paramref name="progress"/> gets files done and the total.
        /// </summary>
        public static RestoreResult Run(RestorePlan plan, DateTime now, Action<int, int> progress, CancellationToken cancel)
        {
            var result = new RestoreResult();
            var work = plan.Files.Where(f => f.Action != RestoreAction.Same).ToList();
            var aside = Path.Combine(plan.Target, PutAsideName, now.ToString(History.StampFormat, CultureInfo.InvariantCulture));
            for (var n = 2; plan.Different > 0 && Directory.Exists(Paths.Long(aside)); n++)
                aside = Path.Combine(plan.Target, PutAsideName, now.ToString(History.StampFormat, CultureInfo.InvariantCulture) + " (" + n + ")");
            var done = 0;
            foreach (var f in work)
            {
                cancel.ThrowIfCancellationRequested();
                var to = Paths.Full(plan.Target, f.Relative);
                string keep = null;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    if (File.Exists(to))
                    {
                        // Kept first: the one there now is never lost.
                        keep = Paths.Full(aside, f.Relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(keep));
                        File.Move(to, keep);
                        result.PutAside++;
                        result.PutAsideFolder = aside;
                    }
                    var temp = to + Paths.TempSuffix;
                    File.Copy(f.From, temp, true);
                    File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(f.From));
                    var a = File.GetAttributes(temp);
                    if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(temp, a & ~FileAttributes.ReadOnly);
                    File.Move(temp, to);
                    result.Copied++;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    result.Problems.Add(f.Relative + ": " + ex.Message);
                    try
                    {
                        if (File.Exists(to + Paths.TempSuffix)) File.Delete(to + Paths.TempSuffix);
                        // The copy didn't come: the file put aside goes back where it was.
                        if (keep != null && File.Exists(keep) && !File.Exists(to))
                        {
                            File.Move(keep, to);
                            result.PutAside--;
                        }
                    }
                    catch (Exception again) when (again is IOException || again is UnauthorizedAccessException) { }
                }
                progress?.Invoke(++done, work.Count);
            }
            return result;
        }

        /// <summary>
        /// The pairs that are backups (one way, folder 1 copied to folder 2): those are the ones that can be restored from.
        /// </summary>
        public static IEnumerable<FolderPair> Backups(IEnumerable<FolderPair> pairs) =>
            pairs.Where(p => p != null && p.IsOneWay && p.Left != null && p.Right != null && !string.IsNullOrEmpty(p.Right.Path));
    }
}
