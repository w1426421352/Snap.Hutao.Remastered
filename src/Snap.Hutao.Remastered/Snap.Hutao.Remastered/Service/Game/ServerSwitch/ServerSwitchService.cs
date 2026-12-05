// Copyright (c) DGP Studio. All rights reserved.
// Licensed under the MIT license.

using Snap.Hutao.Remastered.Core;
using Snap.Hutao.Remastered.Core.Threading;
using Snap.Hutao.Remastered.Model.Intrinsic;
using Snap.Hutao.Remastered.Service.Game.Configuration;
using Snap.Hutao.Remastered.Service.Game.FileSystem;
using Snap.Hutao.Remastered.Service.Game.Package;
using Snap.Hutao.Remastered.Service.Game.Package.Advanced;
using Snap.Hutao.Remastered.Service.Game.Scheme;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace Snap.Hutao.Remastered.Service.Game.ServerSwitch;

public sealed class ServerSwitchResult
{
    public ServerSwitchResult(bool ok, string message)
    {
        Ok = ok;
        Message = message;
    }

    public bool Ok { get; }

    public string Message { get; }
}

public interface IServerSwitchService
{
    ValueTask<ServerSwitchResult> SwitchAsync(string target, string? gamePath, CancellationToken token = default);
}

/// <summary>
/// 无 UI 区服转换：复用 PackageConverter 的官方下载与文件替换流程。
/// <paramref name="gamePath"/> 为可执行文件路径（YuanShen.exe / GenshinImpact.exe）；
/// 为空时使用胡桃设置里已保存的游戏路径。
/// </summary>
[Service(ServiceLifetime.Singleton, typeof(IServerSwitchService))]
public sealed partial class ServerSwitchService : IServerSwitchService
{
    private readonly IServiceProvider serviceProvider;
    private readonly LaunchOptions launchOptions;
    private readonly IHoyoPlayService hoyoPlay;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly ILogger<ServerSwitchService> logger;

    [GeneratedConstructor]
    public partial ServerSwitchService(IServiceProvider serviceProvider);

