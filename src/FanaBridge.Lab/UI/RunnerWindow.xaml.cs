using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FanaBridge.Lab.Engine;
using FanaBridge.Lab.Hosting;
using FanaBridge.Lab.Scenarios;

namespace FanaBridge.Lab.UI
{
    /// <summary>
    /// The runner the person at the rig sees: one step at a time in large
    /// text, one key per action. All logic lives in <see cref="ScenarioRunner"/>;
    /// this window only shows its state and forwards keys and clicks.
    ///
    /// Any program can show it: what differs between programs comes from the
    /// <see cref="ILabHost"/>, its words included. A session ends, and the base
    /// is left tidy, when the scenario finishes, is aborted, or the window
    /// closes, so nothing here waits for the program itself to exit.
    ///
    /// Closing the window with a session running asks first, whoever closes
    /// it and however. The one way to end a session without the question is
    /// <see cref="EndWithoutAsking"/>, for a host that is going away and has
    /// nobody to ask. The question is never asked from inside the window's
    /// Closing event: that close is turned down, the question is asked once
    /// the event has returned, and a yes closes the window again. So the
    /// window is never "closing" while a dialog is up, and
    /// <see cref="EndWithoutAsking"/> can close it at any moment. A close
    /// that cannot be turned down (the program or Windows shutting down)
    /// ends the session when the window has gone.
    /// </summary>
    public partial class RunnerWindow : Window
    {
        private readonly ILabHost _host;
        private readonly LabWording _words;
        private bool _closed;
        private LabSession? _starting;    // opened, with the host still getting ready
        private LabSession? _finishing;   // ended, with files the host has not closed yet
        private bool _finishedWhole;
        private readonly DispatcherTimer _finishTimer;

        /// <summary>Tests: takes a message in place of a dialog. Text, caption, whether it is an error.</summary>
        internal Action<string, string, bool>? TellForTest { get; set; }

        /// <summary>Tests: answers a yes-or-no question in place of a dialog. Text, caption.</summary>
        internal Func<string, string, bool>? AskForTest { get; set; }

        /// <summary>Tests: true once the window has closed.</summary>
        internal bool IsClosedForTest => _closed;

        /// <summary>Tests: shows a saved zip in place of Explorer. Throws as Explorer would.</summary>
        internal Action<string>? RevealForTest { get; set; }

        /// <summary>
        /// Tests: picks where the zip goes in place of the Save dialog, given
        /// the file name the dialog would suggest. Null is a cancel.
        /// </summary>
        internal Func<string, string?>? ChooseZipForTest { get; set; }

        /// <summary>
        /// For a host that ends sessions without asking: given what a session
        /// left for the person to put right (<see cref="LabSession.Problem"/>)
        /// when the window ended it and showed no dialog, so the host can say
        /// it some other way. Without one, a problem that could not be asked
        /// about is still shown when the window was closed over the session.
        /// </summary>
        public Action<LabNotice>? ProblemNotTold { get; set; }
        private readonly DispatcherTimer _statusTimer;
        private readonly DispatcherTimer _listTimer;
        private string _listedAs = "";
        private IReadOnlyList<ScenarioEntry> _entries = new ScenarioEntry[0];
        private LabSession? _session;
        private readonly List<QuestionView> _questions = new List<QuestionView>();
        private int _activeQuestion;
        private readonly Stopwatch _stepWatch = new Stopwatch();
        private string _renderKey = "";

