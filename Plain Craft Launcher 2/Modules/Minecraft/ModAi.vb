Imports System.Globalization
Imports System.IO
Imports System.Net.Http
Imports System.Text.RegularExpressions
Imports System.Threading
Imports PCLCS.Ai
Imports IoPath = System.IO.Path

Public Module ModAi
    Private _configured As Boolean
    Private _view As AiChatView
    Private _page As MyPageRight
    Private _dockHost As Border
    Private _floating As Window

    Public ReadOnly Property IsBusy As Boolean
        Get
            Return _view IsNot Nothing AndAlso _view.IsBusy
        End Get
    End Property

    Public Sub [Stop]()
        _view?.Stop()
    End Sub

    Public Sub Cleanup()
        Try
            _view?.DeleteTemporarySkin()
        Catch ex As IOException
            Logger.Warn(ex, "无法清理 AI 皮肤临时文件")
        Catch ex As UnauthorizedAccessException
            Logger.Warn(ex, "无法清理 AI 皮肤临时文件")
        End Try
    End Sub

    Private Function GetView(owner As FormMain, Optional preferences As AiPreferences = Nothing) As AiChatView
        If _view Is Nothing Then
            _view = New AiChatView(owner, AddressOf CurrentRoot, AddressOf Targets, AddressOf Metadata,
                Function(name, args, turn, token) Execute(owner, turn.GameRoot, name, args, turn, token),
                If(preferences, AiPreferences.Load()))
            AddHandler _view.WindowModeChanged, Sub() ChangePresentation(owner)
        End If
        Return _view
    End Function

    Public Sub ConfigureOnce(owner As FormMain)
        If _configured Then Return
        _configured = True
        Try
            Dim preferences = AiPreferences.Load()
            If Not preferences.FirstRunDone Then GetView(owner, preferences).FirstRun()
        Catch ex As Exception
            MessageBox.Show(owner, "AI API 设置读取失败。" & vbCrLf & ex.GetType().Name, "PCL AI")
        End Try
    End Sub

    Public Function OpenIfWindowMode(owner As FormMain) As Boolean
        Try
            If Not GetView(owner).WindowMode Then Return False
            OpenFloating(owner)
        Catch ex As Exception
            MessageBox.Show(owner, "无法打开 PCL AI 助手 / Could not open PCL AI Assistant" & vbCrLf & ex.GetType().Name, "PCL AI")
        End Try
        Return True
    End Function

    Public Function DockedPage(owner As FormMain) As MyPageRight
        Dim view = GetView(owner)
        If _page Is Nothing Then
            _dockHost = New Border()
            _page = New MyPageRight With {.Child = _dockHost}
        End If
        If _dockHost.Child Is Nothing Then _dockHost.Child = view
        view.RefreshInstances(McInstanceSelected?.Name)
        Return _page
    End Function

    Private Sub ChangePresentation(owner As FormMain)
        If _view.WindowMode Then
            If _dockHost IsNot Nothing Then _dockHost.Child = Nothing
            If owner.PageCurrent = FormMain.PageType.AiAssistant Then owner.PageChange(FormMain.PageType.Launch)
            OpenFloating(owner)
        Else
            _floating?.Close()
            owner.PageChange(FormMain.PageType.AiAssistant)
        End If
    End Sub

    Private Sub OpenFloating(owner As FormMain)
        If _floating IsNot Nothing Then
            If owner.PanMsg.IsVisible Then Return
            _view.RefreshInstances(McInstanceSelected?.Name)
            If _floating.WindowState = WindowState.Minimized Then _floating.WindowState = WindowState.Normal
            _floating.Activate()
            Return
        End If
        Dim view = GetView(owner)
        view.RefreshInstances(McInstanceSelected?.Name)
        Dim window As New Window With {
            .Owner = owner, .Title = view.Title, .Content = view, .Icon = owner.Icon,
            .Width = 860, .Height = 680, .MinWidth = 560, .MinHeight = 420,
            .WindowStartupLocation = WindowStartupLocation.CenterOwner
        }
        'PCL renders its own confirmation dialogs inside the main window.
        Dim hiddenForLauncherDialog = False
        Dim onLauncherDialog As DependencyPropertyChangedEventHandler =
            Sub(sender, args)
                If owner.PanMsg.IsVisible AndAlso window.IsVisible Then
                    hiddenForLauncherDialog = True
                    window.Hide()
                    owner.Activate()
                ElseIf hiddenForLauncherDialog AndAlso owner.IsVisible AndAlso Not owner.PanMsg.IsVisible Then
                    hiddenForLauncherDialog = False
                    window.Show()
                End If
            End Sub
        AddHandler owner.PanMsg.IsVisibleChanged, onLauncherDialog
        AddHandler window.Closing,
            Sub(sender, e)
                If view.IsBusy Then
                    e.Cancel = True
                    view.Stop()
                End If
            End Sub
        AddHandler window.Closed,
            Sub()
                RemoveHandler owner.PanMsg.IsVisibleChanged, onLauncherDialog
                window.Content = Nothing
                _floating = Nothing
            End Sub
        _floating = window
        window.Show()
    End Sub

    Private Function CurrentRoot() As String
        Return If(String.IsNullOrWhiteSpace(McFolderSelected), Nothing, IoPath.GetFullPath(McFolderSelected))
    End Function

    Private Function VersionsPath(root As String) As String
        If String.IsNullOrEmpty(root) Then Throw New InvalidOperationException("请先选择 PCL 游戏目录 / Choose a game directory in PCL.")
        Dim path = IoPath.Combine(root, "versions")
        AiContent.CheckPath(path)
        Return path
    End Function

    Private Function Targets(root As String) As IEnumerable(Of AiTarget)
        If root Is Nothing Then Return Array.Empty(Of AiTarget)()
        Dim versions = VersionsPath(root)
        If Not Directory.Exists(versions) Then Return Array.Empty(Of AiTarget)()
        Dim result As New List(Of AiTarget)
        For Each path In Directory.EnumerateDirectories(versions).OrderBy(Function(p) p, StringComparer.OrdinalIgnoreCase)
            Dim name = IoPath.GetFileName(path)
            If Not File.Exists(IoPath.Combine(path, name & ".json")) OrElse
               (File.GetAttributes(path) And FileAttributes.ReparsePoint) <> 0 Then Continue For
            Try
                result.Add(TargetFor(path))
            Catch ex As Exception
                Logger.Trace($"AI 无法识别实例 {name} ({ex.GetType().Name})")
            End Try
        Next
        Return result
    End Function

    Private Function TargetFor(path As String) As AiTarget
        Dim name = IoPath.GetFileName(path.TrimEnd(IO.Path.DirectorySeparatorChar))
        AiContent.CheckPath(IoPath.Combine(path, name & ".json"))
        Dim instance As New McInstance(path)
        Dim version = instance.Load().Version
        Dim loader = If(version.HasNeoForge, "neoforge", If(version.HasForge, "forge", If(version.HasFabric, "fabric", "vanilla")))
        Return New AiTarget(instance.Name, version.VanillaName, loader, instance.PathVersion, instance.PathIndie)
    End Function

    Private Function Metadata(url As String) As JToken
        Return DlModRequest(url)
    End Function

    Private Function Reply(message As String, Optional changed As Boolean = False) As JObject
        Return New JObject From {{"message", message}, {"changed", changed}}
    End Function

    Private Function Execute(owner As FormMain, root As String, name As String, args As JObject, turn As AiTurn,
                             token As CancellationToken) As JToken
        token.ThrowIfCancellationRequested()
        If name = "list_instances" Then Return ListInstances(root)
        If name = "read_settings" Then Return owner.Dispatcher.Invoke(Function() ReadSettings(turn.Target))
        If name = "accounts" AndAlso Text(args, "action") = "list" Then Return owner.Dispatcher.Invoke(Function() Accounts(owner, args, token))
        If Not turn.Preferences.AllowChanges Then Throw New InvalidOperationException("AI changes are disabled in API settings.")
        Dim needsInstance = name = "repair_files" OrElse name = "install_loader" OrElse
            (name = "check_write" AndAlso Not args.Value(Of Boolean)("new_instance")) OrElse
            (name = "set_setting" AndAlso Text(args, "scope") = "instance")
        If needsInstance OrElse name = "create_instance" OrElse name = "install_modpack" OrElse name = "manage_content" OrElse name = "check_write" Then
            CheckWrite(root, If(needsInstance, turn.Target, Nothing), needsInstance)
        Else
            CheckIdle()
        End If
        Select Case name
            Case "check_write"
                Return Reply("Write checks passed.")
            Case "create_instance", "install_loader"
                Return CreateInstance(owner, root, args, turn, name = "install_loader", token)
            Case "install_modpack"
                Return InstallModpack(owner, root, args, turn, token)
            Case "repair_files"
                Dim instance As New McInstance(turn.Target.VersionPath)
                Dim loader As New LoaderCombo(Of String)("PCL AI file repair", DlClientFix(instance.Load(), True, False))
                loader.Start(instance.PathVersion)
                WaitLoader(loader, token)
                Return Reply("PCL completed resource and library verification.", True)
            Case "set_setting"
                If Text(args, "scope") = "global" AndAlso Text(args, "key") = "download_source" AndAlso
                   Not Confirm(owner, "下载源 / Download source",
                               "全局下载源 / Global download source → " & Text(args, "value")) Then
                    Dim cancelled = Reply(If(turn.Preferences.English, "Global download source change cancelled.", "已取消全局下载源修改。"))
                    cancelled("status") = "cancelled"
                    Return cancelled
                End If
                token.ThrowIfCancellationRequested()
                Return owner.Dispatcher.Invoke(Function() ChangeSetting(args, turn))
            Case "manage_content"
                Return ManageInstance(owner, root, args, turn, token)
            Case "accounts"
                Return ChangeAccount(owner, args, token)
            Case "skin"
                Return ApplySkin(owner, args, token)
            Case Else
                Throw New InvalidOperationException("Unsupported PCL operation.")
        End Select
    End Function

    Private Function Text(args As JObject, key As String) As String
        Return If(args.Value(Of String)(key), "").Trim()
    End Function

    Private Sub CheckIdle()
        If McLaunchLoader.State = LoadState.Loading OrElse (McLaunchProcess IsNot Nothing AndAlso Not McLaunchProcess.HasExited) Then
            Throw New InvalidOperationException("请先退出 Minecraft / Close Minecraft before modifying the launcher.")
        End If
    End Sub

    Private Sub CheckWrite(root As String, target As AiTarget, requireTarget As Boolean)
        CheckIdle()
        Dim versions = VersionsPath(root)
        If Not String.Equals(CurrentRoot(), root, StringComparison.OrdinalIgnoreCase) Then
            Throw New InvalidOperationException("The PCL game directory changed. Reopen the AI assistant.")
        End If
        If target Is Nothing Then
            If requireTarget Then Throw New InvalidOperationException("请选择目标实例 / Select an instance.")
            Return
        End If
        Dim expected = IoPath.Combine(versions, target.Name)
        If Not AiContent.SafeName(target.Name) OrElse Not Directory.Exists(expected) OrElse
           Not String.Equals(IoPath.GetFullPath(target.VersionPath).TrimEnd("\"c), expected, StringComparison.OrdinalIgnoreCase) Then
            Throw New InvalidOperationException("The selected instance is no longer available.")
        End If
        Dim actual = TargetFor(expected)
        If actual.GameVersion <> target.GameVersion OrElse actual.Loader <> target.Loader OrElse
           Not String.Equals(actual.GamePath, target.GamePath, StringComparison.OrdinalIgnoreCase) Then
            Throw New InvalidOperationException("The instance or its isolation setting changed. Refresh it and retry.")
        End If
        AiContent.CheckPath(actual.GamePath)
    End Sub

    Private Sub WaitLoader(loader As LoaderBase, token As CancellationToken)
        Using registration = token.Register(Sub() loader.Cancel())
            While loader.State = LoadState.Loading
                Thread.Sleep(50)
            End While
        End Using
        token.ThrowIfCancellationRequested()
        If loader.State <> LoadState.Finished Then Throw New InvalidOperationException(If(loader.Error?.Message, "PCL operation did not finish."))
    End Sub

    Private Function CreateInstance(owner As FormMain, root As String, args As JObject, turn As AiTurn,
                                    fromCurrent As Boolean, token As CancellationToken) As JObject
        Dim minecraft = If(fromCurrent, turn.Target?.GameVersion, Text(args, "minecraft"))
        Dim loader = Text(args, "loader").ToLowerInvariant()
        Dim loaderVersion = Text(args, "loader_version")
        If minecraft Is Nothing OrElse Not Regex.IsMatch(minecraft, "^[a-zA-Z0-9_.+-]{1,60}$") OrElse
           Not {"vanilla", "fabric", "forge", "neoforge"}.Contains(loader) OrElse (fromCurrent AndAlso loader = "vanilla") Then
            Throw New InvalidOperationException("PCL AI can install vanilla, Fabric, Forge or NeoForge for a valid Minecraft version.")
        End If
        Dim name = Text(args, "name")
        If name = "" Then name = minecraft & If(loader = "vanilla", "", "-" & loader)
        Dim path = NewPath(root, name)
        Dim request As New McInstallRequest With {
            .NewInstanceName = name, .VersionFolder = path & "\", .MinecraftName = minecraft
        }
        Select Case loader
            Case "fabric"
                Dim choices As JArray = NetRequestByClient($"https://meta.fabricmc.net/v2/versions/loader/{minecraft}",
                    Timeout:=20000, RequireJson:=True).DeserializeJson()
                Dim item = choices.Select(Function(x) x("loader")).FirstOrDefault(
                    Function(x) x IsNot Nothing AndAlso If(loaderVersion = "", x.Value(Of Boolean)("stable"),
                        x.Value(Of String)("version") = loaderVersion))
                If item Is Nothing Then Throw New InvalidOperationException("No matching Fabric loader.")
                request.FabricVersion = item.Value(Of String)("version")
            Case "forge"
                Dim task As New LoaderTask(Of String, List(Of DlForgeVersionEntry))("PCL AI Forge list", AddressOf DlForgeVersionMain)
                task.Start(minecraft)
                WaitLoader(task, token)
                Dim item = task.Output.Where(Function(x) loaderVersion = "" OrElse x.VersionName = loaderVersion).
                    OrderByDescending(Function(x) x.IsRecommended).ThenByDescending(Function(x) x.Version).FirstOrDefault()
                If item Is Nothing Then Throw New InvalidOperationException("No matching Forge loader.")
                request.ForgeVersion = item.VersionName
                request.ForgeEntry = item
            Case "neoforge"
                DlNeoForgeListLoader.WaitForExit(c:=token)
                Dim item = DlNeoForgeListLoader.Output.Value.Where(
                    Function(x) x.Inherit = minecraft AndAlso If(loaderVersion = "", Not x.IsBeta,
                        x.VersionName = loaderVersion OrElse x.ApiName = loaderVersion)).
                    OrderByDescending(Function(x) x.Version).FirstOrDefault()
                If item Is Nothing Then Throw New InvalidOperationException("No matching NeoForge loader.")
                request.NeoForgeVersion = item.VersionName
                request.NeoForgeEntry = item
        End Select
        token.ThrowIfCancellationRequested()
        CheckWrite(root, Nothing, False)
        NewPath(root, name)
        Dim stages = McInstallLoader(request)
        If stages Is Nothing Then Throw New InvalidOperationException("PCL could not prepare the install. Check the native installer prompts.")
        Dim taskLoader As New LoaderCombo(Of String)("PCL AI install " & name, stages) With {.OnStateChanged = AddressOf McInstallState}
        taskLoader.Start(request.VersionFolder)
        WaitLoader(taskLoader, token)
        turn.Target = owner.Dispatcher.Invoke(Function() TargetFor(path))
        Return Reply("PCL installed and selected " & name & " in this conversation.", True)
    End Function

    Private Function NewPath(root As String, name As String) As String
        If Not AiContent.SafeName(name) OrElse name.Length > 100 OrElse name.Contains("!") OrElse name.Contains(";") Then
            Throw New InvalidOperationException("Invalid instance name.")
        End If
        Dim path = IoPath.Combine(VersionsPath(root), name)
        If Directory.Exists(path) OrElse File.Exists(path) Then Throw New InvalidOperationException("An instance with that name already exists.")
        Return path
    End Function

    Private Function InstallModpack(owner As FormMain, root As String, args As JObject, turn As AiTurn,
                                    token As CancellationToken) As JObject
        Dim name = Text(args, "name")
        Dim path = NewPath(root, name)
        Dim loader = owner.Dispatcher.Invoke(Function() ModpackInstall(Text(args, "path"), name))
        If loader Is Nothing Then Throw New InvalidOperationException("PCL did not start the modpack install.")
        WaitLoader(loader, token)
        turn.Target = owner.Dispatcher.Invoke(Function() TargetFor(path))
        Return Reply("PCL installed " & name & " as a new instance.", True)
    End Function

    Private Function ListInstances(root As String) As JObject
        Dim result As New JObject From {
            {"active", New JArray(Targets(root).Select(Function(t) t.Name))}
        }
        If root Is Nothing Then Return result
        For Each state In {"disabled", "removed"}
            Dim folder = IoPath.Combine(root, "PCL-AI-Recovery", state)
            AiContent.CheckPath(folder)
            result(state) = New JArray(If(Directory.Exists(folder),
                Directory.EnumerateDirectories(folder).Select(Function(p) IoPath.GetFileName(p)).ToArray(), Array.Empty(Of String)()))
        Next
        Return result
    End Function

    Private Function ManageInstance(owner As FormMain, root As String, args As JObject, turn As AiTurn,
                                    token As CancellationToken) As JObject
        If Not turn.Preferences.AllowRemoval Then Throw New InvalidOperationException("Enable removal and disabling in API settings.")
        Dim name = Text(args, "name")
        Dim action = Text(args, "action")
        If Not AiContent.SafeName(name) OrElse Not {"disable", "remove", "enable", "restore"}.Contains(action) Then
            Throw New InvalidOperationException("Specify an exact instance name and action.")
        End If
        Dim active = IoPath.Combine(VersionsPath(root), name)
        Dim saved = IoPath.Combine(root, "PCL-AI-Recovery", If(action = "disable" OrElse action = "enable", "disabled", "removed"), name)
        Dim hiding = action = "disable" OrElse action = "remove"
        Dim source = If(hiding, active, saved)
        Dim destination = If(hiding, saved, active)
        AiContent.CheckPath(source)
        AiContent.CheckPath(destination)
        If Not File.Exists(IoPath.Combine(source, name & ".json")) OrElse Directory.Exists(destination) Then
            Throw New InvalidOperationException("Instance is missing or the destination already exists.")
        End If
        If hiding Then
            For Each item In Targets(root)
                If item.Name.Equals(name, StringComparison.OrdinalIgnoreCase) Then Continue For
                If String.Equals(New McInstance(item.VersionPath).InheritName, name, StringComparison.OrdinalIgnoreCase) Then
                    Throw New InvalidOperationException(item.Name & " depends on this instance.")
                End If
            Next
        End If
        If Not Confirm(owner, action & " / 确认操作", name) Then Return Reply("Operation declined.")
        token.ThrowIfCancellationRequested()
        CheckWrite(root, Nothing, False)
        Directory.CreateDirectory(IoPath.GetDirectoryName(destination))
        Directory.Move(source, destination)
        If hiding AndAlso turn.Target?.Name = name Then turn.Target = Nothing
        owner.Dispatcher.Invoke(Sub()
                                    If hiding AndAlso McInstanceSelected?.Name = name Then McInstanceSelected = Nothing
                                    McInstanceListLoader.Start(root, IsForceRestart:=True)
                                End Sub)
        Return Reply("Instance " & action & " completed. Removed or disabled instances are kept in PCL-AI-Recovery.", True)
    End Function

    Private Function Confirm(owner As FormMain, title As String, body As String) As Boolean
        Return owner.Dispatcher.Invoke(
            Function() MessageBox.Show(If(_floating, DirectCast(owner, Window)),
                body, title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) = MessageBoxResult.OK)
    End Function

    Private Function ChangeSetting(args As JObject, turn As AiTurn) As JObject
        Dim scope = Text(args, "scope")
        Dim key = Text(args, "key")
        Dim value = Text(args, "value").ToLowerInvariant()
        If scope <> "global" AndAlso scope <> "instance" Then Throw New InvalidOperationException("Select global or instance settings.")
        Dim instance As McInstance = If(scope = "instance", New McInstance(turn.Target.VersionPath), Nothing)
        Dim prefix = If(instance Is Nothing, "Launch", "Version")
        Select Case key
            Case "isolation"
                If instance Is Nothing Then
                    Settings.Set("LaunchArgumentIndieV2", Index(value, {"off", "modded", "snapshots", "modded_and_snapshots", "on"}))
                Else
                    Settings.Set("VersionArgumentIndieV2", Index(value, {"off", "on"}) = 1, Instance:=instance)
                End If
                If turn.Target IsNot Nothing Then turn.Target = TargetFor(turn.Target.VersionPath)
            Case "java"
                If value <> "auto" Then Throw New InvalidOperationException("Only automatic Java selection is supported.")
                If instance Is Nothing Then
                    Settings.Set("LaunchArgumentJavaSelect", "")
                Else
                    Settings.Set("VersionArgumentJavaV2", 0, Instance:=instance)
                    Settings.Set("VersionArgumentJavaSelect", Settings.GetDefault("VersionArgumentJavaSelect"), Instance:=instance)
                    Settings.Set("VersionArgumentJavaRange", "", Instance:=instance)
                End If
            Case "memory"
                If value = "auto" Then
                    Settings.Set(prefix & "RamType", 0, Instance:=instance)
                Else
                    Dim gb As Double
                    If Not Double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, gb) OrElse
                       gb < 0.3 OrElse gb > 64 Then Throw New InvalidOperationException("Enter a RAM size between 0.3 and 64 GB.")
                    Dim slider = CInt(Math.Round(If(gb <= 1.5, (gb - 0.3) / 0.1, If(gb <= 8, (gb - 1.5) * 2 + 12,
                        If(gb <= 16, gb + 17, (gb - 16) / 2 + 33)))))
                    Settings.Set(prefix & "RamCustom", slider, Instance:=instance)
                    Settings.Set(prefix & "RamType", 1, Instance:=instance)
                End If
            Case Else
                If instance IsNot Nothing Then Throw New InvalidOperationException("This PCL setting is global.")
                Select Case key
                    Case "window"
                        Settings.Set("LaunchArgumentWindowType", Index(value, {"fullscreen", "windowed", "launcher_size", "custom", "maximized"}))
                    Case "launcher"
                        Settings.Set("LaunchArgumentVisible", Index(value, {"", "exit", "close_after_game", "hide", "minimize", "show"}))
                    Case "download_source"
                        Settings.Set("ToolDownloadSource", Index(value, {"mirror", "auto", "official"}))
                    Case "download_threads"
                        Dim count As Integer
                        If Not Integer.TryParse(value, count) OrElse count < 1 OrElse count > 256 Then
                            Throw New InvalidOperationException("Enter a download thread count between 1 and 256.")
                        End If
                        Settings.Set("ToolDownloadThread", count - 1)
                    Case Else
                        Throw New InvalidOperationException("This setting is not available through PCL AI.")
                End Select
        End Select
        Return Reply("PCL saved the " & scope & " setting " & key & ".", True)
    End Function

    Private Function ReadSettings(target As AiTarget) As JObject
        Dim result As New JObject From {
            {"global_isolation", Settings.Get(Of Integer)("LaunchArgumentIndieV2")},
            {"global_memory_mode", Settings.Get(Of Integer)("LaunchRamType")},
            {"global_memory_gb", PageSetupLaunch.GetRam(If(target Is Nothing, Nothing, New McInstance(target.VersionPath)), False)},
            {"global_window", Settings.Get(Of Integer)("LaunchArgumentWindowType")},
            {"global_launcher_visibility", Settings.Get(Of Integer)("LaunchArgumentVisible")},
            {"global_download_source", Settings.Get(Of Integer)("ToolDownloadSource")},
            {"global_download_threads", Settings.Get(Of Integer)("ToolDownloadThread") + 1}
        }
        If target IsNot Nothing Then
            Dim instance As New McInstance(target.VersionPath)
            result("instance_isolated") = instance.PathIndie = instance.PathVersion
            result("instance_memory_gb") = PageInstanceSetup.GetRam(instance)
            result("instance_java_mode") = Settings.Get(Of Integer)("VersionArgumentJavaV2", instance)
        End If
        Return result
    End Function

    Private Function Index(value As String, options As String()) As Integer
        Dim position = Array.IndexOf(options, value)
        If position < 0 OrElse value = "" Then Throw New InvalidOperationException("Unsupported setting value.")
        Return position
    End Function

    Private Function OfflineNames() As String()
        Return Settings.Get(Of String)("LoginLegacyName").Split({"¨"c}, StringSplitOptions.RemoveEmptyEntries)
    End Function

    Private Function Accounts(owner As FormMain, args As JObject, token As CancellationToken) As JObject
        Dim saved = JObject.Parse(Settings.Get(Of String)("LoginMsJson"))
        Return New JObject From {
            {"offline", New JArray(OfflineNames())},
            {"microsoft", New JArray(saved.Properties().Select(Function(p) p.Name))},
            {"current_type", If(Settings.Get(Of McLoginType)("LoginType") = McLoginType.Ms, "microsoft", "offline")}
        }
    End Function

    Private Function ChangeAccount(owner As FormMain, args As JObject, token As CancellationToken) As JObject
        Dim action = Text(args, "action")
        Dim name = Text(args, "name")
        Dim accountType = If(action = "create_offline", "offline", Text(args, "type"))
        If (action <> "select" AndAlso action <> "create_offline") OrElse (accountType <> "offline" AndAlso accountType <> "microsoft") OrElse name = "" Then
            Throw New InvalidOperationException("Specify an account type and exact name.")
        End If
        If Not Confirm(owner, "Account / 账号", action & " " & name & " (" & accountType & ")") Then Return Reply("Account operation declined.")
        token.ThrowIfCancellationRequested()
        Dim mode = owner.Dispatcher.Invoke(Function() If(McInstanceSelected Is Nothing, 0, Settings.Get(Of Integer)("VersionServerLogin", McInstanceSelected)))
        If (accountType = "offline" AndAlso mode <> 0 AndAlso mode <> 2) OrElse
           (accountType = "microsoft" AndAlso mode <> 0 AndAlso mode <> 1) Then
            Throw New InvalidOperationException("The current PCL instance restricts this account type.")
        End If
        If accountType = "offline" Then
            Return owner.Dispatcher.Invoke(
                Function()
                    Dim names = OfflineNames()
                    If action = "create_offline" AndAlso Not Regex.IsMatch(name, "^[A-Za-z0-9_]{3,16}$") Then
                        Throw New InvalidOperationException("Use 3–16 ASCII letters, digits or underscores for the offline name.")
                    End If
                    If action = "select" AndAlso Not names.Contains(name, StringComparer.Ordinal) Then
                        Throw New InvalidOperationException("Offline account not found.")
                    End If
                    Settings.Set("LoginLegacyName", String.Join("¨", {name}.Concat(names.Where(Function(n) n <> name))))
                    FrmLaunchLeft.RadioLoginType0.SetChecked(True, False, False)
                    FrmLaunchLeft.RefreshPage(False, False)
                    Return Reply("PCL selected offline account " & name & ".", True)
                End Function)
        End If
        Dim saved = JObject.Parse(Settings.Get(Of String)("LoginMsJson"))
        Dim refresh = saved.Value(Of String)(name)
        If String.IsNullOrEmpty(refresh) Then Throw New InvalidOperationException("Sign into that Microsoft account in PCL first.")
        RequireMicrosoftClientId()
        If McLoginMsLoader.State = LoadState.Loading Then Throw New InvalidOperationException("Wait for the current Microsoft sign-in to finish.")
        McLoginMsLoader.Start(New McLoginMs With {.UserName = name, .OAuthRefreshToken = refresh}, IsForceRestart:=True)
        Try
            WaitLoader(McLoginMsLoader, token)
        Catch ex As Exception When Not TypeOf ex Is OperationCanceledException
            Throw New InvalidOperationException("PCL could not sign in to the saved Microsoft account.")
        End Try
        owner.Dispatcher.Invoke(Sub()
                                    FrmLaunchLeft.RadioLoginType5.SetChecked(True, False, False)
                                    FrmLaunchLeft.RefreshPage(False, False)
                                End Sub)
        Return Reply("PCL selected Microsoft account " & name & ".", True)
    End Function

    Private Function ApplySkin(owner As FormMain, args As JObject, token As CancellationToken) As JObject
        Dim source = Text(args, "path")
        Dim slim = args.Value(Of Boolean)("slim")
        Dim type = Text(args, "type")
        Dim current = Settings.Get(Of McLoginType)("LoginType")
        If type = "" Then type = If(current = McLoginType.Ms, "microsoft", "offline")
        If type = "offline" AndAlso current = McLoginType.Legacy Then
            Return owner.Dispatcher.Invoke(
                Function()
                    Dim destination = Paths.AppDataThenName & "CustomSkin.png"
                    Dim temp = destination & "." & Guid.NewGuid().ToString("N") & ".tmp"
                    Try
                        File.Copy(source, temp)
                        If File.Exists(destination) Then
                            File.Replace(temp, destination, Nothing)
                        Else
                            File.Move(temp, destination)
                        End If
                    Finally
                        If File.Exists(temp) Then File.Delete(temp)
                    End Try
                    Settings.Set("LaunchSkinSlim", slim)
                    Settings.Set("LaunchSkinType", 4)
                    PageLaunchLeft.SkinLegacy.Start(IsForceRestart:=True)
                    Return Reply("PCL updated the shared offline custom skin.", True)
                End Function)
        End If
        If type <> "microsoft" OrElse current <> McLoginType.Ms Then
            Throw New InvalidOperationException("Select the intended account in PCL before applying a skin.")
        End If
        Dim access = Settings.Get(Of String)("CacheMsV2Access")
        If String.IsNullOrEmpty(access) OrElse McLoginMsLoader.State = LoadState.Loading Then
            Throw New InvalidOperationException("Sign into the Microsoft account in PCL first.")
        End If
        token.ThrowIfCancellationRequested()
        Try
            Using upload As New MultipartFormDataContent From {
                {New StringContent(If(slim, "slim", "classic")), "variant"},
                {New ByteArrayContent(File.ReadAllBytes(source)), "file", "skin.png"}
            }
                Dim response As JObject = NetRequestByClientRetry("https://api.minecraftservices.com/minecraft/profile/skins", HttpMethod.Post,
                    Content:=upload, Headers:={{"Authorization", "Bearer " & access}, {"Accept", "application/json"}, {"User-Agent", "PCL-AI"}}).DeserializeJson()
                Dim skin = TryCast(response("skins"), JArray)?.FirstOrDefault(Function(s) s.Value(Of String)("state") = "ACTIVE")
                If skin Is Nothing Then Throw New InvalidOperationException("Minecraft did not return an active skin.")
                Dim url = skin.Value(Of String)("url")
                owner.Dispatcher.Invoke(Sub() MySkin.ReloadCache(url))
            End Using
        Catch ex As Exception
            Throw New InvalidOperationException("Minecraft could not confirm the skin upload. Try signing in to PCL again.")
        End Try
        Return Reply("Minecraft confirmed the new Microsoft account skin.", True)
    End Function
End Module
