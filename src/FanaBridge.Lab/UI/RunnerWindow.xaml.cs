using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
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
    /// Closing the window with a session running asks first, but only when
    /// the person closed it. A close from anywhere else (the host ending the
    /// session, the program or Windows shutting down) ends the session without
    /// a question nobody may be there to answer. The question is never asked
    /// from inside the window's Closing event: that close is turned down, the
    /// question is asked once the event has returned, and a yes closes the
    /// window again. So the window is never "closing" while a dialog is up,
    /// and <see cref="EndWithoutAsking"/> can close it at any moment.
    /// </summary>
    public partial class RunnerWindow : Window
    {
        private readonly ILabHost _host;
        private readonly LabWording _words;
        private bool _closeAsked;
        private bool _closed;
        private bool _starting;
        private LabSession? _finishing;   // ended, with files the host has not closed yet
        private bool _finishedWhole;
        private readonly DispatcherTimer _finishTimer;

        /// <summary>Tests: takes a message in place of a dialog. Text, caption, whether it is an error.</summary>
        internal Action<string, string, bool>? TellForTest { get; set; }

        /// <summary>Tests: answers a yes-or-no question in place of a dialog. Text, caption.</summary>
        internal Func<string, string, bool>? AskForTest { get; set; }

        /// <summary>Tests: true once the window has closed.</summary>
        internal bool IsClosedForTest => _closed;
        private readonly DispatcherTimer _statusTimer;
        private readonly DispatcherTimer _listTimer;
        private string _listedAs = "";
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
            };
        }

        private ScenarioRunner? Runner => _session?.Runner;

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
            var items = new List<ScenarioItem>();
            foreach (var entry in _host.Scenarios())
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

                int human = s.Steps.Count(x => x.IsHuman);
                var badge = new[]
                {
                    _words.ModeName(s.Mode),
                    s.EstimatedMinutes != null ? "~" + s.EstimatedMinutes + " min" : null,
                    human + " of " + s.Steps.Count + " steps for you",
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
            _listedAs = string.Join("\n", items.Select(i => i.Title + "|" + (i.Scenario != null) + "|" + i.Problem));
        }

        /// <summary>
        /// Shows the list again when what it says has changed, keeping the
        /// selection where it can. Only while the list is what is showing.
        /// </summary>
        private void RefreshScenarios()
        {
            if (_session != null || StartPanel.Visibility != Visibility.Visible) return;
            string now;
            try
            {
                now = string.Join("\n", _host.Scenarios().Select(entry =>
                {
                    var s = entry.Scenario;
                    if (s == null) return entry.Name + "|False|" + (entry.Problem ?? "");
                    var missing = _host.Capabilities.Missing(s);
                    if (missing.Count > 0) return s.Title + "|False|" + string.Join("\n", missing.Take(5));
                    string? notNow = _host.WhyNotNow(s);
                    return s.Title + "|" + (notNow == null) + "|" + (notNow ?? "");
                }));
            }
            catch (Exception)
            {
                return;   // the list stays as it is; Start asks the host again
            }
            if (now == _listedAs) return;

            string? selected = (ScenarioList.SelectedItem as ScenarioItem)?.Title;
            LoadScenarios();
            var items = (List<ScenarioItem>)ScenarioList.ItemsSource;
            int same = items.FindIndex(i => i.Scenario != null && i.Title == selected);
            if (same >= 0) ScenarioList.SelectedIndex = same;
        }

        private void ScenarioList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => StartSelected();
        private void StartButton_Click(object sender, RoutedEventArgs e) => StartSelected();

        private async void StartSelected()
        {
            if (_starting || _session != null) return;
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
                Tell(_words.CouldNotStart + ex.Message, _words.DialogCaption, error: true);
                return;
            }

            // The window has the session from here, so closing it ends it,
            // but nothing is shown as started until the host says it is ready.
            _session = session;
            _starting = true;
            try
            {
                await session.Host.Ready;
            }
            catch (Exception ex)
            {
                // A start that did not happen: the host has undone its side.
                _starting = false;
                if (ReferenceEquals(_session, session)) _session = null;
                session.Dispose();
                if (!_closed) Tell(_words.CouldNotStart + ex.Message, _words.DialogCaption, error: true);
                return;
            }
            _starting = false;
            if (!ReferenceEquals(_session, session) || _closed) return;   // ended while it was getting ready

            ScenarioTitle.Text = scenario.Title + (label.Length > 0 ? " · " + label : "");
            StartPanel.Visibility = Visibility.Collapsed;
            RunPanel.Visibility = Visibility.Visible;
            session.Runner.Changed += () => Dispatcher.BeginInvoke(new Action(Render));
            _statusTimer.Start();
            Focus();
            await session.Runner.StartAsync();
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

            StepCounter.Text = "Step " + (runner.Index + 1) + " of " + runner.Count;
            Progress.Value = runner.Count == 0 ? 0 : (double)runner.Index / runner.Count;
            StepKind.Text = KindLabel(step);
            StepText.Text = step.Type == StepType.Observe || step.IsHuman ? step.Text ?? "" : step.Text ?? AutoText(step);
            StepDetail.Text = runner.State == RunnerState.Working ? step.Detail ?? "" : runner.LastDetail ?? step.Detail ?? "";
            StepDetail.Visibility = StepDetail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            WorkingBar.Visibility = runner.State == RunnerState.Working ? Visibility.Visible : Visibility.Collapsed;
            ErrorBox.Visibility = runner.State == RunnerState.Failed || (runner.State == RunnerState.Paused && runner.LastError != null)
                ? Visibility.Visible : Visibility.Collapsed;
            ErrorText.Text = runner.LastError ?? "";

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

        private static string KindLabel(Step s)
        {
            switch (s.Type)
            {
                case StepType.Instruct: return "DO THIS";
                case StepType.Observe: return "LOOK, THEN ANSWER";
                case StepType.Set: return "SETTING A KNOWN STATE";
                case StepType.Blank: return "BLANKING";
                case StepType.Wait: return "WAITING";
                case StepType.ReadIdentity: return "READING WHAT THE BASE REPORTS";
                default: return "SOFTWARE EVENT";
            }
        }

        private static string AutoText(Step s)
        {
            switch (s.Type)
            {
                case StepType.Set: return "Setting " + s.Output + "…";
                case StepType.Blank: return "Blanking " + s.Output + "…";
                case StepType.Wait: return "Waiting…";
                case StepType.ReadIdentity: return "Reading the identity…";
                default:
                    switch (s.Action)
                    {
                        case "usbRestart": return "Restarting the base's USB device…";
                        case "usbDisable": return "Disabling the base's USB device…";
                        case "usbEnable": return "Enabling the base's USB device…";
                        case "startSimHub": return "Starting SimHub with the trace on…";
                        case "stopSimHub": return "Closing SimHub…";
                        case "restartSimHub": return "Restarting SimHub…";
                        case "labDisconnect": return "Closing the lab's connection to the base…";
                        case "labReconnect": return "Reconnecting to the base…";
                        default: return s.Action ?? "";
                    }
            }
        }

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
            public int Selected = -1;
        }

        private void BuildQuestions(Step step)
        {
            ClearQuestions();
            foreach (var q in Runner!.VisibleQuestions(step))
            {
                var view = new QuestionView { Step = step, Question = q };
                var panel = new StackPanel();
                panel.Children.Add(new TextBlock { Text = q.Prompt, FontSize = 26, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
                var wrap = new WrapPanel();
                var answers = q.AllAnswers;
                for (int i = 0; i < answers.Count; i++)
                {
                    int index = i;
                    var content = new StackPanel { Orientation = Orientation.Horizontal };
                    content.Children.Add(new Border
                    {
                        Background = (Brush)FindResource("Line"), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 12, 0),
                        Child = new TextBlock { Text = (i + 1).ToString(), FontSize = 16, VerticalAlignment = VerticalAlignment.Center },
                    });
                    content.Children.Add(new TextBlock { Text = answers[i], VerticalAlignment = VerticalAlignment.Center });
                    var button = new ToggleButton { Content = content, Style = (Style)FindResource("Answer") };
                    button.Click += (s, e) =>
                    {
                        _activeQuestion = _questions.IndexOf(view);
                        Choose(view, index);
                    };
                    view.Buttons.Add(button);
                    wrap.Children.Add(button);
                }
                panel.Children.Add(wrap);
                view.Note = new TextBox { Margin = new Thickness(0, 2, 0, 0), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 480, ToolTip = "Optional note (N)" };
                view.Note.GotKeyboardFocus += (s, e) => { _activeQuestion = _questions.IndexOf(view); HighlightActive(); };
                var noteRow = new DockPanel();
                noteRow.Children.Add(new TextBlock { Text = "Note", FontSize = 16, Foreground = (Brush)FindResource("Muted"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
                noteRow.Children.Add(view.Note);
                panel.Children.Add(noteRow);

                view.Root = new Border { Child = panel, Padding = new Thickness(22, 18, 22, 18), Margin = new Thickness(0, 0, 0, 16), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(2) };
                _questions.Add(view);
                QuestionsPanel.Children.Add(view.Root);
            }
            _activeQuestion = 0;
            HighlightActive();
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
                view.Note.Focus();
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
            if (_questions.Count > 0) DoneLabel.Text = answered ? "Save answers" : "Answer every question";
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
        private async void Skip_Click(object sender, RoutedEventArgs e) { if (Runner != null) await Runner.SkipAsync(); }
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

        private bool ConfirmAbort()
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
                    if (_questions.Count > 0) _questions[_activeQuestion].Note.Focus();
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
            try
            {
                SummaryText.Text = _host.Summarize(session.Directory);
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

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (DonePath.Tag is string dir && Directory.Exists(dir))
                Process.Start("explorer.exe", "\"" + dir + "\"");
        }

        /// <summary>
        /// Writes a zip of the session folder next to it and shows it in
        /// Explorer, ready to attach.
        /// </summary>
        private void Zip_Click(object sender, RoutedEventArgs e)
        {
            if (!(DonePath.Tag is string dir) || !_finishedWhole) return;
            try
            {
                string zip = SessionArchive.Write(dir);
                ZipText.Text = "Saved " + zip;
                Process.Start("explorer.exe", "/select,\"" + zip + "\"");
            }
            catch (Exception ex)
            {
                ZipText.Text = _words.ZipFailed + ex.Message;
            }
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
        /// alive. Safe at any point of the window's life: before it is shown,
        /// while a question or a notice of its own is up, and after it has
        /// closed. The session is ended first, whatever becomes of the
        /// window: that is what leaves the hardware as it should be.
        /// Call it on the window's thread.
        /// </summary>
        public void EndWithoutAsking()
        {
            _closeAsked = false;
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
            _statusTimer.Stop();
            if (session == null) return;
            try { session.Runner.Abort(); }   // nobody to ask: record that it was stopped, and stop
            finally { session.Dispose(); }
            // A dialog would hold up whoever is ending the session unasked.
            if (tellProblem) ShowProblem(session);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(WatchForCloseCommand);
        }

        /// <summary>
        /// Notes the window's own close command: the X, Alt+F4, or Close on
        /// its system or taskbar menu. Windows sends it only for those, so it
        /// tells the person closing the window apart from every other close.
        /// </summary>
        private IntPtr WatchForCloseCommand(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WmSysCommand = 0x0112;
            const long ScClose = 0xF060;
            if (msg == WmSysCommand && (wParam.ToInt64() & 0xFFF0) == ScClose)
                _closeAsked = true;
            return IntPtr.Zero;
        }

        /// <summary>Tests: the person's own close command, as <see cref="WatchForCloseCommand"/> notes it.</summary>
        internal void NoteCloseCommandForTest() => _closeAsked = true;

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            bool asked = _closeAsked;
            _closeAsked = false;
            if (_session != null && asked)
            {
                // The person closed it with a session running. This close is
                // turned down, and the question is asked once this event has
                // returned: a dialog shown from in here would leave the window
                // "closing" for as long as it is up, and a host that had to
                // end the session meanwhile could not close it.
                e.Cancel = true;
                Dispatcher.BeginInvoke(new Action(AskThenClose));
                return;
            }
            EndSession(tellProblem: false);
        }

        private void AskThenClose()
        {
            if (_closed) return;
            // Ended or closed while the question was up, or before it was
            // asked: then there is nothing left to ask about.
            if (_session != null && !ConfirmAbort()) return;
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
