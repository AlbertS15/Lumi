using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Lumi.Rag;

namespace Lumi;

/// The Spotlight-style bar: one text box, then either results or an answer.
public sealed class LauncherWindow : Window
{
    private readonly FileSearch _search = new();
    private readonly ClaudeRunner _claude = new();
    private readonly ApiRunner _api = new();
    private readonly GeminiRunner _gemini = new();
    private readonly CodexRunner _codex = new();
    private readonly OpenCodeRunner _openCode = new();
    private readonly FilesRunner _files = new();

    private readonly TextBox _input = new();
    private readonly MascotView _mascot = new();
    private readonly Button _modelButton = new();
    private readonly Button _roleButton = new();
    private readonly Button _copyMarkdown = new();
    private readonly ListBox _results = new();
    private readonly SelectableTextBlock _answer = new();
    private readonly TextBlock _asked;
    private readonly TextBlock _error;
    private readonly TextBlock _footer;
    private readonly ScrollViewer _answerScroll;
    private readonly StackPanel _answerPanel;
    private readonly WrapPanel _sources = new() { IsVisible = false, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _filesNote;
    private readonly Border _divider;
    private readonly Border _frame;

    private List<Hit> _hits = new();
    private List<ActionRow> _actions = new();
    private int _selection;
    private bool _hasAnswer;
    private bool _isAnswering;
    private AnswerContext? _answerContext;
    private IReadOnlyList<RagHit> _answerSources = Array.Empty<RagHit>();
    private bool _answerComplete;
    private int _copyVersion;
    /// Counts questions: a late callback from an older one must not touch the bar.
    private int _requestId;
    /// The answer on screen came from the person's files; follow-ups go there too.
    private bool _filesMode;
    private DateTime _hiddenAt = DateTime.MinValue;

    public LauncherWindow()
    {
        Title = "Lumi";
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Background = Brushes.Transparent;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        Width = 720;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Icon = new WindowIcon(Mascot.Icon());

        _input.FontSize = 22;
        _input.BorderThickness = new Thickness(0);
        _input.Background = Brushes.Transparent;
        _input.VerticalContentAlignment = VerticalAlignment.Center;
        _input.MinHeight = 40;
        _input.Resources["TextControlBackgroundFocused"] = Brushes.Transparent;
        _input.Resources["TextControlBackgroundPointerOver"] = Brushes.Transparent;
        _input.Resources["TextControlBorderBrushFocused"] = Brushes.Transparent;
        _input.Resources["TextControlBorderBrushPointerOver"] = Brushes.Transparent;
        _input.TextChanged += (_, _) => OnQueryChanged();
        ToolTip.SetTip(_input, AnswerText.RagShortcut);
        _input.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);

        _mascot.Width = 26;
        _mascot.Height = 24;
        _mascot.Margin = new Thickness(0, 0, 12, 0);
        _mascot.VerticalAlignment = VerticalAlignment.Center;

        _modelButton.Padding = new Thickness(10, 3, 10, 3);
        _modelButton.BorderThickness = new Thickness(0);
        _modelButton.FontSize = 12;
        _modelButton.Cursor = new Cursor(StandardCursorType.Hand);
        _modelButton.VerticalAlignment = VerticalAlignment.Center;
        _modelButton.Click += (_, _) => ShowModelMenu();

        _roleButton.Padding = new Thickness(10, 3, 10, 3);
        _roleButton.Margin = new Thickness(6, 0, 0, 0);
        _roleButton.BorderThickness = new Thickness(0);
        _roleButton.FontSize = 12;
        _roleButton.MaxWidth = 145;
        _roleButton.VerticalAlignment = VerticalAlignment.Center;
        _roleButton.Cursor = new Cursor(StandardCursorType.Hand);
        _roleButton.Click += (_, _) => ShowRoleMenu();

        var top = new DockPanel { Height = 58, Margin = new Thickness(18, 0, 14, 0) };
        DockPanel.SetDock(_mascot, Dock.Left);
        DockPanel.SetDock(_roleButton, Dock.Right);
        DockPanel.SetDock(_modelButton, Dock.Right);
        top.Children.Add(_mascot);
        top.Children.Add(_roleButton);
        top.Children.Add(_modelButton);
        top.Children.Add(_input);

        _divider = new Border { Height = 1, IsVisible = false };

        _results.MaxHeight = 420;
        _results.Margin = new Thickness(8);
        _results.Background = Brushes.Transparent;
        _results.BorderThickness = new Thickness(0);
        _results.IsVisible = false;
        _results.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        _results.AddHandler(TextInputEvent, (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text)) return;
            _input.Focus();
            _input.SelectedText = e.Text;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AutomationProperties.SetName(_results, AnswerText.SearchResults);
        _results.SelectionChanged += (_, _) =>
        {
            if (_results.SelectedIndex >= 0) _selection = _results.SelectedIndex;
        };

        _asked = Look.Label("", 13, null, FontWeight.SemiBold);
        _asked.TextWrapping = TextWrapping.Wrap;
        _answer.TextWrapping = TextWrapping.Wrap;
        _answer.AddHandler(KeyDownEvent, OnAnswerKey, RoutingStrategies.Tunnel);
        _answer.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || !e.GetCurrentPoint(_answer).Properties.IsLeftButtonPressed) return;
            var point = e.GetPosition(_answer);
            var hit = _answer.TextLayout.HitTestPoint(new Point(point.X - _answer.Padding.Left, point.Y - _answer.Padding.Top));
            if (!hit.IsInside || RagContext.CitationAt(_answer.Text ?? "", hit.TextPosition, _answerSources) is not { } chunk) return;
            e.Handled = true;
            OpenCitation(chunk);
        }, RoutingStrategies.Tunnel);
        _answer.FontSize = 15;
        _answer.Margin = new Thickness(0, 8, 0, 0);
        _error = Look.Label("", 13, Look.Error);
        _error.TextWrapping = TextWrapping.Wrap;
        _error.Focusable = true;
        _error.AddHandler(KeyDownEvent, OnAnswerKey, RoutingStrategies.Tunnel);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        _answerPanel = new StackPanel { Margin = new Thickness(18, 14, 18, 10) };
        _answerPanel.Children.Add(_asked);
        _answerPanel.Children.Add(_answer);
        _answerPanel.Children.Add(_error);
        _filesNote = Look.Label("", 11);
        _filesNote.TextWrapping = TextWrapping.Wrap;
        _filesNote.Margin = new Thickness(0, 8, 0, 0);
        _filesNote.IsVisible = false;
        _answerPanel.Children.Add(_sources);
        _answerPanel.Children.Add(_filesNote);
        _answerScroll = new ScrollViewer
        {
            Content = _answerPanel,
            MaxHeight = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsVisible = false,
        };
        _footer = Look.Label("", 11);
        _footer.VerticalAlignment = VerticalAlignment.Center;
        _copyMarkdown.IsVisible = false;
        _copyMarkdown.Padding = new Thickness(8, 3, 8, 3);
        _copyMarkdown.FontSize = 11;
        _copyMarkdown.Click += async (_, _) => await CopyMarkdownAsync();
        var answerActions = new DockPanel { Margin = new Thickness(18, 0, 18, 10) };
        DockPanel.SetDock(_copyMarkdown, Dock.Right);
        answerActions.Children.Add(_copyMarkdown);
        answerActions.Children.Add(_footer);
        _footer.IsVisible = false;

        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(_divider);
        stack.Children.Add(_results);
        stack.Children.Add(_answerScroll);
        stack.Children.Add(answerActions);

        _frame = new Border
        {
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            Child = stack,
            Margin = new Thickness(16), // room for the shadow
            BoxShadow = BoxShadows.Parse("0 4 24 0 #59000000"),
        };
        Content = _frame;

        Deactivated += (_, _) => HideBar();
        Opened += (_, _) => FitFrame();
        // SizeToContent doesn't follow the content once the window is open on X11, so the height is set by hand.
        LayoutUpdated += (_, _) => Fit();
        Settings.Shared.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            Refresh();
            RetryAfterError();
        });
        LibraryHost.FoldersRemoved += () =>
        {
            if (Dispatcher.UIThread.CheckAccess()) InvalidateFilesAnswer();
            else Dispatcher.UIThread.Post(InvalidateFilesAnswer);
        };
        Refresh();
    }

    /// Re-applies colours and texts: theme, language and model may have changed.
    private void Refresh()
    {
        _frame.Background = Look.Background;
        _frame.BorderBrush = Look.Border;
        _divider.Background = Look.Border;
        _input.Foreground = Look.Text;
        _input.CaretBrush = Look.Text;
        _answer.Foreground = Look.Text;
        _asked.Foreground = Look.Secondary;
        _footer.Foreground = Look.Secondary;
        _filesNote.Foreground = Look.Secondary;
        _input.PlaceholderText = _hasAnswer ? S.FollowupPlaceholder : S.SearchPlaceholder;
        _modelButton.Content = Settings.Shared.ChoiceTitle;
        _modelButton.Background = Look.Card;
        _modelButton.Foreground = Look.Text;
        _roleButton.Background = Look.Card;
        _roleButton.Foreground = Look.Text;
        _copyMarkdown.Background = Look.Card;
        _copyMarkdown.Foreground = Look.Text;
        _copyMarkdown.Content = AnswerText.Copy;
        RefreshRole();
        _footer.Text = _isAnswering ? S.HintStop : S.HintDone("Ctrl+C");
        if (IsClaudeWebRow(_selection)) _selection = 0;
        RenderResults();
    }

    // MARK: showing and hiding

    /// Without a compositor the window can't be see-through: drop the shadow's margin and the rounded corners.
    private void FitFrame()
    {
        if (ActualTransparencyLevel != WindowTransparencyLevel.None) return;
        _frame.Margin = new Thickness(0);
        _frame.CornerRadius = new CornerRadius(0);
        _frame.BoxShadow = default;
    }

    private void Fit()
    {
        // DesiredSize includes the frame's margin, which is the window's own size.
        _frame.Measure(new Size(Width, double.PositiveInfinity));
        var height = Math.Ceiling(_frame.DesiredSize.Height);
        if (height > 0 && (double.IsNaN(Height) || Math.Abs(Height - height) > 0.5))
        {
            SizeToContent = SizeToContent.Manual;
            Height = height;
        }
    }

    public void Toggle()
    {
        if (IsVisible) HideBar();
        else ShowBar();
    }

    public void ShowBar()
    {
        // A fresh start after a few minutes away, like Spotlight; a quick reopen keeps the answer.
        if (DateTime.Now - _hiddenAt > TimeSpan.FromMinutes(5)) ResetAll();
        Refresh();
        Show();
        Place();
        Activate();
        _input.Focus();
        Log.Write("bar: shown");
    }

    private void HideBar()
    {
        if (!IsVisible) return;
        Hide();
        _hiddenAt = DateTime.Now;
        Log.Write("bar: hidden");
    }

    /// Centred on the primary screen, its top edge a fifth of the way down.
    private void Place()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null) return;
        var area = screen.WorkingArea;
        var width = (int)(Width * screen.Scaling);
        Position = new PixelPoint(area.X + (area.Width - width) / 2, area.Y + area.Height / 5);
    }

    private void ResetAll()
    {
        _requestId++;
        _claude.Reset();
        _api.Reset();
        _gemini.Reset();
        _codex.Reset();
        _openCode.Reset();
        _files.Cancel();
        _hasAnswer = false;
        _isAnswering = false;
        _filesMode = false;
        _input.Text = "";
        _hits = new List<Hit>();
        _actions = new List<ActionRow>();
        _selection = 0;
        ShowResultsMode();
    }

    // MARK: searching

    private void OnQueryChanged()
    {
        if (_hasAnswer) return;
        var text = _input.Text ?? "";
        // A system command ("volume 50", "тёмная тема") shows as rows above the files; Enter runs the first one.
        _actions = SystemActions.For(text);
        _selection = _actions.Count > 0 ? FirstAction : LooksLikeQuestion(text) ? 0 : FirstHit;
        _search.Search(text, hits => Dispatcher.UIThread.Post(() =>
        {
            if ((_input.Text ?? "") != text) return;
            _hits = hits;
            // A search lands on the first file or app; a question stays on the ask row.
            if (!_results.IsKeyboardFocusWithin && _actions.Count == 0 && !LooksLikeQuestion(text)
                && _selection < FirstHit && hits.Count > 0)
                _selection = FirstHit;
            RenderResults();
        }));
        RenderResults();
    }

    internal static bool LooksLikeQuestion(string text)
    {
        var t = text.Trim().ToLowerInvariant();
        if (t.EndsWith("?")) return true;
        var words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 4) return true;
        return words.Length > 0 && Lang.QuestionWords.Contains(words[0]);
    }

    /// Optional provider rows precede the system actions, files command and search hits.
    private int ChatGptIndex => Settings.Shared.UsesClaude ? 2 : 1;
    private int FirstAction => ChatGptIndex + (Settings.Shared.ShowChatGpt ? 1 : 0);
    private int FirstHit => FirstAction + _actions.Count + (LibraryHost.IsEnabled ? 1 : 0);
    private int RowCount => (_input.Text ?? "").Trim().Length == 0 ? 0 : FirstHit + _hits.Count;
    private bool IsChatGptRow(int i) => Settings.Shared.ShowChatGpt && i == ChatGptIndex;
    private bool IsClaudeWebRow(int i) => Settings.Shared.UsesClaude && i == 1;
    private bool IsActionRow(int i) => i >= FirstAction && i < FirstAction + _actions.Count;
    private bool IsFilesRow(int i) => LibraryHost.IsEnabled && i == FirstHit - 1;

    /// Ctrl+Shift+Enter or the ChatGPT row: opens chatgpt.com with the typed text, else the question on screen.
    private void AskChatGpt()
    {
        var text = (_input.Text ?? "").Trim();
        var question = text.Length > 0 ? text : _asked.Text ?? "";
        if (question.Length == 0) return;
        Updates.Open("https://chatgpt.com/?q=" + Uri.EscapeDataString(question));
        HideBar();
    }

    private void RenderResults()
    {
        if (_hasAnswer) return;
        var hadFocus = _results.IsKeyboardFocusWithin;
        _results.Items.Clear();
        AutomationProperties.SetName(_results, AnswerText.SearchResults);
        var count = RowCount;
        _divider.IsVisible = count > 0;
        _results.IsVisible = count > 0;
        if (count == 0)
        {
            if (hadFocus) _input.Focus();
            return;
        }
        var selectedIndex = _selection < count ? _selection : 0;

        for (var i = 0; i < count; i++)
        {
            var row = new DockPanel { Margin = new Thickness(10, 6, 10, 6) };
            Control icon;
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var fg = Look.Text;
            var sub = Look.Secondary;
            if (i == 0)
            {
                icon = new MascotView() { Width = 24, Height = 22 };
                texts.Children.Add(Look.Label(S.AskRow(Settings.Shared.ChoiceTitle), 14, fg, FontWeight.SemiBold));
                texts.Children.Add(Look.Label(_input.Text ?? "", 12, sub));
                var hint = Look.Label("Ctrl+↩", 12, sub);
                DockPanel.SetDock(hint, Dock.Right);
                row.Children.Add(hint);
            }
            else if (IsClaudeWebRow(i))
            {
                icon = Look.Label("🌐", 18, fg);
                texts.Children.Add(Look.Label(AnswerText.AskClaudeWithWeb, 14, fg, FontWeight.SemiBold));
            }
            else if (IsChatGptRow(i))
            {
                icon = Look.Label("💬", 18, fg);
                texts.Children.Add(Look.Label(S.AskChatgpt, 14, fg, FontWeight.SemiBold));
                texts.Children.Add(Look.Label(S.ChatgptNote, 12, sub));
                var hint = Look.Label("Ctrl+Shift+↩", 12, sub);
                DockPanel.SetDock(hint, Dock.Right);
                row.Children.Add(hint);
            }
            else if (IsFilesRow(i))
            {
                icon = Look.Label("📄", 18, fg);
                texts.Children.Add(Look.Label(S.FilesTitle, 14, fg, FontWeight.SemiBold));
                texts.Children.Add(Look.Label("🔒 " + S.FilesRowNote, 12, sub));
            }
            else if (IsActionRow(i))
            {
                var action = _actions[i - FirstAction];
                icon = new Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(7),
                    Background = Look.Card,
                    Child = new TextBlock
                    {
                        Text = action.Icon,
                        FontSize = 15,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                texts.Children.Add(Look.Label(action.Title, 14, fg, FontWeight.SemiBold));
                texts.Children.Add(Look.Label(action.Subtitle, 11, sub));
                var hint = Look.Label(S.ActionHint, 12, sub);
                DockPanel.SetDock(hint, Dock.Right);
                row.Children.Add(hint);
            }
            else
            {
                var hit = _hits[i - FirstHit];
                icon = Initial(hit);
                texts.Children.Add(Look.Label(hit.Name, 14, fg, FontWeight.Medium));
                texts.Children.Add(Look.Label(hit.Subtitle, 11, sub));
            }
            icon.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(texts);

            var item = new ListBoxItem
            {
                Content = row,
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            item.GotFocus += (_, _) => _results.SelectedItem = item;
            item.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                if (e.InitialPressMouseButton != MouseButton.Left) return;
                _results.SelectedItem = item;
                Run(false, false);
            }, RoutingStrategies.Bubble, handledEventsToo: true);
            AutomationProperties.SetName(item, string.Join(" — ", texts.Children.OfType<TextBlock>().Select(label => label.Text)));
            AutomationProperties.SetPositionInSet(item, i + 1);
            AutomationProperties.SetSizeOfSet(item, count);
            _results.Items.Add(item);
        }

        SelectResult(selectedIndex, hadFocus);
    }

    private void SelectResult(int index, bool focus)
    {
        if (index < 0 || index >= _results.Items.Count || _results.Items[index] is not ListBoxItem item) return;
        _results.SelectedIndex = index;
        _results.ScrollIntoView(index);
        if (focus) item.Focus();
    }

    /// The app's icon from the icon themes (hicolor, the current theme, png or svg); a tile with its first letter when none is found.
    private static Control Initial(Hit hit)
    {
        if (hit.IsApp && Icons.Load(hit.Icon) is { } bmp)
            return new Avalonia.Controls.Image { Source = bmp, Width = 28, Height = 28 };
        var letter = hit.Name.Length > 0 ? char.ToUpperInvariant(hit.Name[0]).ToString() : "?";
        return new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(7),
            Background = hit.IsApp ? Look.Accent : Look.Card,
            Child = new TextBlock
            {
                Text = letter,
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = hit.IsApp ? Brushes.White : Look.Text,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    // MARK: keys

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        switch (e.Key)
        {
            case Key.Escape:
                Escape();
                e.Handled = true;
                break;
            case Key.Tab when ReferenceEquals(sender, _input) && e.KeyModifiers == KeyModifiers.None && _hasAnswer:
                e.Handled = (_error.IsVisible && string.IsNullOrEmpty(_answer.Text) ? (Control)_error : _answer).Focus();
                break;
            case Key.Tab when ReferenceEquals(sender, _input) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                && !ctrl && !alt && !_hasAnswer && _results.SelectedIndex >= 0:
                SelectResult(_results.SelectedIndex, focus: true);
                e.Handled = true;
                break;
            case Key.Tab when _results.IsKeyboardFocusWithin && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !ctrl && !alt:
                _input.Focus();
                e.Handled = true;
                break;
            case Key.Down when !_hasAnswer && RowCount > 0:
                SelectResult((_selection + 1) % RowCount, focus: true);
                e.Handled = true;
                break;
            case Key.Up when !_hasAnswer && RowCount > 0:
                SelectResult((_selection - 1 + RowCount) % RowCount, focus: true);
                e.Handled = true;
                break;
            case Key.V when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !alt:
                e.Handled = true;
                _ = AskWithContextAsync();
                break;
            case Key.Enter when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                AskChatGpt();
                e.Handled = true;
                break;
            case Key.Enter:
                Run(ctrl, alt);
                e.Handled = true;
                break;
            case Key.C when ctrl && _hasAnswer && (_input.SelectedText ?? "").Length == 0 && (_input.Text ?? "").Length == 0:
                if ((_answer.Text ?? "").Length > 0) Clipboard?.SetTextAsync(_answer.Text);
                e.Handled = true;
                break;
        }
    }

    private void OnAnswerKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.Shift)
            e.Handled = _input.Focus();
        else if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None && ReferenceEquals(sender, _answer) && _error.IsVisible)
            e.Handled = _error.Focus();
        else if (e.Key == Key.Escape)
        {
            _input.Focus();
            OnKey(sender, e);
        }
    }

    private async Task AskWithContextAsync()
    {
        var question = (_input.Text ?? "").Trim();
        if (question.Length == 0) return;

        var requestId = _requestId;
        var selection = _answer.SelectedText;
        var active = !_hasAnswer && _selection >= FirstHit && _selection < RowCount
            ? _hits[_selection - FirstHit] : null;
        string? clipboard = null;
        if (string.IsNullOrWhiteSpace(selection) && (active == null || active.IsApp) && Clipboard is { } source)
        {
            try
            {
                var files = await source.TryGetFilesAsync();
                clipboard = files?.FirstOrDefault()?.TryGetLocalPath() ?? await source.TryGetTextAsync();
            }
            catch (Exception) { /* Clipboard may become unavailable while the launcher is open. */ }
        }

        var fromSelection = !string.IsNullOrWhiteSpace(selection);
        var context = fromSelection ? selection : active is { IsApp: false } ? active.Path : clipboard;
        if (IsVisible && requestId == _requestId && question == (_input.Text ?? "").Trim() &&
            !string.IsNullOrWhiteSpace(context))
            Ask(question, true, context, fromSelection);
    }

    private void Run(bool forceAsk, bool reveal)
    {
        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0)
        {
            RetryAfterError();
            return;
        }
        if (_hasAnswer || forceAsk || _selection == 0 || _selection >= RowCount)
        {
            Ask(text, _hasAnswer && _filesMode);
            return;
        }
        if (IsClaudeWebRow(_selection))
        {
            if (!reveal) Ask(text, allowWeb: true);
            return;
        }
        if (IsFilesRow(_selection))
        {
            Ask(text, true);
            return;
        }
        if (IsChatGptRow(_selection))
        {
            AskChatGpt();
            return;
        }
        if (IsActionRow(_selection))
        {
            // Hidden first, so the lock screen or the raised window isn't covered by the bar.
            var action = _actions[_selection - FirstAction];
            _input.Text = "";
            HideBar();
            SystemActions.Start(action);
            return;
        }
        var hit = _hits[_selection - FirstHit];
        try
        {
            if (reveal) hit.Reveal();
            else hit.Open();
        }
        catch
        {
            // Nothing to open it with; the bar just closes.
        }
        HideBar();
    }

    private void Escape()
    {
        // Whatever was in flight is no longer wanted, so its late callbacks must not touch the bar.
        _requestId++;
        if (_isAnswering)
        {
            _claude.Cancel();
            _api.Cancel();
            _gemini.Cancel();
            _codex.Cancel();
            _openCode.Cancel();
            _files.Cancel();
            SetAnswering(false);
        }
        else if (_hasAnswer)
        {
            _claude.Reset();
            _api.Reset();
            _gemini.Reset();
            _codex.Reset();
            _openCode.Reset();
            _files.Cancel();
            _hasAnswer = false;
            _filesMode = false;
            _input.Text = "";
            ShowResultsMode();
        }
        else if ((_input.Text ?? "").Length > 0)
        {
            _input.Text = "";
        }
        else
        {
            HideBar();
        }
    }

    // MARK: answering

    private void InvalidateFilesAnswer()
    {
        if (!_hasAnswer || !_filesMode || (!_isAnswering && _answerSources.All(LibraryHost.IsCurrentSource))) return;
        if (_answerScroll.IsKeyboardFocusWithin) _input.Focus();
        ++_requestId;
        _files.Cancel();
        SetAnswering(false);
        _hasAnswer = false;
        _filesMode = false;
        _answer.Text = "";
        _sources.Children.Clear();
        ShowResultsMode();
    }

    private void ShowResultsMode()
    {
        ++_copyVersion;
        _answerContext = null;
        _answerSources = Array.Empty<RagHit>();
        _copyMarkdown.IsVisible = false;
        _answerScroll.IsVisible = false;
        _footer.IsVisible = false;
        _input.PlaceholderText = S.SearchPlaceholder;
        RenderResults();
    }

    private void SetAnswering(bool value)
    {
        _isAnswering = value;
        _mascot.IsWalking = value;
        _footer.Text = value ? S.HintStop : S.HintDone("Ctrl+C");
    }

    /// Asks the last question again when its answer failed: Enter on an empty bar, or a switch of model.
    private void RetryAfterError()
    {
        if (!_hasAnswer || _isAnswering || (_error.Text ?? "").Length == 0 || (_asked.Text ?? "").Length == 0) return;
        _claude.Reset();
        _api.Reset();
        _gemini.Reset();
        _codex.Reset();
        _openCode.Reset();
        Ask(_asked.Text!, _filesMode);
    }

    private void Ask(string question, bool files = false, string? context = null, bool selection = false, bool allowWeb = false)
    {
        // The id of this question: callbacks that arrive after it is replaced or stopped are dropped.
        var requestId = ++_requestId;
        ++_copyVersion;
        var settings = Settings.Shared;
        var role = settings.SelectedRole();
        var connection = settings.Connection;
        var model = files ? S.FilesSearching : connection == null ? settings.ChoiceTitle : $"{connection.Name} ({connection.Model})";
        _answerContext = new AnswerContext(question, model, role);
        _answerSources = Array.Empty<RagHit>();
        _answerComplete = false;
        _copyMarkdown.Content = AnswerText.Copy;
        _copyMarkdown.IsVisible = false;
        _hasAnswer = true;
        _filesMode = files && context == null;
        _sources.Children.Clear();
        _sources.IsVisible = false;
        _filesNote.IsVisible = false;
        _asked.Text = question;
        _error.Text = "";
        _error.IsVisible = false;
        _input.Text = "";
        _input.PlaceholderText = S.FollowupPlaceholder;
        _results.IsVisible = false;
        _divider.IsVisible = true;
        _answerScroll.IsVisible = true;
        _footer.IsVisible = true;
        _input.Focus();
        _answer.Text = files ? S.FilesSearching : S.Thinking;
        var first = true;
        SetAnswering(true);

        void Post(Action a) => Dispatcher.UIThread.Post(a);
        void OnText(string chunk)
        {
            if (requestId != _requestId) return;
            if (first)
            {
                _answer.Text = "";
                first = false;
            }
            _answer.Text += chunk;
            if (!string.IsNullOrWhiteSpace(_answer.Text)) _copyMarkdown.IsVisible = true;
            _answerScroll.ScrollToEnd();
        }
        void OnDone(string? error)
        {
            if (requestId != _requestId) return;
            if (first) _answer.Text = "";
            _answerComplete = error == null;
            SetAnswering(false);
            if (error != null)
            {
                _error.IsVisible = true;
                _error.Text = error;
            }
        }
        void OnSources(IReadOnlyList<RagHit> hits, string sourceModel)
        {
            if (requestId != _requestId) return;
            _answerSources = hits;
            _answerContext = _answerContext! with { Model = sourceModel };
            ShowSources(hits, sourceModel);
        }

        _claude.Cancel();
        _api.Cancel();
        _gemini.Cancel();
        _codex.Cancel();
        _openCode.Cancel();
        _files.Cancel();
        if (files) _files.Ask(question, Post, OnSources, OnText, OnDone, role.Instruction, context, selection);
        else if (connection != null) _api.Ask(question, connection, Post, OnText, OnDone, role.Instruction);
        else if (settings.GeminiModel is GeminiModel g) _gemini.Ask(question, g, Post, OnText, OnDone, role.Instruction);
        else if (settings.IsCodex) _codex.Ask(question, Post, OnText, OnDone, role.Instruction);
        else if (settings.IsOpenCode) _openCode.Ask(question, Post, OnText, OnDone, role.Instruction);
        else _claude.Ask(question, Post, OnText, OnDone, role.Instruction, allowWeb);
    }

    /// The files an answer from "Ask my files" was drawn from, each opening on a click, and which local model answered.
    private void ShowSources(IReadOnlyList<RagHit> hits, string model)
    {
        _answer.Text = S.Thinking;
        _sources.Children.Clear();
        _sources.Children.Add(new TextBlock { Text = S.FilesSources, FontSize = 12, Foreground = Look.Secondary, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        foreach (var chunk in hits.Select(hit => hit.Chunk).DistinctBy(RagPrompt.Citation))
        {
            var link = new Button
            {
                Content = RagPrompt.Citation(chunk),
                IsEnabled = RagContext.IsFile(chunk),
                FontSize = 12,
                Foreground = Look.Accent,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 12, 2),
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(link, chunk.Path);
            link.Click += (_, _) => OpenCitation(chunk);
            _sources.Children.Add(link);
        }
        _sources.IsVisible = true;
        _filesNote.Text = "🔒 " + S.FilesAnswerNote(model);
        _filesNote.IsVisible = true;
    }

    private void OpenCitation(RagChunk chunk)
    {
        RagContext.Open(chunk);
        HideBar();
    }

    private async Task CopyMarkdownAsync()
    {
        if (_answerContext is not { } context || _answer.Text is not { } answer || string.IsNullOrWhiteSpace(answer)) return;
        var copyVersion = ++_copyVersion;
        var markdown = context.ToMarkdown(answer, _answerComplete, _answerSources);
        string status;
        try
        {
            var clipboard = Clipboard ?? throw new InvalidOperationException();
            await clipboard.SetTextAsync(markdown);
            status = AnswerText.Copied;
        }
        catch (Exception)
        {
            status = AnswerText.CopyFailed;
        }
        if (copyVersion != _copyVersion) return;
        _copyMarkdown.Content = status;
        await Task.Delay(1500);
        if (copyVersion == _copyVersion) _copyMarkdown.Content = AnswerText.Copy;
    }

    private void RefreshRole()
    {
        var role = Settings.Shared.SelectedRole();
        _roleButton.Content = $"{AnswerText.Role} · {role.Name}";
        ToolTip.SetTip(_roleButton, role.Name);
    }

    private void ShowRoleMenu()
    {
        var settings = Settings.Shared;
        var roles = settings.AvailableRoles();
        var selected = settings.SelectedRole(roles);
        var menu = new ContextMenu();
        foreach (var role in roles)
        {
            var item = new MenuItem { Header = role.Name, ToggleType = MenuItemToggleType.Radio, IsChecked = role.Id == selected.Id };
            item.Click += (_, _) =>
            {
                try
                {
                    settings.SelectRole(role.Id);
                    RefreshRole();
                }
                catch (System.IO.IOException) { }
                catch (UnauthorizedAccessException) { }
            };
            menu.Items.Add(item);
        }
        menu.Placement = PlacementMode.Bottom;
        menu.Open(_roleButton);
    }

    // MARK: model menu

    private void ShowModelMenu()
    {
        var menu = ModelMenu.Build(() => App.Current.ShowWelcome(addConnection: true));
        menu.Placement = PlacementMode.Bottom;
        menu.Open(_modelButton);
    }
}
