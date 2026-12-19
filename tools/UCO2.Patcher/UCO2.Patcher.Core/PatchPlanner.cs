namespace UCO2.Patcher.Core;

public sealed class PatchPlanner(ArtifactLocator artifacts)
{
    public PatchPlan Create(GameScanResult game, PatchOptions options)
    {
        if (options.AppId == 0) throw new InvalidOperationException("AppId 必须大于 0。");
        if (options.OriginalAppId == 0) throw new InvalidOperationException("请输入游戏真实的 Steam AppId。");
        if (options.EnableSdr && options.OriginalAppId == 0) throw new InvalidOperationException("SDR 需要设置 ogAppId。");

        var operations = new List<PatchOperation>();
        var warnings = new List<string>(game.Warnings);
        string? steamSource = artifacts.FindSteamApi(game.Architecture);
        if (steamSource is null)
            throw new FileNotFoundException($"补丁工具旁边未找到 {game.Architecture} 版的 UCOnline2 Steam API 文件。");

        // Replace EVERY steam_api64.dll copy in the game folder. A Unity game
        // that ships one in the root and one under Data/Plugins/x86_64 loads the
        // Data/Plugins copy, so patching only the primary leaves it on the real
        // Steam DLL and UCOnline2 never gets called.
        IReadOnlyList<string> apiTargets = game.SteamApiPaths.Count > 0
            ? game.SteamApiPaths
            : [game.SteamApiPath];
        foreach (string target in apiTargets)
        {
            operations.Add(new PatchOperation
            {
                Kind = PatchOperationKind.ReplaceFile,
                SourcePath = steamSource,
                TargetPath = target,
                Description = apiTargets.Count > 1
                    ? $"安装 {Path.GetFileName(target)}（{Path.GetFileName(Path.GetDirectoryName(target))}）"
                    : $"安装 {Path.GetFileName(target)}"
            });
        }

        operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.WriteText,
            TextContent = ConfigBuilder.Build(game, options),
            TargetPath = Path.Combine(game.ConfigDirectory, "union-crax.ini"),
            Description = "写入 union-crax.ini"
        });

        if (options.InstallOverlayProxy && game.Architecture == GameArchitecture.X64)
            AddOverlay(game, operations, warnings);

        if (game.Architecture == GameArchitecture.X64)
        {
            if (options.InstallPhoton) AddPlugin("photon_universal", game, operations);
            if (options.InstallEos)
            {
                // EOS_custom is always installed when EOS is selected. With no ini
                // credentials it redirects to the Epic app baked into the DLL at
                // release ("just works"); a COMPLETE [EOS] block overrides that with
                // your own app, and KeepGameApp overrides both (game's own app, no
                // redirect). Only warn on a PARTIAL own-app block, which the plugin
                // ignores in favour of the baked default.
                AddPlugin("EOS_custom", game, operations);
                int filled = new[] { options.EosProductId, options.EosSandboxId, options.EosDeploymentId,
                    options.EosClientId, options.EosClientSecret }.Count(v => !string.IsNullOrWhiteSpace(v));
                if (!options.EosKeepGameApp && filled > 0 && filled < 5)
                    warnings.Add("EOS：你填写的 Epic 应用配置不完整，EOS_custom 会忽略它并使用内置默认应用。要使用自己的应用请填满全部五项，或者将它们清空。");
            }
            if (options.InstallPlayFab)
            {
                if (!string.IsNullOrWhiteSpace(options.PlayFabTitleId))
                    AddPlugin("playfab_universal", game, operations);
                else
                    warnings.Add("已选择 PlayFab，但 TitleId 为空，因此不会安装 playfab_universal。");
            }
            if (options.InstallCoherence) AddPlugin("coherence_universal", game, operations);
        }
        else if (options.InstallPhoton || options.InstallEos || options.InstallPlayFab || options.InstallCoherence)
        {
            warnings.Add("插件目前仅支持 x64，此 32 位游戏将跳过插件。");
        }

        if (options.InstallCoherence && !string.IsNullOrWhiteSpace(options.CoherenceRuntimeKey) && game.UnityDataDirectory is not null)
        {
            string assets = Path.Combine(game.UnityDataDirectory, "globalgamemanagers.assets");
            if (File.Exists(assets))
            {
                operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.WriteBytes,
                    BinaryContent = CoherenceKeyPatcher.CreatePatchedCopy(assets, options.CoherenceRuntimeKey),
                    TargetPath = assets,
                    Description = "修改 coherence 运行时密钥"
                });
            }
            else warnings.Add("未找到 globalgamemanagers.assets，无法自动修改 coherence 运行时密钥。");
        }

        if (options.QuarantineCompetingFiles)
        {
            operations.AddRange(game.CompetingFiles.Select(path => new PatchOperation
            {
                Kind = PatchOperationKind.RemoveFile,
                TargetPath = path,
                Description = $"隔离冲突加载器 {Path.GetFileName(path)}"
            }));
        }

        return new PatchPlan { Game = game, Options = options, Operations = operations, Warnings = warnings };
    }

    private void AddOverlay(GameScanResult game, List<PatchOperation> operations, List<string> warnings)
    {
        if (Path.GetFileName(game.ExecutablePath).Equals("Phasmophobia.exe", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add("Phasmophobia 不接受额外的 version.dll，因此将跳过可选的覆盖层代理。");
            return;
        }

        string? source = artifacts.FindOverlayProxy();
        if (source is null)
        {
            warnings.Add("此构建未包含 overlay_proxy.dll，因此将跳过覆盖层的提前加载。");
            return;
        }

        // One binary, two identities. Unreal shipping exes statically import
        // winmm.dll (timeGetTime), which loads before OEP -- early enough to arm
        // the SteamStub bypass. (The old XINPUT1_3.dll identity loaded after UE5's
        // D3D12 renderer, too late for the stub; patch.bat retires any left behind.)
        string? fileName = game.Engine switch
        {
            EngineKind.Unity => "version.dll",
            EngineKind.Unreal => "winmm.dll",
            _ => null
        };
        if (fileName is null)
            return;

        operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceFile,
            SourcePath = source,
            TargetPath = Path.Combine(Path.GetDirectoryName(game.ExecutablePath)!, fileName),
            Description = $"将提前加载的覆盖层代理安装为 {fileName}"
        });
    }

    private void AddPlugin(string name, GameScanResult game, List<PatchOperation> operations)
    {
        string? source = artifacts.FindPlugin(name);
        if (source is null)
            throw new FileNotFoundException($"补丁工具旁边未找到所选插件 {name}.dll。");
        operations.Add(new PatchOperation
        {
            Kind = PatchOperationKind.ReplaceFile,
            SourcePath = source,
            TargetPath = Path.Combine(game.ConfigDirectory, "plugins", name + ".dll"),
            Description = $"安装 {name}.dll"
        });
    }
}