        /// <param name="host">The program showing the runner.</param>
        /// <param name="label">What to put in the build-under-test box to begin with.</param>
        public RunnerWindow(ILabHost host, string label = "")
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _words = host.Wording ?? new LabWording();
            InitializeComponent();
            FitToScreen();
            ApplyWording();
            LabelBox.Text = label;
            LoadScenarios();
            _statusTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (s, e) => UpdateStatus(), Dispatcher);
            _statusTimer.Stop();
            // What can be started can change while the list is showing: a
            // base is switched on, or swapped for another.
            _listTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (s, e) => RefreshScenarios(), Dispatcher);
            _listTimer.Stop();
            // The folder of a session that ended in the middle of a step is
            // complete only when that step has ended.
            _finishTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (s, e) => WatchFinishing(), Dispatcher);
            _finishTimer.Stop();
            Loaded += (s, e) =>
            {
                ScenarioList.Focus();
                _listTimer.Start();
            };
            // A timer left running would keep a closed window alive in a program that carries on.
            Closed += (s, e) =>
            {
                _closed = true;
                _listTimer.Stop();
                _statusTimer.Stop();
                _finishTimer.Stop();
                // Closed over a session all the same: a close that could not
                // be turned down. Nothing can be asked now; the session is
                // ended, and what it left to say is said, or handed to the
                // host that asked for it.
                EndSession(tellProblem: ProblemNotTold == null);
            };
        }

        private ScenarioRunner? Runner => _session?.Runner;

        // A screen smaller than the default size, or one with large text
        // scaling, gets a window that fits on it.
        private void FitToScreen()
        {
            var area = SystemParameters.WorkArea;
            if (area.Width > 0) Width = Math.Min(Width, area.Width - 24);
            if (area.Height > 0) Height = Math.Min(Height, area.Height - 24);
        }

        /// <summary>Puts the host's words where the window has none of its own.</summary>
        private void ApplyWording()
        {
            Title = _words.WindowTitle;
            HeadingText.Text = _words.Heading;
            IntroText.Text = _words.Intro;
            if (_words.LabelPrompt == null)
            {
                LabelPrompt.Visibility = Visibility.Collapsed;
                LabelBox.Visibility = Visibility.Collapsed;
                LabelColumn.Width = new GridLength(0);
            }
            else
            {
                LabelPrompt.Text = _words.LabelPrompt;
                LabelBox.ToolTip = _words.LabelToolTip;
            }
            StopLabel.Text = _words.StopButton;
            CancelStartButton.Content = _words.CancelStartButton;
            PausedHint.Text = _words.PausedHint;
            OpenFolderButton.Content = _words.OpenFolderButton;
            AnotherButton.Content = _words.AnotherButton;
            if (_words.ZipButton != null)
            {
                ZipButton.Content = _words.ZipButton;
                ZipButton.Visibility = Visibility.Visible;
            }
            if (_words.SummaryIsProse)
            {
                SummaryText.FontFamily = FontFamily;
                SummaryText.FontSize = 17;
                SummaryText.TextWrapping = TextWrapping.Wrap;
                SummaryText.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            }
        }

        // ── Start ────────────────────────────────────────────────────────

        private sealed class ScenarioItem
        {
            /// <summary>The scenario, when it loaded and this host can run it. Null rows cannot be started.</summary>
            public Scenario? Scenario { get; set; }
            public string Title { get; set; } = "";
            public string Description { get; set; } = "";
            public string Badge { get; set; } = "";
            public string Problem { get; set; } = "";
            public Visibility ProblemVisibility => Problem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            /// <summary>Which wheel bases the scenario is for, when it names any and can be started.</summary>
            public string Requirement { get; set; } = "";
            public Visibility RequirementVisibility => Requirement.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LoadScenarios()
        {
            _entries = _host.Scenarios();
            ShowScenarios();
        }

        private void ShowScenarios()
        {
            var items = new List<ScenarioItem>();
            foreach (var entry in _entries)
            {
                var s = entry.Scenario;
                if (s == null)
                {
                    items.Add(new ScenarioItem { Title = entry.Name, Badge = "invalid", Problem = entry.Problem ?? "" });
                    continue;
                }

                // Valid, but in a mode this host does not offer or with a step
                // it cannot run: listed, so it is clear why it is not on offer,
                // and not startable.
                var missing = _host.Capabilities.Missing(s);
                if (missing.Count > 0)
                {
                    items.Add(new ScenarioItem
                    {
                        Title = s.Title, Description = s.Description ?? "", Badge = "not available here",
                        Problem = string.Join("\n", missing.Take(5)),
                    });
                    continue;
                }

                // One this host could run, but not as things stand: the base
                // connected is not one it is for. The reason says which it is for.
                string? notNow = _host.WhyNotNow(s);
                if (notNow != null)
                {
                    items.Add(new ScenarioItem
                    {
                        Title = s.Title, Description = s.Description ?? "", Badge = "not available", Problem = notNow,
                    });
                    continue;
                }

                // The steps the person acts on: the automatic ones between
                // them are not theirs to count.
                int human = s.Steps.Count(x => x.IsHuman);
                var badge = new[]
                {
                    _words.ModeName(s.Mode),
                    s.EstimatedMinutes != null ? "~" + s.EstimatedMinutes + " min" : null,
                    human == 0 ? "automatic" : human == 1 ? "1 step" : human + " steps",
                };
                items.Add(new ScenarioItem
                {
                    Scenario = s, Title = s.Title, Description = s.Description ?? "",
                    Badge = string.Join(" · ", badge.Where(part => part != null)),
                    Requirement = s.Wheelbases != null ? "For " + s.DescribeWheelbases() : "",
                });
            }
            ScenarioList.ItemsSource = items;
            ScenarioList.SelectedIndex = items.FindIndex(i => i.Scenario != null);
            EnvironmentText.Text = items.Count == 0 ? _host.NoScenariosNotice : _host.StartNotice;
            _listedAs = Availability();
        }

        // What the host says, right now, of starting each scenario it could
        // run. The scenarios themselves are not asked for again.
        private string Availability() =>
            string.Join("\n", _entries.Select(entry =>
                entry.Scenario == null || _host.Capabilities.Missing(entry.Scenario).Count > 0
                    ? ""
                    : _host.WhyNotNow(entry.Scenario) ?? "ok"));

        /// <summary>
        /// Shows the list again when what the host says of starting each
        /// scenario has changed (a base was switched on, or swapped), keeping
        /// the selection where it can. Only while the list is what is showing.
        /// </summary>
        internal void RefreshScenarios()
        {
            if (_session != null || StartPanel.Visibility != Visibility.Visible) return;
            try
            {
                if (Availability() == _listedAs) return;
            }
            catch (Exception)
            {
                return;   // the list stays as it is; Start asks the host again
            }

            string? selected = (ScenarioList.SelectedItem as ScenarioItem)?.Title;
            ShowScenarios();
            var items = (List<ScenarioItem>)ScenarioList.ItemsSource;
            int same = items.FindIndex(i => i.Scenario != null && i.Title == selected);
            if (same >= 0) ScenarioList.SelectedIndex = same;
        }

        private void ScenarioList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => StartSelected();
        private void StartButton_Click(object sender, RoutedEventArgs e) => StartSelected();

        private async void StartSelected()
        {
            if (_starting != null || _session != null) return;
            if (!(ScenarioList.SelectedItem is ScenarioItem item) || item.Scenario == null) return;
            var scenario = item.Scenario;

            var wait = _host.BeforeStart(scenario);
            if (wait != null)
            {
                Tell(wait.Message, wait.Title, error: false);
                return;
            }

            string label = _words.LabelPrompt == null ? "" : LabelBox.Text.Trim();
            LabSession session;
            try
            {
                session = LabSession.Start(scenario, _host, label, Log);
            }
            catch (Exception ex)
            {
                Tell(_words.StartFailure(ex), _words.DialogCaption, error: true);
                return;
            }

            // The window has the session from here, so closing it ends it,
            // but nothing is shown as started until the host says it is ready.
            // Until then the list says so and offers the one thing left to
            // do, which is to give the start up.
            _session = session;
            _starting = session;
            // A host that is ready at once (the developer EXE) never shows this.
            bool waiting = !session.Host.Ready.IsCompleted;
            if (waiting) ShowGettingReady(true);
            try
            {
                await session.Host.Ready;
            }
            catch (Exception ex)
            {
                // Given up meanwhile, or ended with the window: whoever did
                // that has ended the session, and there is nothing to report.
                if (!ReferenceEquals(_starting, session)) return;
                // A start that did not happen: the host has undone its side.
                _starting = null;
                if (ReferenceEquals(_session, session)) _session = null;
                if (waiting) ShowGettingReady(false);
                session.Dispose();
                if (!_closed) Tell(_words.StartFailure(ex), _words.DialogCaption, error: true);
                return;
            }
            if (!ReferenceEquals(_starting, session)) return;   // given up or ended while it was getting ready
            _starting = null;
            if (waiting) ShowGettingReady(false);
            if (!ReferenceEquals(_session, session) || _closed) return;

            ScenarioTitle.Text = scenario.Title + (label.Length > 0 ? " · " + label : "");
            StartPanel.Visibility = Visibility.Collapsed;
            RunPanel.Visibility = Visibility.Visible;
            session.Runner.Changed += () => Dispatcher.BeginInvoke(new Action(Render));
            _statusTimer.Start();
            Focus();
            await session.Runner.StartAsync();
        }

        // While the host gets ready the list is not a list of things to
        // start: Start is off, the line under it says what is happening, and
        // Cancel is the way out.
        private void ShowGettingReady(bool gettingReady)
        {
            if (_closed) return;
            StartButton.IsEnabled = !gettingReady;
            ScenarioList.IsEnabled = !gettingReady;
            CancelStartButton.Visibility = gettingReady ? Visibility.Visible : Visibility.Collapsed;
            EnvironmentText.Text = gettingReady ? _words.GettingReady
                : ScenarioList.Items.Count == 0 ? _host.NoScenariosNotice : _host.StartNotice;
        }

        private void CancelStart_Click(object sender, RoutedEventArgs e) => CancelStart();

        /// <summary>
        /// Gives up a start the host has not finished getting ready for. The
        /// session is ended at once as far as the window goes; the host lets
        /// go of what it had taken when its getting ready comes to an end,
        /// and says so in the session's <see cref="LabSession.Problem"/> if
        /// that is not yet.
        /// </summary>
        private void CancelStart()
        {
            var session = _starting;
            if (session == null) return;
            _starting = null;
            if (ReferenceEquals(_session, session)) _session = null;
            ShowGettingReady(false);
            session.Dispose();
            ShowProblem(session);
        }

        private void Tell(string text, string caption, bool error)
        {
            if (TellForTest != null)
            {
                TellForTest(text, caption, error);
                return;
            }
            var image = error ? MessageBoxImage.Error : MessageBoxImage.Information;
            if (IsVisible) MessageBox.Show(this, text, caption, MessageBoxButton.OK, image);
            else MessageBox.Show(text, caption, MessageBoxButton.OK, image);
        }

        private bool Ask(string text, string caption)
        {
            if (AskForTest != null) return AskForTest(text, caption);
            return MessageBox.Show(this, text, caption, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                   == MessageBoxResult.Yes;
        }

        private void Log(string message) =>
            Dispatcher.BeginInvoke(new Action(() => LogLine.Text = DateTime.Now.ToString("HH:mm:ss") + "  " + message));

        // ── Run ──────────────────────────────────────────────────────────

        private void Render()
        {
            var runner = Runner;
            if (runner == null) return;

            if (runner.State == RunnerState.Finished || runner.State == RunnerState.Aborted)
            {
                Finish(runner.State == RunnerState.Finished);
                return;
            }

            var step = runner.Current;
            if (step == null) return;
            string key = runner.Index + ":" + runner.State;
            if (key != _renderKey)
            {
                _renderKey = key;
                _stepWatch.Restart();
            }

            StepCounter.Text = CounterText(runner);
            Progress.Value = ProgressOf(runner);
            StepKind.Text = _words.StepKind(step.Type);
            StepText.Text = step.Type == StepType.Observe || step.IsHuman ? step.Text ?? "" : step.Text ?? _words.StepProgress(step);
            // A screen of questions needs the room for its answers.
            bool asking = step.Type == StepType.Observe;
            StepText.FontSize = asking ? 26 : 36;
            StepText.LineHeight = asking ? 34 : 46;
            StepDetail.Text = runner.State == RunnerState.Working || !_words.ShowStepResults
                ? step.Detail ?? ""
                : runner.LastDetail ?? step.Detail ?? "";
            StepDetail.Visibility = StepDetail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            WorkingBar.Visibility = runner.State == RunnerState.Working ? Visibility.Visible : Visibility.Collapsed;
            ErrorBox.Visibility = runner.State == RunnerState.Failed || (runner.State == RunnerState.Paused && runner.LastError != null)
                ? Visibility.Visible : Visibility.Collapsed;
            ErrorText.Text = runner.LastError == null ? "" : _words.FailureText(step, runner.LastFailure, runner.LastError);
            SkipButton.Visibility = _words.CanSkip(step) ? Visibility.Visible : Visibility.Collapsed;

            bool human = runner.State == RunnerState.AwaitingHuman || (runner.State == RunnerState.Paused && step.IsHuman);
            // A step the scenario stops at has no way on: only Back and stopping the session.
            DoneButton.Visibility = human && !step.Stop ? Visibility.Visible : Visibility.Collapsed;
            if (step.Type == StepType.Observe && human)
            {
                if (_questions.Count == 0 || _questions[0].Step != step) BuildQuestions(step);
            }
            else
                ClearQuestions();
            UpdateDoneButton();

            PausedOverlay.Visibility = runner.State == RunnerState.Paused ? Visibility.Visible : Visibility.Collapsed;
            PauseLabel.Text = runner.State == RunnerState.Paused ? "Resume"
                : runner.PauseRequested ? "Pausing after this step…" : "Pause";
            if (step.Type != StepType.Observe) DoneLabel.Text = "Done";
            BackButton.IsEnabled = runner.State != RunnerState.Working && runner.PreviousHumanStep(runner.Index) >= 0;
        }

        /// <summary>
        /// "Step 3 of 30", counting only the steps the person acts on. While
        /// the automatic steps before one run, the counter shows that one's
        /// number, beside the working bar. A scenario with none counts all.
        /// </summary>
        internal static string CounterText(ScenarioRunner runner) =>
            runner.HumanCount > 0
                ? "Step " + runner.HumanNumber + " of " + runner.HumanCount
                : "Step " + Math.Min(runner.Index + 1, runner.Count) + " of " + runner.Count;

        /// <summary>How far through the steps the person acts on, from 0 to 1.</summary>
        internal static double ProgressOf(ScenarioRunner runner) =>
            runner.HumanCount > 0 ? (double)runner.HumanStepsBefore(runner.Index) / runner.HumanCount
            : runner.Count == 0 ? 0 : (double)runner.Index / runner.Count;

        private void UpdateStatus()
        {
            var runner = Runner;
            if (runner == null) return;
            var status = _session!.Host.Status;
            RigText.Text = status.Text;
            RigDot.Fill = (Brush)FindResource(status.Ok == null ? "Muted" : status.Ok.Value ? "Good" : "Warn");

            var step = runner.Current;
            if (step?.Type == StepType.Wait && runner.State == RunnerState.Working && step.Ms != null)
            {
                double left = Math.Max(0, step.Ms.Value - _stepWatch.ElapsedMilliseconds) / 1000.0;
                StepDetail.Text = (step.Detail != null ? step.Detail + "  " : "") + Math.Ceiling(left) + " s left";
                StepDetail.Visibility = Visibility.Visible;
            }
        }

        // ── Observe questions ────────────────────────────────────────────

        private sealed class QuestionView
        {
            public Step Step = null!;
            public Question Question = null!;
            public Border Root = null!;
            public List<ToggleButton> Buttons = new List<ToggleButton>();
            public TextBox Note = null!;
            public FrameworkElement NoteRow = null!;
            public Button NoteLink = null!;
            public int Selected = -1;
        }

        // The widest an answer button gets: a screen with few short answers
        // does not stretch them across the window.
        private const double MaxAnswerWidth = 270;

        /// <summary>
        /// How many answers go in a row: every question on a screen uses the
        /// same columns, so its buttons line up. At most six to a row, with
        /// the rows of a longer list kept even.
        /// </summary>
        internal static int AnswerColumns(int mostAnswers)
        {
            if (mostAnswers <= 0) return 1;
            int rows = (mostAnswers + 5) / 6;
            return (mostAnswers + rows - 1) / rows;
        }

        private void BuildQuestions(Step step)
        {
            ClearQuestions();
            var questions = Runner!.VisibleQuestions(step);
            int columns = AnswerColumns(questions.Count == 0 ? 0 : questions.Max(q => q.AllAnswers.Count));
            foreach (var q in questions)
            {
                var view = new QuestionView { Step = step, Question = q };
                var panel = new StackPanel();

                // The prompt, with a quiet way to add a note on the right.
                var header = new DockPanel { Margin = new Thickness(0, 0, 8, 6) };
                view.NoteLink = new Button { Content = "Add a note (N)", Style = (Style)FindResource("NoteLink") };
                view.NoteLink.Click += (s, e) => { _activeQuestion = _questions.IndexOf(view); OpenNote(view); };
                DockPanel.SetDock(view.NoteLink, Dock.Right);
                header.Children.Add(view.NoteLink);
                header.Children.Add(new TextBlock { Text = q.Prompt, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                panel.Children.Add(header);

                var grid = new UniformGrid { Columns = columns };
                var answers = q.AllAnswers;
                for (int i = 0; i < answers.Count; i++)
                {
                    int index = i;
                    var content = new DockPanel();
                    var key = new Border
                    {
                        Background = (Brush)FindResource("Line"), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(0, 0, 10, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock { Text = (i + 1).ToString(), FontSize = 14 },
                    };
                    DockPanel.SetDock(key, Dock.Left);
                    content.Children.Add(key);
                    content.Children.Add(new TextBlock { Text = answers[i], TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                    var button = new ToggleButton { Content = content, Style = (Style)FindResource("Answer") };
                    button.Click += (s, e) =>
                    {
                        _activeQuestion = _questions.IndexOf(view);
                        Choose(view, index);
                    };
                    view.Buttons.Add(button);
                    grid.Children.Add(button);
                }
                // Left-aligned, and as wide on every question of the screen.
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = columns * MaxAnswerWidth });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
                row.Children.Add(grid);
                panel.Children.Add(row);

                // Out of sight until it is wanted: N, the button above, or "Something else".
                view.Note = new TextBox { ToolTip = "Enter or Esc leaves the note" };
                view.Note.GotKeyboardFocus += (s, e) => { _activeQuestion = _questions.IndexOf(view); HighlightActive(); };
                view.Note.LostKeyboardFocus += (s, e) => CloseNoteIfEmpty(view);
                var noteRow = new DockPanel { Margin = new Thickness(0, 0, 8, 8), Visibility = Visibility.Collapsed };
                var noteLabel = new TextBlock { Text = "Note", FontSize = 15, Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                DockPanel.SetDock(noteLabel, Dock.Left);
                noteRow.Children.Add(noteLabel);
                noteRow.Children.Add(view.Note);
                view.NoteRow = noteRow;
                panel.Children.Add(noteRow);

                view.Root = new Border { Child = panel, Padding = new Thickness(16, 8, 8, 0), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(2) };
                _questions.Add(view);
                QuestionsPanel.Children.Add(view.Root);
            }
            _activeQuestion = 0;
            HighlightActive();
        }

        private void OpenNote(QuestionView view)
        {
            view.NoteRow.Visibility = Visibility.Visible;
            view.NoteLink.Visibility = Visibility.Collapsed;
            // Once it is laid out: a box that has only just appeared cannot take focus yet.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => view.Note.Focus()));
        }

        // An empty note goes out of sight again, unless "Something else" asks for it.
        private void CloseNoteIfEmpty(QuestionView view)
        {
            if (view.Note.Text.Trim().Length > 0) return;
            if (view.Selected >= 0 && view.Question.AllAnswers[view.Selected] == Question.Other) return;
            view.NoteRow.Visibility = Visibility.Collapsed;
            view.NoteLink.Visibility = Visibility.Visible;
        }

        private void ClearQuestions()
        {
            _questions.Clear();
            QuestionsPanel.Children.Clear();
        }

        private void HighlightActive()
        {
            for (int i = 0; i < _questions.Count; i++)
            {
                bool active = i == _activeQuestion && _questions.Count > 1;
                _questions[i].Root.BorderBrush = (Brush)FindResource(active ? "Accent" : "Line");
                _questions[i].Root.Background = (Brush)FindResource("Panel");
            }
        }

        private void Choose(QuestionView view, int index)
        {
            view.Selected = index;
            for (int i = 0; i < view.Buttons.Count; i++) view.Buttons[i].IsChecked = i == index;
            if (view.Question.AllAnswers[index] == Question.Other)
            {
                OpenNote(view);
            }
            else
            {
                int next = _questions.FindIndex(q => q.Selected < 0);
                if (next >= 0) _activeQuestion = next;
            }
            HighlightActive();
            UpdateDoneButton();
        }

        private void UpdateDoneButton()
        {
            bool answered = _questions.Count == 0 || _questions.All(q => q.Selected >= 0);
            DoneButton.IsEnabled = answered && Runner?.State != RunnerState.Paused;   // nothing completes while paused
            if (_questions.Count > 0) DoneLabel.Text = answered ? "Save answers" : "Answer each question";
        }

        // ── Actions ──────────────────────────────────────────────────────

        private async void Done()
        {
            var runner = Runner;
            if (runner == null || runner.State != RunnerState.AwaitingHuman || runner.Current?.Stop == true || !DoneButton.IsEnabled) return;
            if (runner.Current?.Type == StepType.Observe)
            {
                var answers = _questions.ToDictionary(q => q.Question.Id, q => new Answer(q.Question.AllAnswers[q.Selected], q.Note.Text));
                ClearQuestions();
                await runner.AnswerAsync(answers);
            }
            else
                await runner.DoneAsync();
        }

        private void Done_Click(object sender, RoutedEventArgs e) => Done();
        private async void Retry_Click(object sender, RoutedEventArgs e) { if (Runner != null) await Runner.RetryAsync(); }
        private async void Skip_Click(object sender, RoutedEventArgs e)
        {
            var runner = Runner;
            // The S key comes here too, whether or not the button is showing.
            if (runner?.Current == null || !_words.CanSkip(runner.Current)) return;
            await runner.SkipAsync();
        }
        private async void Back_Click(object sender, RoutedEventArgs e) { ClearQuestions(); if (Runner != null) await Runner.RedoPreviousAsync(); }
        private void Pause_Click(object sender, RoutedEventArgs e) => TogglePause();
        private void Abort_Click(object sender, RoutedEventArgs e) => ConfirmAbort();

        private async void TogglePause()
        {
            var runner = Runner;
            if (runner == null) return;
            if (runner.State == RunnerState.Paused) await runner.ResumeAsync();
            else runner.Pause();
        }

        // True from when a stop question is on its way to being asked until
        // it has been answered: one question at a time, whoever asks. A
        // second close, or Esc, while one is waiting or up asks nothing more.
        private bool _stopAsked;

        // Esc and the Stop button.
        private bool ConfirmAbort()
        {
            if (_stopAsked) return false;
            _stopAsked = true;
            try { return AskToStop(); }
            finally { _stopAsked = false; }
        }

        private bool AskToStop()
        {
            var runner = Runner;
            if (runner == null || runner.State == RunnerState.Finished || runner.State == RunnerState.Aborted) return true;
            if (!Ask(_words.StopQuestion, _words.StopCaption)) return false;
            runner.Abort();
            return true;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (StartPanel.Visibility == Visibility.Visible)
            {
                if (_starting != null)
                {
                    // Getting ready: Esc gives the start up, and nothing else does anything.
                    if (e.Key == Key.Escape) CancelStart();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Enter && !LabelBox.IsKeyboardFocused) { StartSelected(); e.Handled = true; }
                else if (e.Key == Key.Enter) { ScenarioList.Focus(); e.Handled = true; }
                return;
            }
            if (RunPanel.Visibility != Visibility.Visible || Runner == null) return;

            // Typing a note: keys are text, except Enter and Esc, which leave the box.
            if (Keyboard.FocusedElement is TextBox)
            {
                if (e.Key == Key.Enter || e.Key == Key.Escape)
                {
                    Keyboard.ClearFocus();
                    Focus();
                    e.Handled = true;
                }
                return;
            }

            var runner = Runner;
            e.Handled = true;
            // A held key repeats; one press is one action, so a held Space
            // cannot finish several steps.
            if (e.IsRepeat) return;
            switch (e.Key)
            {
                case Key.Space:
                case Key.Enter:
                    Done();
                    break;
                case Key.Back:
                    Back_Click(this, new RoutedEventArgs());
                    break;
                case Key.P:
                    TogglePause();
                    break;
                case Key.Escape:
                    ConfirmAbort();
                    break;
                case Key.R:
                    Retry_Click(this, new RoutedEventArgs());
                    break;
                case Key.S:
                    Skip_Click(this, new RoutedEventArgs());
                    break;
                case Key.N:
                    if (_questions.Count > 0) OpenNote(_questions[_activeQuestion]);
                    break;
                case Key.Up:
                    if (_questions.Count > 0) { _activeQuestion = Math.Max(0, _activeQuestion - 1); HighlightActive(); }
                    break;
                case Key.Down:
                case Key.Tab:
                    if (_questions.Count > 0) { _activeQuestion = (_activeQuestion + 1) % _questions.Count; HighlightActive(); }
                    break;
                default:
                    int digit = e.Key >= Key.D1 && e.Key <= Key.D9 ? e.Key - Key.D1 : e.Key >= Key.NumPad1 && e.Key <= Key.NumPad9 ? e.Key - Key.NumPad1 : -1;
                    if (digit >= 0 && _questions.Count > 0 && runner.State == RunnerState.AwaitingHuman)
                    {
                        var view = _questions[_activeQuestion];
                        if (digit < view.Buttons.Count) Choose(view, digit);
                    }
                    else
                        e.Handled = false;
                    break;
            }
        }

        // ── Finish ───────────────────────────────────────────────────────

        private void Finish(bool completed)
        {
            _statusTimer.Stop();
            var session = _session;
            _session = null;
            if (session == null) return;
            session.Dispose();   // closes the rig and the trace, so the files are complete
            ShowProblem(session);
            if (_closed) return;

            RunPanel.Visibility = Visibility.Collapsed;
            DonePanel.Visibility = Visibility.Visible;
            DoneTitle.Text = completed ? _words.CompleteTitle : _words.StoppedTitle;
            DonePath.Text = session.Directory;
            DonePath.Tag = session.Directory;
            ZipText.Text = "";
            ShowFinished(session);
        }

        /// <summary>
        /// Fills the finished screen from what the host says of the session,
        /// and again when the host has closed the session's files: a session
        /// that ended in the middle of a step is not whole until that step
        /// has ended, and its folder is not packed before then.
        /// </summary>
        private void ShowFinished(LabSession session)
        {
            bool whole;
            try { whole = session.Host.FilesClosed; }
            catch (Exception) { whole = true; }
            _finishedWhole = whole;
            _finishing = whole ? null : session;
            ZipButton.IsEnabled = whole;
            if (whole) _finishTimer.Stop();
            else
            {
                ZipText.Text = _words.ZipNotYet;
                _finishTimer.Start();
            }
            FillSummary(session.Directory);
        }

        private void FillSummary(string directory)
        {
            try
            {
                SummaryText.Text = _host.Summarize(directory);
            }
            catch (Exception ex)
            {
                SummaryText.Text = "The summary could not be built: " + ex.Message;
            }
        }

        private void WatchFinishing()
        {
            var session = _finishing;
            if (session == null || DonePanel.Visibility != Visibility.Visible)
            {
                _finishTimer.Stop();
                return;
            }
            bool whole;
            try { whole = session.Host.FilesClosed; }
            catch (Exception) { whole = true; }
            if (!whole) return;
            ZipText.Text = "";
            ShowFinished(session);
        }

        /// <summary>
        /// For a host that has learned something about a session after its
        /// finished screen was filled: fills the summary again from
        /// <see cref="ILabHost.Summarize"/>, and scrolls to its start, where
        /// what matters most is.
        /// </summary>
        /// <returns>
        /// False when the finished screen of that session is not what is
        /// showing (the window has moved on, or has closed): the host then
        /// has to say it some other way, with <see cref="TellNotice"/> or
        /// without this window.
        /// </returns>
        public bool RefreshFinished(string sessionDirectory)
        {
            if (_closed || DonePanel.Visibility != Visibility.Visible) return false;
            if (!(DonePath.Tag is string shown) || !string.Equals(shown, sessionDirectory, StringComparison.OrdinalIgnoreCase)) return false;
            FillSummary(shown);
            SummaryText.ScrollToHome();
            return true;
        }

        /// <summary>Shows a notice of the host's in a dialog over this window. False when the window has closed.</summary>
        public bool TellNotice(LabNotice notice)
        {
            if (notice == null) throw new ArgumentNullException(nameof(notice));
            if (_closed) return false;
            Tell(notice.Message, notice.Title, error: true);
            return true;
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (DonePath.Tag is string dir && Directory.Exists(dir))
                Process.Start("explorer.exe", "\"" + dir + "\"");
        }

        /// <summary>
        /// Asks where to save a zip of the session folder, writes it there and
        /// shows it in Explorer, ready to attach. A cancel writes nothing.
        /// Saving it and showing it are two things: a zip that was saved is
        /// said to be saved, whether or not Explorer could then be opened on it.
        /// </summary>
        private void Zip_Click(object sender, RoutedEventArgs e)
        {
            if (!(DonePath.Tag is string dir) || !_finishedWhole) return;
            string? chosen = ChooseZip(SuggestedZipName(dir));
            if (chosen == null) return;
            string zip;
            try
            {
                zip = SessionArchive.Write(dir, chosen);
            }
            catch (Exception ex)
            {
                ZipText.Text = _words.ZipFailed(ex);
                return;
            }
            ZipText.Text = "Saved " + zip;
            try
            {
                if (RevealForTest != null) RevealForTest(zip);
                else Process.Start("explorer.exe", "/select,\"" + zip + "\"");
            }
            catch (Exception)
            {
                ZipText.Text = "Saved " + zip + ". " + _words.ZipNotShown;
            }
        }

        /// <summary>The name the Save dialog offers: what it is, and the session folder's own name, which says when and which test.</summary>
        internal static string SuggestedZipName(string sessionDirectory) =>
            "FanaBridge-hardware-test-" + Path.GetFileName(sessionDirectory.TrimEnd('\\', '/')) + ".zip";

        // The standard Save dialog, over this window. Null when cancelled.
        private string? ChooseZip(string suggested)
        {
            if (ChooseZipForTest != null) return ChooseZipForTest(suggested);
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = _words.ZipButton ?? "Save as a zip",
                FileName = suggested,
                DefaultExt = ".zip",
                AddExtension = true,
                Filter = "Zip files (*.zip)|*.zip",
                OverwritePrompt = true,
            };
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        }

        private void Another_Click(object sender, RoutedEventArgs e)
        {
            _finishing = null;
            _finishTimer.Stop();
            DonePanel.Visibility = Visibility.Collapsed;
            StartPanel.Visibility = Visibility.Visible;
            LoadScenarios();
            ScenarioList.Focus();
        }

        /// <summary>
        /// Ends the session, if one is running, and closes the window, without
        /// asking. For a host that is going away and cannot wait for an
        /// answer, and for one whose dialog has come back with a session still
        /// alive. It is the only way a session is ended without the question.
        /// Safe at any point of the window's life: before it is shown,
        /// while a question or a notice of its own is up, and after it has
        /// closed. The session is ended first, whatever becomes of the
        /// window: that is what leaves the hardware as it should be. What
        /// the session left to say is not shown in a dialog, which would hold
        /// up whoever is ending it; it goes to <see cref="ProblemNotTold"/>.
        /// Call it on the window's thread.
        /// </summary>
        public void EndWithoutAsking()
        {
            EndSession(tellProblem: false);
            if (_closed) return;
            try
            {
                Close();
            }
            catch (InvalidOperationException)
            {
                // Already on its way out, by someone else's hand: it closes
                // when that is done, and its session is over either way.
            }
        }

        // Ends the session now: recorded as stopped, if it had not finished,
        // and the host's side closed. Does nothing when there is none.
        private void EndSession(bool tellProblem)
        {
            var session = _session;
            _session = null;
            _starting = null;
            _statusTimer.Stop();
            if (session == null) return;
            try { session.Runner.Abort(); }   // nobody to ask: record that it was stopped, and stop
            finally { session.Dispose(); }
            if (tellProblem) ShowProblem(session);
            else if (session.Problem != null)
            {
                // A dialog would hold up whoever is ending the session unasked.
                try { ProblemNotTold?.Invoke(session.Problem); }
                catch (Exception) { /* the host's own affair */ }
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // Every close over a running session is asked about, whoever
            // closed the window and however. EndWithoutAsking has ended the
            // session before it closes the window, so it never gets here
            // with one.
            if (_session == null) return;

            // This close is turned down, and the question is asked once this
            // event has returned: a dialog shown from in here would leave the
            // window "closing" for as long as it is up, and a host that had to
            // end the session meanwhile could not close it.
            e.Cancel = true;
            // One question, however many times the window is closed before
            // it is answered.
            if (_stopAsked) return;
            _stopAsked = true;
            Dispatcher.BeginInvoke(new Action(AskThenClose));
        }

        private void AskThenClose()
        {
            try
            {
                if (_closed) return;
                // Ended or closed while the question was up, or before it was
                // asked: then there is nothing left to ask about.
                if (_session != null && !AskToStop()) return;
            }
            finally
            {
                _stopAsked = false;
            }
            if (_closed) return;
            EndSession(tellProblem: true);
            if (!_closed) Close();
        }

        private void ShowProblem(LabSession session)
        {
            if (session.Problem != null)
                Tell(session.Problem.Message, session.Problem.Title, error: true);
        }
    }
}
