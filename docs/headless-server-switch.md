# 无 UI 转服（Headless Server Switch）· 发布流程

> 适用：本 fork（`headless-switch-*` 分支）。
> 目标：给 Snap.Hutao 增加命令行转服入口，做成免安装绿色版，同时**保证官方版版本校验不报警**。
>
> 核心原则：**必须基于官方当前版本的同一个 tag 构建**。用 main/dev 构建会导致版本元数据与
> 官方不一致，官方「启动游戏」页会提示「缺少一个版本来源 / 游戏脚本版本: 缺失」。
> 通过注入官方程序内部接口去绕过是不可取的方向。

## 1. 功能与实现（补丁清单）

| # | 文件 | 改动 |
|---|---|---|
| 1 | `Core/HutaoRuntime.cs` | `GetDataServerCacheDirectory()` 支持 `SNAP_HUTAO_SERVER_CACHE` 覆盖；`InitializeDataDirectory()` 开头支持 `SNAP_HUTAO_PROFILE_ROOT` 提前返回（绿色隔离） |
| 2 | `Service/Game/ServerSwitch/ServerSwitchService.cs`（新增） | 复用 `PackageConverter`：读 `config.ini` → 取分支/SDK/弃用文件 → `EnsureGameResourceAsync` → 换 exe → `EnsureDeprecatedFilesAndSDKAsync`；`--game-path` 直接构造 `GameFileSystem`；进度/结果写文件 |
| 3 | `Core/LifeCycle/ServerSwitchActivation.cs`（新增） | 解析 `--switch-server chinese\|oversea [--game-path <exe>]`；`DependencyInjection.Initialize()` 起无 UI 容器，调 Service，写结果并设退出码 |
| 4 | `Bootstrap.cs` | `Main` 中 `InitializeSentry()` 之后、`HasRunningInstance()` 之前插入 `ServerSwitchActivation.IsRequested(args)` 分支 |
| 5 | `.github/workflows/build-unpackaged.yml`（新增） | 整工作区滚动缓存 + restore + publish（见 §3） |

## 2. 官方升级后：出新版本

以官方新 tag `X.Y.Z` 为例：

```powershell
$repo = '<本地仓库>'
git -C $repo fetch --depth=1 https://github.com/SnapHutaoRemasteringProject/Snap.Hutao.Remastered.git `
  refs/tags/X.Y.Z:refs/tags/X.Y.Z
git -C $repo checkout -B headless-switch-X.Y.Z X.Y.Z

# 从旧分支取回 4 个补丁文件，再按新 tag 的 API 差异微调
git -C $repo checkout headless-switch-2.0.2 -- `
  src/Snap.Hutao.Remastered/Snap.Hutao.Remastered/Core/LifeCycle/ServerSwitchActivation.cs `
  src/Snap.Hutao.Remastered/Snap.Hutao.Remastered/Service/Game/ServerSwitch/ServerSwitchService.cs `
  .github/workflows/build-unpackaged.yml
# HutaoRuntime.cs / Bootstrap.cs 的改动需按新 tag 手动重放（见 §1）

git -C $repo add -A
git -C $repo commit -m "feat: headless server switch on X.Y.Z baseline"
git -C $repo push -u origin headless-switch-X.Y.Z
gh workflow run build-unpackaged.yml -R <owner>/<repo> --ref headless-switch-X.Y.Z
```

## 3. 构建要求（不要改回去）

- **必须 `dotnet publish`**（`--self-contained true -p:Platform=x64`）。只 `dotnet build`
  会缺少 WindowsAppSDK 自包含运行时（约 367MB vs 465MB），启动即崩。
- **必须 `-p:PublishReadyToRun=false`**：csproj 默认 `PublishReadyToRun=true`，
  SatoriGC/crossgen2 每次构建多花约 4 分钟。
- **整工作区滚动缓存**：`actions/cache/restore` 还原 `.`（源码 + `.git` + `obj/bin`），
  用 `git fetch --depth=1 && git checkout -f <sha>` 只更新变更文件（未变文件保留旧 mtime，
  增量才成立），最后 `actions/cache/save` 回存；key 用 `workspace-${{ github.run_id }}`，
  `restore-keys: workspace-`。Actions 缓存会保留文件 mtime（已实测）。
- **`--no-restore` + 独立 restore 步骤**：2.0.2 没有 `Directory.Packages.props`，
  `setup-dotnet` 的 `cache-dependency-path` 不可用。先 `dotnet restore`，
  再 `dotnet publish --no-restore`，避免隐式 restore 重写 `obj/*.nuget.g.*` 破坏增量。
- 其它：`-p:RunAnalyzers=false -p:EnforceCodeStyleInBuild=false -p:DebugType=none -p:DebugSymbols=false`。

参考耗时：publish ≈ 184s；首次 restore ≈ 123s（之后走缓存）。

## 4. 部署与验证

```powershell
gh run download <run-id> -R <owner>/<repo> -n Snap.Hutao-Unpackaged -D <临时目录>
robocopy <临时目录> C:\snap-green /E /NFL /NDL /NJH /NJS /NP   # 保留已有 profile
```

验证（**必须在原路径运行**，profile 中已有通知注册）：

```powershell
$env:SNAP_HUTAO_PROFILE_ROOT = 'C:\snap-green\profile'
$env:SNAP_HUTAO_SERVER_CACHE = '<官方版 ServerCache 路径>'
& 'C:\snap-green\Snap.Hutao.Remastered.exe' --switch-server oversea --game-path '<当前 exe>'
# 期望 exit=0；ServerSwitch.last 内容为 "0 / 已经是目标区服，无需转换"
```

真实转换前：关闭游戏与 BetterGI。转换完成后打开**官方版**「启动游戏」页，确认无
「缺少一个版本来源」警告、转换按钮正常。

## 5. 已知坑

| 坑 | 说明 |
|---|---|
| 安装路径含 `;` | Snap.Hutao host 起不来（`Failed to create CoreCLR 0x80070057`）。绿色版应放在不含分号的目录。 |
| TEMP 下新 profile | `AppNotificationManager.Default` 抛 `UnauthorizedAccessException`，属环境问题，不是构建问题。 |
| 游戏 / BetterGI 运行中 | 转换会失败或损坏客户端，必须先全部关闭。 |
| 用 main/dev 构建去转服 | 官方版本校验会报版本来源缺失；必须同 tag 构建。 |
| 无外部接口 | 官方没有可调用的转服 API；不要采用注入内部类型的方式，升级即失效。 |

## 6. 控制层调用示例

```python
NativeBackend().server_state(r'<游戏目录>')                       # 读当前区服
NativeBackend().server_switch('chinese', r'<游戏 exe>')           # 转国服
NativeBackend().server_switch('oversea', r'<游戏 exe>')           # 转国际服
```

`server_switch` 内部即执行 `Snap.Hutao.Remastered.exe --switch-server ...`，并自动复用官方版
`ServerCache`。
