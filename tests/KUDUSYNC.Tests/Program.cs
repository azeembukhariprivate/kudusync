// The tests for the parts that don't need Windows: alerts, every way of syncing on real folders, renames, safety
// checks, history and earlier versions, records, schedules and bringing in SyncToy's pairs. Run with "dotnet run".
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using Kudusync.Core;

namespace Kudusync.Tests
{
    public static partial class Program
    {
        /// <summary>How many checks failed.</summary>
        private static int _failed;
        /// <summary>How many checks passed.</summary>
        private static int _passed;
        /// <summary>A folder for the test files, removed at the end.</summary>
        private static string _root;

        /// <summary>Runs every test and returns 1 when any check failed.</summary>
        public static int Main()
        {
            _root = Path.Combine(Path.GetTempPath(), "kudusync-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
            DataStore.OverrideFolder = Path.Combine(_root, "data");
            try
            {
                foreach (var m in typeof(Program).GetMethods(BindingFlags.NonPublic | BindingFlags.Static).Where(m => m.Name.StartsWith("Test")))
                {
                    try
                    {
                        m.Invoke(null, null);
                        _passed++;
                        Console.WriteLine("PASS " + m.Name);
                    }
                    catch (TargetInvocationException ex)
                    {
                        _failed++;
                        Console.WriteLine("FAIL " + m.Name + ": " + ex.InnerException);
                    }
                }
            }
            finally
            {
                try { Directory.Delete(_root, true); }
                catch { /* ignore */ }
            }
            Console.WriteLine($"{_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }

        // ================================================================== alerts about scheduled backups

        /// <summary>A pair that runs daily.</summary>
        private static FolderPair Daily(string id, string time = "21:00") =>
            new FolderPair { Id = id, Name = "Photos " + id, Schedule = new Schedule { Kind = ScheduleKind.Daily, Time = time } };

        /// <summary>A made-up run.</summary>
        private static RunResult Ran(string pairId, DateTime finished, RunStatus status, string trigger = Triggers.Scheduled, string message = null, int failed = 0) =>
            new RunResult { PairId = pairId, PairName = "Photos " + pairId, Trigger = trigger, Started = finished.AddMinutes(-2), Finished = finished, Status = status, Message = message, Failed = failed,
                            Problems = failed > 0 ? new List<string> { "IMG_0001.JPG: it's open in another program" } : new List<string>() };

        /// <summary>A scheduled run that failed, was paused or had problems is an alert.</summary>
        private static void TestAlertsForFailedAndProblemBackups()
        {
            var now = new DateTime(2026, 11, 18, 9, 0, 0);
            var state = new AlertState();
            var pairs = new List<FolderPair> { Daily("a"), Daily("b"), Daily("c"), Daily("d"), new FolderPair { Id = "e", Name = "By hand", Schedule = new Schedule() } };
            state.Watched["a"] = state.Watched["b"] = state.Watched["c"] = state.Watched["d"] = now.AddDays(-30);
            var runs = new List<RunResult>
            {
                Ran("a", now.AddHours(-12), RunStatus.Failed, message: "The drive E: isn't there."),
                Ran("b", now.AddHours(-12), RunStatus.Warnings, failed: 3),
                Ran("c", now.AddHours(-12), RunStatus.Failed), Ran("c", now.AddHours(-1), RunStatus.Ok, Triggers.Manual), // put right by hand since
                Ran("d", now.AddHours(-12), RunStatus.Skipped, message: "Paused for safety: it would delete every file."),
                Ran("e", now.AddHours(-12), RunStatus.Failed, Triggers.Manual)
            };
            var alerts = Alerts.Find(pairs, runs, now, state);
            Equal("a:Failed b:Problems d:Failed", string.Join(" ", alerts.Select(x => x.PairId + ":" + x.Level).OrderBy(x => x)), "a failed, b had problems, c was put right, d was paused, e isn't scheduled");
            var a = alerts.First(x => x.PairId == "a");
            Check(a.IsRed && a.Text.Contains("The drive E: isn't there.") && a.Title.Contains("Photos a"), "says what went wrong: " + a.Text);
            var b = alerts.First(x => x.PairId == "b");
            Check(!b.IsRed && b.Text.Contains("3 files") && b.Text.Contains("IMG_0001.JPG"), "problems are orange, with how many and an example: " + b.Text);
            Check(alerts.First().IsRed, "red ones first");

            // Looked at: they go, until something new happens.
            state.Seen["a"] = now;
            Check(!Alerts.Find(pairs, runs, now, state).Any(x => x.PairId == "a"), "gone once looked at");
            runs.Add(Ran("a", now.AddHours(1), RunStatus.Failed, message: "Again."));
            Check(Alerts.Find(pairs, runs, now.AddHours(2), state).Any(x => x.PairId == "a" && x.Text.Contains("Again.")), "back when it fails again");
            Check(Alerts.Find(pairs, runs, now, state).Select(x => x.Key).Distinct().Count() == Alerts.Find(pairs, runs, now, state).Count, "each has its own key");
            Equal(Alerts.Find(pairs, runs, now, state)[0].Key, Alerts.Find(pairs, runs, now, state)[0].Key, "the same alert keeps its key");
        }

        /// <summary>A pair that missed two scheduled times is an alert.</summary>
        private static void TestAlertsForMissedBackups()
        {
            var watched = new DateTime(2026, 11, 1, 12, 0, 0);
            var pair = Daily("m", "21:00");
            var state = new AlertState();
            state.Watched["m"] = watched;
            var runs = new List<RunResult> { Ran("m", new DateTime(2026, 11, 15, 21, 3, 0), RunStatus.Ok) };
            List<Alert> At(DateTime now) => Alerts.Find(new[] { pair }, runs, now, state);

            Check(!At(new DateTime(2026, 11, 16, 23, 0, 0)).Any(), "one time missed: not yet (it may have been one evening off)");
            Check(!At(new DateTime(2026, 11, 17, 21, 10, 0)).Any(), "the second time, a little grace to finish");
            var missed = At(new DateTime(2026, 11, 17, 22, 0, 0));
            Check(missed.Count == 1 && missed[0].Level == AlertLevel.Missed && missed[0].IsRed, "missed twice: an alert");
            Equal(new DateTime(2026, 11, 17, 21, 0, 0), missed[0].When, "about the last time it should have run");
            Check(missed[0].Text.Contains("Every day at 21:00") && missed[0].LastDone == new DateTime(2026, 11, 15, 21, 3, 0), "says when it last backed up and when it should run: " + missed[0].Text);
            Equal(new DateTime(2026, 11, 19, 21, 0, 0), At(new DateTime(2026, 11, 20, 8, 0, 0))[0].When, "later still: about the latest missed time");

            // Tries that didn't back up (the drive wasn't there) don't count as backing up, and say why.
            runs.Add(Ran("m", new DateTime(2026, 11, 16, 21, 0, 0), RunStatus.Skipped, message: "The drive F: isn't plugged in."));
            runs.Add(Ran("m", new DateTime(2026, 11, 17, 21, 0, 0), RunStatus.Skipped, message: "The drive F: isn't plugged in."));
            var skipped = At(new DateTime(2026, 11, 17, 22, 0, 0));
            Check(skipped.Count == 1 && skipped[0].Level == AlertLevel.Missed && skipped[0].Text.Contains("isn't plugged in"), "skipped tries are still missed backups, with the reason: " + skipped[0].Text);

            // A backup by hand counts; so does looking at the alert.
            runs.Add(Ran("m", new DateTime(2026, 11, 17, 23, 0, 0), RunStatus.Ok, Triggers.Manual));
            Check(!At(new DateTime(2026, 11, 18, 8, 0, 0)).Any(), "a backup by hand puts it right");
            state.Seen["m"] = new DateTime(2026, 11, 21, 8, 0, 0);
            Check(!At(new DateTime(2026, 11, 21, 9, 0, 0)).Any(), "looked at: gone");
            Check(At(new DateTime(2026, 11, 22, 22, 0, 0)).Any(), "back when more are missed");

            // Just scheduled: nothing missed yet, however long ago it last ran.
            var fresh = new AlertState();
            var old = new List<RunResult> { Ran("m", new DateTime(2025, 1, 1), RunStatus.Ok, Triggers.Manual) };
            Check(!Alerts.Find(new[] { pair }, old, new DateTime(2026, 11, 18, 9, 0, 0), fresh).Any(), "a pair scheduled today hasn't missed anything");
            Equal(new DateTime(2026, 11, 18, 9, 0, 0), fresh.Watched["m"], "from now on it's watched");

            // Other schedules.
            var weekly = new Schedule { Kind = ScheduleKind.Weekly, Days = 1 << (int)DayOfWeek.Monday, Time = "10:00" };
            var monday = new DateTime(2026, 11, 16, 10, 0, 0);
            Check(Alerts.MissedSince(weekly, monday.AddMinutes(5), monday.AddDays(7).AddHours(2)) == null, "weekly: one Monday missed is fine");
            Equal(monday.AddDays(14), Alerts.MissedSince(weekly, monday.AddMinutes(5), monday.AddDays(14).AddHours(1)), "two Mondays: missed");
            var hours = new Schedule { Kind = ScheduleKind.EveryHours, Hours = 4 };
            Check(Alerts.MissedSince(hours, monday, monday.AddHours(5)) == null && Alerts.MissedSince(hours, monday, monday.AddHours(9)) != null, "every 4 hours: missed after two");
            Check(Alerts.MissedSince(new Schedule { Kind = ScheduleKind.AtLogon }, monday, monday.AddDays(30)) == null, "at sign-in can't be missed by the clock");
        }

        /// <summary>What was seen and notified is remembered.</summary>
        private static void TestAlertsAreRemembered()
        {
            var pair = Daily("r");
            DataStore.SavePairs(new[] { pair });
            var state = Alerts.Load();
            state.Watched["r"] = new DateTime(2026, 11, 1);
            Alerts.Save(state);
            RunLog.Add(Ran("r", DateTime.Now.AddMinutes(-5), RunStatus.Failed, message: "Couldn't reach the network share."));
            var first = Alerts.TakeNew(DateTime.Now);
            Check(first.Any(a => a.PairId == "r" && a.Level == AlertLevel.Failed), "a new alert to notify");
            Check(!Alerts.TakeNew(DateTime.Now).Any(a => a.PairId == "r" && a.Level == AlertLevel.Failed), "notified once only");
            Check(Alerts.Current(DateTime.Now).Any(a => a.PairId == "r"), "but it stays until it's looked at");
            Alerts.MarkSeen("r", DateTime.Now.AddSeconds(1));
            Check(!Alerts.Current(DateTime.Now.AddSeconds(2)).Any(a => a.PairId == "r" && a.Level == AlertLevel.Failed), "looked at");
            Equal(new DateTime(2026, 11, 1), Alerts.Load().Watched["r"], "watched times are kept");
            DataStore.SavePairs(new FolderPair[0]);
            RunLog.Forget("r");
        }

        // ================================================================== helpers

        /// <summary>Counts a check, writing what failed.</summary>
        /// <summary>Portable mode: settings and files next to the app.</summary>
        private static void TestPortable() => PortableTests.Run();

        private static void Check(bool condition, string what)
        {
            if (!condition) throw new Exception("Check failed: " + what);
        }

        /// <summary>Checks two values are equal, writing both when they aren't.</summary>
        private static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
        }

        /// <summary>The time test files are given.</summary>
        private static readonly DateTime Base = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        /// <summary>A new empty test folder.</summary>
        private static string NewDir(string name)
        {
            var dir = Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>Writes a test file, minutes after the base time.</summary>
        private static void Put(string root, string relative, string content, int minutes = 0)
        {
            var path = Path.Combine(root, relative.Replace('\\', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, Base.AddMinutes(minutes));
        }

        /// <summary>A test file's text.</summary>
        private static string Read(string root, string relative)
        {
            var path = Path.Combine(root, relative.Replace('\\', Path.DirectorySeparatorChar));
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        /// <summary>True when a file is there.</summary>
        private static bool Has(string root, string relative) => File.Exists(Path.Combine(root, relative.Replace('\\', Path.DirectorySeparatorChar)));
        /// <summary>True when a folder is there.</summary>
        private static bool HasDir(string root, string relative) => Directory.Exists(Path.Combine(root, relative.Replace('\\', Path.DirectorySeparatorChar)));

        /// <summary>A pair for the test.</summary>
        private static FolderPair Pair(string left, string right, SyncMode mode, string name = null) => new FolderPair
        {
            Name = name ?? "Test " + mode,
            Left = new Location { Path = left },
            Right = new Location { Path = right },
            Mode = mode
        };

        /// <summary>Runs a pair to the end (check looks at its plan first).</summary>
        private static RunResult Run(FolderPair pair, Action<Plan> check = null)
        {
            using (var s = SyncSession.Open(pair, Triggers.Manual))
            {
                s.Scan();
                var plan = s.BuildPlan(new DateTime(2026, 10, 24));
                check?.Invoke(plan);
                return s.Execute();
            }
        }

        /// <summary>A pair's plan, without running it.</summary>
        private static Plan PlanOnly(FolderPair pair)
        {
            using (var s = SyncSession.Open(pair, Triggers.Manual))
            {
                s.Scan();
                return s.BuildPlan(new DateTime(2026, 10, 24));
            }
        }

        /// <summary>The files in a side's history.</summary>
        private static List<string> HistoryFiles(string root) =>
            Directory.Exists(Path.Combine(root, Paths.HistoryName))
                ? Directory.GetFiles(Path.Combine(root, Paths.HistoryName), "*", SearchOption.AllDirectories).Select(Path.GetFileName).OrderBy(n => n).ToList()
                : new List<string>();

        // ================================================================== Mirror, Update, Move

        /// <summary>The language tests.</summary>
        private static void TestOtherLanguages() => LangTests.Run();


        /// <summary>A mirror copies, updates and deletes.</summary>
        private static void TestMirrorCopiesUpdatesAndDeletes()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.txt", "new a", 10);
            Put(l, @"sub\b.txt", "b");
            Put(l, @"sub\deep\c.txt", "c");
            Directory.CreateDirectory(Path.Combine(l, "empty"));
            Put(r, "a.txt", "old a", 0);
            Put(r, "x.txt", "extra");
            Put(r, @"gone\y.txt", "y");

            var result = Run(Pair(l, r, SyncMode.Mirror), plan =>
            {
                Equal(2, plan.NewFiles, "new files");
                Equal(1, plan.ChangedFiles, "changed");
                Equal(2, plan.DeletedFiles, "deleted");
            });
            Equal(RunStatus.Ok, result.Status, "status");
            Equal("new a", Read(r, "a.txt"), "updated a");
            Equal("c", Read(r, @"sub\deep\c.txt"), "deep copy");
            Check(HasDir(r, "empty"), "empty folder copied");
            Check(!Has(r, "x.txt") && !HasDir(r, "gone"), "extras removed");
            Equal(Base.AddMinutes(10), File.GetLastWriteTimeUtc(Path.Combine(r, "a.txt")), "modified time kept");
            var kept = HistoryFiles(r);
            Check(kept.SequenceEqual(new[] { "a.txt", "x.txt", "y.txt" }), "old versions kept: " + string.Join(",", kept));
            Equal("old a", File.ReadAllText(Directory.GetFiles(Path.Combine(r, Paths.HistoryName), "a.txt", SearchOption.AllDirectories)[0]), "old a kept");
            Check(!Directory.GetFiles(r, "*" + Paths.TempSuffix, SearchOption.AllDirectories).Any(), "no temp files");

            var again = PlanOnly(Pair(l, r, SyncMode.Mirror));
            Check(again.IsEmpty, "second run has nothing to do: " + string.Join("; ", again.Actions));
        }

        /// <summary>Update never deletes.</summary>
        private static void TestUpdateNeverDeletes()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.txt", "a");
            Put(r, "keep.txt", "mine");
            var result = Run(Pair(l, r, SyncMode.Update));
            Equal(1, result.Copied, "copied");
            Equal(0, result.Deleted, "deleted");
            Check(Has(r, "keep.txt") && Has(r, "a.txt"), "both there");
        }

        /// <summary>Move empties the source.</summary>
        private static void TestMoveEmptiesSource()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, @"cam\1.jpg", "one");
            Put(l, @"cam\2.jpg", "two");
            Put(l, "same.txt", "same", 5);
            Put(r, "same.txt", "same", 5);
            Directory.CreateDirectory(Path.Combine(l, "was-empty"));
            var result = Run(Pair(l, r, SyncMode.Move));
            Equal(3, result.Moved, "moved");
            Check(Has(r, @"cam\1.jpg") && Has(r, @"cam\2.jpg"), "in destination");
            Check(!Has(l, @"cam\1.jpg") && !Has(l, "same.txt"), "removed from source");
            Check(!HasDir(l, "cam"), "emptied folder removed");
            Check(HasDir(l, "was-empty"), "folder that was already empty stays");
            Check(Directory.Exists(l), "source folder itself stays");
            Check(!File.Exists(DataStore.RecordFile(Pair(l, r, SyncMode.Move).Id)), "no record for Move");
        }

        /// <summary>Files left out by the filters are left alone.</summary>
        private static void TestFiltersAreLeftAlone()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "doc.txt", "d");
            Put(l, "skip.tmp", "t");
            Put(l, @"node_modules\x.js", "x");
            Put(l, @"Projects\bin\out.dll", "o");
            Put(l, @"Projects\src\a.cs", "a");
            Put(r, "dest-only.tmp", "excluded in the destination too");
            var pair = Pair(l, r, SyncMode.Mirror);
            pair.Filters.ExcludeFolders = @"node_modules; Projects\bin";
            Run(pair);
            Check(Has(r, "doc.txt") && Has(r, @"Projects\src\a.cs"), "included copied");
            Check(!Has(r, "skip.tmp") && !HasDir(r, "node_modules") && !HasDir(r, @"Projects\bin"), "excluded not copied");
            Check(Has(r, "dest-only.tmp"), "excluded file in the destination isn't deleted");

