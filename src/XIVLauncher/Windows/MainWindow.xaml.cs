using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using XIVLauncher.Common.Game;
using XIVLauncher.Common.Korea;
using XIVLauncher.Common.Korea.Dalamud;
using XIVLauncher.Common.Korea.Patching;
using XIVLauncher.Common.Windows;

namespace XIVLauncher.Windows;

public partial class MainWindow : Window
{
    private readonly ActozAuthenticationClient authentication = new();
    private readonly HttpClient dalamudClient = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly CancellationTokenSource closing = new();
    private readonly AccountStore accounts;
    private StoredAccount? account;
    private readonly HttpClient gameUpdateClient = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly KrGameUpdater gameUpdater;
    private CancellationTokenSource? gameUpdateCancellation;
    private readonly LauncherSettingsStore settingsStore;
    private readonly DalamudPreparation dalamudPreparation;
    private LauncherSession? session;
    private bool challengeReady;
    private bool forceManualLogin;
    private bool requiresCaptcha;
    private string launcherId = "";
    private GameIntegrityCheck? integrityCheck;
    private string? integrityDirectory;
    private bool busy;
    private bool launching;
    private bool initialized;
    private bool startupHandled;
    private bool backupInProgress;
    private readonly bool suppressAutoLaunch;

    public MainWindow() : this(false) { }

    internal MainWindow(bool suppressAutoLaunch)
    {
        this.suppressAutoLaunch = suppressAutoLaunch;
        InitializeComponent();
        var assembly = typeof(MainWindow).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "?";
        LauncherVersion.Text = $"v{version.Split('+')[0]} · GPL-3.0";
        var data = Program.UserDataDirectory;
        accounts = new AccountStore(Path.Combine(data, "accounts.dat"));
        gameUpdater = new KrGameUpdater(gameUpdateClient);
        settingsStore = new LauncherSettingsStore(Path.Combine(data, "settings.json"));
        dalamudPreparation = new(dalamudClient, data);
        ReloadSettings();
        initialized = true;
        UpdateControls();
    }

    private void ReloadSettings()
    {
        if (initialized) ResetIntegrityResult("설정을 불러왔습니다. 무결성 검사를 다시 실행해 주세요.");
        authentication.ResetAuthentication();
        var previous = initialized;
        initialized = false;
        try
        {
            var settings = settingsStore.Load();
            launcherId = Guid.TryParseExact(settings.LauncherId, "D", out _) ? settings.LauncherId : Guid.NewGuid().ToString("D").ToUpperInvariant();
            forceManualLogin = false;
            GameDirectory.Text = settings.GameDirectory;
            LoginProviderPicker.SelectedValue = Enum.IsDefined(settings.Provider) ? settings.Provider : LoginProvider.Actoz;
            UserName.Text = settings.UserName;
            SaveSession.IsChecked = settings.SaveSession;
            RunAsAdministrator.IsChecked = settings.RunAsAdministrator;
            AutoLaunch.IsChecked = settings.AutoLaunch;
            UnlockDownloadBandwidth.IsChecked = settings.UnlockDownloadBandwidth;
            gameUpdater.UnlockDownloadBandwidth = settings.UnlockDownloadBandwidth;
            var options = settings.Dalamud ?? new();
            UseDalamud.IsChecked = options.Enabled;
            DalamudLoadMethodPicker.SelectedValue = Enum.IsDefined(options.LoadMethod) ? options.LoadMethod : DalamudLoadMethod.DllInject;
            UseLocalDalamud.IsChecked = options.UseLocalBuild;
            LocalDalamudDirectory.Text = options.LocalBuildDirectory;
            LocalDalamudGameVersion.Text = options.LocalBuildGameVersion;
            DalamudNoPlugins.IsChecked = options.NoPlugins;
            DalamudIgnoreGameVersion.IsChecked = options.IgnoreGameVersion;
            DalamudDelay.Text = options.InjectionDelayMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
            account = null;
            session = null;
            AccountStorageWarning.Text = "";
            try
            {
                ReloadAccounts(settings.UserName, settings.Provider);
                account = AccountPicker.SelectedItem as StoredAccount;
                if (account is not null) UserName.Text = account.UserName;
            }
            catch (LauncherException error) { AccountStorageWarning.Text = error.Message + " 이번 실행에서는 로그인 정보를 저장하지 않고 사용할 수 있습니다."; }
            session = account?.AutomaticLogin is null ? account?.RestoreSession() : null;
        }
        finally { initialized = previous; }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (startupHandled) return;
        startupHandled = true;
        var skipAutoLaunch = suppressAutoLaunch || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        await RunBusyAsync(async () =>
        {
            _ = GetGameDirectory();
            await RestoreSelectedAccountAsync(checkPage: true);
            if (AutoLaunch.IsChecked != true) return;
            if (skipAutoLaunch)
            {
                Status.Text = "자동 실행을 건너뛰었습니다. 준비되면 로그인 또는 게임 실행 버튼을 눌러 주세요.";
                return;
            }
            if (session is null)
                throw new LauncherException("저장된 로그인 세션이 없어 자동 실행할 수 없습니다. 먼저 로그인한 뒤 게임 실행 버튼을 눌러 주세요.");
            await StartGameAsync();
        });
    }

    private bool CanAutomaticLogin => !forceManualLogin && SelectedProvider == LoginProvider.Actoz && account?.AutomaticLogin is not null;

    private async Task RestoreSelectedAccountAsync(bool checkPage = false)
    {
        authentication.ResetAuthentication();
        session = null;
        if (CanAutomaticLogin)
        {
            await LoginAutomaticallyAsync(checkPage);
            return;
        }
        if (!forceManualLogin) session = account?.RestoreSession();
        if (session is null) await PrepareLoginAsync();
        else Status.Text = "저장된 세션을 불러왔습니다. 게임 실행 버튼을 눌러 주세요.";
    }

    private async Task LoginAutomaticallyAsync(bool checkPage)
    {
        var saved = account ?? throw new LauncherException("저장된 계정을 선택해 주세요.");
        var credentials = saved.AutomaticLogin ?? throw new LauncherException("자동 로그인을 먼저 등록해 주세요.");
        Status.Text = "저장된 기기 정보로 자동 로그인하는 중입니다…";
        try
        {
            session = await authentication.LoginAutomaticallyAsync(saved.UserName, credentials, closing.Token, checkPage);
            RememberAccount();
            Status.Text = session.IsPatchOnly ? "자동 로그인했습니다. 사전 패치와 접속 상태 새로고침을 사용할 수 있습니다." : "자동 로그인했습니다. 게임 실행 버튼을 눌러 주세요.";
        }
        catch (LauncherException error) when (ActozAuthenticationClient.IsInvalidAutomaticLogin(error.Code))
        {
            account = new StoredAccount { UserName = saved.UserName, Provider = saved.Provider };
            session = null;
            forceManualLogin = true;
            PersistAccount();
            await PrepareLoginAsync();
            throw;
        }
    }

