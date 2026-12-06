using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    private readonly TextBlock _placeholder;
    private readonly MascotView _mascot = new();
    private readonly Button _modelButton = new();
    private readonly Button _roleButton = new();
    private readonly Button _copyMarkdown = new();
    private readonly ListBox _results = new();
    private readonly TextBox _answer = new();
    private readonly TextBlock _asked;
    private readonly TextBlock _error;
    private readonly TextBlock _footer;
    private readonly ScrollViewer _answerScroll;
    private readonly StackPanel _answerPanel;
    private readonly WrapPanel _sources = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _filesNote;
    private readonly Border _divider;

    private List<Hit> _hits = new();
    private List<ActionRow> _actions = new();
    private int _selection;
    /// Grows on every stop or new question; callbacks from older requests are dropped by it.
    private int _requestId;
    private bool _hasAnswer;
    private bool _isAnswering;
    private AnswerContext? _answerContext;
    private IReadOnlyList<RagHit> _answerSources = Array.Empty<RagHit>();
    private bool _answerComplete;
    private int _copyVersion;
    /// The answer on screen came from the person's files; follow-ups go there too.
    private bool _filesMode;
    private DateTime _hiddenAt = DateTime.MinValue;

    public LauncherWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Width = 720;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Segoe UI Variable, Segoe UI");

        _input.FontSize = 22;
        _input.BorderThickness = new Thickness(0);
        _input.Background = Brushes.Transparent;
        _input.VerticalContentAlignment = VerticalAlignment.Center;
        _input.TextChanged += (_, _) => OnQueryChanged();
        _input.ToolTip = AnswerText.RagShortcut;
        _input.PreviewKeyDown += OnKey;

        _placeholder = Theme.Label("", 22, Theme.Secondary);
        _placeholder.IsHitTestVisible = false;
        _placeholder.Margin = new Thickness(3, 0, 0, 0);

        _mascot.Width = 26;
        _mascot.Height = 24;
        _mascot.Margin = new Thickness(0, 0, 12, 0);

        _modelButton.Padding = new Thickness(10, 3, 10, 3);
        _modelButton.BorderThickness = new Thickness(0);
        _modelButton.FontSize = 12;
        _modelButton.Cursor = Cursors.Hand;
        _modelButton.Click += (_, _) => ShowModelMenu();

        _roleButton.Padding = new Thickness(10, 3, 10, 3);
        _roleButton.Margin = new Thickness(6, 0, 0, 0);
        _roleButton.BorderThickness = new Thickness(0);
        _roleButton.FontSize = 12;
        _roleButton.MaxWidth = 145;
        _roleButton.VerticalAlignment = VerticalAlignment.Center;
        _roleButton.Cursor = Cursors.Hand;
        _roleButton.Click += (_, _) => ShowRoleMenu();

        var inputGrid = new Grid();
        inputGrid.Children.Add(_placeholder);
        inputGrid.Children.Add(_input);

        var top = new DockPanel { Height = 58, Margin = new Thickness(18, 0, 14, 0) };
        DockPanel.SetDock(_mascot, Dock.Left);
        DockPanel.SetDock(_roleButton, Dock.Right);
        DockPanel.SetDock(_modelButton, Dock.Right);
        top.Children.Add(_mascot);
        top.Children.Add(_roleButton);
        top.Children.Add(_modelButton);
        top.Children.Add(inputGrid);
        _modelButton.VerticalAlignment = VerticalAlignment.Center;

        _divider = new Border { Height = 1, Visibility = Visibility.Collapsed };

        _results.MaxHeight = 420;
        _results.Padding = new Thickness(8);
        _results.Background = Brushes.Transparent;
        _results.BorderThickness = new Thickness(0);
        _results.Visibility = Visibility.Collapsed;
        _results.ItemContainerStyle = ResultItemStyle();
        _results.PreviewKeyDown += OnKey;
        _results.PreviewTextInput += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text) || e.Text.Any(char.IsControl)) return;
            _input.Focus();
            var start = _input.SelectionStart;
            _input.SelectedText = e.Text;
            _input.Select(start + e.Text.Length, 0);
            e.Handled = true;
        };
        AutomationProperties.SetName(_results, AnswerText.SearchResults);
        _results.SelectionChanged += (_, _) =>
        {
            if (_results.SelectedIndex >= 0) _selection = _results.SelectedIndex;
        };

        _asked = Theme.Label("", 13, null, FontWeights.SemiBold);
        _asked.TextWrapping = TextWrapping.Wrap;
        _answer.IsReadOnly = true;
        _answer.TextWrapping = TextWrapping.Wrap;
        _answer.PreviewKeyDown += OnAnswerKey;
        _answer.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
            var offset = _answer.GetCharacterIndexFromPoint(e.GetPosition(_answer), false);
            if (RagContext.CitationAt(_answer.Text, offset, _answerSources) is not { } chunk) return;
            e.Handled = true;
            OpenCitation(chunk);
        };
        _answer.BorderThickness = new Thickness(0);
        _answer.Background = Brushes.Transparent;
        _answer.FontSize = 15;
        _answer.Margin = new Thickness(0, 8, 0, 0);
        _error = Theme.Label("", 13, Theme.Error);
        _error.TextWrapping = TextWrapping.Wrap;
        _error.Focusable = true;
        _error.PreviewKeyDown += OnAnswerKey;
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Assertive);
        _answerPanel = new StackPanel { Margin = new Thickness(18, 14, 18, 10) };
        _answerPanel.Children.Add(_asked);
        _answerPanel.Children.Add(_answer);
        _answerPanel.Children.Add(_error);
        _filesNote = Theme.Label("", 11);
        _filesNote.TextWrapping = TextWrapping.Wrap;
        _filesNote.Margin = new Thickness(0, 8, 0, 0);
        _filesNote.Visibility = Visibility.Collapsed;
        _answerPanel.Children.Add(_sources);
        _answerPanel.Children.Add(_filesNote);
        _answerScroll = new ScrollViewer
        {
            Content = _answerPanel,
            MaxHeight = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed,
        };
        _footer = Theme.Label("", 11);
        _footer.VerticalAlignment = VerticalAlignment.Center;
        _copyMarkdown.Visibility = Visibility.Collapsed;
        _copyMarkdown.Padding = new Thickness(8, 3, 8, 3);
        _copyMarkdown.FontSize = 11;
        _copyMarkdown.Click += async (_, _) => await CopyMarkdownAsync();
        var answerActions = new DockPanel { Margin = new Thickness(18, 0, 18, 10) };
        DockPanel.SetDock(_copyMarkdown, Dock.Right);
        answerActions.Children.Add(_copyMarkdown);
        answerActions.Children.Add(_footer);
        _footer.Visibility = Visibility.Collapsed;

        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(_divider);
        stack.Children.Add(_results);
        stack.Children.Add(_answerScroll);
        stack.Children.Add(answerActions);

        Content = new Border
        {
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            Child = stack,
            Margin = new Thickness(16), // room for the shadow
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.35 },
        };

        Deactivated += (_, _) => HideBar();
        SizeChanged += (_, _) => Place();
        Settings.Shared.Changed += () => Dispatcher.Invoke(() =>
        {
            Refresh();
            RetryAfterError();
        });
        LibraryHost.FoldersRemoved += () => Dispatcher.Invoke(InvalidateFilesAnswer);
        Refresh();
    }

    /// Re-applies colours and texts: theme, language and model may have changed.
    private void Refresh()
    {
        var border = (Border)Content;
        border.Background = Theme.Background;
        border.BorderBrush = Theme.Border;
        _divider.Background = Theme.Border;
        _input.Foreground = Theme.Text;
        _input.CaretBrush = Theme.Text;
        _answer.Foreground = Theme.Text;
        _asked.Foreground = Theme.Secondary;
        _footer.Foreground = Theme.Secondary;
        _filesNote.Foreground = Theme.Secondary;
        _placeholder.Text = _hasAnswer ? S.FollowupPlaceholder : S.SearchPlaceholder;
        _modelButton.Content = Settings.Shared.ChoiceTitle;
        _modelButton.Background = Theme.Card;
        _modelButton.Foreground = Theme.Text;
        _roleButton.Background = Theme.Card;
        _roleButton.Foreground = Theme.Text;
        _copyMarkdown.Background = Theme.Card;
        _copyMarkdown.Foreground = Theme.Text;
        _copyMarkdown.Content = AnswerText.Copy;
        RefreshRole();
        _footer.Text = _isAnswering ? S.HintStop : S.HintDone("Ctrl+C");
        if (IsClaudeWebRow(_selection)) _selection = 0;
        RenderResults();
    }

    // MARK: showing and hiding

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
        Keyboard.Focus(_input);
    }

    private void HideBar()
    {
        if (!IsVisible) return;
        Hide();
        _hiddenAt = DateTime.Now;
    }

    /// Centred on the screen under the mouse, its top edge a fifth of the way down.
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        var screen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
        var source = PresentationSource.FromVisual(this);
        var scale = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        var left = screen.Left * scale + (screen.Width * scale - ActualWidth) / 2;
        var top = screen.Top * scale + screen.Height * scale * 0.2;
        Left = double.IsNaN(left) ? area.Left : left;
        Top = top;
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
        _placeholder.Visibility = _input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_hasAnswer) return;
        var text = _input.Text;
        // A system command ("volume 50", "тёмная тема") shows as rows above the files; Enter runs the first one.
        _actions = SystemActions.For(text);
        _selection = _actions.Count > 0 ? FirstAction : LooksLikeQuestion(text) ? 0 : FirstHit;
        _search.Search(text, hits => Dispatcher.InvokeAsync(() =>
        {
            if (_input.Text != text) return;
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
    private int RowCount => _input.Text.Trim().Length == 0 ? 0 : FirstHit + _hits.Count;
    private bool IsChatGptRow(int i) => Settings.Shared.ShowChatGpt && i == ChatGptIndex;
    private bool IsClaudeWebRow(int i) => Settings.Shared.UsesClaude && i == 1;
    private bool IsActionRow(int i) => i >= FirstAction && i < FirstAction + _actions.Count;
    private bool IsFilesRow(int i) => LibraryHost.IsEnabled && i == FirstHit - 1;

    /// Ctrl+Shift+Enter or the ChatGPT row: opens chatgpt.com with the typed text, else the question on screen.
    private void AskChatGpt()
    {
        var text = _input.Text.Trim();
        var question = text.Length > 0 ? text : _asked.Text;
        if (question.Length == 0) return;
        Process.Start(new ProcessStartInfo("https://chatgpt.com/?q=" + Uri.EscapeDataString(question)) { UseShellExecute = true });
        HideBar();
    }

    private void RenderResults()
    {
        if (_hasAnswer) return;
        var hadFocus = _results.IsKeyboardFocusWithin;
        _results.Items.Clear();
        AutomationProperties.SetName(_results, AnswerText.SearchResults);
        var count = RowCount;
        _divider.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _results.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count == 0)
        {
            if (hadFocus) _input.Focus();
            return;
        }
        var selectedIndex = _selection < count ? _selection : 0;

        for (var i = 0; i < count; i++)
        {
            var row = new DockPanel { Margin = new Thickness(10, 6, 10, 6) };
            FrameworkElement icon;
            StackPanel texts = new() { VerticalAlignment = VerticalAlignment.Center };
            var fg = Theme.Text;
            var sub = Theme.Secondary;
            if (i == 0)
            {
                icon = new MascotView() { Width = 24, Height = 22 };
                texts.Children.Add(Theme.Label(S.AskRow(Settings.Shared.ChoiceTitle), 14, fg, FontWeights.SemiBold));
                texts.Children.Add(Theme.Label(_input.Text, 12, sub));
                var hint = Theme.Label("Ctrl+↩", 12, sub);
                DockPanel.SetDock(hint, Dock.Right);
                row.Children.Add(hint);
            }
            else if (IsClaudeWebRow(i))
            {
                icon = Theme.Label("🌐", 18, fg);
                texts.Children.Add(Theme.Label(AnswerText.AskClaudeWithWeb, 14, fg, FontWeights.SemiBold));
            }
            else if (IsChatGptRow(i))
            {
                icon = Theme.Label("💬", 18, fg);
                texts.Children.Add(Theme.Label(S.AskChatgpt, 14, fg, FontWeights.SemiBold));
                texts.Children.Add(Theme.Label(S.ChatgptNote, 12, sub));
                var hint = Theme.Label("Ctrl+Shift+↩", 12, sub);
                DockPanel.SetDock(hint, Dock.Right);
                row.Children.Add(hint);
            }
            else if (IsFilesRow(i))
            {
                icon = Theme.Label("📄", 18, fg);
                texts.Children.Add(Theme.Label(S.FilesTitle, 14, fg, FontWeights.SemiBold));
                texts.Children.Add(Theme.Label("🔒 " + S.FilesRowNote, 12, sub));
            }
            else if (IsActionRow(i))
            {
                var action = _actions[i - FirstAction];
                icon = new Border
                {
                    Width = 28,
                    Height = 28,
                    CornerRadius = new CornerRadius(7),
                    Background = Theme.Card,
                    Child = new TextBlock
                    {
                        Text = action.Icon,
                        FontSize = 15,
                        FontFamily = new FontFamily("Segoe UI Emoji"),
                        Foreground = fg,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                texts.Children.Add(Theme.Label(action.Title, 14, fg, FontWeights.SemiBold));
                texts.Children.Add(Theme.Label(action.Subtitle, 11, sub));
                var hint = Theme.Label(S.ActionHint, 12, sub);
                DockPanel.SetDock(hint, Dock.Right);
                row.Children.Add(hint);
            }
            else
            {
                var hit = _hits[i - FirstHit];
                icon = new System.Windows.Controls.Image { Width = 28, Height = 28, Source = IconFor(hit.Path) };
                texts.Children.Add(Theme.Label(hit.Name, 14, fg, FontWeights.Medium));
                texts.Children.Add(Theme.Label(hit.Subtitle, 11, sub));
            }
            icon.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(texts);

            var item = new ListBoxItem { Content = row, Cursor = Cursors.Hand };
            item.GotKeyboardFocus += (_, _) => _results.SelectedItem = item;
            item.MouseLeftButtonUp += (_, _) =>
            {
                _results.SelectedItem = item;
                Run(false, false);
            };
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
        _results.ScrollIntoView(item);
        if (focus) item.Focus();
    }

    private static Style ResultItemStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Row";
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, Theme.Brush("#332F6FDB"), border.Name));
        template.Triggers.Add(selected);
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(TemplateProperty, template));
        return style;
    }

    private static readonly Dictionary<string, ImageSource?> IconCache = new();

    private static ImageSource? IconFor(string path)
    {
        if (IconCache.TryGetValue(path, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon != null)
            {
                image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
            }
        }
        catch
        {
            // Folders and locked files have no extractable icon.
        }
        IconCache[path] = image;
        return image;
    }

    // MARK: keys

    private void OnKey(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        switch (e.Key)
        {
            case Key.Escape:
                Escape();
                e.Handled = true;
                break;
            case Key.Tab when ReferenceEquals(sender, _input) && Keyboard.Modifiers == ModifierKeys.None && _hasAnswer:
                e.Handled = (_error.IsVisible && _answer.Text.Length == 0 ? (FrameworkElement)_error : _answer).Focus();
                break;
            case Key.Tab when ReferenceEquals(sender, _input) && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                && !ctrl && !alt && !_hasAnswer && _results.SelectedIndex >= 0:
                SelectResult(_results.SelectedIndex, focus: true);
                e.Handled = true;
                break;
            case Key.Tab when _results.IsKeyboardFocusWithin && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && !ctrl && !alt:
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
            case Key.V when ctrl && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && !alt:
                e.Handled = true;
                AskWithContext();
                break;
            case Key.Enter when ctrl && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift):
                AskChatGpt();
                e.Handled = true;
                break;
            case Key.Enter:
                Run(ctrl, alt);
                e.Handled = true;
                break;
            case Key.System when e.SystemKey == Key.Enter:
                Run(false, true);
                e.Handled = true;
                break;
            case Key.C when ctrl && _hasAnswer && _input.SelectionLength == 0 && _input.Text.Length == 0:
                if (_answer.Text.Length > 0) Clipboard.SetText(_answer.Text);
                e.Handled = true;
                break;
        }
    }

    private void OnAnswerKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Shift)
            e.Handled = _input.Focus();
        else if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None && ReferenceEquals(sender, _answer) && _error.IsVisible)
            e.Handled = _error.Focus();
        else if (e.Key == Key.Escape)
        {
            _input.Focus();
            OnKey(sender, e);
        }
    }

    private void AskWithContext()
    {
        var question = _input.Text.Trim();
        if (question.Length == 0) return;

        var selection = _answer.SelectedText;
        var active = !_hasAnswer && _selection >= FirstHit && _selection < RowCount
            ? _hits[_selection - FirstHit] : null;
        string? clipboard = null;
        if (string.IsNullOrWhiteSpace(selection) && (active == null || active.IsApp))
        {
            try
            {
                clipboard = Clipboard.ContainsFileDropList()
                    ? Clipboard.GetFileDropList().Cast<string>().FirstOrDefault() : Clipboard.GetText();
            }
            catch (System.Runtime.InteropServices.ExternalException) { }
        }

        var fromSelection = !string.IsNullOrWhiteSpace(selection);
        var context = fromSelection ? selection : active is { IsApp: false } ? active.Path : clipboard;
        if (!string.IsNullOrWhiteSpace(context))
            Ask(question, true, context, fromSelection);
    }

    private void Run(bool forceAsk, bool reveal)
    {
        var text = _input.Text.Trim();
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
            // Raising a window needs Lumi to still have the focus, so the action starts before the bar hides.
            var action = _actions[_selection - FirstAction];
            SystemActions.Start(action);
            _input.Text = "";
            HideBar();
            return;
        }
        var hit = _hits[_selection - FirstHit];
        try
        {
            if (reveal) Process.Start("explorer.exe", $"/select,\"{hit.Path}\"");
            else Process.Start(new ProcessStartInfo(hit.Path) { UseShellExecute = true });
        }
        catch
        {
            System.Media.SystemSounds.Beep.Play();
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
        else if (_input.Text.Length > 0)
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
        _copyMarkdown.Visibility = Visibility.Collapsed;
        _answerScroll.Visibility = Visibility.Collapsed;
        _footer.Visibility = Visibility.Collapsed;
        _placeholder.Text = S.SearchPlaceholder;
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
        if (!_hasAnswer || _isAnswering || _error.Text.Length == 0 || _asked.Text.Length == 0) return;
        _claude.Reset();
        _api.Reset();
        _gemini.Reset();
        _codex.Reset();
        _openCode.Reset();
        Ask(_asked.Text, _filesMode);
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
        _copyMarkdown.Visibility = Visibility.Collapsed;
        _hasAnswer = true;
        _filesMode = files && context == null;
        _sources.Children.Clear();
        _sources.Visibility = Visibility.Collapsed;
        _filesNote.Visibility = Visibility.Collapsed;
        _asked.Text = question;
        _answer.Text = "";
        _error.Text = "";
        _error.Visibility = Visibility.Collapsed;
        _input.Text = "";
        _placeholder.Text = S.FollowupPlaceholder;
        _results.Visibility = Visibility.Collapsed;
        _divider.Visibility = Visibility.Visible;
        _answerScroll.Visibility = Visibility.Visible;
        _footer.Visibility = Visibility.Visible;
        _input.Focus();
        _answer.Text = files ? S.FilesSearching : S.Thinking;
        var first = true;
        SetAnswering(true);

        void Post(Action a) => Dispatcher.InvokeAsync(a);
        void OnText(string chunk)
        {
            if (requestId != _requestId) return;
            if (first)
            {
                _answer.Text = "";
                first = false;
            }
            _answer.Text += chunk;
            if (!string.IsNullOrWhiteSpace(_answer.Text)) _copyMarkdown.Visibility = Visibility.Visible;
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
                _error.Text = error;
                _error.Visibility = Visibility.Visible;
                UIElementAutomationPeer.CreatePeerForElement(_error)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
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
        _sources.Children.Add(new TextBlock { Text = S.FilesSources, FontSize = 12, Foreground = Theme.Secondary, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        foreach (var chunk in hits.Select(hit => hit.Chunk).DistinctBy(RagPrompt.Citation))
        {
            var link = new Button
            {
                Content = RagPrompt.Citation(chunk),
                IsEnabled = RagContext.IsFile(chunk),
                ToolTip = chunk.Path,
                FontSize = 12,
                Foreground = Theme.Accent,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 12, 2),
                Cursor = Cursors.Hand,
            };
            link.Click += (_, _) => OpenCitation(chunk);
            _sources.Children.Add(link);
        }
        _sources.Visibility = Visibility.Visible;
        _filesNote.Text = "🔒 " + S.FilesAnswerNote(model);
        _filesNote.Visibility = Visibility.Visible;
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
            Clipboard.SetText(markdown);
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
        _roleButton.ToolTip = role.Name;
    }

    private void ShowRoleMenu()
    {
        var settings = Settings.Shared;
        var roles = settings.AvailableRoles();
        var selected = settings.SelectedRole(roles);
        var menu = new ContextMenu();
        foreach (var role in roles)
        {
            var item = new MenuItem { Header = role.Name, IsCheckable = true, IsChecked = role.Id == selected.Id };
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
        menu.PlacementTarget = _roleButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // MARK: model menu

    private void ShowModelMenu()
    {
        var menu = ModelMenu.Build(() => App.Current.ShowWelcome(addConnection: true));
        menu.PlacementTarget = _modelButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}

/// The model list shared by the bar's button and the welcome window.
public static class ModelMenu
{
    public static ContextMenu Build(Action addConnection)
    {
        var menu = new ContextMenu();
        foreach (var m in ClaudeModel.All)
        {
            var choice = "claude:" + m.Id;
            var item = new MenuItem { Header = $"{m.Title} — {m.Note}", IsChecked = Settings.Shared.Choice == choice };
            item.Click += (_, _) => Settings.Shared.Select(choice);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var codex = new MenuItem { Header = $"{S.CodexTitle} — {S.NoteCodex}", IsChecked = Settings.Shared.IsCodex };
        codex.Click += (_, _) => Settings.Shared.Select("codex:");
        menu.Items.Add(codex);
        var openCode = new MenuItem { Header = $"{AnswerText.OpenCodeTitle} — {AnswerText.NoteOpenCode}", IsChecked = Settings.Shared.IsOpenCode };
        openCode.Click += (_, _) => Settings.Shared.Select("opencode:");
        menu.Items.Add(openCode);
        menu.Items.Add(new Separator());
        foreach (var m in GeminiModel.All)
        {
            var choice = "gemini:" + m.Id;
            var item = new MenuItem { Header = $"{m.Title} — {m.Note}", IsChecked = Settings.Shared.Choice == choice };
            item.Click += (_, _) => Settings.Shared.Select(choice);
            menu.Items.Add(item);
        }
        if (Settings.Shared.Connections.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var c in Settings.Shared.Connections)
            {
                var choice = "custom:" + c.Id;
                var item = new MenuItem { Header = $"{c.Name} — {c.Model}", IsChecked = Settings.Shared.Choice == choice };
                item.Click += (_, _) => Settings.Shared.Select(choice);
                menu.Items.Add(item);
            }
        }
        menu.Items.Add(new Separator());
        var add = new MenuItem { Header = S.ConnectModel };
        add.Click += (_, _) => addConnection();
        menu.Items.Add(add);
        return menu;
    }
}