    public async ValueTask<ServerSwitchResult> SwitchAsync(string target, string? gamePath, CancellationToken token = default)
    {
        bool targetOversea = IsOverseaToken(target);
        string statusPath = Path.Combine(HutaoRuntime.DataDirectory, "ServerSwitch.status.json");

        IGameFileSystem? fileSystem = TryCreateFileSystem(gamePath, out string error);
        if (fileSystem is null)
        {
            return new(false, error);
        }

        try
        {
            ChannelOptions options = GameConfiguration.Read(fileSystem);
            LaunchScheme current = options.IsOversea
                ? new LaunchSchemeOversea(options.Channel, options.SubChannel)
                : new LaunchSchemeChinese(options.Channel, options.SubChannel);
            LaunchScheme targetScheme = targetOversea
                ? new LaunchSchemeOversea(ChannelType.Official, SubChannelType.Official)
                : new LaunchSchemeChinese(ChannelType.Official, SubChannelType.Official);

            if (current.IsOversea == targetOversea
                && current.Channel == targetScheme.Channel
                && current.SubChannel == targetScheme.SubChannel)
            {
                WriteResult(statusPath, true, "已经是目标区服，无需转换");
                return new(true, "已经是目标区服，无需转换");
            }

            if (await hoyoPlay.TryGetBranchesAsync(current).ConfigureAwait(false) is not (true, { } currentBranches))
            {
                return new(false, "获取当前区服分支失败");
            }

            if (await hoyoPlay.TryGetBranchesAsync(targetScheme).ConfigureAwait(false) is not (true, { } targetBranches))
            {
                return new(false, "获取目标区服分支失败");
            }

            if (await hoyoPlay.TryGetChannelSDKsAsync(targetScheme).ConfigureAwait(false) is not (true, { } channelSdks))
            {
                return new(false, "获取目标渠道 SDK 失败");
            }

            if (await hoyoPlay.TryGetDeprecatedFileConfigurationsAsync(targetScheme).ConfigureAwait(false) is not (true, { } deprecatedFiles))
            {
                return new(false, "获取弃用文件配置失败");
            }

            token.ThrowIfCancellationRequested();
            using HttpClient httpClient = httpClientFactory.CreateClient(GamePackageService.HttpClientName);
            PackageConverterContext converterContext = new(current, targetScheme, fileSystem)
            {
                HttpClient = httpClient,
                Progress = new ServerSwitchProgress(statusPath),
                CurrentBranch = currentBranches.GetMainBranch(current.GameId),
                TargetBranch = targetBranches.GetMainBranch(targetScheme.GameId),
            };

            using (IServiceScope scope = serviceProvider.CreateScope())
            {
                IPackageConverter converter = scope.ServiceProvider.GetRequiredService<IPackageConverter>();
                bool converted = await converter.EnsureGameResourceAsync(converterContext).ConfigureAwait(false);
                if (!converted)
                {
                    WriteResult(statusPath, false, "游戏资源转换失败");
                    return new(false, "游戏资源转换失败");
                }

                if (targetOversea ^ fileSystem.IsExecutableOversea)
                {
                    string executableName = targetOversea ? GameConstants.GenshinImpactFileName : GameConstants.YuanShenFileName;
                    string newGamePath = Path.Combine(fileSystem.GameDirectory, executableName);
                    IGameFileSystem updated = launchOptions.UnsafeForceUpdateGamePath(newGamePath, fileSystem);
                    fileSystem = updated;
                }

                PackageConverterDeprecationContext deprecationContext = new(
                    httpClient,
                    fileSystem,
                    channelSdks.GameChannelSDKs.SingleOrDefault(),
                    deprecatedFiles.DeprecatedFileConfigurations.SingleOrDefault());
                await converter.EnsureDeprecatedFilesAndSDKAsync(deprecationContext).ConfigureAwait(false);
            }

            WriteResult(statusPath, true, "转换完成");
            return new(true, "转换完成");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "切换区服失败");
            WriteResult(statusPath, false, ex.Message);
            return new(false, ex.Message);
        }
        finally
        {
            fileSystem.Dispose();
        }
    }

    private IGameFileSystem? TryCreateFileSystem(string? gamePath, out string error)
    {
        if (!string.IsNullOrWhiteSpace(gamePath))
        {
            if (!File.Exists(gamePath))
            {
                error = $"游戏可执行文件不存在：{gamePath}";
                return null;
            }

            AsyncReaderWriterLock gate = new();
            if (!gate.TryReaderLock(nameof(SwitchAsync), out AsyncReaderWriterLock.Releaser releaser))
            {
                error = "无法锁定游戏路径";
                return null;
            }

            error = string.Empty;
            return GameFileSystem.Create(gamePath, releaser);
        }

        if (launchOptions.TryGetGameFileSystem(nameof(SwitchAsync), out IGameFileSystem? fileSystem) != GameFileSystemErrorKind.None
            || fileSystem is null)
        {
            error = "未选择游戏路径（请先设置游戏目录，或使用 --game-path <exe 路径>）";
            return null;
        }

        error = string.Empty;
        return fileSystem;
    }

    private static bool IsOverseaToken(string target)
    {
        return string.Equals(target, "oversea", StringComparison.OrdinalIgnoreCase)
            || string.Equals(target, "international", StringComparison.OrdinalIgnoreCase)
            || string.Equals(target, "国际服", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteResult(string path, bool ok, string message)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                ok,
                message,
                at = DateTimeOffset.Now,
            }));
        }
        catch
        {
            // 状态文件写失败不影响转换结果
        }
    }

    private sealed class ServerSwitchProgress : IProgress<PackageConvertStatus>
    {
        private readonly string path;

        public ServerSwitchProgress(string path)
        {
            this.path = path;
        }

        public void Report(PackageConvertStatus value)
        {
            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(new
                {
                    running = true,
                    step = value.Name,
                    description = value.Description,
                    percent = value.Percent,
                    at = DateTimeOffset.Now,
                }));
            }
            catch
            {
                // 忽略状态写失败
            }
        }
    }
}
