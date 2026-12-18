Public Class PageLoginMs

    ''' <summary>
    ''' 刷新页面显示的所有信息。
    ''' </summary>
    Public Sub Reload(KeepInput As Boolean)
        Dim IndexBefore = ComboAccounts.SelectedIndex
        '刷新下拉框列表
        ComboAccounts.Items.Clear()
        ComboAccounts.Items.Add(New MyComboBoxItem With {.Content = GetLang("LangPageLoginMsAddAccount")})
        Try
            Dim MsJson As JObject = Settings.Get(Of String)("LoginMsJson").DeserializeJson()
            For Each Account In MsJson
                Dim Item As MyListItem = CType(FindResource("ComboBoxItemTemplateWithDelete"), DataTemplate).LoadContent()
                Item.Tag = Account.Value.ToString
                Item.Title = Account.Key
                CType(Item.Buttons(0), MyIconButton).Tag = Account.Key
                ComboAccounts.Items.Add(Item)
            Next
        Catch ex As Exception
            Logger.Error(ex, $"微软登录信息出错，登录信息已被重置（{Settings.Get(Of String)("LoginMsJson")}）", LogBehavior.Toast)
            Settings.Set("LoginMsJson", "{}")
        End Try
        '如果不保留输入，刷新列表后自动选择第一项
        ComboAccounts.SelectedIndex = If(KeepInput, Math.Max(0, IndexBefore), 0)
    End Sub
    Private Sub ComboAccounts_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboAccounts.SelectionChanged
        If AniControlEnabled <> 0 OrElse ComboAccounts.SelectedItem Is Nothing OrElse ComboAccounts.ContentPresenter Is Nothing Then Return
        If TypeOf ComboAccounts.SelectedItem Is MyListItem Then
            ComboAccounts.ContentPresenter.Content = CType(ComboAccounts.SelectedItem, MyListItem).Title
        ElseIf TypeOf ComboAccounts.SelectedItem Is MyComboBoxItem Then
            ComboAccounts.ContentPresenter.Content = CType(ComboAccounts.SelectedItem, MyComboBoxItem).Content
        End If
    End Sub

    ''' <summary>
    ''' 获取当前页面的登录信息。
    ''' </summary>
    Public Shared Function GetLoginData() As McLoginMs
        If FrmLoginMs Is Nothing Then Return New McLoginMs With {.OAuthRefreshToken = Settings.Get(Of String)("CacheMsV2OAuthRefresh"), .UserName = Settings.Get(Of String)("CacheMsV2Name")}
        Dim Result As McLoginMs = Nothing
        RunInUiWait(
        Sub()
            If FrmLoginMs.ComboAccounts.SelectedIndex = 0 Then
                Result = New McLoginMs
            Else
                Dim Item As MyListItem = FrmLoginMs.ComboAccounts.SelectedItem
                Result = New McLoginMs With {.OAuthRefreshToken = Item.Tag, .UserName = Item.Title}
            End If
        End Sub)
        Return Result
    End Function
    ''' <summary>
    ''' 当前页面的登录信息是否有效。
    ''' </summary>
    Public Shared Function IsVaild(LoginData As McLoginMs) As String
        If LoginData.OAuthRefreshToken = "" Then
            Return GetLang("LangPageLoginMsAddAccountBeforeStart")
        Else
            Return ""
        End If
    End Function
    Public Function IsVaild() As String
        Return IsVaild(GetLoginData())
    End Function

    Private Sub BtnMicrosoftLoginSettings_Click(sender As Object, e As EventArgs) Handles BtnMicrosoftLoginSettings.Click
        ConfigureMicrosoftLogin()
    End Sub

    Private Function ConfigureMicrosoftLogin() As Boolean
        Dim value = MyMsgBoxInput(GetLang("LangPageLoginMsClientSettings"), GetLang("LangPageLoginMsClientIdRequired"),
                                  NormalizeMicrosoftClientId(ConfiguredMicrosoftClientId()), HintText:="Application (client) ID")
        If value Is Nothing Then Return False
        Dim id = NormalizeMicrosoftClientId(value)
        If id = "" Then
            Hint(GetLang("LangPageLoginMsClientIdInvalid"), HintType.Red)
            Return False
        End If
        Settings.Set("LoginMsClientId", id)
        Return True
    End Function

    Private _loginInProgress As Boolean

    Private Sub BtnLogin_Click(sender As Object, e As EventArgs) Handles BtnLogin.Click
        If _loginInProgress Then
            McLoginMsLoader.Cancel()
            Return
        End If
        BeginLogin(False)
    End Sub

    Private Sub BtnDeviceCodeLogin_Click(sender As Object, e As EventArgs) Handles BtnDeviceCodeLogin.Click
        BeginLogin(True)
    End Sub

    Private Sub BeginLogin(useDeviceCode As Boolean)
        If _loginInProgress OrElse McLoginMsLoader.State = LoadState.Loading Then Return
        If NormalizeMicrosoftClientId(ConfiguredMicrosoftClientId()) = "" AndAlso Not ConfigureMicrosoftLogin() Then Return
        Dim input = If(useDeviceCode, New McLoginMs With {.UseDeviceCode = True}, GetLoginData())
        _loginInProgress = True
        ComboAccounts.IsEnabled = False
        BtnMicrosoftLoginSettings.IsEnabled = False
        BtnDeviceCodeLogin.IsEnabled = False
        BtnLogin.Text = GetLang("LangDialogBtnCancel")
        Try
            McLoginMsLoader.Start(input, IsForceRestart:=True)
        Catch ex As Exception
            ResetLoginControls()
            Logger.Error(ex, GetLang("LangPageLoginMsSignInFailed"), LogBehavior.Alert)
            Return
        End Try
        RunInNewThread(
        Sub()
            Try
                Do While McLoginMsLoader.State = LoadState.Loading
                    Thread.Sleep(50)
                Loop
                If McLoginMsLoader.State = LoadState.Finished Then
                    RunInUi(Sub() FrmLaunchLeft.RefreshPage(False, True))
                ElseIf McLoginMsLoader.State = LoadState.Canceled Then
                    Throw New OperationCanceledException
                ElseIf McLoginMsLoader.Error Is Nothing Then
                    Throw New Exception("未知错误！")
                Else
                    Throw New Exception(McLoginMsLoader.Error.Message, McLoginMsLoader.Error)
                End If
            Catch ex As Exception
                If ex.IsCanceled Then
                ElseIf ex.Message.StartsWithF("$") Then
                    Hint(ex.Message.TrimStart("$"), HintType.Red)
                Else
                    Logger.Error(ex, GetLang("LangPageLoginMsSignInFailed"), LogBehavior.Alert)
                End If
            Finally
                RunInUi(AddressOf ResetLoginControls)
            End Try
        End Sub, "Ms Login")
    End Sub

    Private Sub ResetLoginControls()
        _loginInProgress = False
        ComboAccounts.IsEnabled = True
        BtnMicrosoftLoginSettings.IsEnabled = True
        BtnDeviceCodeLogin.IsEnabled = True
        BtnLogin.Text = GetLang("LangPageLoginMsBrowserLogin")
    End Sub

End Class