    private void UpdateControls()
    {
        var patchOnly = session?.IsPatchOnly == true;
        LoginPanel.Visibility = session is not null || CanAutomaticLogin ? Visibility.Collapsed : Visibility.Visible;
        ActozLoginPanel.Visibility = SelectedProvider == LoginProvider.Actoz ? Visibility.Visible : Visibility.Collapsed;
        NaverLoginHint.Visibility = SelectedProvider == LoginProvider.Naver ? Visibility.Visible : Visibility.Collapsed;
        LoginProviderPicker.IsEnabled = !busy;
        SessionSummary.Text = patchOnly ? $"{session!.UserName} · 사전 패치 로그인" : account is null ? "로그인되어 있지 않습니다." : $"{account.DisplayName} · {(session is null ? "로그인 필요" : "실행 준비됨")}";
        var patchHint = authentication.CanRefreshSession
            ? "현재는 사전 패치만 가능합니다. 점검이 끝나면 접속 상태를 새로고침해 주세요."
            : "현재 로그인 인증 정보가 없습니다. 새로 로그인해 주세요.";
        SessionDate.Text = patchOnly ? patchHint : session is null ? "로그인하면 게임을 실행할 수 있습니다." : $"세션 발급: {session.IssuedAtUtc.ToOffset(TimeSpan.FromHours(9)):yyyy-MM-dd HH:mm} (KST)";
        LaunchButton.Content = patchOnly ? "게임 설치 / 업데이트" : session is not null ? "게임 실행" : CanAutomaticLogin ? "자동 로그인" : SelectedProvider == LoginProvider.Naver ? "네이버 로그인" : challengeReady ? "로그인" : "로그인 화면 불러오기";
        AccountPicker.IsEnabled = !busy;
        AddAccountButton.IsEnabled = !busy;
        CheckGameUpdateButton.IsEnabled = !busy;
        InstallGameButton.IsEnabled = !busy;
        CheckIntegrityButton.IsEnabled = !busy;
        RepairIntegrityButton.IsEnabled = !busy && integrityCheck?.NeedsRepair == true;
        var hasAutomaticLogin = account?.AutomaticLogin is not null;
        var showAutomaticLogin = SelectedProvider == LoginProvider.Actoz && (!forceManualLogin || session is not null);
        var canManageAutomaticLogin = session is not null && (hasAutomaticLogin || authentication.CanRegisterAutomaticLogin);
        AutomaticLoginActions.Visibility = showAutomaticLogin ? Visibility.Visible : Visibility.Collapsed;
        AutomaticLoginButton.Visibility = AutomaticLoginActions.Visibility;
        AutomaticLoginHint.Visibility = AutomaticLoginActions.Visibility;
        AutomaticLoginButton.Content = hasAutomaticLogin ? "자동 로그인 등록 해제" : "U-OTP 자동 로그인 등록";
        AutomaticLoginButton.IsEnabled = !busy && canManageAutomaticLogin;
        RenewAutomaticLoginButton.Visibility = showAutomaticLogin && hasAutomaticLogin ? Visibility.Visible : Visibility.Collapsed;
        RenewAutomaticLoginButton.IsEnabled = !busy && session is not null && hasAutomaticLogin;
        AutomaticLoginHint.Text = hasAutomaticLogin
            ? $"자동 로그인 환경: {account!.AutomaticLogin!.EnvironmentName} · 유효기간 갱신에는 새 U-OTP 인증번호가 필요합니다."
            : session is not null && !forceManualLogin
                ? "저장된 게임 세션만 불러온 상태입니다. ‘새로 로그인’에서 U-OTP 인증을 마치면 자동 로그인을 등록할 수 있습니다."
                : "U-OTP를 사용하는 액토즈 계정으로 로그인하면 이 PC를 자동 로그인 환경으로 등록할 수 있습니다.";
        UnlockDownloadBandwidth.IsEnabled = !busy;
        CancelGameUpdateButton.IsEnabled = gameUpdateCancellation is not null;
        LaunchButton.IsEnabled = !busy;
        BrowseButton.IsEnabled = !busy;
        NewLoginButton.IsEnabled = !busy;
        RefreshSessionButton.Visibility = patchOnly && authentication.CanRefreshSession ? Visibility.Visible : Visibility.Collapsed;
        RefreshSessionButton.IsEnabled = !busy && patchOnly && authentication.CanRefreshSession;
        DeleteSessionButton.IsEnabled = !busy && account is not null;
        RefreshCaptchaButton.IsEnabled = !busy;
        GameDirectory.IsEnabled = !busy;
        LoginPanel.IsEnabled = !busy;
        SaveSession.IsEnabled = !busy;
        AutoLaunch.IsEnabled = !busy;
        CreateBackupButton.IsEnabled = !busy;
        RestoreBackupButton.IsEnabled = !busy;
        BackupIncludeGameSettings.IsEnabled = !busy;
        RunAsAdministrator.IsEnabled = !busy;
        InjectDalamudButton.IsEnabled = !busy;
        UseDalamud.IsEnabled = !busy;
        DalamudSettingsPanel.IsEnabled = !busy && UseDalamud.IsChecked == true;
        LocalDalamudPanel.Visibility = UseLocalDalamud.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CheckDalamudButton.IsEnabled = UseLocalDalamud.IsChecked != true;
        ReinstallDalamudButton.IsEnabled = UseLocalDalamud.IsChecked != true;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        ErrorMessage.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
        Status.Text = "";
    }

