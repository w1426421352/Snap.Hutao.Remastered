// Copyright (c) DGP Studio. All rights reserved.
// Licensed under the MIT license.

using Snap.Hutao.Remastered.Core;
using Snap.Hutao.Remastered.Service.Game.ServerSwitch;
using System.IO;

namespace Snap.Hutao.Remastered.Core.LifeCycle;

/// <summary>
/// 命令行触发的无 UI 区服转换：<c>--switch-server chinese|oversea [--game-path &lt;dir&gt;]</c>。
/// 在单实例接管与 XAML 启动之前运行，完成后写结果文件并退出。
/// </summary>
internal static class ServerSwitchActivation
{
    internal const string Argument = "--switch-server";
    private const string GamePathArgument = "--game-path";
    private const string ResultFileName = "ServerSwitch.last";

    public static bool IsRequested(string[] args)
    {
        return args.Contains(Argument, StringComparer.OrdinalIgnoreCase);
    }

    public static void RunHeadless(string[] args)
    {
        string? target = GetArgument(args, Argument);
        string? gamePath = GetArgument(args, GamePathArgument);
        int exitCode = 1;
        string? detail = null;

        try
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                WriteResult(2, "missing target (chinese|oversea)");
                Environment.ExitCode = 2;
                return;
            }

            // 与磁贴刷新一致：无 UI 容器，不注册单实例、不启动 XAML。
            ServiceProvider serviceProvider = Core.DependencyInjection.DependencyInjection.Initialize();
            IServerSwitchService service = serviceProvider.GetRequiredService<IServerSwitchService>();

            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(30));
            ServerSwitchResult result = service.SwitchAsync(target!, gamePath, timeout.Token).AsTask().GetAwaiter().GetResult();
            exitCode = result.Ok ? 0 : 1;
            detail = result.Message;
        }
        catch (Exception ex)
        {
            exitCode = 3;
            detail = ex.ToString();
        }

        WriteResult(exitCode, detail);
        Environment.ExitCode = exitCode;
    }

    private static string? GetArgument(string[] args, string name)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static void WriteResult(int exitCode, string? detail)
    {
        try
        {
            string path = Path.Combine(HutaoRuntime.DataDirectory, ResultFileName);
            File.WriteAllText(path, $"{exitCode}{Environment.NewLine}{detail}");
        }
        catch
        {
            // 结果文件写失败时以退出码为准
        }
    }
}
