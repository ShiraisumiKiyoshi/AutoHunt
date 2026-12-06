namespace AutoHunt;

/// <summary>
/// 依赖插件检测：vnavmesh（必需）/ Rotation Solver Reborn / Boss Mod 三个插件的安装状态，
/// 以及 Daily Routines 三个功能模块（快捷跨界传送 / 快捷切换副本区 / 即刻下坐骑）的一键开关。
/// 缺失时聊天提示，并在设置界面「高级-依赖插件」展示。
/// 注：Teleporter 不检测——传送链为 Teleporter → 原生 Telepo，
/// 任意一级缺失都有完整兜底，无需提示用户安装。
/// </summary>
internal static class DependencyChecker
{
    public readonly record struct Dep(string[] Names, string Label, string Feature, bool Required);

    private static readonly Dep[] Dependencies =
    {
        new(new[] { "vnavmesh" }, "vnavmesh", "自动寻路", true),
        new(new[] { "RotationSolver" }, "Rotation Solver Reborn", "自动输出", false),
        new(new[] { "BossMod" }, "Boss Mod", "自动躲机制", false),
    };

    /// <summary>Daily Routines 的功能模块（内部名称即 /pdr load|unload 的参数）。</summary>
    public readonly record struct DrModule(string Label, string InternalName);

    public static readonly DrModule[] DrModules =
    {
        new("Daily Routines - 快捷跨界传送", "FastWorldTravel"),
        new("Daily Routines - 快捷切换副本区", "FastInstanceZoneChange"),
        new("Daily Routines - 即刻下坐骑", "InstantDismount"),
    };

    private static readonly string[] DrNames = { "DailyRoutines", "Daily Routines" };

    /// <summary>Daily Routines 是否已安装并加载。</summary>
    public static bool DrInstalled => IsInstalled(DrNames);

    /// <summary>插件是否已安装并加载（被禁用的插件不会加载，同样视为缺失）。检测失败时返回 true（不误报）。
    /// 支持传入多个候选内部名（不同版本/分支可能改名）。</summary>
    public static bool IsInstalled(params string[] names)
    {
        try
        {
            return Svc.PluginInterface.InstalledPlugins.Any(p => names.Contains(p.InternalName) && p.IsLoaded);
        }
        catch (Exception e)
        {
            PluginLog.Warning($"检测插件 {string.Join("/", names)} 是否安装失败: {e.Message}");
            return true;
        }
    }

    /// <summary>启用 / 关闭一个 DR 功能模块：/pdr load|unload &lt;模块内部名称&gt;。</summary>
    public static void SetDrModule(DrModule module, bool enable)
    {
        if (!DrInstalled)
        {
            Notify.Error("未检测到 Daily Routines（DR），无法切换功能模块。");
            return;
        }
        var cmd = $"/pdr {(enable ? "load" : "unload")} {module.InternalName}";
        Chat.ExecuteCommand(cmd);
        Dbg.Log("DR 模块指令: " + cmd);
        Notify.Info($"已发送：{cmd}");
    }

    /// <summary>检查全部依赖并聊天提示缺失项。返回是否存在缺失（供延迟复核用）。</summary>
    public static bool CheckAndNotify()
    {
        var missingRequired = Dependencies.Where(d => d.Required && !IsInstalled(d.Names)).ToList();
        var missingOptional = Dependencies.Where(d => !d.Required && !IsInstalled(d.Names)).ToList();

        if (missingRequired.Count > 0)
        {
            Notify.Error("缺少必需依赖插件: " + string.Join("、", missingRequired.Select(d => $"{d.Label}（{d.Feature}）"))
                + "。请先安装，否则对应功能无法工作！");
        }

        if (missingOptional.Count > 0)
        {
            Notify.Info("未安装可选依赖: " + string.Join("、", missingOptional.Select(d => $"{d.Label}（{d.Feature}）"))
                + "，对应功能不可用。");
        }

        if (!DrInstalled)
        {
            Notify.Info("未安装 Daily Routines（DR）：快捷跨界传送、快捷切换副本区、即刻下坐骑三个功能不可用，"
                + "可在「高级-依赖插件」查看详情。");
        }

        return missingRequired.Count > 0 || missingOptional.Count > 0;
    }

    /// <summary>「高级-依赖插件」展示用的插件依赖状态列表。</summary>
    public static List<(string Label, string Feature, bool Installed, bool Required)> GetDependencyStatus()
    {
        return Dependencies
            .Select(d => (d.Label, d.Feature, IsInstalled(d.Names), d.Required))
            .ToList();
    }
}
