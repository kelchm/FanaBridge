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
using FanaBridge.HardwareLab.Engine;
using FanaBridge.HardwareLab.Rig;
using FanaBridge.HardwareLab.Scenarios;
using FanaBridge.HardwareLab.Traces;

namespace FanaBridge.HardwareLab.UI
{
    /// <summary>
    /// The runner the person at the rig sees: one step at a time in large
    /// text, one key per action. All logic lives in <see cref="ScenarioRunner"/>;
    /// this window only shows its state and forwards keys and clicks.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly LabOptions _options;
        private readonly DispatcherTimer _statusTimer;
        private LabSession? _session;
        private readonly List<QuestionView> _questions = new List<QuestionView>();
        private int _activeQuestion;
        private readonly Stopwatch _stepWatch = new Stopwatch();
        private string _renderKey = "";

        internal MainWindow(LabOptions options)
        {
            _options = options;
            InitializeComponent();
            LabelBox.Text = options.Label;
            LoadScenarios();
            EnvironmentText.Text =
                (SoftwareActions.IsElevated ? "Running as administrator." : "Not elevated: a USB restart will ask Windows for permission.") +
                "  Sessions go to " + options.Output + ".";
            _statusTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (s, e) => UpdateStatus(), Dispatcher);
            Loaded += (s, e) => ScenarioList.Focus();
        }

        private ScenarioRunner? Runner => _session?.Runner;

        // ── Start ────────────────────────────────────────────────────────

        private sealed class ScenarioItem
        {
            public string Path { get; set; } = "";
            public Scenario? Scenario { get; set; }
            public string Title { get; set; } = "";
            public string Description { get; set; } = "";
            public string Badge { get; set; } = "";
            public string Problem { get; set; } = "";
            public Visibility ProblemVisibility => Problem.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LoadScenarios()
        {
            var files = _options.ScenarioPath != null
                ? new[] { _options.ScenarioPath }
                : Directory.Exists(Program.ScenarioDirectory)
                    ? Directory.GetFiles(Program.ScenarioDirectory, "*.json").OrderBy(f => f).ToArray()
                    : new string[0];

            var items = new List<ScenarioItem>();
            foreach (var f in files)
            {
                try
                {
                    var s = Scenario.Load(f);
                    int human = s.Steps.Count(x => x.IsHuman);
                    items.Add(new ScenarioItem
                    {
                        Path = f, Scenario = s, Title = s.Title, Description = s.Description ?? "",
                        Badge = (s.Mode == ScenarioMode.SimHub ? "SimHub" : "Standalone") +
                                (s.EstimatedMinutes != null ? " · ~" + s.EstimatedMinutes + " min" : "") +
                                " · " + human + " of " + s.Steps.Count + " steps for you",
                    });
                }
                catch (Exception ex)
                {
                    items.Add(new ScenarioItem
                    {
                        Path = f, Title = System.IO.Path.GetFileName(f), Badge = "invalid",
                        Problem = ex is ScenarioException se ? string.Join("\n", se.Errors.Take(5)) : ex.Message,
                    });
                }
            }
            ScenarioList.ItemsSource = items;
            ScenarioList.SelectedIndex = items.FindIndex(i => i.Scenario != null);
            if (items.Count == 0)
                EnvironmentText.Text = "No scenarios found in " + Program.ScenarioDirectory + ".";
        }

        private void ScenarioList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => StartSelected();
        private void StartButton_Click(object sender, RoutedEventArgs e) => StartSelected();

        private async void StartSelected()
        {
            if (!(ScenarioList.SelectedItem is ScenarioItem item) || item.Scenario == null) return;
            var scenario = item.Scenario;

            if (scenario.Mode == ScenarioMode.Standalone && Process.GetProcessesByName("SimHubWPF").Length > 0)
            {
                MessageBox.Show(this, "SimHub is running. Standalone scenarios open the base themselves, and two programs writing to it would spoil the measurement.\n\nClose SimHub, then press Start again.",
                    "Close SimHub first", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _options.Label = LabelBox.Text.Trim();
            try
            {
                _session = LabSession.Start(scenario, _options, Log);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "The session could not start: " + ex.Message, "Hardware Lab", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            ScenarioTitle.Text = scenario.Title + (_options.Label.Length > 0 ? " · " + _options.Label : "");
            StartPanel.Visibility = Visibility.Collapsed;
            RunPanel.Visibility = Visibility.Visible;
            _session.Runner.Changed += () => Dispatcher.BeginInvoke(new Action(Render));
            _statusTimer.Start();
            Focus();
            await _session.Runner.StartAsync();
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
            DoneButton.Visibility = human ? Visibility.Visible : Visibility.Collapsed;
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
            if (_session?.Rig != null)
            {
                string status = _session.Rig.Status;
                RigText.Text = status;
                bool ok = !status.StartsWith("Not", StringComparison.Ordinal) && !status.StartsWith("Lab", StringComparison.Ordinal) && !status.StartsWith("Could", StringComparison.Ordinal);
                RigDot.Fill = (Brush)FindResource(ok ? "Good" : "Warn");
            }
            else
            {
                RigText.Text = "SimHub mode: the lab does not open the base";
                RigDot.Fill = (Brush)FindResource("Muted");
            }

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
            if (runner == null || runner.State != RunnerState.AwaitingHuman || !DoneButton.IsEnabled) return;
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
            var answer = MessageBox.Show(this, "Stop this session? What was recorded so far is kept.", "Abort",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return false;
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
            ShowRestoreProblem(session);

            RunPanel.Visibility = Visibility.Collapsed;
            DonePanel.Visibility = Visibility.Visible;
            DoneTitle.Text = completed ? "Session complete" : "Session stopped";
            DonePath.Text = session.Directory;
            DonePath.Tag = session.Directory;
            try
            {
                SummaryText.Text = SessionSummary.ToText(TraceSet.Load(session.Directory));
            }
            catch (Exception ex)
            {
                SummaryText.Text = "The summary could not be built: " + ex.Message;
            }
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (DonePath.Tag is string dir && Directory.Exists(dir))
                Process.Start("explorer.exe", "\"" + dir + "\"");
        }

        private void Another_Click(object sender, RoutedEventArgs e)
        {
            DonePanel.Visibility = Visibility.Collapsed;
            StartPanel.Visibility = Visibility.Visible;
            LoadScenarios();
            ScenarioList.Focus();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_session != null)
            {
                if (!ConfirmAbort())
                {
                    e.Cancel = true;
                    return;
                }
                var session = _session;
                _session = null;
                session?.Dispose();
                if (session != null) ShowRestoreProblem(session);
            }
        }

        private static void ShowRestoreProblem(LabSession session)
        {
            if (session.RestoreProblem != null)
                MessageBox.Show(session.RestoreProblem, "The base is still disabled", MessageBoxButton.OK, MessageBoxImage.Error);
            if (session.MotorProblem != null)
                MessageBox.Show(session.MotorProblem, "A vibration motor may still be running", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
