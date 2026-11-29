// Restore everything: for when a PC died or a folder was lost. Four steps: which backup (one of the backup pairs, or a
// backup folder chosen by hand on a new PC), from when (as it is now, or as it was before an earlier run, from the kept
// versions), where to (where it came from, or another folder), then a check of what will happen before anything is
// copied. Files already there and the same are left; files there that are different are put aside first (Core/Restore.cs).
// The backup itself is only read.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Kudusync.Controls;
using Kudusync.Core;

namespace Kudusync.Views
{
    public sealed class RestoreWindow : Window
    {
        /// <summary>The backup pairs offered.</summary>
        private readonly List<FolderPair> _backups;
        /// <summary>Each step's panel.</summary>
        private readonly StackPanel[] _steps = new StackPanel[4];
        /// <summary>"Step 2 of 4".</summary>
        private readonly TextBlock _stepTitle = Ui.Subtle(string.Empty, 12, false);
        /// <summary>Why the next step can't come yet, or how it went.</summary>
        private readonly TextBlock _note = Ui.Subtle(string.Empty, 12.5, true);
        /// <summary>Goes back a step.</summary>
        private readonly Button _back;
        /// <summary>Goes on a step, or restores on the last one.</summary>
        private readonly Button _next;
        /// <summary>Stops restoring.</summary>
        private readonly Button _stop;
        /// <summary>How far the restore is.</summary>
        private readonly ProgressBar _bar = new ProgressBar { Maximum = 1, Height = 6, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        /// <summary>The step shown (0 to 3).</summary>
        private int _step;
        /// <summary>Stops the restore (null when none is going on).</summary>
        private CancellationTokenSource _working;

        /// <summary>The backup's folder.</summary>
        private string _backupRoot;
        /// <summary>Its kept versions' folder.</summary>
        private string _history;
        /// <summary>The pair chosen (null for a folder chosen by hand).</summary>
        private FolderPair _pair;
        /// <summary>As it was before this run (null: as it is now).</summary>
        private DateTime? _asOf;
        /// <summary>Where to put the files back.</summary>
        private string _target;
        /// <summary>The runs with kept versions, newest first.</summary>
        private List<DateTime> _runs = new List<DateTime>();
        /// <summary>The plan, once worked out.</summary>
        private RestorePlan _plan;

        /// <summary>For the self-test: don't ask before restoring.</summary>
        public bool SkipConfirm { get; set; }
        /// <summary>The plan worked out (for the self-test).</summary>
        public RestorePlan Plan => _plan;
        /// <summary>The step shown, from 1 (for the self-test).</summary>
        public int Step => _step + 1;

        /// <summary>Makes the window, at its first step.</summary>
        public RestoreWindow(Window owner, IEnumerable<FolderPair> pairs)
        {
            _backups = Restore.Backups(pairs ?? Enumerable.Empty<FolderPair>()).ToList();
            Width = 680;
            Height = 600;
            MinHeight = 480;
            Dialogs.Prepare(this, "Restore everything · " + AppInfo.Name, owner);

            var root = new Grid { Margin = new Thickness(24, 20, 24, 18) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.Children.Add(Ui.Column(Ui.Heading("Restore everything", 19), _stepTitle.Margin(0, 2, 0, 0),
                Ui.Subtle("Puts a backup's files back, for example on a new PC. The backup itself isn't changed, and nothing on this PC is replaced without being kept first.", 12.5)
                    .Margin(0, 6, 0, 10)).At(0, 0));
            var body = new Grid();
            for (var i = 0; i < 4; i++)
            {
                _steps[i] = new StackPanel { Visibility = i == 0 ? Visibility.Visible : Visibility.Collapsed };
                body.Children.Add(_steps[i]);
            }
            root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }.At(1, 0));

            _back = Ui.Button("Back", "IconBack", "SecondaryButton", (s, e) => Go(_step - 1));
            _next = Ui.Button("Next", "IconArrowRight", "PrimaryButton", async (s, e) => await Next());
            _stop = Ui.Button("Stop", "IconStop", "SecondaryButton", (s, e) => _working?.Cancel());
            _stop.Visibility = Visibility.Collapsed;
            var buttons = Ui.Columns(Ui.Star(), Ui.Auto, Ui.Auto, Ui.Auto);
            buttons.Children.Add(Ui.Column(_note, _bar).At(0, 0));
            buttons.Children.Add(_back.Margin(12, 0, 0, 0).At(0, 1));
            buttons.Children.Add(_stop.Margin(8, 0, 0, 0).At(0, 2));
            buttons.Children.Add(_next.Margin(8, 0, 0, 0).At(0, 3));
            buttons.Margin = new Thickness(0, 12, 0, 0);
            root.Children.Add(buttons.At(2, 0));
            Content = root;
            Closing += (s, e) => _working?.Cancel();

            FillWhich();
            Go(0);
        }

