using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace PCLCS.Ai;

public sealed class AiChatView : UserControl
{
    private enum Speaker { Notice, User, Assistant }

    private static readonly Brush UserBackground = new SolidColorBrush(Color.FromRgb(229, 242, 255));
    private static readonly Brush AssistantBackground = new SolidColorBrush(Color.FromRgb(242, 243, 245));

    private readonly AiSession _session = new();
    private readonly AiContent _content;
    private readonly Window _mainWindow;
    private readonly Func<string?> _gameRoot;
    private readonly Func<string?, IEnumerable<AiTarget>> _targets;
    private readonly Func<string, JObject, AiTurn, CancellationToken, JToken> _native;
    private AiPreferences _prefs;
    private readonly ComboBox _instances = new() { MinWidth = 260, DisplayMemberPath = nameof(AiTarget.Name) };
    private readonly RichTextBox _transcript = new()
    {
        IsReadOnly = true, IsDocumentEnabled = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        BorderThickness = new Thickness(0), Padding = new Thickness(12)
    };
    private readonly TextBox _composer = new()
    {
        MinHeight = 70, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8)
    };
    private readonly WrapPanel _attachmentsBar = new();
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly List<AiAttachment> _attachments = new();
    private readonly Button _send;
    private readonly Button _stop;
    private readonly Button _settings;
    private readonly Button _clear;
    private readonly Button _skin;
    private readonly Button _reload;
    private readonly Button _attach;
    private readonly CheckBox _windowMode = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _heading = new() { FontSize = 19, FontWeight = FontWeights.SemiBold };
    private string? _listedRoot;
    private bool _instancesLoaded;
    private volatile CancellationTokenSource? _running;
    private string? _chosenSkin;
    private bool _slimSkin;
    private readonly TextBlock _skinStatus = new() { Margin = new Thickness(6, 3, 0, 3) };
    private readonly TextBlock _instanceLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
    private int _changes;
    private int _failures;

    public event Action? WindowModeChanged;
    public bool WindowMode => _prefs.WindowMode;
    public bool IsBusy => _running != null;
    public string Title => T("PCL AI 助手", "PCL AI Assistant");
    private Window DialogOwner => Window.GetWindow(this) ?? _mainWindow;

    public AiChatView(Window owner, Func<string?> gameRoot, Func<string?, IEnumerable<AiTarget>> targets, Func<string, JToken> metadata,
        Func<string, JObject, AiTurn, CancellationToken, JToken> native, AiPreferences preferences)
    {
        _mainWindow = owner;
        _gameRoot = gameRoot;
        _targets = targets;
        _native = native;
        _content = new AiContent(metadata, RunNative, Confirm);
        _prefs = preferences;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        Background = new SolidColorBrush(Color.FromRgb(239, 244, 250));
        _transcript.Document.PagePadding = new Thickness(0);
        _transcript.Document.FontFamily = FontFamily;
        _transcript.Document.FontSize = 15;
        var root = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        DockPanel.SetDock(_windowMode, Dock.Right);
        header.Children.Add(_windowMode);
        header.Children.Add(_heading);
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        top.Children.Add(_instanceLabel);
        top.Children.Add(_instances);
        _reload = Button(top, () => RefreshInstances());
        _settings = Button(top, () => ShowPreferences());
        _clear = Button(top, Clear);
        _skin = Button(top, EditSkin);
        var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        bottom.Children.Add(_attachmentsBar);
        bottom.Children.Add(_skinStatus);
        bottom.Children.Add(_composer);
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        bottom.Children.Add(actions);
        _attach = Button(actions, Attach);
        _send = Button(actions, async () => await Send());
        _stop = Button(actions, () => _running?.Cancel());
        actions.Children.Add(_status);
        root.Children.Add(new Border
        {
            Background = Brushes.White, CornerRadius = new CornerRadius(8),
            BorderBrush = Brushes.LightSteelBlue, BorderThickness = new Thickness(1),
            Child = _transcript
        });
        Content = root;
        _composer.PreviewKeyDown += ComposerKey;
        _windowMode.IsChecked = _prefs.WindowMode;
        _windowMode.Click += (_, _) => ChangeWindowMode();
        Localize();
        SetRunning(false);
        Clear();
    }

    private string T(string chinese, string english) => _prefs.English ? english : chinese;

    private static Button Button(Panel parent, Action click, string label = "")
    {
        var button = new Button { Content = label, MinHeight = 28, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(5, 2, 0, 2) };
        button.Click += (_, _) => click();
        parent.Children.Add(button);
        return button;
    }

    private void Localize()
    {
        _heading.Text = Title;
        if (Window.GetWindow(this) is Window window && window != _mainWindow) window.Title = Title;
        _windowMode.Content = T("窗口模式", "Window mode");
        _instanceLabel.Text = T("目标实例", "Instance");
        _reload.Content = T("刷新", "Refresh");
        _settings.Content = T("API 设置", "API settings");
        _clear.Content = T("清空对话", "Clear");
        _attach.Content = T("添加附件", "Attach");
        _skin.Content = T("皮肤编辑器", "Skin editor");
        _send.Content = T("发送", "Send") + " · " + _prefs.SendGesture;
        _stop.Content = T("停止", "Stop");
        _skinStatus.Text = _chosenSkin == null ? "" : T("本地皮肤已就绪，可以让 AI 应用", "Local skin ready to apply");
    }

    private void ChangeWindowMode()
    {
        var previous = _prefs.WindowMode;
        _prefs.WindowMode = _windowMode.IsChecked == true;
        try { _prefs.Save(); }
        catch (Exception ex)
        {
            _prefs.WindowMode = previous;
            _windowMode.IsChecked = previous;
            Append(Title, AiSession.Redact(ex.Message));
            return;
        }
        WindowModeChanged?.Invoke();
    }

    public void RefreshInstances(string? name = null)
    {
        if (IsBusy) return;
        var root = _gameRoot();
        if (string.Equals(root, _listedRoot, StringComparison.OrdinalIgnoreCase))
            name = (_instances.SelectedItem as AiTarget)?.Name ?? name;
        PopulateInstances(root, name);
    }

    private void PopulateInstances(string? root, string? name)
    {
        if (_instancesLoaded && !string.Equals(root, _listedRoot, StringComparison.OrdinalIgnoreCase))
        {
            _session.Clear();
            _content.Clear();
            Append(Title, T("游戏目录已更换，后续请求将使用新目录。", "The game directory changed. New requests will use the new directory."));
        }
        _instancesLoaded = true;
        _listedRoot = root;
        try
        {
            var values = _targets(root).ToList();
            _instances.ItemsSource = values;
            _instances.SelectedItem = values.FirstOrDefault(v => v.Name == name) ?? values.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _instances.ItemsSource = null;
            Append(T("实例", "Instances"), AiSession.Redact(ex.Message));
        }
    }

    public void Stop() => _running?.Cancel();

    public void DeleteTemporarySkin()
    {
        if (_chosenSkin != null && File.Exists(_chosenSkin)) File.Delete(_chosenSkin);
        _chosenSkin = null;
    }

    public void FirstRun()
    {
        if (!_prefs.FirstRunDone) ShowPreferences(firstRun: true);
    }

    private void Clear()
    {
        _session.Clear();
        _content.Clear();
        _transcript.Document.Blocks.Clear();
        Append(Title, T("可以安装模组、资源包、光影和整合包，创建实例，或诊断启动失败。也可以上传日志、压缩包和截图。",
            "Install mods, resource packs, shaders and modpacks, create an instance, or diagnose a failed launch. You can attach logs, archives and screenshots."),
            Speaker.Assistant);
    }

    private void SetRunning(bool busy)
    {
        foreach (var control in new Control[] { _send, _settings, _clear, _reload, _skin, _attach, _instances, _composer, _windowMode })
            control.IsEnabled = !busy;
        _stop.IsEnabled = busy;
        _status.Text = busy ? T("处理中", "Working") : T("就绪", "Ready");
    }

    private async Task Send()
    {
        if (_running != null) return;
        if (string.IsNullOrWhiteSpace(_prefs.ApiKey))
        {
            ShowPreferences();
            return;
        }
        var request = _composer.Text.Trim();
        if (request.Length == 0 && _attachments.Count == 0) return;
        var root = _gameRoot();
        if (!string.Equals(root, _listedRoot, StringComparison.OrdinalIgnoreCase))
        {
            PopulateInstances(root, null);
            Append(Title, T("游戏目录已更换。请检查目标实例后重新发送。", "The game directory changed. Check the target instance and send again."));
            return;
        }
        if (request.Length > 24000)
        {
            Append(Title, T("单条消息最多 24,000 个字符。", "Messages are limited to 24,000 characters."));
            return;
        }
        if (request.Length == 0) request = T("请分析我附上的文件。", "Please analyze my attachments.");
        var target = _instances.SelectedItem as AiTarget;
        Append(T("你", "You") + (target == null ? "" : " · " + target.Name), request +
            (_attachments.Count == 0 ? "" : "\n📎 " + string.Join(", ", _attachments.Select(a => a.Name))), Speaker.User);
        var attachments = _attachments.ToArray();
        _attachments.Clear();
        RefreshAttachments();
        _composer.Clear();
        _changes = 0;
        _failures = 0;
        using var running = new CancellationTokenSource();
        _running = running;
        SetRunning(true);
        var turn = new AiTurn(_prefs, target, request, root);
        try
        {
            var answer = await _session.SendAsync(turn, attachments, _content.Execute,
                (name, value) => Dispatcher.Invoke(() => ShowActivity(name, value)), running.Token);
            Append(Title, answer, Speaker.Assistant);
        }
        catch (OperationCanceledException)
        {
            Append(Title, T("操作已停止。已完成的修改会保留。", "Stopped. Completed changes have been retained."));
        }
        catch (Exception ex) { Append(Title, AiSession.Redact(ex.Message)); }
        finally
        {
            if (_changes != 0 || _failures != 0)
                Append(T("执行结果", "Execution result"), T($"完成 {_changes} 项工具操作，失败 {_failures} 项。", $"{_changes} tool operations changed something, {_failures} failed."));
            _running = null;
            SetRunning(false);
            var activeRoot = _gameRoot();
            PopulateInstances(activeRoot, string.Equals(activeRoot, turn.GameRoot, StringComparison.OrdinalIgnoreCase)
                ? turn.Target?.Name : null);
            if (IsVisible) _composer.Focus();
        }
    }

    private JToken RunNative(string name, JObject args, AiTurn turn, CancellationToken token)
    {
        if (name == "skin")
        {
            var action = args.Value<string>("action");
            if (action == "edit")
            {
                Dispatcher.Invoke(EditSkin);
                return new JObject { ["message"] = "Opened the local editor." };
            }
            if (action == "apply")
            {
                if (!turn.Preferences.AllowChanges) throw new InvalidOperationException("AI changes are disabled.");
                var path = Dispatcher.Invoke(() => _chosenSkin);
                if (path == null) throw new InvalidOperationException(T("请通过皮肤编辑器选择 PNG。", "Choose a PNG in the skin editor first."));
                if (!Confirm(T("应用皮肤", "Apply skin"), T("将预览过的皮肤用于当前账号？", "Apply the previewed skin to the current account?")))
                    return new JObject { ["message"] = "Skin application declined." };
                args["path"] = path;
                args["slim"] = _slimSkin;
            }
            else if (action == "recolor")
            {
                if (!turn.Preferences.AllowSkinRecolor) throw new InvalidOperationException("AI skin recoloring is disabled in API settings.");
                return Dispatcher.Invoke(() => Recolor(args));
            }
            else throw new InvalidOperationException("Unsupported skin operation.");
        }
        return _native(name, args, turn, token);
    }

    private bool Confirm(string title, string details) => Dispatcher.Invoke(() =>
        MessageBox.Show(DialogOwner, details, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK);

    private void ShowActivity(string name, JToken value)
    {
        if (value is not JObject data) return;
        if (data.Value<bool?>("changed") == true) _changes++;
        if (data["error"] != null) _failures++;
        if (name == "search_content" && data["projects"] is JArray projects && projects.Count > 0)
        {
            var lines = projects.Take(10).Select(project =>
                $"- [{project.Value<string>("title")?.Replace("]", "")}]({project.Value<string>("url")})");
            Append(T("项目搜索", "Project search"), string.Join("\n", lines));
        }
        else if (data["error"] != null || data.Value<bool?>("changed") == true || data.Value<string>("status") == "cancelled")
        {
            var text = data.Value<string>("error") ?? data.Value<string>("message") ?? name;
            if (data["installed"] is JArray files) text += "\n" + string.Join("\n", files.Select(f => "- " + f));
            Append(T("执行记录", "Activity") + " · " + name, text);
        }
    }

    private static readonly Regex InlineMarkdown = new(
        @"\[([^\]\r\n]+)\]\((https?://[^\s)]+)\)|\*\*([^*]+)\*\*|`([^`]+)`|(https?://[^\s<>)]+)|\*([^*]+)\*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private void Append(string author, string text, Speaker speaker = Speaker.Notice)
    {
        var message = new Section
        {
            Margin = new Thickness(0, 0, 0, 10),
            Padding = speaker == Speaker.Notice ? new Thickness(0) : new Thickness(12, 9, 12, 6),
            Background = speaker switch
            {
                Speaker.User => UserBackground,
                Speaker.Assistant => AssistantBackground,
                _ => null
            }
        };
        var label = new Paragraph(new Bold(new Run(author))) { Margin = new Thickness(0, 0, 0, 4), Foreground = Brushes.MidnightBlue };
        message.Blocks.Add(label);
        bool code = false;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("```", StringComparison.Ordinal)) { code = !code; continue; }
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
            if (code)
            {
                paragraph.FontFamily = new FontFamily("Consolas");
                paragraph.Inlines.Add(new Run(line));
            }
            else
            {
                var trimmed = line.TrimStart();
                var heading = Regex.Match(trimmed, @"^#{1,6}\s+");
                if (heading.Success)
                {
                    paragraph.FontWeight = FontWeights.Bold;
                    paragraph.FontSize = 18;
                    trimmed = trimmed.Substring(heading.Length);
                }
                else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                {
                    paragraph.Padding = new Thickness(12, 0, 0, 0);
                    trimmed = "• " + trimmed.Substring(2);
                }
                else if (trimmed.StartsWith("> ", StringComparison.Ordinal))
                {
                    paragraph.Padding = new Thickness(12, 0, 0, 0);
                    paragraph.Foreground = Brushes.DimGray;
                    trimmed = trimmed.Substring(2);
                }
                AddInline(paragraph, trimmed);
            }
            message.Blocks.Add(paragraph);
        }
        _transcript.Document.Blocks.Add(message);
        _transcript.ScrollToEnd();
    }

    private void AddInline(Paragraph paragraph, string text)
    {
        int position = 0;
        foreach (Match match in InlineMarkdown.Matches(text))
        {
            paragraph.Inlines.Add(new Run(text.Substring(position, match.Index - position)));
            if (match.Groups[2].Success || match.Groups[5].Success)
            {
                var address = (match.Groups[2].Success ? match.Groups[2] : match.Groups[5]).Value;
                var title = match.Groups[1].Success ? match.Groups[1].Value : address;
                var link = new Hyperlink(new Run(title)) { ToolTip = address };
                link.Click += (_, _) =>
                {
                    var modifier = (ModifierKeys)new ModifierKeysConverter().ConvertFromInvariantString(_prefs.LinkModifier)!;
                    if ((Keyboard.Modifiers & modifier) != modifier) return;
                    if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
                    {
                        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                        catch (Exception ex) { Append(Title, AiSession.Redact(ex.Message)); }
                    }
                };
                var menu = new ContextMenu();
                var copy = new MenuItem { Header = T("复制链接", "Copy link") };
                copy.Click += (_, _) => Clipboard.SetText(address);
                menu.Items.Add(copy);
                link.ContextMenu = menu;
                paragraph.Inlines.Add(link);
            }
            else if (match.Groups[3].Success) paragraph.Inlines.Add(new Bold(new Run(match.Groups[3].Value)));
            else if (match.Groups[4].Success) paragraph.Inlines.Add(new Run(match.Groups[4].Value) { FontFamily = new FontFamily("Consolas") });
            else paragraph.Inlines.Add(new Italic(new Run(match.Groups[6].Value)));
            position = match.Index + match.Length;
        }
        paragraph.Inlines.Add(new Run(text.Substring(position)));
    }

    private void ComposerKey(object sender, KeyEventArgs e)
    {
        if (MatchesGesture(_prefs.SendGesture, e))
        {
            e.Handled = true;
            _ = Send();
        }
        else if (MatchesGesture(_prefs.NewlineGesture, e) ||
                 _prefs.NewlineGesture == "Shift+Enter" && MatchesGesture("Ctrl+Enter", e))
        {
            _composer.SelectedText = Environment.NewLine;
            _composer.CaretIndex = _composer.SelectionStart + _composer.SelectionLength;
            _composer.SelectionLength = 0;
            e.Handled = true;
        }
    }

    private static bool MatchesGesture(string text, KeyEventArgs e)
    {
        if (!TryGesture(text, out var key, out var modifiers)) return false;
        return (e.Key == Key.System ? e.SystemKey : e.Key) == key && Keyboard.Modifiers == modifiers;
    }

    private static bool TryGesture(string text, out Key key, out ModifierKeys modifiers)
    {
        key = Key.None;
        modifiers = ModifierKeys.None;
        try
        {
            var parts = text.Split('+');
            key = (Key)new KeyConverter().ConvertFromInvariantString(parts.Last())!;
            if (parts.Length > 1)
                modifiers = (ModifierKeys)new ModifierKeysConverter().ConvertFromInvariantString(string.Join("+", parts.Take(parts.Length - 1)))!;
            return key == Key.Enter || key >= Key.F1 && key <= Key.F24 ||
                modifiers != ModifierKeys.None && key >= Key.A && key <= Key.Z;
        }
        catch (Exception) { return false; }
    }

    private void Attach()
    {
        var open = new OpenFileDialog
        {
            Multiselect = true,
            Filter = T("日志、压缩包、截图|*.log;*.txt;*.json;*.zip;*.jar;*.png;*.jpg;*.jpeg;*.md;*.toml;*.cfg|所有文件|*.*",
                "Logs, archives and screenshots|*.log;*.txt;*.json;*.zip;*.jar;*.png;*.jpg;*.jpeg;*.md;*.toml;*.cfg|All files|*.*")
        };
        if (open.ShowDialog(DialogOwner) != true) return;
        foreach (var path in open.FileNames.Take(4 - _attachments.Count))
        {
            try { _attachments.Add(AiAttachment.Read(path)); }
            catch (Exception ex) { Append(T("附件", "Attachment"), AiSession.Redact(ex.Message)); }
        }
        RefreshAttachments();
    }

    private void RefreshAttachments()
    {
        _attachmentsBar.Children.Clear();
        foreach (var attachment in _attachments)
            Button(_attachmentsBar, () => { _attachments.Remove(attachment); RefreshAttachments(); }, "📎 " + attachment.Name + " ×");
    }

    private void ShowPreferences(bool firstRun = false)
    {
        var dialog = new Window
        {
            Owner = DialogOwner, Title = T("AI API 设置", "AI API settings"), Width = 540, Height = 660,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily, FontSize = FontSize
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        TextBox Field(string label, string value)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 9, 0, 3) });
            var box = new TextBox { Text = value, Padding = new Thickness(4), MinHeight = 26 };
            panel.Children.Add(box);
            return box;
        }
        CheckBox Check(string text, bool selected)
        {
            var check = new CheckBox { Content = text, IsChecked = selected, Margin = new Thickness(0, 8, 0, 0) };
            panel.Children.Add(check);
            return check;
        }
        if (firstRun) panel.Children.Add(new TextBlock
        {
            Text = T("首次启动可填写 DeepSeek API Key，也可以稍后在 AI 助手里设置。", "Enter a DeepSeek API key now or set it later in the AI assistant."),
            TextWrapping = TextWrapping.Wrap
        });
        var endpoint = Field(T("API 地址", "API URL"), _prefs.Endpoint);
        var model = Field(T("模型", "Model"), _prefs.Model);
        panel.Children.Add(new TextBlock { Text = "API Key", Margin = new Thickness(0, 9, 0, 3) });
        var key = new PasswordBox { Password = _prefs.ApiKey, Padding = new Thickness(4), MinHeight = 26 };
        panel.Children.Add(key);
        var send = Field(T("发送快捷键", "Send shortcut"), _prefs.SendGesture);
        var newline = Field(T("换行快捷键", "New line shortcut"), _prefs.NewlineGesture);
        panel.Children.Add(new TextBlock { Text = T("打开链接的修饰键", "Modifier for opening links"), Margin = new Thickness(0, 9, 0, 3) });
        var links = new ComboBox { ItemsSource = new[] { "Control", "Shift", "Alt", "Windows", "None" }, SelectedItem = _prefs.LinkModifier };
        panel.Children.Add(links);
        var changes = Check(T("允许 AI 安装、修复和修改设置", "Allow AI installation, repairs and settings changes"), _prefs.AllowChanges);
        var remove = Check(T("允许 AI 删除或禁用内容和实例（每次确认）", "Allow AI removal and disabling (confirm each operation)"), _prefs.AllowRemoval);
        var prerelease = Check(T("允许安装测试版", "Allow prerelease versions"), _prefs.AllowPrerelease);
        var logs = Check(T("允许发送脱敏游戏日志", "Allow sending redacted game logs"), _prefs.ShareLogs);
        var recolor = Check(T("允许 AI 更改本地皮肤颜色（每次确认）", "Allow AI to recolor local skins (confirm each operation)"), _prefs.AllowSkinRecolor);
        var english = Check("English UI / 英文界面", _prefs.English);
        var footer = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(footer);
        Button(footer, () =>
        {
            try
            {
                var options = new AiPreferences
                {
                    Endpoint = endpoint.Text.Trim(), Model = model.Text.Trim(), ApiKey = key.Password.Trim(), FirstRunDone = true,
                    AllowChanges = changes.IsChecked == true, AllowRemoval = remove.IsChecked == true,
                    AllowPrerelease = prerelease.IsChecked == true, ShareLogs = logs.IsChecked == true,
                    English = english.IsChecked == true, AllowSkinRecolor = recolor.IsChecked == true, WindowMode = _prefs.WindowMode,
                    SendGesture = send.Text.Trim(), NewlineGesture = newline.Text.Trim(),
                    LinkModifier = links.SelectedItem as string ?? "Control"
                };
                _ = options.ChatUri();
                if (!TryGesture(options.SendGesture, out var sendKey, out var sendMod) ||
                    !TryGesture(options.NewlineGesture, out var newlineKey, out var newlineMod) ||
                    sendKey == newlineKey && sendMod == newlineMod)
                    throw new InvalidOperationException(T("请设置两个不同的快捷键，例如 Enter、Shift+Enter、Ctrl+Enter。", "Choose two different shortcuts, such as Enter, Shift+Enter or Ctrl+Enter."));
                if (options.Model.Length == 0) throw new InvalidOperationException(T("请输入模型名。", "Enter a model name."));
                options.Save();
                _prefs = options;
                Localize();
                dialog.Close();
            }
            catch (Exception ex) { MessageBox.Show(dialog, AiSession.Redact(ex.Message), dialog.Title); }
        }, T("保存", "Save"));
        Button(footer, dialog.Close, firstRun ? T("稍后设置", "Later") : T("取消", "Cancel"));
        dialog.ShowDialog();
        if (firstRun && !_prefs.FirstRunDone)
        {
            _prefs.FirstRunDone = true;
            _prefs.Save();
        }
    }

    private void EditSkin()
    {
        var editor = new AiSkinEditor(DialogOwner, _prefs.English, _chosenSkin, _slimSkin);
        if (editor.ShowDialog() == true) SetSkin(editor.ExportTemporary(), editor.Slim);
    }

    private JObject Recolor(JObject args)
    {
        if (_chosenSkin == null) throw new InvalidOperationException("Select a PNG skin first.");
        var from = args.Value<string>("from") ?? "";
        var to = args.Value<string>("to") ?? "";
        if (!Regex.IsMatch(from, "^#[a-fA-F0-9]{6}$") || !Regex.IsMatch(to, "^#[a-fA-F0-9]{6}$"))
            throw new InvalidOperationException("Specify both colors as #RRGGBB.");
        if (!Confirm(T("预览换色", "Preview recolor"), from + " → " + to)) return new JObject { ["message"] = "Recolor declined." };
        var editor = new AiSkinEditor(DialogOwner, _prefs.English, _chosenSkin, _slimSkin);
        editor.ReplaceColor((Color)ColorConverter.ConvertFromString(from), (Color)ColorConverter.ConvertFromString(to));
        if (editor.ShowDialog() != true) return new JObject { ["message"] = "Recolored skin was not saved." };
        SetSkin(editor.ExportTemporary(), editor.Slim);
        return new JObject { ["changed"] = true, ["message"] = "A recolored copy is ready locally. Apply it separately." };
    }

    private void SetSkin(string path, bool slim)
    {
        if (_chosenSkin != null && File.Exists(_chosenSkin)) File.Delete(_chosenSkin);
        _chosenSkin = path;
        _slimSkin = slim;
        Localize();
    }
}