    private void ClearError()
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
        ErrorMessage.Text = "";
    }

    private void DismissError_Click(object sender, RoutedEventArgs e) => ClearError();

    private async Task RunBusyAsync(Func<Task> operation)
    {
        if (busy) return;
        ClearError();
        busy = true;
        UpdateControls();
        try { await operation(); }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (OperationCanceledException) { ShowError("서버 응답 시간이 초과되었습니다. 다시 시도해 주세요."); }
        catch (LauncherException error) { ShowError(error.Message); }
        catch (BackupFileException error) { ShowError("백업 파일을 처리하지 못했습니다. 파일 형식과 폴더 권한을 확인해 주세요.\n대상: " + error.FilePath); }
        catch (HttpRequestException) { ShowError("서버에 연결하지 못했습니다. 인터넷 연결과 서버 점검 상태를 확인해 주세요."); }
        catch (InvalidDataException error) { ShowError("업데이트 파일을 확인하지 못했습니다. " + error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            ShowError("설정 또는 파일을 읽거나 저장하지 못했습니다. 해당 폴더의 권한을 확인해 주세요.");
        }
        catch (Exception) { ShowError("작업을 완료하지 못했습니다. 설정과 게임 설치 경로를 확인해 주세요."); }
        finally { busy = false; UpdateControls(); }
    }

    private LoginProvider SelectedProvider => LoginProviderPicker.SelectedValue is LoginProvider provider ? provider : LoginProvider.Actoz;

    private Task PrepareLoginAsync()
    {
        authentication.ResetAuthentication();
        if (SelectedProvider == LoginProvider.Actoz) return LoadCaptchaAsync();
        challengeReady = false;
        CaptchaImage.Source = null;
        CaptchaCode.Clear();
        Password.Clear();
        Status.Text = "네이버 로그인 버튼을 눌러 계정을 인증해 주세요.";
        return Task.CompletedTask;
    }

    private async void LoginProvider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || busy) return;
        account = null;
        session = null;
        forceManualLogin = true;
        initialized = false;
        AccountPicker.SelectedItem = null;
        initialized = true;
        UserName.Clear();
        Password.Clear();
        await RunBusyAsync(async () => { await PrepareLoginAsync(); SaveSettings(); });
    }

    private Task<string?> RequestOtpAsync(string? error, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prompt = new OtpWindow(error) { Owner = this };
        using var canceled = cancellationToken.Register(() => Dispatcher.BeginInvoke(() => prompt.Close()));
        return Task.FromResult(prompt.ShowDialog() == true ? prompt.Code : null);
    }

    private async Task LoadCaptchaAsync(bool requireCaptcha = false)
    {
        requiresCaptcha = requireCaptcha;
        CaptchaPanel.Visibility = requireCaptcha ? Visibility.Visible : Visibility.Collapsed;
        challengeReady = false;
        CaptchaImage.Source = null;
        CaptchaCode.Clear();
        Status.Text = "로그인 화면을 불러오는 중입니다…";
        var challenge = await authentication.PrepareAsync(closing.Token, requireCaptcha);
        if (challenge.CaptchaImage is null)
        {
            challengeReady = true;
            Status.Text = "액토즈 계정 정보를 입력해 주세요. U-OTP는 필요한 계정에서 추가로 입력합니다.";
            return;
        }
        using var stream = new MemoryStream(challenge.CaptchaImage);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        CaptchaImage.Source = image;
        challengeReady = true;
        Status.Text = "액토즈 계정 정보와 자동 입력 방지 문자를 입력해 주세요.";
    }

    private async void RefreshCaptcha_Click(object sender, RoutedEventArgs e) => await RunBusyAsync(() => LoadCaptchaAsync(requireCaptcha: true));

    private void ReloadAccounts(string? selectedUser = null, LoginProvider? provider = null)
    {
        var previous = initialized;
        initialized = false;
        try
        {
            var saved = accounts.LoadAll().OrderBy(x => x.UserName, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Provider).ToList();
            AccountPicker.ItemsSource = saved;
            AccountPicker.SelectedItem = saved.FirstOrDefault(x => x.Provider == (provider ?? SelectedProvider) && string.Equals(x.UserName, selectedUser, StringComparison.OrdinalIgnoreCase));
        }
        finally { initialized = previous; }
    }

    private async void AccountSelection_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!initialized || busy || AccountPicker.SelectedItem is not StoredAccount selected) return;
        authentication.ResetAuthentication();
        account = selected;
        session = null;
        forceManualLogin = false;
        UserName.Text = account.UserName;
        Password.Clear();
        initialized = false;
        LoginProviderPicker.SelectedValue = selected.Provider;
        SaveSession.IsChecked = true;
        initialized = true;
        await RunBusyAsync(async () =>
        {
            await RestoreSelectedAccountAsync();
            SaveSettings();
        });
    }

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        account = null;
        session = null;
        forceManualLogin = true;
        initialized = false;
        AccountPicker.SelectedItem = null;
        initialized = true;
        UserName.Clear();
        Password.Clear();
        await RunBusyAsync(PrepareLoginAsync);
        UserName.Focus();
    }

    private async void NewLogin_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (account is not null)
        {
            account = new StoredAccount { UserName = account.UserName, Provider = account.Provider, AutomaticLogin = account.AutomaticLogin };
            PersistAccount();
        }
        session = null;
        forceManualLogin = true;
        Password.Clear();
        await RunBusyAsync(PrepareLoginAsync);
        UserName.Focus();
    }

    private async void RefreshSession_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            if (session?.IsPatchOnly != true || !authentication.CanRefreshSession) return;
            Status.Text = "게임 접속 가능 여부를 확인하는 중입니다…";
            try { session = await authentication.RefreshSessionAsync(closing.Token); }
            catch (LauncherException error)
            {
                session = null;
                authentication.ResetAuthentication();
                challengeReady = false;
                if (account is not null)
                {
                    account = new StoredAccount
                    {
                        UserName = account.UserName, Provider = account.Provider,
                        AutomaticLogin = ActozAuthenticationClient.IsInvalidAutomaticLogin(error.Code) ? null : account.AutomaticLogin,
                    };
                    PersistAccount();
                }
                throw;
            }
            if (session.IsPatchOnly)
            {
                Status.Text = "아직 서버 점검 중입니다. 잠시 후 접속 상태를 다시 새로고침해 주세요.";
                return;
            }
            RememberAccount();
            SaveSettings();
            Status.Text = "게임에 접속할 준비가 되었습니다. 게임 실행 버튼을 눌러 주세요.";
        });
    }

    private async void DeleteSession_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            if (account is not null) accounts.Delete(account.UserName, account.Provider);
            account = null;
            session = null;
            ReloadAccounts();
            Password.Clear();
            await PrepareLoginAsync();
            SaveSettings();
            Status.Text = "선택한 계정의 저장된 로그인 정보를 삭제했습니다.";
        });
    }

    private void PersistAccount()
    {
        if (account is null) return;
        try
        {
            if (SaveSession.IsChecked == true) accounts.Save(account);
            else accounts.Delete(account.UserName, account.Provider);
            ReloadAccounts(account.UserName, account.Provider);
            AccountStorageWarning.Text = "";
        }
        catch (Exception error) when (error is LauncherException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            AccountStorageWarning.Text = "로그인 정보를 저장하지 못했습니다. 이번 실행에서는 저장 없이 사용합니다. 기존 계정 파일은 유지합니다.";
        }
    }

    private void RememberAccount()
    {
        if (session is null || session.IsPatchOnly) return;
        var automatic = account?.Provider == session.Provider && string.Equals(account.UserName, session.UserName, StringComparison.OrdinalIgnoreCase)
            ? account.AutomaticLogin : null;
        account = StoredAccount.FromSession(session, automatic);
        PersistAccount();
    }

    private string GetGameDirectory()
    {
        if (string.IsNullOrWhiteSpace(GameDirectory.Text))
        {
            MainTabs.SelectedItem = GameUpdateTab;
            throw new LauncherException("게임 설치 경로가 설정되지 않았습니다. 게임 설치 / 업데이트 탭에서 경로를 지정해 주세요.");
        }
        return GameLaunchPlan.GetInstallationDirectory(GameDirectory.Text);
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var picker = new OpenFolderDialog { Title = "파이널판타지 XIV 한국 서버 설치 폴더 선택" };
        if (picker.ShowDialog(this) != true) return;
        GameDirectory.Text = picker.FolderName;
        await SaveGameDirectoryAsync();
    }

    private async void GameDirectory_LostFocus(object sender, RoutedEventArgs e)
        => await SaveGameDirectoryAsync();

    private async Task SaveGameDirectoryAsync()
    {
        if (!initialized || busy || closing.IsCancellationRequested) return;
        await RunBusyAsync(async () =>
        {
            var directory = GetGameDirectory();
            if (integrityCheck is not null && !string.Equals(integrityDirectory, directory, StringComparison.OrdinalIgnoreCase))
            {
                ResetIntegrityResult("설치 경로가 바뀌었습니다. 무결성 검사를 다시 실행해 주세요.");
            }
            SaveSettings();
            if (session is null && !CanAutomaticLogin && (SelectedProvider == LoginProvider.Naver || !challengeReady)) await PrepareLoginAsync();
            else Status.Text = "게임 설치 경로를 저장했습니다.";
        });
    }

    private void BrowseDalamud_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "KR Dalamud 빌드 출력 폴더 선택" };
        if (picker.ShowDialog(this) != true) return;
        LocalDalamudDirectory.Text = picker.FolderName;
        LocalDalamudGameVersion.Clear();
        try
        {
            var metadata = Path.Combine(picker.FolderName, "version.json");
            if (File.Exists(metadata))
                LocalDalamudGameVersion.Text = JsonSerializer.Deserialize<DalamudVersionInfo>(File.ReadAllBytes(metadata),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.SupportedGameVer ?? "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            ShowError("빌드의 version.json을 읽지 못했습니다. 대상 게임 버전을 직접 입력해 주세요.");
        }
    }

    private void UseCurrentGameVersion_Click(object sender, RoutedEventArgs e)
    {
        try { LocalDalamudGameVersion.Text = ReadGameVersion(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or LauncherException or ArgumentException)
        { ShowError("설치된 게임 버전을 읽지 못했습니다. 게임 경로를 확인해 주세요."); }
    }

    private string ReadGameVersion()
    {
        return File.ReadAllText(Path.Combine(GetGameDirectory(), "game", "ffxivgame.ver")).Trim();
    }

    private DalamudOptions GetDalamudOptions(bool validate = false, bool manualInjection = false)
    {
        var validDelay = int.TryParse(DalamudDelay.Text, out var delay) && delay is >= 0 and <= 60000;
        if (validate && (UseDalamud.IsChecked == true || manualInjection) && !validDelay)
            throw new LauncherException("Dalamud 초기화 지연은 0~60000ms로 입력해 주세요.");
        var options = new DalamudOptions
        {
            Enabled = UseDalamud.IsChecked == true,
            LoadMethod = DalamudLoadMethodPicker.SelectedValue is DalamudLoadMethod method ? method : DalamudLoadMethod.DllInject,
            UseLocalBuild = UseLocalDalamud.IsChecked == true,
            LocalBuildDirectory = LocalDalamudDirectory.Text.Trim(),
            LocalBuildGameVersion = LocalDalamudGameVersion.Text.Trim(),
            NoPlugins = DalamudNoPlugins.IsChecked == true,
            IgnoreGameVersion = DalamudIgnoreGameVersion.IsChecked == true,
            InjectionDelayMs = validDelay ? delay : 0,
        };
        if (validate && (options.Enabled || manualInjection) && options.UseLocalBuild &&
            (string.IsNullOrWhiteSpace(options.LocalBuildDirectory) ||
             (string.IsNullOrWhiteSpace(options.LocalBuildGameVersion) && !File.Exists(Path.Combine(options.LocalBuildDirectory, "version.json")))))
            throw new LauncherException("Dalamud 로컬 빌드 폴더와 대상 게임 버전을 지정해 주세요.");
        return options;
    }

    private async void CheckDalamud_Click(object sender, RoutedEventArgs e) => await UpdateDalamudAsync(false);

    private async void ReinstallDalamud_Click(object sender, RoutedEventArgs e) => await UpdateDalamudAsync(true);

    private async Task UpdateDalamudAsync(bool forceRedownload)
    {
        await RunBusyAsync(async () =>
        {
            var options = GetDalamudOptions();
            if (options.UseLocalBuild)
                throw new LauncherException("직접 빌드 사용을 끈 뒤 배포 업데이트를 진행해 주세요.");
            var prepared = await dalamudPreparation.PrepareAsync(options, ReadGameVersion(),
                new Progress<string>(message => Status.Text = message), closing.Token, forceRedownload);
            var version = Path.GetFileName(prepared.BinaryDirectory);
            Status.Text = forceRedownload ? $"KR Dalamud {version}을 다시 설치했습니다."
                : $"KR Dalamud {version}: 최신 배포 확인과 파일 준비를 마쳤습니다.";
        });
    }

    private async void RenewAutomaticLogin_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            var credentials = account?.AutomaticLogin;
            if (credentials is null) throw new LauncherException("자동 로그인을 먼저 등록해 주세요.");
            var prompt = new OtpWindow(null, "이 PC의 자동 로그인 유효기간을 오늘부터 90일로 갱신합니다. 새 U-OTP 인증번호 7자리를 입력해 주세요.")
            { Owner = this, Title = "자동 로그인 유효기간 갱신" };
            string? otp;
            using (closing.Token.Register(() => Dispatcher.BeginInvoke(() => prompt.Close())))
            {
                if (prompt.ShowDialog() != true) return;
                otp = prompt.Code;
            }
            if (otp is null) return;
            await authentication.RenewAutomaticLoginAsync(credentials, otp, closing.Token);
            Status.Text = "이 PC의 자동 로그인 유효기간을 갱신했습니다.";
        });
    }

    private async void AutomaticLogin_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            if (account?.AutomaticLogin is AutoLoginCredentials registered)
            {
                await authentication.UnregisterAutomaticLoginAsync(registered, closing.Token);
                account = new StoredAccount { UserName = account.UserName, Provider = account.Provider };
                session = null;
                forceManualLogin = true;
                PersistAccount();
                await PrepareLoginAsync();
                Status.Text = "이 PC의 자동 로그인 등록을 해제했습니다.";
            }
            else
            {
                if (session is null || !authentication.CanRegisterAutomaticLogin)
                    throw new LauncherException("U-OTP를 사용하는 액토즈 계정으로 먼저 로그인해 주세요.");
                var dialog = new AutoLoginWindow { Owner = this };
                if (dialog.ShowDialog() != true) return;
                var credentials = await authentication.RegisterAutomaticLoginAsync(launcherId, AutoLoginDevice.CreateId(), dialog.EnvironmentName, dialog.Code, closing.Token);
                account = new StoredAccount { UserName = session.UserName, Provider = session.Provider, Token = session.Token, IssuedAtUtc = session.IssuedAtUtc, AutomaticLogin = credentials };
                SaveSession.IsChecked = true;
                PersistAccount();
                Status.Text = string.IsNullOrEmpty(AccountStorageWarning.Text)
                    ? "자동 로그인 환경을 등록했습니다. 다음 실행부터 비밀번호와 U-OTP 입력 없이 로그인합니다."
                    : "환경 등록은 완료했지만 자동 로그인 정보를 저장하지 못했습니다. 위 안내를 확인해 주세요.";
            }
            SaveSettings();
        });
    }

    private async void InjectDalamud_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            var options = GetDalamudOptions(validate: true, manualInjection: true);
            var expectedPath = Path.Combine(GetGameDirectory(), "game", "ffxiv_dx11.exe");
            var running = Process.GetProcessesByName("ffxiv_dx11");
            try
            {
                var candidates = new List<InjectionTarget>();
                var accessDenied = false;
                foreach (var process in running)
                {
                    try
                    {
                        if (!process.HasExited && string.Equals(process.MainModule?.FileName, expectedPath, StringComparison.OrdinalIgnoreCase))
                            candidates.Add(new InjectionTarget(process, process.StartTime, process.MainWindowTitle));
                    }
                    catch (Win32Exception) { accessDenied = true; }
                    catch (InvalidOperationException) { }
                }
                if (candidates.Count == 0)
                    throw new LauncherException(accessDenied
                        ? "게임 프로세스에 접근하지 못했습니다. 게임이 관리자 권한으로 실행 중이라면 런처도 관리자 권한으로 실행해 주세요."
                        : "지정한 설치 경로에서 실행 중인 게임을 찾지 못했습니다. 게임을 먼저 실행하거나 게임 설치 경로를 확인해 주세요.");
                var selected = SelectInjectionTarget(candidates);
                if (selected is null) { Status.Text = "Dalamud 수동 연결을 취소했습니다."; return; }
                selected.EnsureStillRunning();
                var target = selected.Process;
                var gamePath = KrDalamudGameRunner.GetInjectionTargetPath(target);
                var gameVersion = (await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(gamePath)!, "ffxivgame.ver"), closing.Token)).Trim();
                SaveSettings();
                Status.Text = "실행 중인 게임에 연결할 Dalamud를 준비하는 중입니다…";
                var prepared = await dalamudPreparation.PrepareAsync(options, gameVersion,
                    new Progress<string>(message => Status.Text = message), closing.Token);
                selected.EnsureStillRunning();
                Status.Text = $"PID {target.Id}에 Dalamud를 연결하는 중입니다…";
                launching = true;
                try { await new KrDalamudGameRunner().InjectAsync(target, prepared, options, closing.Token); }
                finally { launching = false; }
                Status.Text = $"PID {target.Id}에 KR Dalamud를 연결했습니다.";
            }
            finally { foreach (var process in running) process.Dispose(); }
        });
    }

    private sealed record InjectionTarget(Process Process, DateTime StartedAt, string WindowTitle)
    {
        public string Label => $"PID {Process.Id} · {StartedAt:HH:mm:ss} · {(string.IsNullOrWhiteSpace(WindowTitle) ? "파이널판타지 XIV" : WindowTitle)}";

        public void EnsureStillRunning()
        {
            Process.Refresh();
            if (Process.HasExited || Process.StartTime != StartedAt)
                throw new LauncherException("선택한 게임이 종료되었거나 다시 실행되었습니다. 수동 연결을 다시 눌러 주세요.");
        }
    }

    private InjectionTarget? SelectInjectionTarget(IReadOnlyList<InjectionTarget> games)
    {
        var targets = games.OrderBy(game => game.Process.Id).ToArray();
        var dialog = new Window
        {
            Owner = this, Title = "Dalamud를 연결할 게임 선택", Width = 440,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground, FontFamily = FontFamily, FontSize = FontSize
        };
        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock { Text = "PID와 실행 시각을 확인하고 연결할 게임을 선택해 주세요.", Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap });
        var picker = new ListBox
        {
            ItemsSource = targets.Select(game => game.Label).ToArray(),
            SelectedIndex = targets.Length == 1 ? 0 : -1,
            MaxHeight = 240, Margin = new Thickness(0, 0, 0, 16)
        };
        System.Windows.Automation.AutomationProperties.SetName(picker, "연결할 게임 프로세스");
        content.Children.Add(picker);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var connect = new Button { Content = "연결", IsDefault = true, IsEnabled = picker.SelectedIndex >= 0, Margin = new Thickness(0, 0, 8, 0) };
        picker.SelectionChanged += (_, _) => connect.IsEnabled = picker.SelectedIndex >= 0;
        connect.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(connect);
        buttons.Children.Add(new Button { Content = "취소", IsCancel = true });
        content.Children.Add(buttons);
        dialog.Content = content;
        dialog.Loaded += (_, _) => picker.Focus();
        return dialog.ShowDialog() == true && picker.SelectedIndex >= 0 ? targets[picker.SelectedIndex] : null;
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            if (session is null)
            {
                _ = GetGameDirectory();
                if (SelectedProvider == LoginProvider.Actoz && !CanAutomaticLogin && !challengeReady)
                {
                    await LoadCaptchaAsync(requiresCaptcha);
                    if (requiresCaptcha) return;
                }
                try
                {
                    if (CanAutomaticLogin)
                    {
                        await LoginAutomaticallyAsync(checkPage: false);
                    }
                    else if (SelectedProvider == LoginProvider.Naver)
                    {
                        var login = new NaverLoginWindow { Owner = this };
                        if (login.ShowDialog() != true)
                        {
                            if (login.ErrorMessage is not null) throw new LauncherException(login.ErrorMessage);
                            Status.Text = "네이버 로그인을 취소했습니다.";
                            return;
                        }
                        Status.Text = "네이버 계정의 게임 세션을 발급받는 중입니다…";
                        session = await authentication.LoginNaverAsync(login.Identity!, closing.Token, RequestOtpAsync, login.Cookies);
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(UserName.Text) || Password.Password.Length == 0)
                            throw new LauncherException("아이디와 비밀번호를 입력해 주세요.");
                        if (requiresCaptcha && CaptchaCode.Text.Trim().Length != 5)
                            throw new LauncherException("자동 입력 방지 문자 5자리를 입력해 주세요.", "CAPTCHA");
                        Status.Text = "로그인하고 게임 세션을 발급받는 중입니다…";
                        challengeReady = false;
                        var login = authentication.LoginAsync(UserName.Text, Password.Password, CaptchaCode.Text, closing.Token, RequestOtpAsync);
                        Password.Clear();
                        session = await login;
                    }
                }
                catch (LauncherException error) when (error.Code == "CANCELED")
                {
                    await PrepareLoginAsync();
                    Status.Text = "OTP 인증을 취소했습니다. 다시 로그인할 수 있습니다.";
                    return;
                }
                catch (LauncherException error) when (SelectedProvider == LoginProvider.Actoz && !CanAutomaticLogin && !ActozAuthenticationClient.IsInvalidAutomaticLogin(error.Code))
                {
                    await LoadCaptchaAsync(requireCaptcha: requiresCaptcha || error.Code is "-106" or "P" or "T" or "E" or "C" or "-102" or "-107");
                    throw;
                }
                finally { Password.Clear(); }
                var authenticated = session ?? throw new LauncherException("로그인 상태를 확인하지 못했습니다. 다시 로그인해 주세요.");
                RememberAccount();
                SaveSettings();
                if (authenticated.IsPatchOnly)
                {
                    var check = await gameUpdater.CheckAsync(GetGameDirectory(), cancellationToken: closing.Token);
                    ShowGameUpdate(check);
                    if (check.NeedsUpdate) MainTabs.SelectedItem = GameUpdateTab;
                    Status.Text = check.NeedsUpdate
                        ? "로그인했습니다. 사전 패치를 진행할 수 있습니다. 점검 종료 후 접속 상태를 새로고침해 주세요."
                        : "사전 패치 로그인 상태이며 게임 파일이 최신 버전입니다. 점검 종료 후 접속 상태를 새로고침해 주세요.";
                }
                else Status.Text = "로그인했습니다. 게임 실행 버튼을 눌러 주세요.";
                return;
            }
            await StartGameAsync();
        });
    }

    private async Task StartGameAsync()
    {
        if (session is null) throw new LauncherException("먼저 로그인해 주세요.");
        var gameDirectory = GetGameDirectory();
        SaveSettings();
        if (!await EnsureGameReadyAsync(session)) return;
        if (session.IsPatchOnly)
        {
            Status.Text = "게임 파일이 최신 버전입니다. 점검 종료 후 접속 상태를 새로고침해 주세요.";
            return;
        }
        var options = GetDalamudOptions(validate: true);
        var plan = GameLaunchPlan.Create(gameDirectory, session);
        PreparedDalamud? prepared = null;
        string? withoutDalamud = null;
        if (options.Enabled)
        {
            try
            {
                prepared = await dalamudPreparation.PrepareAsync(options, ReadGameVersion(),
                    new Progress<string>(message => Status.Text = message), closing.Token);
            }
            catch (OperationCanceledException) when (!closing.IsCancellationRequested)
            { withoutDalamud = "서버 응답 시간이 초과되었습니다."; }
            catch (Exception error) when (error is LauncherException or IOException or UnauthorizedAccessException)
            { withoutDalamud = error.Message; }
        }
        closing.Token.ThrowIfCancellationRequested();
        Status.Text = prepared is null ? "게임을 실행하는 중입니다…" : "KR Dalamud와 게임을 실행하는 중입니다…";
        launching = true;
        try
        {
            using var process = prepared is null
                ? await Task.Run(() => new WindowsGameRunner().Start(plan))
                : await new KrDalamudGameRunner().StartAsync(plan, prepared, options, closing.Token);
            if (withoutDalamud is not null) ShowError("게임은 실행했지만 KR Dalamud를 연결하지 못했습니다. " + withoutDalamud);
            Status.Text = prepared is not null ? "게임을 실행하고 KR Dalamud를 연결했습니다." : "게임을 실행했습니다.";
        }
        finally { launching = false; }
    }

    private void ShowGameUpdate(GameUpdateCheck check)
    {
        GameUpdateStatus.Text = check.Message;
        GameVersionSummary.Text = $"설치 버전: {check.CurrentVersion ?? "미설치"}  /  최신 버전: {check.LatestVersion ?? "확인 필요"}";
        InstallGameButton.Content = check.IsMaintenance ? "점검 중" : check.RequiresAuthentication ? "로그인 필요" : check.NeedsUpdate ? "게임 설치 / 업데이트" : "최신 버전 확인됨";
    }

    private async Task<bool> EnsureGameReadyAsync(LauncherSession authenticated)
    {
        Status.Text = "게임 버전과 패치 상태를 확인하는 중입니다…";
        var check = await gameUpdater.CheckAsync(GetGameDirectory(), authenticated.Token, closing.Token);
        ShowGameUpdate(check);
        if (check.IsMaintenance || check.RequiresAuthentication) { ShowError(check.Message); return false; }
        if (!check.NeedsUpdate) return true;
        MainTabs.SelectedItem = GameUpdateTab;
        return await ApplyGameUpdateAsync(check);
    }

    private async void CheckGameUpdate_Click(object sender, RoutedEventArgs e)
        => await RunBusyAsync(async () =>
        {
            var check = await gameUpdater.CheckAsync(GetGameDirectory(), session?.Token, closing.Token);
            ShowGameUpdate(check);
            if (check.IsMaintenance || check.RequiresAuthentication) ShowError(check.Message);
            else Status.Text = check.Message;
        });

    private async void InstallGame_Click(object sender, RoutedEventArgs e)
        => await RunBusyAsync(async () =>
        {
            var check = await gameUpdater.CheckAsync(GetGameDirectory(), session?.Token, closing.Token);
            ShowGameUpdate(check);
            if (check.IsMaintenance) { ShowError(check.Message); return; }
            if (!check.NeedsUpdate) { Status.Text = check.Message; return; }
            if (check.RequiresAuthentication && session is null)
            { MainTabs.SelectedItem = GameTab; ShowError("게임 설치에 로그인 인증이 필요합니다. 먼저 로그인해 주세요."); return; }
            await ApplyGameUpdateAsync(check);
        });

    private async Task<bool> ApplyGameUpdateAsync(GameUpdateCheck check)
    {
        var gameRoot = GetGameDirectory();
        ResetIntegrityResult();
        foreach (var name in new[] { "ffxiv_dx11", "FFXIV_Boot", "FFXIV_Launcher" })
        {
            var running = Process.GetProcessesByName(name);
            try { if (running.Length != 0) throw new LauncherException("게임과 공식 런처를 종료한 뒤 설치·업데이트해 주세요."); }
            finally { foreach (var process in running) process.Dispose(); }
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        gameUpdateCancellation = cancellation;
        UpdateControls();
        try
        {
            await gameUpdater.UpdateAsync(gameRoot, check, new Progress<GameUpdateProgress>(value =>
            {
                GameUpdateProgressBar.Value = value.Percentage;
                GameUpdateStatus.Text = value.Message;
                Status.Text = value.Message;
            }), cancellation.Token);
            var verified = await gameUpdater.CheckAsync(gameRoot, session?.Token, closing.Token);
            ShowGameUpdate(verified);
            if (verified.NeedsUpdate || verified.IsMaintenance || verified.RequiresAuthentication)
            {
                ShowError("게임 실행을 보류했습니다. " + verified.Message);
                return false;
            }
            Status.Text = "게임 설치·업데이트를 완료했습니다.";
            return true;
        }
        catch (OperationCanceledException) when (!closing.IsCancellationRequested)
        {
            Status.Text = "게임 업데이트를 취소했습니다. 다시 실행하면 내려받기를 이어갑니다.";
            throw new LauncherException("게임 업데이트를 취소했습니다. 다시 실행하면 내려받기를 이어갑니다.");
        }
        finally { gameUpdateCancellation = null; UpdateControls(); }
    }

    private void ResetIntegrityResult(string? message = null)
    {
        integrityCheck = null;
        integrityDirectory = null;
        IntegrityIssues.ItemsSource = null;
        IntegrityIssues.Visibility = Visibility.Collapsed;
        if (message is not null) IntegrityStatus.Text = message;
    }

    private async void CheckIntegrity_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            ResetIntegrityResult();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            gameUpdateCancellation = cancellation;
            UpdateControls();
            try
            {
                integrityDirectory = GetGameDirectory();
                integrityCheck = await gameUpdater.CheckIntegrityAsync(integrityDirectory, new Progress<GameIntegrityProgress>(value =>
                {
                    GameUpdateProgressBar.Value = value.Percentage;
                    IntegrityStatus.Text = $"{value.CompletedFiles:N0} / {value.TotalFiles:N0}개 파일 · {value.Percentage:F1}% · {value.Message}";
                    Status.Text = "게임 파일의 무결성을 검사하는 중입니다…";
                }), cancellation.Token);
                IntegrityStatus.Text = $"{integrityCheck.Message}\n불일치: {integrityCheck.Issues.Count:N0}개 · 복구 다운로드: {integrityCheck.DownloadBytes / (1024.0 * 1024.0):N1} MB";
                IntegrityIssues.ItemsSource = integrityCheck.Issues.Select(x => $"{x.RelativePath} · {x.Kind switch { GameIntegrityIssueKind.Missing => "누락", GameIntegrityIssueKind.RecoverySnapshotMismatch => "공식 복구 기준과 다름", _ => "공식 파일과 다름" }}");
                IntegrityIssues.Visibility = integrityCheck.Issues.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                Status.Text = "무결성 검사를 완료했습니다.";
            }
            catch (OperationCanceledException) when (!closing.IsCancellationRequested) { Status.Text = "무결성 검사를 취소했습니다."; IntegrityStatus.Text = Status.Text; }
            finally { gameUpdateCancellation = null; UpdateControls(); }
        });
    }

    private async void RepairIntegrity_Click(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            var check = integrityCheck;
            if (check?.NeedsRepair != true) return;
            ResetIntegrityResult();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            gameUpdateCancellation = cancellation;
            UpdateControls();
            try
            {
                await gameUpdater.RepairIntegrityAsync(GetGameDirectory(), check, new Progress<GameUpdateProgress>(value =>
                {
                    GameUpdateProgressBar.Value = value.Percentage;
                    IntegrityStatus.Text = value.Message;
                    Status.Text = value.Message;
                }), cancellation.Token);
                integrityCheck = null;
                IntegrityIssues.ItemsSource = null;
                IntegrityIssues.Visibility = Visibility.Collapsed;
                var verified = await gameUpdater.CheckAsync(GetGameDirectory(), session?.Token, closing.Token);
                ShowGameUpdate(verified);
                if (verified.NeedsUpdate || verified.IsMaintenance || verified.RequiresAuthentication)
                    throw new LauncherException("복구 후 게임 상태를 확인해 주세요. " + verified.Message);
                IntegrityStatus.Text = "게임 파일을 복구하고 최신 패치를 적용했습니다.";
                Status.Text = IntegrityStatus.Text;
            }
            catch (OperationCanceledException) when (!closing.IsCancellationRequested) { integrityCheck = null; Status.Text = "게임 파일 복구를 취소했습니다. 다시 검사하거나 업데이트를 실행해 주세요."; IntegrityStatus.Text = Status.Text; }
            finally { gameUpdateCancellation = null; UpdateControls(); }
        });
    }

    private void CancelGameUpdate_Click(object sender, RoutedEventArgs e) => gameUpdateCancellation?.Cancel();

    private static DirectoryInfo GetGameUserDirectory() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "FINAL FANTASY XIV - KOREA"));

    private static void EnsureGameClosedForBackup()
    {
        var games = Process.GetProcessesByName("ffxiv_dx11");
        try
        {
            if (games.Length != 0) throw new LauncherException("게임을 종료한 뒤 백업·복원을 진행해 주세요.");
        }
        finally { foreach (var game in games) game.Dispose(); }
    }

    private async Task RunBackupAsync(Func<Task> operation)
    {
        await RunBusyAsync(async () =>
        {
            EnsureGameClosedForBackup();
            backupInProgress = true;
            try { await operation(); }
            finally { backupInProgress = false; }
        });
    }

    private async void CreateBackup_Click(object sender, RoutedEventArgs e)
    {
        await RunBackupAsync(async () =>
        {
            var dialog = new SaveFileDialog
            {
                Title = "백업 파일 저장", Filter = $"XIVLauncher 백업 (*{Backup.BACKUP_EXTENSION})|*{Backup.BACKUP_EXTENSION}",
                DefaultExt = Backup.BACKUP_EXTENSION, AddExtension = true,
                FileName = $"xiv_kr_{DateTime.Now:yyyy-MM-dd_HH-mm}{Backup.BACKUP_EXTENSION}",
            };
            if (dialog.ShowDialog(this) != true) return;
            SaveSettings();
            var userPath = BackupIncludeGameSettings.IsChecked == true ? GetGameUserDirectory() : null;
            Status.Text = "백업 파일을 만드는 중입니다…";
            await Task.Run(() =>
            {
                EnsureGameClosedForBackup();
                Backup.CreateBackup(new DirectoryInfo(Program.UserDataDirectory), userPath, new FileInfo(dialog.FileName));
            });
            Status.Text = "백업 파일을 저장했습니다.\n" + dialog.FileName;
        });
    }

    private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        await RunBackupAsync(async () =>
        {
            var dialog = new OpenFileDialog
            {
                Title = "복원할 백업 선택", Filter = $"XIVLauncher 백업 (*{Backup.BACKUP_EXTENSION})|*{Backup.BACKUP_EXTENSION}",
                CheckFileExists = true, Multiselect = false,
            };
            if (dialog.ShowDialog(this) != true) return;
            var file = new FileInfo(dialog.FileName);
            DirectoryInfo? userPath = null;
            if (await Task.Run(() => Backup.BackupHasUserFiles(file)))
            {
                var choice = MessageBox.Show(this, "이 백업에는 게임·캐릭터 설정이 들어 있습니다. 함께 복원할까요?",
                    "백업 복원", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (choice == MessageBoxResult.Cancel) return;
                if (choice == MessageBoxResult.Yes) userPath = GetGameUserDirectory();
            }
            Status.Text = "백업을 복원하는 중입니다…";
            await Task.Run(() =>
            {
                EnsureGameClosedForBackup();
                Backup.RestoreBackup(new DirectoryInfo(Program.UserDataDirectory), userPath, file);
            });
            ReloadSettings();
            Password.Clear();
            CaptchaCode.Clear();
            if (session is null && (SelectedProvider == LoginProvider.Naver || !challengeReady))
            {
                try { await PrepareLoginAsync(); }
                catch (Exception error) when (error is LauncherException or HttpRequestException or OperationCanceledException or IOException or NotSupportedException)
                {
                    ShowError("백업 복원은 완료했지만 로그인 화면을 불러오지 못했습니다. 게임 실행 탭에서 자동 입력 방지 이미지를 새로고침해 주세요.");
                    return;
                }
            }
            Status.Text = "백업을 복원하고 설정을 적용했습니다.";
        });
    }

    private void SaveSettings() => settingsStore.Save(new LauncherSettings
    {
        UserName = session?.UserName ?? UserName.Text.Trim(),
        LauncherId = launcherId,
        Provider = session?.Provider ?? SelectedProvider,
        GameDirectory = GameDirectory.Text.Trim(),
        SaveSession = SaveSession.IsChecked == true,
        RunAsAdministrator = RunAsAdministrator.IsChecked == true,
        AutoLaunch = AutoLaunch.IsChecked == true,
        UnlockDownloadBandwidth = UnlockDownloadBandwidth.IsChecked == true,
        Dalamud = GetDalamudOptions(),
    });

    private void DownloadBandwidth_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized || busy) return;
        gameUpdater.UnlockDownloadBandwidth = UnlockDownloadBandwidth.IsChecked == true;
        try { SaveSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ShowError("다운로드 설정을 저장하지 못했습니다. 저장 폴더의 권한을 확인해 주세요."); }
    }

    private void AutoLaunch_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized || busy) return;
        try { SaveSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ShowError("자동 실행 설정을 저장하지 못했습니다. 저장 폴더의 권한을 확인해 주세요."); }
    }

    private async void Administrator_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized || busy) return;
        var enabled = RunAsAdministrator.IsChecked == true;
        await RunBusyAsync(async () =>
        {
            try { SaveSettings(); }
            catch { RunAsAdministrator.IsChecked = !enabled; throw; }
            if (!enabled)
            {
                Status.Text = "다음 실행부터 관리자 권한을 요청하지 않습니다.";
                return;
            }
            if (Program.IsElevated())
            {
                Status.Text = "관리자 권한으로 실행 중입니다. 설정을 저장했습니다.";
                return;
            }
            try
            {
                await Task.Run(Program.RestartAsAdministrator);
                Close();
            }
            catch (Exception error) when (error is Win32Exception or LauncherException or InvalidOperationException)
            {
                RunAsAdministrator.IsChecked = false;
                SaveSettings();
                if (error is Win32Exception { NativeErrorCode: 1223 })
                    Status.Text = "관리자 권한 요청을 취소했습니다. 설정은 해제 상태로 유지합니다.";
                else ShowError("관리자 권한으로 재시작하지 못했습니다. 설정은 해제 상태로 유지합니다.");
            }
        });
    }

    private void DalamudSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        UpdateControls();
    }

    private void DalamudVersionCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized || busy) return;
        try { SaveSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ShowError("Dalamud 버전 검사 설정을 저장하지 못했습니다. 저장 폴더의 권한을 확인해 주세요."); }
    }

    private void DalamudLoadMethod_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!initialized || busy) return;
        try { SaveSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { ShowError("Dalamud 연결 방식을 저장하지 못했습니다. 저장 폴더의 권한을 확인해 주세요."); }
    }

    private void SaveSession_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        try
        {
            PersistAccount();
            SaveSettings();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        { ShowError("세션 저장 설정을 변경하지 못했습니다. 저장 폴더의 권한을 확인해 주세요."); }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (backupInProgress) { e.Cancel = true; Status.Text = "백업·복원이 끝난 뒤 런처를 닫아 주세요."; return; }
        if (launching) { e.Cancel = true; Status.Text = "게임 실행·연결 작업이 끝난 뒤 런처를 닫아 주세요."; return; }
        closing.Cancel();
        Password.Clear();
        try { SaveSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        authentication.Dispose();
        gameUpdateCancellation?.Cancel();
        gameUpdateClient.Dispose();
        dalamudClient.Dispose();
    }
}
