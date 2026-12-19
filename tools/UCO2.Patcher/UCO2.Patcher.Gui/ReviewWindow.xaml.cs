using System.IO;
using System.Windows;
using UCO2.Patcher.Core;

namespace UCO2.Patcher.Gui;

public partial class ReviewWindow : Window
{
    public ReviewWindow(PatchPlan plan, string gameName, string actionName, bool allowConfirm = true)
    {
        InitializeComponent();
        HeadingText.Text = actionName;
        ConfirmButton.Visibility = allowConfirm ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Content = allowConfirm ? "取消" : "关闭";
        FooterText.Text = allowConfirm ? "写入前会先备份现有文件" : $"计划变更 {plan.Operations.Count} 个文件";
        GameValue.Text = gameName;
        FolderValue.Text = plan.Game.GameDirectory;
        DetectedValue.Text = $"{plan.Game.EngineLabel} | {plan.Game.BackendLabel}";
        GameAppIdValue.Text = plan.Options.OriginalAppId.ToString();
        EmulatedAppIdValue.Text = plan.Options.AppId.ToString();

        IReadOnlyList<ReviewSetting> settings = BuildSettings(plan.Options);
        ReviewSetting[] enabled = settings.Where(setting => setting.Enabled).ToArray();
        ReviewSetting[] disabled = settings.Where(setting => !setting.Enabled).ToArray();
        EnabledSettingsList.ItemsSource = enabled;
        EnabledCountText.Text = $"已选 {enabled.Length} 项";
        DisabledSettingsText.Text = disabled.Length == 0
            ? "已选择所有可用选项。"
            : "未选：" + string.Join("、", disabled.Select(setting => setting.Name));

        WarningsList.ItemsSource = plan.Warnings;
        WarningsPanel.Visibility = plan.Warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoWarningsPanel.Visibility = plan.Warnings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        ReviewChange[] changes = plan.Operations.Select(operation =>
        {
            string relativePath = Path.GetRelativePath(plan.Game.GameDirectory, operation.TargetPath);
            return new ReviewChange(
                DescribeAction(operation.Kind),
                operation.Description,
                Path.GetFileName(relativePath),
                Path.GetDirectoryName(relativePath) is { Length: > 0 } directory ? directory : "游戏根目录");
        }).ToArray();
        ChangesList.ItemsSource = changes;
        ChangeCountText.Text = $"共 {changes.Length} 处文件变更";
    }

    private static IReadOnlyList<ReviewSetting> BuildSettings(PatchOptions options)
    {
        var settings = new List<ReviewSetting>
        {
            State("覆盖层代理", options.InstallOverlayProxy),
            State("Steam 覆盖层", options.LoadOverlay),
            State("解锁 DLC", options.UnlockAllDlc),
            State("移除冲突加载器", options.QuarantineCompetingFiles),
            State("强制拥有", options.ForceOwnership),
            State("SteamStub", options.EnableSteamStub),
            State("票据透传", options.PassthroughTicket),
            State("票据模拟", options.EmulateTicket),
            State("SDR", options.EnableSdr),
            State("覆盖层日志", options.LogOverlay),
            State("详细日志", options.VerboseLog),
            State("Photon", options.InstallPhoton),
            State("EOS", options.InstallEos),
            State("PlayFab", options.InstallPlayFab),
            State("Coherence", options.InstallCoherence)
        };
        if (!string.IsNullOrWhiteSpace(options.EosClientSecret))
            settings.Add(new ReviewSetting("已配置 EOS 凭据", true));
        if (options.AdditionalSettings.Count > 0)
            settings.Add(new ReviewSetting($"附加参数（{options.AdditionalSettings.Count}）", true));
        return settings;
    }

    private static ReviewSetting State(string name, bool enabled) => new(name, enabled);

    private static string DescribeAction(PatchOperationKind kind) => kind switch
    {
        PatchOperationKind.ReplaceFile => "替换文件",
        PatchOperationKind.WriteText => "写入配置",
        PatchOperationKind.WriteBytes => "修改数据",
        PatchOperationKind.RemoveFile => "删除文件",
        _ => kind.ToString()
    };

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private sealed record ReviewSetting(string Name, bool Enabled);
    private sealed record ReviewChange(string Action, string Description, string FileName, string Directory);
}