            var only = Pair(l, NewDir("r2"), SyncMode.Mirror);
            only.Filters.Include = "*.cs; *.txt";
            var plan = PlanOnly(only);
            Check(plan.Actions.Where(a => a.IsCopy).Select(a => Paths.Name(a.Path)).OrderBy(n => n).SequenceEqual(new[] { "a.cs", "doc.txt" }), "include patterns");
        }

        /// <summary>A rename is found in a mirror.</summary>
        private static void TestRenameDetectedInMirror()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, @"Videos\holiday.mp4", new string('v', 5000), 3);
            Put(l, "other.txt", "o");
            var pair = Pair(l, r, SyncMode.Mirror);
            Run(pair);

            Directory.CreateDirectory(Path.Combine(l, "Archive"));
            File.Move(Path.Combine(l, "Videos", "holiday.mp4"), Path.Combine(l, "Archive", "Holiday 2026.mp4"));
            Directory.Delete(Path.Combine(l, "Videos"));
            var result = Run(pair, plan =>
            {
                Equal(1, plan.Renamed, "renamed");
                Equal(0, plan.NewFiles, "nothing copied");
                Equal(0, plan.DeletedFiles, "nothing deleted");
            });
            Equal(1, result.Renamed, "renamed result");
            Check(Has(r, @"Archive\Holiday 2026.mp4") && !Has(r, @"Videos\holiday.mp4"), "renamed in destination");
            Check(!HasDir(r, "Videos"), "old empty folder removed");
            Equal(0, HistoryFiles(r).Count, "nothing went to history");
        }

        /// <summary>A rename isn't guessed when two files could be it.</summary>
        private static void TestRenameIgnoredWhenAmbiguous()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.bin", new string('1', 2000), 1);
            Put(l, "b.bin", new string('2', 2000), 1);
            var pair = Pair(l, r, SyncMode.Mirror);
            Run(pair);
            File.Move(Path.Combine(l, "a.bin"), Path.Combine(l, "c.bin"));
            File.Move(Path.Combine(l, "b.bin"), Path.Combine(l, "d.bin"));
            var plan = PlanOnly(pair);
            if (Paths.IsWindows)
            {
                // NTFS file IDs tell the two files apart, so both renames are certain.
                Equal(2, plan.Renamed, "renames proven by file ID");
                Check(plan.Actions.Any(a => a.Kind == ActionKind.Rename && a.From == "a.bin" && a.Path == "c.bin"), "matched to the right file");
            }
            else
            {
                Equal(0, plan.Renamed, "ambiguous renames aren't guessed");
                Equal(2, plan.NewFiles, "copied instead");
            }
        }

        /// <summary>A rename that only changes upper and lower case.</summary>
        private static void TestCaseOnlyRename()
        {
            var left = new Tree();
            var right = new Tree();
            left.Add(new Entry { Path = "Photo.JPG", Size = 3, Mtime = 100 });
            right.Add(new Entry { Path = "photo.jpg", Size = 3, Mtime = 100 });
            var plan = Planner.Build(left, right, null, new PlanOptions { Mode = SyncMode.Mirror });
            Equal(1, plan.Actions.Count, "one action");
            Equal(ActionKind.Rename, plan.Actions[0].Kind, "rename");
            Equal("photo.jpg", plan.Actions[0].From, "from");
        }

        /// <summary>FAT drives' rounded times and summer time shifts don't count as changes.</summary>
        private static void TestClockChangeOnFatDrives()
        {
            var hour = TimeSpan.TicksPerHour;
            var two = TimeSpan.FromSeconds(2).Ticks;
            Check(Planner.TimesMatch(1000, 1000 + hour, two, true), "exactly an hour apart, on FAT");
            Check(Planner.TimesMatch(1000, 1000 + hour + two, two, true), "an hour and two seconds (FAT's 2-second steps)");
            Check(!Planner.TimesMatch(1000, 1000 + hour, two, false), "an hour apart elsewhere is a change");
            Check(!Planner.TimesMatch(1000, 1000 + 2 * hour, two, true), "two hours apart is a change");
            Check(!Planner.TimesMatch(1000, 1000 + 30 * TimeSpan.TicksPerMinute, two, true), "half an hour apart is a change");

            // After the clocks change, every file on a FAT drive looks an hour off: nothing is copied again.
            var left = new Tree();
            var right = new Tree();
            for (var i = 0; i < 5; i++)
            {
                left.Add(new Entry { Path = $"photo{i}.jpg", Size = 5000 + i, Mtime = Base.Ticks });
                right.Add(new Entry { Path = $"photo{i}.jpg", Size = 5000 + i, Mtime = Base.Ticks + hour });
            }
            right.Add(new Entry { Path = "edited.jpg", Size = 7, Mtime = Base.Ticks + hour });
            left.Add(new Entry { Path = "edited.jpg", Size = 8, Mtime = Base.Ticks + 2 * hour }); // really changed: different size
            Equal(6, Planner.Build(left, right, null, new PlanOptions { Mode = SyncMode.Mirror }).ChangedFiles, "without the allowance every file is copied");
            var plan = Planner.Build(left, right, null, new PlanOptions { Mode = SyncMode.Mirror, HourShift = true });
            Equal(1, plan.ChangedFiles, "with the allowance only the edited file is copied");
            Equal("edited.jpg", plan.Actions.Single(a => a.Kind == ActionKind.Update).Path, "the edited file");

            // Two-way: the record was made before the clocks changed; both sides shifted, nothing changed.
            var record = RecordOfPhotos(left, hour);
            var twoWay = Planner.Build(Shift(left, hour), Shift(right, hour), record, new PlanOptions { Mode = SyncMode.TwoWay, HourShift = true });
            Equal(0, twoWay.Actions.Count(a => a.Path.StartsWith("photo")), "two-way leaves shifted files alone");
        }

        /// <summary>Comparing contents finds a change with the same size and time.</summary>
        private static void TestCompareContents()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "same.txt", "hello", 0);
            Put(r, "same.txt", "hello", 0);
            Put(l, "sneaky.txt", "AAAA", 0); // same size and time, different bytes
            Put(r, "sneaky.txt", "BBBB", 0);

            var pair = Pair(l, r, SyncMode.Mirror);
            Equal(0, PlanOnly(pair).ChangedFiles, "size and time alone see no change");
            pair.CompareContents = true;
            var result = Run(pair, plan =>
            {
                Equal(1, plan.ChangedFiles, "contents compared");
                Equal("sneaky.txt", plan.Actions.Single(a => a.Kind == ActionKind.Update).Path, "the changed file");
            });
            Equal(RunStatus.Ok, result.Status, "status");
            Equal("AAAA", Read(r, "sneaky.txt"), "copied");

            // Two-way: neither side can be said to be the changed one, so both copies are kept.
            var l2 = NewDir("l");
            var r2 = NewDir("r");
            Put(l2, "notes.txt", "left", 0);
            Put(r2, "notes.txt", "rite", 0);
            var two = Pair(l2, r2, SyncMode.TwoWay);
            two.CompareContents = true;
            Equal(1, PlanOnly(two).Conflicts, "two-way keeps both");

            Check(Paths.SameContents(Path.Combine(l, "same.txt"), Path.Combine(r, "same.txt")), "same bytes");
            Check(!Paths.SameContents(Path.Combine(l, "same.txt"), Path.Combine(l, "sneaky.txt")), "different sizes");
        }

        /// <summary>A tree with every time moved.</summary>
        private static Tree Shift(Tree tree, long by)
        {
            var copy = new Tree();
            foreach (var e in tree.Items.Values) copy.Add(new Entry { Path = e.Path, Size = e.Size, Mtime = e.Mtime + by, IsDir = e.IsDir });
            return copy;
        }

        /// <summary>A record of the photos test.</summary>
        private static SyncRecord RecordOfPhotos(Tree left, long hour)
        {
            // A record of the photos as both sides were at the last sync (the right side an hour ahead, as above).
            var record = new SyncRecord();
            foreach (var e in left.Items.Values.Where(e => e.Path.StartsWith("photo")))
                record.Items[e.Path] = new RecordEntry { Path = e.Path, Size = e.Size, LeftMtime = e.Mtime, RightMtime = e.Mtime + hour };
            return record;
        }

        // ================================================================== Two-way

        /// <summary>Two-way's first run puts both sides together.</summary>
        private static void TestTwoWayFirstRunMerges()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "only-left.txt", "L");
            Put(r, "only-right.txt", "R");
            Put(l, "both.txt", "left version", 1);
            Put(r, "both.txt", "right version!", 2);
            var result = Run(Pair(l, r, SyncMode.TwoWay), plan => Equal(0, plan.DeletedFiles, "first run never deletes"));
            Check(Has(l, "only-right.txt") && Has(r, "only-left.txt"), "merged");
            Equal(1, result.Conflicts, "conflict");
            var conflict = "both (conflict 2026-10-24).txt";
            Equal("right version!", Read(l, "both.txt"), "newer keeps the name on the left");
            Equal("right version!", Read(r, "both.txt"), "newer keeps the name on the right");
            Equal("left version", Read(l, conflict), "older kept on the left");
            Equal("left version", Read(r, conflict), "older kept on the right");
        }

        /// <summary>Two-way carries changes and deletes both ways.</summary>
        private static void TestTwoWayPropagatesChangesAndDeletes()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.txt", "a");
            Put(l, "b.txt", "b");
            Put(l, @"dir\c.txt", "c");
            var pair = Pair(l, r, SyncMode.TwoWay);
            Run(pair);

            File.Delete(Path.Combine(l, "a.txt"));
            Put(r, "b.txt", "b changed on the right", 30);
            File.Delete(Path.Combine(r, "dir", "c.txt"));
            Directory.Delete(Path.Combine(r, "dir"));
            Put(r, "new-right.txt", "n");

            var result = Run(pair, plan =>
            {
                Equal(2, plan.DeletedFiles, "two deletes");
                Equal(1, plan.ChangedFiles, "one change");
                Equal(1, plan.NewFiles, "one new");
                Equal(0, plan.Conflicts, "no conflicts");
            });
            Equal(RunStatus.Ok, result.Status, "status");
            Check(!Has(r, "a.txt"), "delete on left reaches the right");
            Check(!Has(l, @"dir\c.txt") && !HasDir(l, "dir"), "folder deleted on right is removed on the left");
            Equal("b changed on the right", Read(l, "b.txt"), "change on right reaches the left");
            Check(Has(l, "new-right.txt"), "new file reaches the left");
            Check(HistoryFiles(r).Contains("a.txt") && HistoryFiles(l).Contains("b.txt") && HistoryFiles(l).Contains("c.txt"), "old versions kept on both sides");
            Check(PlanOnly(pair).IsEmpty, "in step afterwards");
        }

        /// <summary>In two-way, a change beats a delete.</summary>
        private static void TestTwoWayChangeBeatsDelete()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "doc.txt", "v1");
            var pair = Pair(l, r, SyncMode.TwoWay);
            Run(pair);
            Put(l, "doc.txt", "v2 longer", 9);
            File.Delete(Path.Combine(r, "doc.txt"));
            Run(pair);
            Equal("v2 longer", Read(r, "doc.txt"), "the changed file comes back");
        }

        /// <summary>In two-way, a rename on the right is followed.</summary>
        private static void TestTwoWayRenameOnRight()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "report.docx", new string('r', 3000), 4);
            var pair = Pair(l, r, SyncMode.TwoWay);
            Run(pair);
            File.Move(Path.Combine(r, "report.docx"), Path.Combine(r, "Final report.docx"));
            var result = Run(pair, plan => Equal(1, plan.Renamed, "rename"));
            Check(Has(l, "Final report.docx") && !Has(l, "report.docx"), "renamed on the left");
            Equal(0, result.Copied, "nothing copied");
        }

        /// <summary>In two-way, a missing folder is refused.</summary>
        private static void TestTwoWayMissingFolderIsRefused()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.txt", "a");
            var pair = Pair(l, r, SyncMode.TwoWay);
            Run(pair);
            Directory.Delete(r, true);
            try
            {
                SyncSession.Open(pair, Triggers.Manual).Dispose();
                throw new Exception("should have refused");
            }
            catch (SyncProblem p)
            {
                Check(p.Message.Contains("wasn't found"), "message: " + p.Message);
            }
            Check(Has(l, "a.txt"), "nothing deleted");
        }

        // ================================================================== safety and plumbing

        /// <summary>An empty source needs the person to say yes.</summary>
        private static void TestEmptySourceNeedsConfirmation()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            for (var i = 0; i < 5; i++) Put(r, $"f{i}.txt", "x");
            var pair = Pair(l, r, SyncMode.Mirror);
            using (var s = SyncSession.Open(pair, Triggers.Manual))
            {
                s.Scan();
                s.BuildPlan();
                Check(s.SafetyCheck().Any(i => i.NeedsConfirmation), "empty source flagged");
            }
            var result = Runner.RunUnattended(pair, Triggers.Scheduled);
            Equal(RunStatus.Skipped, result.Status, "unattended run pauses");
            Check(result.Message.StartsWith("Paused"), "message");
            Equal(5, Directory.GetFiles(r).Length, "nothing deleted");
        }

        /// <summary>Deleting a lot pauses the run.</summary>
        private static void TestMassDeletePaused()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            for (var i = 0; i < 30; i++) Put(l, $"f{i}.txt", "x");
            var pair = Pair(l, r, SyncMode.Mirror);
            Run(pair);
            for (var i = 0; i < 20; i++) File.Delete(Path.Combine(l, $"f{i}.txt"));
            using (var s = SyncSession.Open(pair, Triggers.Manual))
            {
                s.Scan();
                s.BuildPlan();
                Check(s.SafetyCheck(true).Any(i => i.NeedsConfirmation && i.Message.Contains("more than half")), "mass delete flagged");
                Check(!s.SafetyCheck(false).Any(i => i.NeedsConfirmation), "not flagged when turned off");
            }
        }

        /// <summary>Folders inside each other are refused.</summary>
        private static void TestOverlappingFoldersRefused()
        {
            var l = NewDir("l");
            var inner = Path.Combine(l, "backup");
            Directory.CreateDirectory(inner);
            try
            {
                SyncSession.Open(Pair(l, inner, SyncMode.Mirror), Triggers.Manual).Dispose();
                throw new Exception("should have refused");
            }
            catch (SyncProblem p)
            {
                Check(p.Message.Contains("inside"), p.Message);
            }
        }

        /// <summary>A pair runs once at a time.</summary>
        private static void TestOnlyOneRunAtATime()
        {
            var pair = Pair(NewDir("l"), NewDir("r"), SyncMode.Mirror);
            using (SyncSession.Open(pair, Triggers.Manual))
            {
                try
                {
                    SyncSession.Open(pair, Triggers.Manual).Dispose();
                    throw new Exception("second run allowed");
                }
                catch (SyncProblem p)
                {
                    Check(p.Message.Contains("already running"), p.Message);
                }
            }
            SyncSession.Open(pair, Triggers.Manual).Dispose();
        }

        /// <summary>Nothing below an unreadable folder is deleted.</summary>
        private static void TestUnreadableFolderIsProtected()
        {
            var left = new Tree();
            var right = new Tree();
            left.Add(new Entry { Path = "Docs", IsDir = true });
            left.Unreadable.Add("Docs");
            right.Add(new Entry { Path = "Docs", IsDir = true });
            right.Add(new Entry { Path = @"Docs\a.txt", Size = 1 });
            right.Add(new Entry { Path = "other.txt", Size = 1 });
            var plan = Planner.Build(left, right, null, new PlanOptions { Mode = SyncMode.Mirror });
            Check(plan.Actions.All(a => !a.Path.StartsWith("Docs")), "nothing under an unreadable folder is touched");
            Check(plan.Actions.Any(a => a.Path == "other.txt" && a.Kind == ActionKind.Delete), "the rest still syncs");
        }

        /// <summary>An action left out runs next time.</summary>
        private static void TestUntickedActionIsRetried()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.txt", "a");
            Put(l, "b.txt", "b");
            var pair = Pair(l, r, SyncMode.TwoWay);
            using (var s = SyncSession.Open(pair, Triggers.Manual))
            {
                s.Scan();
                var plan = s.BuildPlan();
                plan.Actions.First(a => a.Path == "b.txt").Enabled = false;
                s.Execute();
            }
            Check(Has(r, "a.txt") && !Has(r, "b.txt"), "only the ticked one ran");
            var again = PlanOnly(pair);
            Check(again.Actions.Any(a => a.Path == "b.txt" && a.Kind == ActionKind.Copy), "unticked step comes back next time (not a delete)");
        }

        /// <summary>Leftover temporary files are removed, and copies are checked.</summary>
        private static void TestLeftoverTempRemovedAndVerify()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "big.bin", new string('z', 3 * 1024 * 1024 + 17));
            Put(r, "big.bin" + Paths.TempSuffix, "half-written");
            var pair = Pair(l, r, SyncMode.Mirror);
            pair.Verify = true;
            var result = Run(pair);
            Equal(RunStatus.Ok, result.Status, "status");
            Equal(new FileInfo(Path.Combine(l, "big.bin")).Length, new FileInfo(Path.Combine(r, "big.bin")).Length, "full copy");
            Check(!Has(r, "big.bin" + Paths.TempSuffix), "leftover removed");
        }

        /// <summary>Keeping no history means files are really deleted.</summary>
        private static void TestNoHistoryMeansDelete()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(r, "old.txt", "o");
            Put(l, "new.txt", "n");
            var pair = Pair(l, r, SyncMode.Mirror);
            pair.KeepDays = -1;
            Run(pair);
            Check(!Has(r, "old.txt") && !HasDir(r, Paths.HistoryName), "deleted permanently");
        }

        /// <summary>A history folder of one's own, and removing old versions.</summary>
        private static void TestCustomHistoryFolderAndCleanup()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            var h = NewDir("h");
            Put(l, "a.txt", "new", 5);
            Put(r, "a.txt", "old", 1);
            var pair = Pair(l, r, SyncMode.Mirror, "My backup");
            pair.HistoryFolder = h;
            pair.KeepDays = 7;
            Run(pair);
            var folder = Path.Combine(h, "My backup");
            Equal(1, Directory.GetFiles(folder, "a.txt", SearchOption.AllDirectories).Length, "kept in the chosen folder");
            Directory.CreateDirectory(Path.Combine(folder, "2020-01-01 101010"));
            Directory.CreateDirectory(Path.Combine(folder, "not a run"));
            Equal(1, History.Cleanup(pair, r, Side.Right, DateTime.Now), "old run removed");
            Check(Directory.Exists(Path.Combine(folder, "not a run")), "other folders left alone");
        }


        // ================================================================== earlier versions

        /// <summary>A backup with three syncs' worth of kept versions, made by hand with known times.</summary>
        private static (string Root, string History) VersionedBackup()
        {
            var r = NewDir("versions");
            var h = Path.Combine(r, Paths.HistoryName);
            // Now: report v3, photo, a file added later.
            Put(r, "Docs\\report.txt", "v3");
            Put(r, "photo.jpg", "photo");
            Put(r, "added-later.txt", "new");
            Put(r, "half" + Paths.TempSuffix, "unfinished");
            // 1 Oct: report v1 replaced. 10 Oct: report v2 replaced, and old.txt deleted. 20 Oct: nothing for report.
            Put(h, "2026-10-01 090000\\Docs\\report.txt", "v1");
            Put(h, "2026-10-10 090000\\Docs\\report.txt", "v2");
            Put(h, "2026-10-10 090000\\old.txt", "gone");
            Put(h, "2026-10-20 090000\\photo.jpg", "older photo");
            Directory.CreateDirectory(Path.Combine(h, "not a run"));
            return (r, h);
        }

        /// <summary>Earlier versions are read from the history.</summary>
        private static void TestEarlierVersionsAreRead()
        {
            var (r, h) = VersionedBackup();
            var v = Versions.Read(h);
            Check(v.Files.SequenceEqual(new[] { "Docs\\report.txt", "old.txt", "photo.jpg" }), "files with versions: " + string.Join(", ", v.Files));
            var report = v.Of("docs\\REPORT.txt");
            Equal(2, report.Count, "two versions of the report (any case)");
            Equal(new DateTime(2026, 10, 10, 9, 0, 0), report[0].ReplacedAt, "newest first");
            Equal("v1", File.ReadAllText(report[1].FullPath), "the oldest");
            Equal(4, v.Count, "versions in all");
            Equal(3, v.Runs.Count, "three syncs kept something");
            Equal(0, Versions.Read(Path.Combine(r, "nothing here")).Count, "no history folder: none");
            var now = Versions.CurrentFiles(r);
            Check(now.OrderBy(x => x).SequenceEqual(new[] { "added-later.txt", "Docs\\report.txt", "photo.jpg" }.OrderBy(x => x)), "files now, without history or unfinished copies: " + string.Join(", ", now));
        }

        /// <summary>The folder as it was at a run.</summary>
        private static void TestTheFolderAsItWas()
        {
            var (r, h) = VersionedBackup();
            var v = Versions.Read(h);
            var now = Versions.CurrentFiles(r);
            string Content(List<(string Relative, string From)> plan, string rel) => File.ReadAllText(plan.Single(x => x.Relative == rel).From);

            var beforeOct10 = v.AsItWas(new DateTime(2026, 10, 10, 9, 0, 0), now, x => Paths.Full(r, x));
            Equal("v2", Content(beforeOct10, "Docs\\report.txt"), "the report as it was until 10 Oct");
            Equal("gone", Content(beforeOct10, "old.txt"), "a deleted file comes back");
            Equal("older photo", Content(beforeOct10, "photo.jpg"), "the photo as it was until 20 Oct");

            var beforeOct1 = v.AsItWas(new DateTime(2026, 10, 1, 9, 0, 0), now, x => Paths.Full(r, x));
            Equal("v1", Content(beforeOct1, "Docs\\report.txt"), "the first report");

            var latest = v.AsItWas(new DateTime(2026, 10, 30), now, x => Paths.Full(r, x));
            Equal("v3", Content(latest, "Docs\\report.txt"), "after every sync: as it is now");
            Check(!latest.Any(x => x.Relative == "old.txt"), "the deleted file isn't there now");

            var target = Path.Combine(_root, "as-it-was-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Equal(null, Versions.CheckTarget(target, r, h), "a new folder is fine");
            var problems = new List<string>();
            var steps = new List<int>();
            Equal(4, Versions.CopyAsItWas(beforeOct10, target, (d, t) => steps.Add(d), problems, CancellationToken.None), "four files copied");
            Equal("v2", Read(target, "Docs\\report.txt"), "copied as it was");
            Equal("gone", Read(target, "old.txt"), "with the deleted file");
            Equal("v3", Read(r, "Docs\\report.txt"), "the backup isn't touched");
            Check(steps.Last() == 4 && problems.Count == 0, "progress to the end, no problems");
            Check(Versions.CheckTarget(target, r, h).Contains("empty"), "a folder with files in it isn't used");
            Check(Versions.CheckTarget(Path.Combine(r, "inside"), r, h).Contains("outside the backup"), "not inside the backup");
            Check(Versions.CheckTarget(Path.GetDirectoryName(r), r, h).Contains("outside the backup"), "not around the backup either");
            Check(Versions.CheckTarget("", r, h) != null, "a folder must be chosen");
        }

        /// <summary>Restoring everything: onto a new PC, again (nothing to do), over a changed file (kept first), and as it was.</summary>
        private static void TestRestoringEverything()
        {
            var (r, h) = VersionedBackup();
            var target = NewDir("new-pc");
            Equal(null, Restore.CheckTarget(target, r, h), "a folder outside the backup is fine, even one with files in it");
            Check(Restore.CheckTarget(Path.Combine(r, "Docs"), r, h).Contains("outside the backup"), "not inside the backup");
            Check(Restore.CheckTarget(Path.GetDirectoryName(r), r, h).Contains("outside the backup"), "not around it");
            Check(Restore.CheckTarget(Path.Combine(_root, "elsewhere"), Path.Combine(_root, "no backup here"), null).Contains("can't be found"), "a backup that isn't there");
            Check(Restore.CheckTarget("", r, h) != null, "a folder must be chosen");
            var outsideHistory = Path.Combine(_root, "hist-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            Check(Restore.CheckTarget(Path.Combine(outsideHistory, "x"), r, outsideHistory).Contains("kept versions"), "not inside the kept versions");

            // A new PC: everything is copied, with the backup's own times.
            var plan = Restore.Plan(r, h, null, target);
            Equal("added-later.txt, Docs\\report.txt, photo.jpg", string.Join(", ", plan.Files.Select(f => f.Relative)), "every file in the backup, not its history or unfinished copies");
            Check(plan.Files.All(f => f.Action == RestoreAction.Copy) && plan.ToCopy == 3 && plan.BytesToCopy == 3 + 2 + 5, "all of it is copied: " + plan.BytesToCopy);
            var steps = new List<int>();
            var result = Restore.Run(plan, new DateTime(2026, 11, 29, 20, 0, 0), (d, t) => steps.Add(d), CancellationToken.None);
            Equal(3, result.Copied, "three files put back");
            Check(result.PutAside == 0 && result.PutAsideFolder == null && result.Problems.Count == 0, "nothing put aside, no problems");
            Equal("v3", Read(target, "Docs\\report.txt"), "the report as it is in the backup");
            Equal(File.GetLastWriteTimeUtc(Path.Combine(r, "photo.jpg")), File.GetLastWriteTimeUtc(Path.Combine(target, "photo.jpg")), "with the backup's own time");
            Check(steps.SequenceEqual(new[] { 1, 2, 3 }), "progress to the end");
            Check(!Directory.EnumerateFiles(target, "*" + Paths.TempSuffix, SearchOption.AllDirectories).Any(), "no unfinished copies left");

            // Again: everything is already there.
            var again = Restore.Plan(r, h, null, target);
            Check(again.ToCopy == 0 && again.AlreadyThere == 3, "nothing to do the second time");

            // A file changed since: the one there now is put aside first.
            Put(target, "Docs\\report.txt", "changed on the new PC", 30);
            var changed = Restore.Plan(r, h, null, target);
            Check(changed.Different == 1 && changed.ToCopy == 1 && changed.AlreadyThere == 2, "one file is different");
            var put = Restore.Run(changed, new DateTime(2026, 11, 29, 21, 0, 0), null, CancellationToken.None);
            Equal(1, put.PutAside, "it was put aside");
            Equal(Path.Combine(target, Restore.PutAsideName, "2026-11-29 210000"), put.PutAsideFolder, "in a folder named after the time");
            Equal("changed on the new PC", Read(put.PutAsideFolder, "Docs\\report.txt"), "the changed file is kept");
            Equal("v3", Read(target, "Docs\\report.txt"), "and the backup's copy is in its place");

            // As it was before the run of 10 October, into another folder.
            var earlier = NewDir("as-it-was");
            var old = Restore.Plan(r, h, new DateTime(2026, 10, 10, 9, 0, 0), earlier);
            Restore.Run(old, DateTime.Now, null, CancellationToken.None);
            Equal("v2", Read(earlier, "Docs\\report.txt"), "the report as it was then");
            Equal("gone", Read(earlier, "old.txt"), "a file deleted since comes back");
            Equal("older photo", Read(earlier, "photo.jpg"), "the photo as it was then");
            Equal("v3", Read(r, "Docs\\report.txt"), "the backup itself isn't touched");

            // Only backups (one way) are offered.
            var pairs = new[] { Pair(r, target, SyncMode.Mirror), Pair(r, target, SyncMode.TwoWay), Pair(r, target, SyncMode.Update) };
            Equal(2, Restore.Backups(pairs).Count(), "mirror and update pairs, not two-way ones");
        }

        /// <summary>Putting a version back keeps the current file first.</summary>
        private static void TestPuttingAVersionBack()
        {
            var (r, h) = VersionedBackup();
            var pair = Pair(NewDir("l"), r, SyncMode.Mirror);
            var v1 = Versions.Read(h).Of("Docs\\report.txt").Last();
            Versions.PutBack(v1, pair, Side.Right, pair.Left.Path, r, new DateTime(2026, 11, 2, 10, 0, 0));
            Equal("v1", Read(r, "Docs\\report.txt"), "the earlier version is back in its place");
            var after = Versions.Read(h);
            Equal("v3", File.ReadAllText(after.Of("Docs\\report.txt")[0].FullPath), "the one that was there is kept first, so it can be undone");
            Equal(3, after.Of("Docs\\report.txt").Count, "and the earlier version is still kept too");

            // Putting back in the same second as a sync: the kept copy still keeps its own name.
            Versions.PutBack(Versions.Read(h).Of("Docs\\report.txt").Last(), pair, Side.Right, pair.Left.Path, r, new DateTime(2026, 10, 10, 9, 0, 0));
            var same = Versions.Read(h);
            Equal(4, same.Of("Docs\\report.txt").Count, "a fourth version, under its own name");
            Check(!same.Files.Any(f => f.Contains("(2)")), "no renamed copies: " + string.Join(", ", same.Files));

            // A deleted file comes back where it was.
            Versions.PutBack(Versions.Read(h).Of("old.txt")[0], pair, Side.Right, pair.Left.Path, r, new DateTime(2026, 11, 2, 10, 5, 0));
            Equal("gone", Read(r, "old.txt"), "the deleted file is back");

            // Even a pair that keeps no history keeps the copy it replaces when putting a version back.
            pair.KeepDays = -1;
            Versions.PutBack(Versions.Read(h).Of("photo.jpg")[0], pair, Side.Right, pair.Left.Path, r, new DateTime(2026, 11, 2, 10, 10, 0));
            Check(Versions.Read(h).Of("photo.jpg").Any(x => File.ReadAllText(x.FullPath) == "photo"), "the photo that was there is kept");
            Check(!Directory.EnumerateFiles(r, "*" + Paths.TempSuffix, SearchOption.AllDirectories).Any(f => !f.EndsWith("half" + Paths.TempSuffix)), "no unfinished copies left");
        }

        /// <summary>Versions come from real syncs.</summary>
        private static void TestVersionsComeFromRealSyncs()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.txt", "new", 5);
            Put(r, "a.txt", "old", 1);
            Put(r, "extra.txt", "x");
            var pair = Pair(l, r, SyncMode.Mirror);
            Run(pair);
            var v = Versions.Read(History.BaseFolder(pair, r, Side.Right));
            Equal("old", File.ReadAllText(v.Of("a.txt").Single().FullPath), "the replaced file is an earlier version");
            Equal("x", File.ReadAllText(v.Of("extra.txt").Single().FullPath), "so is the deleted one");
        }

        /// <summary>A record is written and read back the same.</summary>
        private static void TestRecordRoundTrip()
        {
            var record = new SyncRecord { LeftRoot = "L", RightRoot = "R" };
            record.Items["a\\b.txt"] = new RecordEntry { Path = "a\\b.txt", Size = 5, LeftMtime = 1, RightMtime = 2, LeftId = 3, RightId = 4 };
            record.Items["a"] = new RecordEntry { Path = "a", IsDir = true };
            var file = Path.Combine(_root, "rec.db");
            record.Save(file);
            var back = SyncRecord.Load(file);
            Equal(2, back.Items.Count, "count");
            Equal(4L, back.Get("A\\B.TXT").RightId, "case-insensitive lookup");
            Equal("R", back.RightRoot, "roots");
            File.WriteAllText(file, "garbage");
            Check(SyncRecord.Load(file).IsEmpty, "damaged record is ignored");
        }

        /// <summary>Pairs are saved and read back.</summary>
        private static void TestPairsSaveAndLoad()
        {
            var pair = Pair(@"C:\a", @"\\nas\share\b", SyncMode.TwoWay, "Photos");
            pair.Schedule.Kind = ScheduleKind.Weekly;
            pair.Filters.Exclude = "*.bak";
            DataStore.SavePairs(new[] { pair });
            var back = DataStore.LoadPairs().Single();
            Equal("Photos", back.Name, "name");
            Equal(SyncMode.TwoWay, back.Mode, "mode");
            Equal(ScheduleKind.Weekly, back.Schedule.Kind, "schedule");
            Equal("*.bak", back.Filters.Exclude, "filters");
            Check(back.Right.IsNetwork, "network");
            Equal(30, back.LiveDelaySeconds, "defaults survive");

            File.WriteAllText(DataStore.PairsFile, "[{\"Id\":\"x\",\"Name\":\"Old\"}]");
            var old = DataStore.LoadPairs().Single();
            Check(old.DetectRenames && old.InRunAll && old.KeepDays == 30 && old.Filters.Include == "*", "missing settings get defaults");
            DataStore.SavePairs(new FolderPair[0]);
        }

        /// <summary>Runs are kept.</summary>
        private static void TestRunLog()
        {
            var l = NewDir("l");
            var r = NewDir("r");
            Put(l, "a.txt", "a");
            var pair = Pair(l, r, SyncMode.Mirror, "Logged");
            var result = Run(pair);
            var latest = RunLog.Latest(RunLog.All(), pair.Id);
            Equal(result.Started, latest.Started, "logged");
            Check(File.Exists(latest.LogFile) && File.ReadAllText(latest.LogFile).Contains("Copied in Destination: a.txt"), "text log");
            Equal("1 copied · 1 B", latest.Summary, "summary");
        }

        /// <summary>Paths are joined and split right.</summary>
        private static void TestPaths()
        {
            Equal(@"\\nas\photos", Paths.ShareRoot(@"\\nas\photos\2026\jan"), "share root");
            Check(Paths.IsUnc(@"\\nas\x") && !Paths.IsUnc(@"C:\x") && !Paths.IsUnc(@"\\?\C:\x"), "unc");
            Equal("E:", Paths.DriveOf(@"e:\stuff"), "drive");
            Equal("Pair_ x", Paths.SafeName("Pair: x"), "safe name");
            Check(Paths.Overlap(_root, Path.Combine(_root, "x")), "nested overlaps");
            Check(!Paths.Overlap(Path.Combine(_root, "ab"), Path.Combine(_root, "abc")), "prefix isn't overlap");
            Equal("x" + Path.DirectorySeparatorChar + "y", Paths.Relative(_root, Path.Combine(_root, "x", "y")).Replace('\\', Path.DirectorySeparatorChar), "relative");
            var taken = new HashSet<string>(Paths.Comparer) { @"d\a (conflict 2026-10-24).txt" };
            Equal(@"d\a (conflict 2026-10-24 2).txt", Planner.ConflictName(@"d\a.txt", new DateTime(2026, 10, 24), taken), "conflict name");
            Equal("Makefile (conflict 2026-10-24)", Planner.ConflictName("Makefile", new DateTime(2026, 10, 24), new HashSet<string>()), "no extension");
        }

        /// <summary>Wildcards match the right files.</summary>
        private static void TestWildcards()
        {
            var f = new FileFilter(new Filters { Include = "*.jpg; IMG_????.png", Exclude = "~$*", SkipHidden = true });
            Check(f.IncludeFile("a.JPG", "a.JPG", FileAttributes.Normal), "case-insensitive");
            Check(f.IncludeFile("IMG_0001.png", "IMG_0001.png", FileAttributes.Normal), "? pattern");
            Check(!f.IncludeFile("IMG_01.png", "IMG_01.png", FileAttributes.Normal), "? needs exactly one");
            Check(!f.IncludeFile("x.jpg", "x.jpg", FileAttributes.Hidden), "hidden skipped");
            Check(!f.IncludeFolder(Paths.HistoryName, Paths.HistoryName, FileAttributes.Directory), "history folder always skipped");
            Check(f.IncludeFolder(@"x\" + Paths.HistoryName, Paths.HistoryName, FileAttributes.Directory), "only at the top");
        }

        /// <summary>Schedules' tasks are made right.</summary>
        private static void TestSchedules()
        {
            var pair = Pair(@"C:\a", @"D:\b", SyncMode.Mirror, "Nightly");
            pair.Schedule = new Schedule { Kind = ScheduleKind.Weekly, Time = "21:30", Days = (1 << 1) | (1 << 5) };
            var xml = Schedules.TaskXml(pair, @"C:\Program Files\KUDUSYNC\KUDUSYNC.exe", @"PC\azeem", new DateTime(2026, 10, 24));
            Check(xml.Contains("<StartBoundary>2026-10-24T21:30:00</StartBoundary>"), "start");
            Check(xml.Contains("<Monday /><Friday />"), "days");
            Check(xml.Contains("--run-scheduled " + pair.Id), "action");
            Check(System.Xml.Linq.XDocument.Parse(xml.Substring(xml.IndexOf("<Task"))) != null, "valid XML");
            Equal("Mon, Fri at 21:30", pair.Schedule.Describe(), "describe");
            Equal(new DateTime(2026, 10, 30, 21, 30, 0), pair.Schedule.NextAfter(new DateTime(2026, 10, 27, 9, 0, 0)), "next run (Tue → Fri)");
            pair.Schedule = new Schedule { Kind = ScheduleKind.EveryHours, Hours = 4 };
            Equal(new DateTime(2026, 10, 24, 12, 0, 0), pair.Schedule.NextAfter(new DateTime(2026, 10, 24, 9, 15, 0)), "every 4 hours");
            Check(Schedules.TaskXml(pair, "k.exe", "u", DateTime.Today).Contains("<Interval>PT4H</Interval>"), "repetition");
        }

        /// <summary>SyncToy's pairs are brought in from a real-looking file.</summary>
        private static void TestSyncToyImport()
        {
            var a = new SyncToy.SyncEngineConfig("Photos", @"C:\Pictures", @"E:\Backup\Pictures", "Echo", "*.jpg", "*.tmp", FileAttributes.Hidden, true);
            var b = new SyncToy.SyncEngineConfig("Docs", @"C:\Docs", @"\\nas\docs", "Synchronize", "*", "", 0, false);
            b.exceptionalDirs = new SyncToy.ExceptionalDirList();
            b.exceptionalDirs.LeftDirectories.Add(@"C:\Docs\Temp");
            var c = new SyncToy.SyncEngineConfig("Add only", @"C:\In", @"D:\Out", "Contribute", "*", "", 0, false);
            var stream = new MemoryStream();
#pragma warning disable SYSLIB0011
            var bf = new BinaryFormatter();
            bf.Serialize(stream, a);
            bf.Serialize(stream, b);
            bf.Serialize(stream, c);
#pragma warning restore SYSLIB0011
            stream.Position = 0;
            var found = SyncToyImport.Read(stream);
            Equal(3, found.Count, "pairs found");
            Equal(SyncMode.Mirror, found[0].Mode, "echo = mirror");
            Equal(SyncMode.TwoWay, found[1].Mode, "synchronize = two-way");
            Equal(SyncMode.Update, found[2].Mode, "contribute = update");
            var photos = SyncToyImport.ToPair(found[0]);
            Equal("Photos", photos.Name, "name");
            Equal(@"E:\Backup\Pictures", found[0].Right, "right");
            Equal("*.jpg", photos.Filters.Include, "include");
            Check(photos.Filters.Exclude.Contains("*.tmp"), "exclude");
            Check(photos.Filters.SkipHidden && photos.CompareContents && !photos.Verify, "attributes, and \"check file contents\" compares contents");
            Check(found[1].ExcludedFolders.Contains(@"C:\Docs\Temp"), "excluded folders");

            try
            {
                SyncToyImport.Read(new MemoryStream(new byte[] { 1, 2, 3 }));
                throw new Exception("garbage accepted");
            }
            catch (InvalidDataException) { }
        }

        /// <summary>Made-up, damaged SyncToy files are refused with a message, never crash the app.</summary>
        private static void TestSyncToyDamagedFiles()
        {
            byte[] Made(Action<BinaryWriter> body)
            {
                var m = new MemoryStream();
                var w = new BinaryWriter(m);
                w.Write((byte)0); w.Write(1); w.Write(-1); w.Write(1); w.Write(0); // header
                body(w);
                w.Flush();
                return m.ToArray();
            }
            void Refused(byte[] data, string what)
            {
                try
                {
                    SyncToyImport.Read(new MemoryStream(data));
                    throw new Exception(what + ": accepted");
                }
                catch (InvalidDataException) { }
                catch (EndOfStreamException) { }
            }
            // Thousands of records nested inside each other.
            Refused(Made(w => { for (var i = 0; i < 100000; i++) { w.Write((byte)12); w.Write(i); w.Write("x"); } }), "deep nesting");
            // An array claiming a billion dimensions.
            Refused(Made(w => { w.Write((byte)7); w.Write(1); w.Write((byte)0); w.Write(1_000_000_000); }), "huge array shape");
            // Dimensions that multiply to far more than fits.
            Refused(Made(w => { w.Write((byte)7); w.Write(1); w.Write((byte)0); w.Write(3); w.Write(9_000_000); w.Write(9_000_000); w.Write(9_000_000); }), "huge array");
            // A run of "nothing" counted backwards.
            Refused(Made(w => { w.Write((byte)16); w.Write(1); w.Write(5); w.Write((byte)14); w.Write(-3); }), "negative run");

            // A very long chain of objects, each pointing to the next: read without running out of room.
            var chain = Made(w =>
            {
                const int n = 200000;
                for (var i = 0; i < n; i++)
                {
                    w.Write((byte)16); w.Write(10 + i); w.Write(1); // an array holding a reference to the next one
                    w.Write((byte)9); w.Write(10 + i + 1);
                }
                w.Write((byte)11);
            });
            SyncToyImport.Read(new MemoryStream(chain));
        }
    }
}

namespace SyncToy
{
    // Stand-ins with the same field names as SyncToy 2.1's settings classes, to produce a realistic file to import.
    [Serializable]
    public class ExceptionalDirList
    {
        public System.Collections.ArrayList LeftDirectories = new System.Collections.ArrayList();
        public System.Collections.ArrayList RightDirectories = new System.Collections.ArrayList();
    }

    [Serializable]
    public class SyncEngineConfig
    {
        private string name;
        private string leftDir;
        private string rightDir;
        private string searchPattern;
        private string excludedPattern;
        private string syncModeName;
        public ExceptionalDirList exceptionalDirs;
        private bool computeHash;
        private bool active = true;
        private bool backupOlderFile = true;
        private DateTime dateTimeLastSync = DateTime.Now;
        private System.IO.FileAttributes excludedFileAttributes;

        public SyncEngineConfig(string name, string left, string right, string mode, string include, string exclude, System.IO.FileAttributes attributes, bool hash)
        {
            this.name = name;
            leftDir = left;
            rightDir = right;
            syncModeName = mode;
            searchPattern = include;
            excludedPattern = exclude;
            excludedFileAttributes = attributes;
            computeHash = hash;
        }

        public override string ToString() => name + leftDir + rightDir + searchPattern + excludedPattern + syncModeName + computeHash + active + backupOlderFile + dateTimeLastSync + excludedFileAttributes;
    }
}
