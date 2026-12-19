using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using Microsoft.Win32;
using UCO2.Patcher.Core;

namespace UCO2.Patcher.Gui;

public partial class MainWindow : Window
{
    private readonly SteamStoreSearchService steamStore = new();
    private readonly GameScanner scanner = new();
    private readonly ArtifactLocator artifacts;
    private readonly BackupService backups = new();
    private readonly InstalledFixService installedFixes = new();
    private readonly FixPackager packager = new();
    private readonly BackendProfileStore backendProfiles = new();
    private readonly string? initialGameDirectory;
    private bool refreshFixAfterUpdate;
    private bool loadingSteamMatches;
    private bool busy;
    private bool advancedExpandedForBackendNotice;
    private string normalStatus = "先选择一个游戏文件夹";
    private CancellationTokenSource? appIdLookupCancellation;
    private GameScanResult? scan;
    private PatchPlan? plan;

    public MainWindow(string? initialGameDirectory = null, bool refreshFixAfterUpdate = false)
    {
        InitializeComponent();
        this.initialGameDirectory = initialGameDirectory;
        this.refreshFixAfterUpdate = refreshFixAfterUpdate;
        artifacts = new ArtifactLocator(FindArtifactRoot());
        VersionText.Text = $"版本 {artifacts.CurrentVersion}  |  {(IsAdministrator() ? "管理员" : "标准用户")}";
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(initialGameDirectory) && Directory.Exists(initialGameDirectory))
            await ScanGameAsync(initialGameDirectory);
        await CheckForUpdatesAsync(interactive: false);
    }

    private async Task ScanGameAsync(string directory)
    {
        SetBusy(true, "正在扫描游戏文件...");
        try
        {
            scan = await scanner.ScanAsync(directory);
            string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            SelectedTitle.Text = folderName;
            SelectedPath.Text = scan.GameDirectory;
            FolderPathBox.Text = scan.GameDirectory;
            FolderHintText.Text = "扫描完成";
            EngineValue.Text = scan.EngineLabel;
            ExecutableValue.Text = scan.ExecutablePath;
            SteamApiValue.Text = scan.SteamApiPaths.Count > 1
                ? $"{scan.SteamApiPath}  （另有 {scan.SteamApiPaths.Count - 1} 个，全部替换）"
                : scan.SteamApiPath;
            ConfigValue.Text = scan.ConfigDirectory;
            ServicesValue.Text = scan.BackendLabel;
            SteamStubValue.Text = scan.SteamStubLabel;
            WarningList.ItemsSource = scan.Warnings;

            loadingSteamMatches = true;
            LoadConfiguration(scan, null);
            loadingSteamMatches = false;
            SelectDetectedBackendPlugins(scan);
            await SearchSteamAsync(scan.GameDirectory);
            OfferSavedBackendSettings();
            await RefreshBackupsAsync();
            RefreshPlan(selectChangesTab: false);
            ApplyButton.IsEnabled = true;
            Log($"已扫描 {scan.GameDirectory}：{scan.EngineLabel}，{scan.BackendLabel}。");
            SetNormalStatus("预检完成");

            UpdateBackendPrompts();
            IReadOnlyList<MissingBackendSettings> missingBackends = GetMissingBackendSettings();
            if (missingBackends.Count > 0)
            {
                ExpandAdvancedForBackendNotice();
                string names = string.Join(", ", missingBackends.Select(item => item.Backend));
                SetNormalStatus($"检测到 {names}，请填写所需插件字段，或关闭这些插件。");
                Log($"缺少 {names} 的必需后端设置。请在高级设置中填写，或关闭这些插件。");
            }

            if (scan.Backends.HasFlag(BackendKind.Coherence))
                OfferCoherenceSchemaUpload();

            if (refreshFixAfterUpdate)
            {
                refreshFixAfterUpdate = false;
                if (NativeDialog.Confirm(this, "更新已安装的修复",
                        "补丁工具已更新，其自带的 DLL 可能更新。现在备份并刷新这份已安装的修复吗？"))
                    await ApplyPlanAsync("更新已安装的修复");
            }
        }
        catch (Exception ex)
        {
            plan = null;
            UpdateFixButton.IsEnabled = false;
            PackageButton.IsEnabled = false;
            if (scan is null)
            {
                ApplyButton.IsEnabled = false;
                ShowError("游戏扫描失败", ex);
            }
            else
            {
                ApplyButton.IsEnabled = true;
                string warning = $"预检需要处理：{ex.Message}";
                WarningList.ItemsSource = scan.Warnings.Append(warning).ToArray();
                Log($"预检警告：{ex.Message}");
                SetNormalStatus(warning);
            }
        }
        finally
        {
            SetBusy(false);
            if (scan is not null)
            {
                SelectDetectedBackendPlugins(scan);
                UpdateBackendPrompts();
                RefreshNormalStatus();
            }
        }
    }

    private void SelectDetectedBackendPlugins(GameScanResult game)
    {
        if (game.Backends.HasFlag(BackendKind.PhotonRealtime) || game.Backends.HasFlag(BackendKind.PhotonFusion))
            PhotonCheck.IsChecked = true;
        if (game.Backends.HasFlag(BackendKind.Eos)) EosCheck.IsChecked = true;
        if (game.Backends.HasFlag(BackendKind.PlayFab)) PlayFabCheck.IsChecked = true;
        if (game.Backends.HasFlag(BackendKind.Coherence)) CoherenceCheck.IsChecked = true;
    }

    private async Task SearchSteamAsync(string gameDirectory)
    {
        string existingAppId = OriginalAppIdBox.Text.Trim();
        string term = SteamStoreSearchService.BuildSearchTerm(gameDirectory);
        SteamSearchStatus.Text = $"正在 Steam 上搜索“{term}”...";
        try
        {
            IReadOnlyList<SteamSearchResult> results = await steamStore.SearchAsync(gameDirectory);
            loadingSteamMatches = true;
            SteamMatchBox.ItemsSource = results;
            SteamSearchResult? match = uint.TryParse(existingAppId, out uint configuredAppId)
                ? results.FirstOrDefault(result => result.AppId == configuredAppId)
                : null;
            if (match is null && configuredAppId > 0)
            {
                SteamSearchResult? configured = await steamStore.LookupAppAsync(configuredAppId);
                if (configured is not null)
                {
                    results = [configured, .. results.Where(result => result.AppId != configured.AppId)];
                    SteamMatchBox.ItemsSource = results;
                    match = configured;
                }
            }
            match ??= SteamStoreSearchService.FindBestMatch(gameDirectory, results);
            SteamMatchBox.SelectedItem = match;
            if (match is not null)
            {
                if (!uint.TryParse(existingAppId, out _))
                    SetOriginalAppId(match.AppId);
                SelectedTitle.Text = match.Name;
                SteamSearchStatus.Text = $"找到 {results.Count} 个匹配项，请核对选中的 AppId";
                Log($"Steam 商店将“{term}”匹配为 {match.Name}（{match.AppId}）。");
            }
            else
            {
                SteamSearchStatus.Text = "未找到 Steam 匹配项，请手动输入 AppId";
                Log($"Steam 商店未返回“{term}”的匹配项。");
            }
        }
        catch (Exception ex)
        {
            SteamMatchBox.ItemsSource = null;
            SteamSearchStatus.Text = "Steam 搜索不可用，请手动输入 AppId";
            Log($"Steam 搜索失败：{ex.Message}");
        }
        finally
        {
            loadingSteamMatches = false;
        }
    }

    private void LoadConfiguration(GameScanResult game, uint? steamAppId)
    {
        string iniPath = Path.Combine(game.ConfigDirectory, "union-crax.ini");
        IniDocument ini = IniDocument.Load(iniPath);
        AppIdBox.Text = ini.Get("Settings", "AppId", "480");
        OriginalAppIdBox.Text = ini.Get("Settings", "ogAppId", steamAppId?.ToString() ?? "");
        OverlayCheck.IsChecked = game.Architecture == GameArchitecture.X64;
        QuarantineCheck.IsChecked = true;
        UnlockDlcCheck.IsChecked = ini.GetBool("DLC", "UnlockAll", true);
        SteamStubCheck.IsChecked = ini.GetBool("Settings", "GetStubbedLol", game.SteamStub == SteamStubStatus.Detected);
        LoadOverlayCheck.IsChecked = ini.GetBool("Settings", "LoadOverlay", true);
        LogOverlayCheck.IsChecked = ini.GetBool("Settings", "LogOverlay");
        WarnOverlayCheck.IsChecked = ini.GetBool("Settings", "WarnOverlayDisabled");
        VerboseLogCheck.IsChecked = ini.GetBool("Settings", "VerboseLog");
        ForceOwnershipCheck.IsChecked = ini.GetBool("Settings", "ForceOwnership", true);
        PassthroughTicketCheck.IsChecked = ini.GetBool("Settings", "PassthroughTicket");
        EmulateTicketCheck.IsChecked = ini.GetBool("Settings", "EmulateTicket");
        SdrCheck.IsChecked = ini.GetBool("Settings", "SDR");
        InventoryGrantCheck.IsChecked = ini.GetBool("Settings", "InventoryAutoGrant");
        LegacyClientBox.Text = ini.Get("Settings", "Client");

        PhotonCheck.IsChecked = game.Backends.HasFlag(BackendKind.PhotonRealtime) || game.Backends.HasFlag(BackendKind.PhotonFusion)
            || File.Exists(Path.Combine(game.ConfigDirectory, "plugins", "photon_universal.dll"));
        EosCheck.IsChecked = game.Backends.HasFlag(BackendKind.Eos)
            || File.Exists(Path.Combine(game.ConfigDirectory, "plugins", "EOS_custom.dll"));
        PlayFabCheck.IsChecked = game.Backends.HasFlag(BackendKind.PlayFab)
            || File.Exists(Path.Combine(game.ConfigDirectory, "plugins", "playfab_universal.dll"));
        CoherenceCheck.IsChecked = game.Backends.HasFlag(BackendKind.Coherence)
            || File.Exists(Path.Combine(game.ConfigDirectory, "plugins", "coherence_universal.dll"));

        PhotonRealtimeBox.Text = ini.Get("Realtime", "PhotonAppIdRealtime");
        PhotonFusionBox.Text = ini.Get("Fusion", "PhotonAppIdFusion");
        PhotonVoiceBox.Text = ini.Get("Realtime", "PhotonAppIdVoice", ini.Get("Fusion", "PhotonAppIdVoice"));
        EosProductBox.Text = ini.Get("EOS", "ProductId");
        EosSandboxBox.Text = ini.Get("EOS", "SandboxId");
        EosDeploymentBox.Text = ini.Get("EOS", "DeploymentId");
        EosClientBox.Text = ini.Get("EOS", "ClientId");
        EosSecretBox.Password = ini.Get("EOS", "ClientSecret");
        DisplayNameBox.Text = ini.Get("EOS", "DisplayName", "Player");
        EosKeepGameAppCheck.IsChecked = ini.GetBool("EOS", "KeepGameApp");
        EosNoPresenceCheck.IsChecked = ini.GetBool("EOS", "NoPresence");
        PlayFabTitleBox.Text = ini.Get("PlayFab", "TitleId");
        PlayFabKeepGameTitleCheck.IsChecked = ini.GetBool("PlayFab", "KeepGameTitle");
        CoherenceKeyBox.Text = ini.Get("Coherence", "RuntimeKey");
        PhotonNicknameBox.Text = ini.Get("Realtime", "Nickname", ini.Get("Fusion", "Nickname"));
        EosVerboseCheck.IsChecked = ini.GetBool("EOS", "VerboseLog");
        PhotonVerboseCheck.IsChecked = ini.GetBool("Realtime", "VerboseLog") || ini.GetBool("Fusion", "VerboseLog");
        PlayFabVerboseCheck.IsChecked = ini.GetBool("PlayFab", "VerboseLog");
        CoherenceProjectBox.Text = ini.Get("Coherence", "ProjectId");
        CoherenceLocalServerCheck.IsChecked = ini.GetBool("Coherence", "LaunchReplicationServer");

        // [VersionProxy] loader flags. LoadDLLsEarly/SdrSafe default to the auto
        // behavior (on when a plugin is deployed / when SDR is on); an ini value wins.
        bool anyPluginSelected = EosCheck.IsChecked == true || PhotonCheck.IsChecked == true
            || PlayFabCheck.IsChecked == true || CoherenceCheck.IsChecked == true;
        LoadDllsEarlyCheck.IsChecked = ini.GetBool("VersionProxy", "LoadDLLsEarly", anyPluginSelected);
        SdrSafeCheck.IsChecked = ini.GetBool("VersionProxy", "SdrSafe", SdrCheck.IsChecked == true);
        RequireSteamCheck.IsChecked = ini.GetBool("VersionProxy", "RequireSteam", true);
        RealAppIdEnvCheck.IsChecked = ini.GetBool("Settings", "RealAppIdEnv");
        LocalSavesCheck.IsChecked = ini.GetBool("Settings", "LocalSaves", true);

        // Round-trip any [DLC] entries already in the ini (everything but UnlockAll)
        // so re-patching doesn't silently drop hand-added DLC.
        ManualDlcBox.Text = string.Join(Environment.NewLine, ini.GetSection("DLC")
            .Where(pair => !string.Equals(pair.Key, "UnlockAll", StringComparison.OrdinalIgnoreCase))
            .Select(pair => $"{pair.Key}={pair.Value}"));

        string[] known =
        [
            "AppId", "ogAppId", "PluginsFolder", "GetStubbedLol", "LoadOverlay", "LogOverlay",
            "WarnOverlayDisabled", "VerboseLog", "ForceOwnership", "PassthroughTicket", "EmulateTicket",
            "SDR", "InventoryAutoGrant", "Client", "RealAppIdEnv", "LocalSaves"
        ];
        AdditionalFlagsBox.Text = string.Join(Environment.NewLine, ini.GetSection("Settings")
            .Where(pair => !known.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .Select(pair => $"{pair.Key}={pair.Value}"));
    }

    private PatchOptions ReadOptions()
    {
        if (!uint.TryParse(AppIdBox.Text.Trim(), out uint appId) || appId == 0)
            throw new InvalidOperationException("Steam AppId 必须是正整数。");
        if (!uint.TryParse(OriginalAppIdBox.Text.Trim(), out uint originalAppId) || originalAppId == 0)
            throw new InvalidOperationException("请输入游戏真实的 Steam AppId。");

        var options = new PatchOptions
        {
            AppId = appId,
            OriginalAppId = originalAppId,
            UnlockAllDlc = UnlockDlcCheck.IsChecked == true,
            InstallOverlayProxy = OverlayCheck.IsChecked == true,
            QuarantineCompetingFiles = QuarantineCheck.IsChecked == true,
            EnableSteamStub = SteamStubCheck.IsChecked == true,
            LoadOverlay = LoadOverlayCheck.IsChecked == true,
            LogOverlay = LogOverlayCheck.IsChecked == true,
            WarnOverlayDisabled = WarnOverlayCheck.IsChecked == true,
            VerboseLog = VerboseLogCheck.IsChecked == true,
            ForceOwnership = ForceOwnershipCheck.IsChecked == true,
            PassthroughTicket = PassthroughTicketCheck.IsChecked == true,
            EmulateTicket = EmulateTicketCheck.IsChecked == true,
            EnableSdr = SdrCheck.IsChecked == true,
            InventoryAutoGrant = InventoryGrantCheck.IsChecked == true,
            InstallPhoton = PhotonCheck.IsChecked == true,
            InstallEos = EosCheck.IsChecked == true,
            InstallPlayFab = PlayFabCheck.IsChecked == true,
            InstallCoherence = CoherenceCheck.IsChecked == true,
            PhotonRealtimeAppId = PhotonRealtimeBox.Text,
            PhotonFusionAppId = PhotonFusionBox.Text,
            PhotonVoiceAppId = PhotonVoiceBox.Text,
            EosProductId = EosProductBox.Text,
            EosSandboxId = EosSandboxBox.Text,
            EosDeploymentId = EosDeploymentBox.Text,
            EosClientId = EosClientBox.Text,
            EosClientSecret = EosSecretBox.Password,
            DisplayName = DisplayNameBox.Text,
            EosKeepGameApp = EosKeepGameAppCheck.IsChecked == true,
            EosNoPresence = EosNoPresenceCheck.IsChecked == true,
            PlayFabTitleId = PlayFabTitleBox.Text,
            PlayFabKeepGameTitle = PlayFabKeepGameTitleCheck.IsChecked == true,
            PlayFabVerboseLog = PlayFabVerboseCheck.IsChecked == true,
            CoherenceRuntimeKey = CoherenceKeyBox.Text,
            CoherenceProjectId = CoherenceProjectBox.Text,
            CoherenceLaunchReplicationServer = CoherenceLocalServerCheck.IsChecked == true,
            PhotonNickname = PhotonNicknameBox.Text,
            PhotonVerboseLog = PhotonVerboseCheck.IsChecked == true,
            EosVerboseLog = EosVerboseCheck.IsChecked == true,
            LoadDllsEarly = LoadDllsEarlyCheck.IsChecked,
            SdrSafe = SdrSafeCheck.IsChecked,
            RequireSteam = RequireSteamCheck.IsChecked == true,
            RealAppIdEnv = RealAppIdEnvCheck.IsChecked == true,
            LocalSaves = LocalSavesCheck.IsChecked == true,
            ManualDlc = ManualDlcBox.Text,
            LegacyClientVersion = LegacyClientBox.Text,
            // The "Advanced ini" box is the raw escape hatch: merged verbatim into
            // the generated config (any section, overrides generated values).
            AdvancedIni = AdditionalFlagsBox.Text
        };
        return options;
    }

    private void RefreshPlan(bool selectChangesTab)
    {
        if (scan is null) return;
        plan = new PatchPlanner(artifacts).Create(scan, ReadOptions());
        OperationList.ItemsSource = plan.Operations;
        WarningList.ItemsSource = plan.Warnings;
        IReadOnlyList<InstalledFileStatus> statuses = installedFixes.Inspect(plan);
        int stale = statuses.Count(status => !status.Current);
        UpdateFixButton.IsEnabled = stale > 0;
        PackageButton.IsEnabled = statuses.Any(status => status.Exists);
        SetNormalStatus(stale == 0 ? "已安装的修复是最新的" : $"有 {stale} 个已安装文件需要更新");
        if (selectChangesTab) MainTabs.SelectedIndex = 0; // Changes is the first details tab now
    }

    // The Changes/Backups/Activity strip stays hidden until the user reviews.
    private void RevealDetails(int tab = 0)
    {
        DetailsExpander.Visibility = Visibility.Visible;
        DetailsExpander.IsExpanded = true;
        MainTabs.SelectedIndex = tab;
    }

    private void BackendField_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateBackendPrompts();
        RefreshNormalStatus();
    }

    private void EosSecret_Changed(object sender, RoutedEventArgs e)
    {
        UpdateBackendPrompts();
        RefreshNormalStatus();
    }

    private void BackendCheck_Toggled(object sender, RoutedEventArgs e)
    {
        if (!busy && scan is not null)
        {
            try
            {
                RefreshPlan(selectChangesTab: false);
            }
            catch (Exception ex)
            {
                plan = null;
                Log($"更改插件后无法刷新补丁计划：{ex.Message}");
            }
        }

        UpdateBackendPrompts();
        if (GetMissingBackendSettings().Count > 0)
        {
            ExpandAdvancedForBackendNotice();
        }
        else if (advancedExpandedForBackendNotice)
        {
            AdvancedExpander.IsExpanded = false;
            advancedExpandedForBackendNotice = false;
        }
        RefreshNormalStatus();
    }

    private void ExpandAdvancedForBackendNotice()
    {
        if (AdvancedExpander.IsExpanded) return;
        AdvancedExpander.IsExpanded = true;
        advancedExpandedForBackendNotice = true;
    }

    private IReadOnlyList<MissingBackendSettings> GetMissingBackendSettings()
    {
        if (scan is null) return [];
        var options = new PatchOptions
        {
            InstallPhoton = PhotonCheck.IsChecked == true,
            PhotonRealtimeAppId = PhotonRealtimeBox.Text,
            PhotonFusionAppId = PhotonFusionBox.Text,
            PhotonVoiceAppId = PhotonVoiceBox.Text,
            InstallEos = EosCheck.IsChecked == true,
            EosProductId = EosProductBox.Text,
            EosSandboxId = EosSandboxBox.Text,
            EosDeploymentId = EosDeploymentBox.Text,
            EosClientId = EosClientBox.Text,
            EosClientSecret = EosSecretBox.Password,
            EosKeepGameApp = EosKeepGameAppCheck.IsChecked == true,
            EosNoPresence = EosNoPresenceCheck.IsChecked == true,
            InstallPlayFab = PlayFabCheck.IsChecked == true,
            PlayFabTitleId = PlayFabTitleBox.Text,
            PlayFabKeepGameTitle = PlayFabKeepGameTitleCheck.IsChecked == true
        };
        return BackendSettingsValidator.FindMissing(scan, options);
    }

    private void UpdateBackendPrompts()
    {
        if (EosCredsGroup is null || PhotonCredsGroup is null || PlayFabCredsGroup is null) return;
        HashSet<string> missing = GetMissingBackendSettings().Select(item => item.Backend).ToHashSet(StringComparer.OrdinalIgnoreCase);
        SetBackendGroupState(EosCredsGroup, EosRequiredBadge, missing.Contains("EOS"));
        SetBackendGroupState(PhotonCredsGroup, PhotonRequiredBadge, missing.Contains("Photon"));
        SetBackendGroupState(PlayFabCredsGroup, PlayFabRequiredBadge, missing.Contains("PlayFab"));
    }

    private void SetBackendGroupState(System.Windows.Controls.Border group, UIElement badge, bool needed)
    {
        badge.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
        group.BorderBrush = (System.Windows.Media.Brush)FindResource(needed ? "WarnBrush" : "BorderBrush");
        group.Background = (System.Windows.Media.Brush)FindResource(needed ? "WarnBgBrush" : "PanelAltBrush");
    }

    private bool ValidateSelectedBackendSettings()
    {
        IReadOnlyList<MissingBackendSettings> missing = GetMissingBackendSettings();
        UpdateBackendPrompts();
        if (missing.Count == 0) return true;

        AdvancedExpander.IsExpanded = true;
        advancedExpandedForBackendNotice = true;
        string details = string.Join(Environment.NewLine, missing.Select(item =>
            $"- {item.Backend}: {string.Join(", ", item.Fields)}"));
        NativeDialog.Warn(this, "需要填写插件设置",
            "所选插件需要先填写以下字段才能安装：\n\n" + details +
            "\n\n请在高级设置中填写这些字段，或关闭不需要的插件。");
        return false;
    }

    private void OfferSavedBackendSettings()
    {
        BackendProfiles profiles = backendProfiles.Load(out string? warning);
        if (warning is not null)
        {
            Log(warning);
            return;
        }

        bool offerPhoton = PhotonCheck.IsChecked == true && profiles.Photon is not null
            && (NeedsSavedValue(PhotonRealtimeBox.Text, profiles.Photon.RealtimeAppId)
                || NeedsSavedValue(PhotonFusionBox.Text, profiles.Photon.FusionAppId)
                || NeedsSavedValue(PhotonVoiceBox.Text, profiles.Photon.VoiceAppId));
        bool offerEos = EosCheck.IsChecked == true && profiles.Eos is not null
            && (NeedsSavedValue(EosProductBox.Text, profiles.Eos.ProductId)
                || NeedsSavedValue(EosSandboxBox.Text, profiles.Eos.SandboxId)
                || NeedsSavedValue(EosDeploymentBox.Text, profiles.Eos.DeploymentId)
                || NeedsSavedValue(EosClientBox.Text, profiles.Eos.ClientId)
                || NeedsSavedValue(EosSecretBox.Password, profiles.Eos.ClientSecret)
                || NeedsSavedValue(DisplayNameBox.Text, profiles.Eos.DisplayName));
        bool offerPlayFab = PlayFabCheck.IsChecked == true && profiles.PlayFab is not null
            && NeedsSavedValue(PlayFabTitleBox.Text, profiles.PlayFab.TitleId);

        var available = new List<string>();
        if (offerPhoton) available.Add("Photon");
        if (offerEos) available.Add("EOS");
        if (offerPlayFab) available.Add("PlayFab");
        if (available.Count == 0) return;

        string names = string.Join(", ", available);
        if (!NativeDialog.Confirm(this, "使用已保存的后端设置",
                $"已保存 {names} 的设置。\n\n要用它们填写此游戏的空字段吗？已有值不会改变。"))
            return;

        if (offerPhoton)
        {
            FillBlank(PhotonRealtimeBox, profiles.Photon!.RealtimeAppId);
            FillBlank(PhotonFusionBox, profiles.Photon.FusionAppId);
            FillBlank(PhotonVoiceBox, profiles.Photon.VoiceAppId);
        }
        if (offerEos)
        {
            FillBlank(EosProductBox, profiles.Eos!.ProductId);
            FillBlank(EosSandboxBox, profiles.Eos.SandboxId);
            FillBlank(EosDeploymentBox, profiles.Eos.DeploymentId);
            FillBlank(EosClientBox, profiles.Eos.ClientId);
            if (string.IsNullOrWhiteSpace(EosSecretBox.Password)) EosSecretBox.Password = profiles.Eos.ClientSecret;
            FillBlank(DisplayNameBox, profiles.Eos.DisplayName);
        }
        if (offerPlayFab) FillBlank(PlayFabTitleBox, profiles.PlayFab!.TitleId);
        UpdateBackendPrompts();
        Log($"已加载保存的 {names} 加密后端设置，现有字段保持不变。");
    }

    private static bool NeedsSavedValue(string current, string saved) =>
        string.IsNullOrWhiteSpace(current) && !string.IsNullOrWhiteSpace(saved);

    private static void FillBlank(System.Windows.Controls.TextBox field, string saved)
    {
        if (string.IsNullOrWhiteSpace(field.Text) && !string.IsNullOrWhiteSpace(saved)) field.Text = saved;
    }

    private async Task ApplyPlanAsync(string actionName)
    {
        if (scan is null) return;
        if (!ValidateSelectedBackendSettings()) return;
        try
        {
            RefreshPlan(selectChangesTab: false);
        }
        catch (Exception ex)
        {
            ShowError("无法生成补丁计划", ex);
            return;
        }
        if (plan is null) return;

        var review = new ReviewWindow(plan, SelectedTitle.Text, actionName) { Owner = this };
        if (review.ShowDialog() != true) return;

        RevealDetails(2); // show the Activity log while patching runs
        SetBusy(true, actionName + "...");
        try
        {
            var progress = new Progress<string>(message => { StatusText.Text = message; Log(message); });
            BackupManifest manifest = await backups.ApplyAsync(plan, progress);
            Log($"补丁完成。快照 {manifest.Id} 包含 {manifest.Entries.Count} 个操作。");
            string? profileWarning = null;
            try
            {
                IReadOnlyList<string> savedProfiles = backendProfiles.SaveFrom(plan.Options);
                if (savedProfiles.Count > 0)
                    Log($"验证补丁后已保存 {string.Join("、", savedProfiles)} 的加密后端设置。");
            }
            catch (Exception ex)
            {
                profileWarning = ex.Message;
                Log($"后端设置未保存：{ex.Message}");
            }
            await RefreshBackupsAsync();
            RefreshPlan(selectChangesTab: false);
            SetNormalStatus("补丁已完成并通过验证");
            string completion = profileWarning is null
                ? "修复已备份、安装并验证。"
                : $"修复已备份、安装并验证。\n\n已保存的后端设置无法更新：{profileWarning}";
            if (profileWarning is null) NativeDialog.Info(this, "修复已安装", completion);
            else NativeDialog.Warn(this, "修复已安装", completion);
        }
        catch (Exception ex)
        {
            ShowError("补丁失败", ex);
            if (ContainsUnauthorized(ex) && !IsAdministrator())
            {
                if (NativeDialog.Confirm(this, "需要管理员权限", "此游戏文件夹需要管理员权限。要以管理员身份重新启动补丁工具吗？"))
                    RestartElevated();
            }
        }
        finally { SetBusy(false); }
    }

    private async Task RefreshBackupsAsync()
    {
        if (scan is null) return;
        IReadOnlyList<BackupSnapshot> snapshots = await backups.ListAsync(scan.GameDirectory);
        BackupGrid.ItemsSource = snapshots;
        BackupGrid.SelectedItem = snapshots.FirstOrDefault(snapshot => snapshot.Status == "Complete");
        PackageButton.IsEnabled = PackageButton.IsEnabled || snapshots.Any(snapshot => snapshot.Status == "Complete");
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await ApplyPlanAsync("备份并打补丁");
    private async void UpdateFix_Click(object sender, RoutedEventArgs e) => await ApplyPlanAsync("更新已安装的修复");

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            RefreshPlan(selectChangesTab: false);
            if (plan is null) return;

            if (DetailsExpander.Visibility == Visibility.Visible
                && DetailsExpander.IsExpanded
                && MainTabs.SelectedIndex == 0)
            {
                DetailsExpander.IsExpanded = false;
            }
            else
            {
                RevealDetails(0);
            }
        }
        catch (Exception ex) { ShowError("无法生成补丁计划", ex); }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (BackupGrid.SelectedItem is not BackupSnapshot snapshot) return;
        if (!NativeDialog.Confirm(this, "还原备份", $"要还原快照 {snapshot.Id} 吗？这些路径下的当前文件将被替换。", warning: true)) return;
        SetBusy(true, "正在还原备份...");
        try
        {
            await backups.RestoreAsync(snapshot.ManifestPath, new Progress<string>(message => { StatusText.Text = message; Log(message); }));
            await RefreshBackupsAsync();
            RefreshPlan(selectChangesTab: false);
            NativeDialog.Info(this, "备份已还原", "备份已还原并验证。");
        }
        catch (Exception ex) { ShowError("还原失败", ex); }
        finally { SetBusy(false); }
    }

    private async void PackageFix_Click(object sender, RoutedEventArgs e)
    {
        if (plan is null) return;
        if (!NativeDialog.Confirm(this, "打包当前修复", "压缩包包含已部署的 union-crax.ini，其中可能含有后端凭据。要在游戏根目录生成可分享的 ZIP 吗？", warning: true)) return;
        SetBusy(true, "正在打包当前修复...");
        try
        {
            FixPackageResult result = await packager.CreateAsync(plan, new Progress<string>(message => { StatusText.Text = message; Log(message); }));
            Log($"已创建 {result.ArchivePath}，包含 {result.FileCount} 个文件。");
            NativeDialog.Info(this, "修复压缩包已生成", $"已在游戏根目录创建 {Path.GetFileName(result.ArchivePath)}。");
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{result.ArchivePath}\"", UseShellExecute = true });
        }
        catch (Exception ex) { ShowError("修复打包失败", ex); }
        finally { SetBusy(false); }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(interactive: true);

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        SetBusy(true, "正在检查 GitHub 发布版本...");
        try
        {
            using var updates = new UpdateService();
            ReleaseInfo release = await updates.GetLatestAsync();
            if (!UpdateService.IsNewer(artifacts.CurrentVersion, release.TagName))
            {
                if (interactive)
                {
                    NativeDialog.Info(this, "UCOnline2 更新",
                        artifacts.CurrentVersion == "development"
                            ? $"开发版本。最新正式版：{release.TagName}"
                            : $"当前已是最新版本 {artifacts.CurrentVersion}。");
                }
                else
                {
                    Log($"启动时更新检查完成。最新正式版：{release.TagName}。");
                }
                return;
            }
            if (release.ReleaseArchive is null) throw new InvalidOperationException("最新版本没有提供发布 ZIP。");
            if (!NativeDialog.Confirm(this, "UCOnline2 有可用更新", $"要下载并安装 {release.TagName} 吗？重启后可以用新的 DLL 刷新当前所选游戏。")) return;
            string archive = await updates.DownloadAsync(release.ReleaseArchive, new Progress<double>(value => Progress.Value = value));
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法获取可执行文件路径。");
            Process.Start(SelfUpdateService.CreateUpdaterStartInfo(
                archive,
                executable,
                artifacts.BaseDirectory,
                Environment.ProcessId,
                scan?.GameDirectory,
                release.TagName));
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            if (interactive)
                ShowError("更新失败", ex);
            else
                Log($"启动时更新检查失败：{ex.Message}");
        }
        finally { SetBusy(false); }
    }

    private void OpenBackupFolder_Click(object sender, RoutedEventArgs e)
    {
        if (BackupGrid.SelectedItem is not BackupSnapshot snapshot) return;
        Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(snapshot.ManifestPath)!, UseShellExecute = true });
    }

    private async void ScanAgain_Click(object sender, RoutedEventArgs e) { if (scan is not null) await ScanGameAsync(scan.GameDirectory); }

    private void OptionsScroller_Loaded(object sender, RoutedEventArgs e) => OptionsScroller.ScrollToTop();

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择游戏文件夹", Multiselect = false };
        if (dialog.ShowDialog(this) == true)
            await ScanGameAsync(dialog.FolderName);
    }

    private void SteamMatchBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (loadingSteamMatches || SteamMatchBox.SelectedItem is not SteamSearchResult match) return;
        SetOriginalAppId(match.AppId);
        SelectedTitle.Text = match.Name;
        SteamSearchStatus.Text = $"已选择 {match.Name}（{match.AppId}）";
        try
        {
            RefreshPlan(selectChangesTab: false);
            RefreshNormalStatus();
        }
        catch (Exception ex) { ShowError("无法更新 AppId", ex); }
    }

    private async void OriginalAppIdBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (OriginalAppIdPlaceholder is not null)
            OriginalAppIdPlaceholder.Visibility = string.IsNullOrWhiteSpace(OriginalAppIdBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (loadingSteamMatches) return;

        appIdLookupCancellation?.Cancel();
        appIdLookupCancellation?.Dispose();
        appIdLookupCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = appIdLookupCancellation.Token;

        string raw = OriginalAppIdBox.Text.Trim();
        if (!uint.TryParse(raw, out uint appId) || appId == 0)
        {
            SteamSearchStatus.Text = raw.Length == 0 ? "请输入游戏的 Steam AppId" : "AppId 必须是正整数";
            if (scan is not null) SetNormalStatus("请输入游戏真实的 Steam AppId。");
            return;
        }

        try
        {
            await Task.Delay(500, cancellationToken);
            SteamSearchStatus.Text = $"正在查询 AppId {appId}...";
            StatusText.Text = $"正在查询 Steam AppId {appId}...";
            SteamSearchResult? match = await steamStore.LookupAppAsync(appId, cancellationToken);
            if (match is null)
            {
                SteamSearchStatus.Text = $"Steam 无法识别 AppId {appId}";
                SetNormalStatus($"Steam 无法识别 AppId {appId}。");
                return;
            }

            loadingSteamMatches = true;
            SteamMatchBox.ItemsSource = new[] { match };
            SteamMatchBox.SelectedItem = match;
            SelectedTitle.Text = match.Name;
            SteamSearchStatus.Text = $"已找到 {match.Name}（{match.AppId}）";
            Log($"手动查询 AppId 找到 {match.Name}（{match.AppId}）。");
            if (scan is not null) RefreshPlan(selectChangesTab: false);
            RefreshNormalStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SteamSearchStatus.Text = $"无法查询 AppId {appId}";
            SetNormalStatus($"无法查询 AppId {appId}。");
            Log($"手动查询 AppId 失败：{ex.Message}");
        }
        finally
        {
            loadingSteamMatches = false;
        }
    }

    private void SetOriginalAppId(uint appId)
    {
        loadingSteamMatches = true;
        OriginalAppIdBox.Text = appId.ToString();
        loadingSteamMatches = false;
    }

    private void RunElevated_Click(object sender, RoutedEventArgs e) => RestartElevated();

    private void RestartElevated()
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法获取可执行文件路径。");
        var start = new ProcessStartInfo { FileName = executable, UseShellExecute = true, Verb = "runas" };
        if (scan is not null) start.Arguments = $"--game \"{scan.GameDirectory}\"";
        try { Process.Start(start); Application.Current.Shutdown(); }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
    }

    private void SetBusy(bool isBusy, string? status = null)
    {
        Progress.IsIndeterminate = isBusy;
        if (!isBusy) Progress.Value = 0;
        ApplyButton.IsEnabled = !isBusy && scan is not null;
        if (status is not null) StatusText.Text = status;

        if (!isBusy && busy)
            StatusText.Text = normalStatus;
        busy = isBusy;
    }

    private void SetNormalStatus(string status)
    {
        normalStatus = status;
        if (!busy) StatusText.Text = status;
    }

    private void RefreshNormalStatus()
    {
        if (scan is null)
        {
            SetNormalStatus("先选择一个游戏文件夹");
            return;
        }
        if (!uint.TryParse(OriginalAppIdBox.Text.Trim(), out uint appId) || appId == 0)
        {
            SetNormalStatus("请输入游戏真实的 Steam AppId。");
            return;
        }
        IReadOnlyList<MissingBackendSettings> missing = GetMissingBackendSettings();
        if (missing.Count > 0)
        {
            string names = string.Join(", ", missing.Select(item => item.Backend));
            SetNormalStatus($"已选择 {names}，请填写必需字段或关闭这些插件。");
            return;
        }
        SetNormalStatus("可以预览并应用");
    }

    private void Log(string message)
    {
        ActivityLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        ActivityLog.ScrollToEnd();
    }

    private void ShowError(string title, Exception exception)
    {
        Log($"错误：{exception.Message}");
        StatusText.Text = exception.Message;
        NativeDialog.Error(this, title, exception.Message);
    }

    // coherence multiplayer needs the game's schema uploaded to the user's own
    // coherence project -- a Unity-Editor-driven flow that lives in the shipped
    // tools\coherence_schema pipeline. We don't reimplement it; when a coherence
    // game is scanned we just offer to launch that tool.
    private void OfferCoherenceSchemaUpload()
    {
        if (!NativeDialog.Confirm(this, "检测到 coherence 游戏",
                "coherence 联机需要把游戏的网络 schema 上传到你自己的 coherence 项目。\n\n" +
                "现在打开 schema 上传工具吗？它会引导你提取并上传 schema " +
                "(需要 Unity 编辑器以及你的 coherence 项目 ID 和令牌)。"))
            return;

        string? tool = artifacts.FindCoherenceSchemaTool();
        if (tool is null)
        {
            NativeDialog.Warn(this, "未找到 schema 工具",
                "此构建中没有 coherence schema 工具（tools\\coherence_schema）。" +
                "请使用包含该工具的完整发布包。");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = tool,
                WorkingDirectory = Path.GetDirectoryName(tool)!,
                UseShellExecute = true
            });
            Log("已启动 coherence schema 上传工具。");
        }
        catch (Exception ex) { ShowError("无法启动 schema 工具", ex); }
    }

    private static bool ContainsUnauthorized(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is UnauthorizedAccessException) return true;
        return false;
    }

    private static bool IsAdministrator()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string FindArtifactRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "uc_online2.vcxproj")) || Directory.Exists(Path.Combine(directory.FullName, "x64")))
                return directory.FullName;
            directory = directory.Parent;
        }
        return AppContext.BaseDirectory;
    }

    protected override void OnClosed(EventArgs e)
    {
        steamStore.Dispose();
        base.OnClosed(e);
    }

}