        // ================================================================ the steps

        /// <summary>Shows a step.</summary>
        private void Go(int step)
        {
            if (step < 0 || step > 3 || _working != null) return;
            _step = step;
            for (var i = 0; i < 4; i++) _steps[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
            _stepTitle.Text = Lang.T("Step {0} of {1}", step + 1, 4);
            _back.IsEnabled = step > 0;
            _next.Content = Ui.Label(step == 3 ? "IconCheck" : "IconArrowRight", Lang.T(step == 3 ? "Restore" : "Next"));
            _next.Visibility = Visibility.Visible;
            _bar.Visibility = Visibility.Collapsed;
            _note.Text = string.Empty;
        }

        /// <summary>Goes on to the next step (working out what's needed for it), or restores on the last one.</summary>
        private async Task Next()
        {
            switch (_step)
            {
                case 0:
                    if (_backupRoot == null) { _note.Text = Lang.T("Choose the backup to restore from."); return; }
                    await FillWhen();
                    Go(1);
                    break;
                case 1:
                    FillWhere();
                    Go(2);
                    break;
                case 2:
                    var problem = Restore.CheckTarget(_target, _backupRoot, _history);
                    if (problem != null) { _note.Text = Lang.T(problem); return; }
                    if (await FillCheck()) Go(3);
                    break;
                default:
                    await RunRestore();
                    break;
            }
        }

        /// <summary>Step 1: the backup pairs, and a backup folder chosen by hand.</summary>
        private void FillWhich()
        {
            var s = _steps[0];
            s.Children.Add(Ui.Heading("Which backup?", 15).Margin(0, 0, 0, 8));
            foreach (var p in _backups)
            {
                var pair = p;
                var choice = new RadioButton
                {
                    GroupName = "which",
                    Content = Ui.Column(Ui.Text(pair.Name, 13.5, bold: true),
                        Ui.Subtle(Lang.T("The backup in {0}, of {1}", Paths.Display(pair.Right.Path), Paths.Display(pair.Left.Path)), 12, false)),
                    Margin = new Thickness(0, 0, 0, 10)
                };
                choice.Checked += (x, e) => ChoosePair(pair);
                s.Children.Add(choice);
            }
            if (_backups.Count == 0)
                s.Children.Add(Ui.Subtle("There are no backup pairs on this PC yet: on a new PC, choose the backup folder on the drive you plugged in.", 12.5).Margin(0, 0, 0, 10));
            var own = new RadioButton { GroupName = "which", Content = Ui.Text("A backup folder I choose (on a drive I plugged in)", 13.5, bold: true), Margin = new Thickness(0, 4, 0, 4) };
            var path = Ui.Subtle(string.Empty, 12, false);
            own.Checked += (x, e) =>
            {
                var folder = Dialogs.PickFolder(this, "Choose the backup folder (the one with your files in it)");
                if (folder == null)
                {
                    if (_pair == null && _backupRoot == null) own.IsChecked = false;
                    return;
                }
                ChooseFolder(folder);
                path.Text = Paths.Display(folder);
            };
            s.Children.Add(own);
            s.Children.Add(path.Margin(26, 0, 0, 0));
        }

        /// <summary>Restores from a backup pair: its folder 2, and folder 1 as where the files came from.</summary>
        public void ChoosePair(FolderPair pair)
        {
            _pair = pair;
            var right = Locations.Resolve(pair.Right);
            _backupRoot = right.Ok ? right.Root : pair.Right.Path;
            _history = History.BaseFolder(pair, _backupRoot, Side.Right);
            var left = Locations.Resolve(pair.Left);
            _target = left.Ok ? left.Root : pair.Left.Path;
            _asOf = null;
            _note.Text = right.Exists ? string.Empty : Lang.T(right.Problem ?? "The backup can't be found. Plug in the drive it's on, or choose the backup folder.");
        }

        /// <summary>Restores from a backup folder chosen by hand (its kept versions, when there are any, are in it).</summary>
        public void ChooseFolder(string folder)
        {
            _pair = null;
            _backupRoot = folder;
            _history = Path.Combine(folder, Paths.HistoryName);
            _target = null;
            _asOf = null;
            _note.Text = string.Empty;
        }

        /// <summary>Step 2: as it is now, or as it was before an earlier run.</summary>
        private async Task FillWhen()
        {
            var history = _history;
            _note.Text = Lang.T("Reading the kept versions…");
            _runs = await Task.Run(() => Versions.Read(history).Runs);
            _note.Text = string.Empty;
            var s = _steps[1];
            s.Children.Clear();
            s.Children.Add(Ui.Heading(Lang.T("From when?"), 15).Margin(0, 0, 0, 8));
            RadioButton Choice(string text, DateTime? when)
            {
                var r = new RadioButton { GroupName = "when", Content = Ui.Text(text, 13.5), IsChecked = _asOf == when, Margin = new Thickness(0, 0, 0, 8) };
                r.Checked += (x, e) => _asOf = when;
                s.Children.Add(r);
                return r;
            }
            Choice(Lang.T("As it is now (the latest backup)"), null);
            foreach (var run in _runs.Take(60)) Choice(Lang.T("As it was before the backup of {0}", run.ToString("d MMM yyyy, HH:mm")), run);
            s.Children.Add(Ui.Subtle(_runs.Count == 0
                ? Lang.T("No earlier versions are kept for this backup, so it's restored as it is now.")
                : Lang.T("Earlier dates take each file as it was then, from the versions the backup kept, and bring back files deleted since."), 12, true).Margin(0, 6, 0, 0));
        }

        /// <summary>The date chosen (for the self-test): null for as it is now.</summary>
        public void ChooseWhen(DateTime? asOf) => _asOf = asOf;
        /// <summary>The runs offered (for the self-test).</summary>
        public IReadOnlyList<DateTime> Runs => _runs;

        /// <summary>Step 3: where it came from, or another folder.</summary>
        private void FillWhere()
        {
            var s = _steps[2];
            s.Children.Clear();
            s.Children.Add(Ui.Heading(Lang.T("Where to?"), 15).Margin(0, 0, 0, 8));
            var path = Ui.Subtle(_target == null ? string.Empty : Paths.Display(_target), 12, false);
            if (_pair != null)
            {
                var from = Locations.Resolve(_pair.Left);
                var back = new RadioButton
                {
                    GroupName = "where", IsChecked = true, Margin = new Thickness(0, 0, 0, 8),
                    Content = Ui.Column(Ui.Text(Lang.T("Where it came from"), 13.5, bold: true), Ui.Subtle(Paths.Display(_pair.Left.Path), 12, false))
                };
                back.Checked += (x, e) => _target = from.Ok ? from.Root : _pair.Left.Path;
                _target = from.Ok ? from.Root : _pair.Left.Path;
                s.Children.Add(back);
            }
            var other = new RadioButton { GroupName = "where", IsChecked = _pair == null && _target != null, Content = Ui.Text(Lang.T("Another folder"), 13.5, bold: true), Margin = new Thickness(0, 0, 0, 4) };
            other.Checked += (x, e) =>
            {
                var folder = Dialogs.PickFolder(this, Lang.T("Choose where to put the files back"));
                if (folder == null) return;
                _target = folder;
                path.Text = Paths.Display(folder);
            };
            s.Children.Add(other);
            s.Children.Add(path.Margin(26, 0, 0, 0));
            s.Children.Add(Ui.Subtle(Lang.T("Files already there and the same are left. Files there that are different are put aside first, never lost."), 12, true).Margin(0, 10, 0, 0));
        }

        /// <summary>The folder to put the files back in (for the self-test).</summary>
        public void ChooseTarget(string folder) => _target = folder;

        /// <summary>Step 4: what will happen, worked out before anything is copied. False when it couldn't be.</summary>
        private async Task<bool> FillCheck()
        {
            var (root, history, asOf, target) = (_backupRoot, _history, _asOf, _target);
            _note.Text = Lang.T("Working out what to put back…");
            _next.IsEnabled = false;
            try
            {
                _plan = await Task.Run(() => Restore.Plan(root, history, asOf, target));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _note.Text = Lang.T("The backup couldn't be read: {0}", ex.Message);
                return false;
            }
            finally
            {
                _next.IsEnabled = true;
            }
            var s = _steps[3];
            s.Children.Clear();
            s.Children.Add(Ui.Heading(Lang.T("Check, then restore"), 15).Margin(0, 0, 0, 8));
            s.Children.Add(Ui.Text(Lang.T("From: {0}", Paths.Display(root)), 13, wrap: true));
            s.Children.Add(Ui.Text(asOf == null ? Lang.T("As it is now (the latest backup)") : Lang.T("As it was before the backup of {0}", asOf.Value.ToString("d MMM yyyy, HH:mm")), 13, wrap: true).Margin(0, 2, 0, 0));
            s.Children.Add(Ui.Text(Lang.T("To: {0}", Paths.Display(target)), 13, wrap: true).Margin(0, 2, 0, 10));
            s.Children.Add(Ui.Text(_plan.ToCopy == 0
                ? Lang.T("Everything is already there: nothing needs putting back.")
                : Lang.T("{0} will be put back ({1}).", Format.Count(_plan.ToCopy, "file"), Format.Size(_plan.BytesToCopy)), 13.5, bold: true, wrap: true));
            if (_plan.AlreadyThere > 0)
                s.Children.Add(Ui.Subtle(Lang.T("{0} already there and the same: left as they are.", Format.Count(_plan.AlreadyThere, "file")), 12.5, true).Margin(0, 4, 0, 0));
            if (_plan.Different > 0)
                s.Children.Add(Ui.Subtle(Lang.T("{0} there now different from the backup: each is moved into \"{1}\" first, then the backup's copy goes in its place.", Format.Count(_plan.Different, "file"), Restore.PutAsideName), 12.5, true).Margin(0, 4, 0, 0));
            _note.Text = string.Empty;
            return true;
        }

        /// <summary>Restores the plan (asked first when files there will be put aside). Returns what it did, or null.</summary>
        public async Task<RestoreResult> RunRestore()
        {
            if (_plan == null || _working != null) return null;
            if (_plan.ToCopy == 0)
            {
                Close();
                return new RestoreResult();
            }
            if (_plan.Different > 0 && !SkipConfirm &&
                !Dialogs.Confirm(this, Lang.T("{0} in {1} will be put aside into \"{2}\" first. Restore?", Format.Count(_plan.Different, "file"), Paths.Display(_plan.Target), Restore.PutAsideName)))
                return null;
            var plan = _plan;
            _working = new CancellationTokenSource();
            var token = _working.Token;
            _back.IsEnabled = false;
            _next.Visibility = Visibility.Collapsed;
            _stop.Visibility = Visibility.Visible;
            _bar.Visibility = Visibility.Visible;
            _bar.Value = 0;
            _note.Text = Lang.T("Putting the files back…");
            try
            {
                var last = DateTime.MinValue;
                var result = await Task.Run(() => Restore.Run(plan, DateTime.Now, (done, total) =>
                {
                    if ((DateTime.UtcNow - last).TotalMilliseconds < 150 && done < total) return;
                    last = DateTime.UtcNow;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _bar.Value = total == 0 ? 1 : (double)done / total;
                        _note.Text = Lang.T("Putting the files back: {0} of {1}", done.ToString("N0"), total.ToString("N0"));
                    }));
                }, token));
                var text = Lang.T("Done: {0} put back into {1}.", Format.Count(result.Copied, "file"), Paths.Display(plan.Target));
                if (result.PutAside > 0) text += " " + Lang.T("{0} that were different are in \"{1}\".", Format.Count(result.PutAside, "file"), Paths.Display(result.PutAsideFolder));
                if (result.Problems.Count > 0) text += " " + Lang.T("{0} couldn't be put back (first: {1}).", Format.Count(result.Problems.Count, "file"), result.Problems[0]);
                _note.Text = text;
                _steps[3].Children.Add(Ui.Link(Lang.T("Open the folder"), (s, e) => AppInfo.OpenFolder(plan.Target)).Margin(0, 14, 0, 0));
                return result;
            }
            catch (OperationCanceledException)
            {
                _note.Text = Lang.T("Stopped. The files put back so far are in the folder.");
                return null;
            }
            finally
            {
                _working = null;
                _stop.Visibility = Visibility.Collapsed;
                _bar.Value = 1;
                _back.IsEnabled = true;
            }
        }

        /// <summary>Goes through the steps from code (for the self-test): returns false when a step stopped.</summary>
        public async Task<bool> GoOn()
        {
            var before = _step;
            await Next();
            return _step != before;
        }
    }
}
