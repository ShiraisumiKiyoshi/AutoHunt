using System.Net.Http;
using System.Text.Json;
using AutoHunt.Services;
using ECommons.GameHelpers;
namespace AutoHunt;

/// <summary>
/// 副本区控制器（v2.4.0.25 起，副本区切换依赖 Daily Routines 的「快捷副本区切换」模块 /pdr insc）：
/// 1) 击杀数按「地图 + 副本区」分桶独立统计，换图 / 换副本区不清零；
///    只有跨区流程启动前、关闭插件总开关、手动「清空击杀数」才清零全部计数。
/// 2) 通过扫描战斗对象统计「玩家参与击杀」的怪物数量。
/// 3) 击杀满 N 只（默认 2 只）且车头下一坐标仍在本地图时：
///    传送到距离坐标最近的水晶 → 执行 /pdr insc (当前区号+1) → 切换完成后继续寻路。
///    通过车头坐标传送到不同地图时：执行 /pdr insc 1（DR 提示不存在可切换副本区 = 本图不分线）。
/// </summary>
internal static unsafe class InstanceController
{
    // ===== 击杀计数（按 地图+副本区 分桶） =====

    /// <summary>击杀计数桶：key = (地图 TerritoryType, 副本区号，0=未知/不分线)。</summary>
    private static readonly Dictionary<(uint Territory, int Line), int> killCounts = new();

    /// <summary>参与过（正在打/打过）的怪物</summary>
    private static readonly HashSet<ulong> engagedMobIds = new();
    /// <summary>已计入击杀数量的死亡怪物（防重复计数）</summary>
    private static readonly HashSet<ulong> countedMobIds = new();
    /// <summary>已评估为非狩猎怪、明确不计数过的死亡怪物（防重复评估）。
    /// 与 countedMobIds 分离：曾经评估为"不计数"不得阻塞后续 forceCount 补计。</summary>
    private static readonly HashSet<ulong> skippedMobIds = new();
    /// <summary>插件主动选中过的怪（HuntController.TrackTarget 标记）。
    /// 这些怪死亡时即使狩猎怪数据库未收录也照常计数。</summary>
    private static readonly HashSet<ulong> markedMobIds = new();

    private static uint lastInstanceId = 0;

    // 缓存的副本区信息（仅供 UI 展示；区数取自本机学习到的最新区号，未学习到则为 0，不用于流程判定）
    private static int cachedInstanceCount = 0;
    private static int cachedCurrentInstance = 0;

    // ===== 副本区号知识（手动编辑 > 自动识别 > 文档默认） =====
    //
    // 全部按「服务器 World RowId + 地图 TerritoryType」两级键记录：
    // 是否分线取决于所在大区/服务器（同一张遗产之地在晨曦王座有分线、在伊修加德没有），
    // 只按地图 ID 记会把陆行鸟的结论错误套到其他大区。

    /// <summary>已知存在分线的「服务器 + 地图」（读到过非 0 区号 / 成功切换过）。
    /// 原生 InstanceId 是"分线选择数据"的一部分，会间歇性读到 0（数据未加载时），
    /// 不能凭一次 0 就断定该地图没有分线。</summary>
    private static readonly HashSet<(uint World, uint Territory)> lineCapableTerritories = new();

    /// <summary>各「服务器 + 地图」最近一次已知区号（原生读数）。
    /// 原生读数偶发为 0 时用它兜底，避免"击杀满却算不出当前区号 → 无法切区"。</summary>
    private static readonly Dictionary<(uint World, uint Territory), int> lastKnownLineByTerritory = new();

    /// <summary>已确认「不存在可切换的副本区」的「服务器 + 地图」（跳过一切切区动作）。</summary>
    private static readonly HashSet<(uint World, uint Territory)> nonInstancedTerritories = new();

    /// <summary>发出 /pdr insc 后无任何反应（无 DR 反馈、无读图过渡、区号未变）的累计次数。
    /// 达到 2 次才把地图记为"不分线"并持久化——避免 DR 模块未启用/一时无响应时误判。</summary>
    private static readonly Dictionary<(uint World, uint Territory), int> noResponseCount = new();

    /// <summary>用户手动指定的分区情况（1=有分区，0=无分区）。来自 Config.ManualInstanceState，
    /// 优先级最高：自动识别、文档同步与"重置"之外的任何来源都不会覆盖它。</summary>
    private static readonly Dictionary<(uint World, uint Territory), int> manualStates = new();

    /// <summary>从云端同步下来的分区快照（整服覆盖）：服务器 World RowId → 该服「有分区」的地图集合。
    /// 出现过在本集合里的服务器，其全部地图都有确定值（集合内=1，集合外=0）。</summary>
    private static readonly Dictionary<uint, HashSet<uint>> syncedWorlds = new();

    /// <summary>被手动重置为「未识别」的地图（优先级最高：命中即显示未识别）。</summary>
    private static readonly HashSet<(uint World, uint Territory)> forcedUnknown = new();

    /// <summary>各「服务器 + 地图」已确认到达过的最高副本区号。
    /// DR 反馈"没有下一个副本区"时记录，避免车头每来一个坐标就重复"传送水晶→切区"空转。</summary>
    private static readonly Dictionary<(uint World, uint Territory), int> maxLineByTerritory = new();

    /// <summary>地图名 → TerritoryType（懒加载，名字兜底解析用）。</summary>
    private static Dictionary<string, uint> territoryIdByName;

    private static readonly Dictionary<uint, string> worldNameCache = new();

    private static bool knowledgeLoaded = false;

    /// <summary>最近一次观测到的服务器 RowId（用于检测跨大区/跨服，切换时清空瞬态缓存）。</summary>
    private static uint lastWorldId = 0;

    // ===== DR 副本区切换状态机 =====

    private static int switchTargetLine = 0;
    /// <summary>发起切区时所在的副本区号（判断"是不是已经是最后一个区"用）。</summary>
    private static int switchStartLine = 0;
    private static DateTime switchStartedAt = DateTime.MinValue;
    private static bool switchSawBetweenAreas = false;
    /// <summary>本次切区所在的地图（切区过程中地图变了 = 异常，直接放弃且不做任何识别记录）。</summary>
    private static uint switchTerritory = 0;
    /// <summary>观察到读图过渡结束的时刻（用于等原生区号刷新）。</summary>
    private static DateTime transitionEndedAt = DateTime.MinValue;
    private static bool drSaidNoInstance = false;
    /// <summary>DR 已通过聊天反馈确认切换成功（"当前所在副本区为…"）。</summary>
    private static bool drConfirmedSwitch = false;

    /// <summary>切换等待超时（秒）。DR 内部会走向水晶/传送（可自动重试），正常几十秒内完成。</summary>
    private const double SwitchTimeoutSeconds = 180.0;
    /// <summary>无响应判定窗口（秒）：发出 /pdr insc 后这么多秒内既无 DR 反馈也无读图过渡且区号未变，
    /// 视为本图没有可切换的副本区（DR 的失败提示是屏幕 toast，聊天频道收不到，只能靠行为判定）。</summary>
    private const double NoResponseSeconds = 8.0;
    /// <summary>同一地图连续无响应多少次才持久化"不分线"标记。</summary>
    private const int NoResponseThreshold = 2;
    /// <summary>读图过渡结束后等原生区号刷新的时间（秒）；超过后仍读不到才放弃本次判定。</summary>
    private const double NativeRefreshGraceSeconds = 4.0;
    /// <summary>原生区号读 0 时的长等待（秒），给分线选择数据加载留足时间。</summary>
    private const double NativeLoadingGraceSeconds = 20.0;


    public static int CachedInstanceCount => cachedInstanceCount;
    public static int CachedCurrentInstance => cachedCurrentInstance;
    public static int SwitchTargetLine => switchTargetLine;

    /// <summary>当前「地图 + 副本区」桶的击杀数。</summary>
    public static int KillCount
    {
        get
        {
            var t = Svc.ClientState.TerritoryType;
            if (t == 0) return 0;
            return killCounts.TryGetValue((t, GetBestKnownInstanceId()), out var v) ? v : 0;
        }
    }

    /// <summary>当前地图+副本区的击杀数是否已达配置值。</summary>
    public static bool IsKillCountFull => KillCount >= P.Config.KillsPerInstance;

    /// <summary>本区击杀是否已满（结束地图自动跨区的触发条件）。</summary>
    public static bool ZoneCleared => IsKillCountFull;

    /// <summary>清零所有地图副本区的击杀数（跨区前 / 关闭总开关 / 手动清空按钮）。</summary>
    public static void ClearAllKillCounts()
    {
        if (killCounts.Count == 0) return;
        killCounts.Clear();
        PluginLog.Information("[AutoHunt] 已清零所有地图副本区的击杀数");
    }

    /// <summary>切换地图时调用：击杀数分桶保留，仅清理对象去重集合（对象 ID 换图后失效）。</summary>
    public static void OnTerritoryChanged(uint territory)
    {
        engagedMobIds.Clear();
        countedMobIds.Clear();
        skippedMobIds.Clear();
        markedMobIds.Clear();
        lastInstanceId = 0;
        cachedInstanceCount = 0;
        cachedCurrentInstance = 0;
    }

    /// <summary>
    /// 当前是否处于可切换副本区的地图（游戏原生判定：InstanceId≠0）。
    /// 注意：读图/传送后原生读数会间歇性为 0，不能凭 0 断定不可切区——
    /// 权威判定来自 DR 的反馈（nonInstancedTerritories）。
    /// </summary>
    public static bool IsInstancedAreaNow()
    {
        var ui = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance();
        return ui != null && ui->PublicInstance.InstanceId != 0;
    }

    /// <summary>当前所在副本区号（游戏原生，0=不可切区地图/数据未就绪）。</summary>
    public static int GetNativeInstanceId()
    {
        var ui = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance();
        return ui != null ? (int)ui->PublicInstance.InstanceId : 0;
    }

    /// <summary>当前所在服务器 RowId（0 = 尚未就绪/正在跨服切换）。
    /// 优先当前世界，其次回退到角色所属世界。</summary>
    public static uint GetCurrentWorldId()
    {
        try
        {
            if (!Player.Available) return 0;
            var cw = Player.Object.CurrentWorld;
            if (cw.RowId is > 0) return cw.RowId;
            var hw = Player.Object.HomeWorld;
            if (hw.RowId is > 0) return hw.RowId;
        }
        catch { }
        return 0;
    }

    /// <summary>当前服务器名称（读取失败返回空串）。</summary>
    public static string GetCurrentWorldName()
    {
        try
        {
            if (!Player.Available) return "";
            var cw = Player.Object.CurrentWorld;
            if (cw.RowId is > 0) return cw.Value.Name.ToString();
            var hw = Player.Object.HomeWorld;
            if (hw.RowId is > 0) return hw.Value.Name.ToString();
        }
        catch { }
        return "";
    }

    /// <summary>把地图 ID 组合成「当前服务器 + 地图」的识别键。</summary>
    private static (uint World, uint Territory) K(uint territory) => (GetCurrentWorldId(), territory);

    /// <summary>该「服务器 + 地图」最近一次已知区号（0 = 未知）。</summary>
    public static int GetLastKnownLine(uint territory)
        => lastKnownLineByTerritory.TryGetValue(K(territory), out var v) ? v : 0;

    /// <summary>
    /// 当前区号：原生优先；原生读到 0（分线选择数据未加载，实测会间歇性发生）时，
    /// 用「当前服务器 + 该地图」最近一次已知区号兜底。两条都拿不到才返回 0（真未知）。
    /// </summary>
    public static int GetBestKnownInstanceId()
    {
        var territory = Svc.ClientState.TerritoryType;
        var native = GetNativeInstanceId();
        if (native != 0)
        {
            MarkLineCapable(territory);
            var k = K(territory);
            if (k.World != 0) lastKnownLineByTerritory[k] = native;
            return native;
        }
        return GetLastKnownLine(territory);
    }

    /// <summary>该「服务器 + 地图」是否已被确认不存在可切换的副本区（含手动指定与文档默认）。</summary>
    public static bool IsKnownNonInstanced(uint territory)
    {
        var k = K(territory);
        return k.World != 0 && GetEffectiveState(k.World, territory) == 0;
    }

    /// <summary>该「服务器 + 地图」是否有分线（含手动指定与文档默认）。</summary>
    public static bool IsKnownInstanced(uint territory)
    {
        var k = K(territory);
        return k.World != 0 && GetEffectiveState(k.World, territory) == 1;
    }

    // ===== 分区情况三层状态：手动 &gt; 自动识别 &gt; 文档默认 =====

    /// <summary>手动指定值：1=有分区，0=无分区，-1=未手动设置。</summary>
    public static int GetManualState(uint world, uint territory)
    {
        if (world == 0 || territory == 0) return -1;
        EnsureKnowledgeLoaded();
        return manualStates.TryGetValue((world, territory), out var v) ? v : -1;
    }

    /// <summary>自动识别结果：1=有分线，0=不分线，-1=尚未有证据。</summary>
    public static int GetAutoState(uint world, uint territory)
    {
        if (world == 0 || territory == 0) return -1;
        EnsureKnowledgeLoaded();
        if (lineCapableTerritories.Contains((world, territory))) return 1;
        if (nonInstancedTerritories.Contains((world, territory))) return 0;
        return -1;
    }

    /// <summary>云端同步的分区状态：1=有分区，0=无分区，-1=该服务器还没有同步数据。
    /// 同步是整服覆盖的：只要该服出现过在快照里，集合外的一律算无分区。</summary>
    public static int GetSyncedState(uint world, uint territory)
    {
        if (world == 0 || territory == 0) return -1;
        EnsureKnowledgeLoaded();
        if (!syncedWorlds.TryGetValue(world, out var set)) return -1;
        return set.Contains(territory) ? 1 : 0;
    }

    /// <summary>最终生效的分区状态：手动 &gt; 文档同步 &gt; 自动识别；都没有返回 -1（未识别）。
    /// 被手动重置过（ForcedUnknownMaps）的地图一律返回 -1。</summary>
    public static int GetEffectiveState(uint world, uint territory)
    {
        if (world == 0 || territory == 0) return -1;
        EnsureKnowledgeLoaded();
        if (forcedUnknown.Contains((world, territory))) return -1;
        var m = GetManualState(world, territory);
        if (m >= 0) return m;
        var s = GetSyncedState(world, territory);
        if (s >= 0) return s;
        return GetAutoState(world, territory);
    }

    /// <summary>生效值的来源文字（供 UI 显示）：手动 / 文档同步 / 自动识别 / 未识别。</summary>
    public static string GetStateSource(uint world, uint territory)
    {
        if (world == 0 || territory == 0) return "未识别";
        EnsureKnowledgeLoaded();
        if (forcedUnknown.Contains((world, territory))) return "手动重置";
        if (GetManualState(world, territory) >= 0) return "手动";
        if (GetSyncedState(world, territory) >= 0) return "文档同步";
        if (GetAutoState(world, territory) >= 0) return "自动识别";
        return "未识别";
    }

    private static string SourceText(int state) => state == 1 ? "有分区" : state == 0 ? "无分区" : "未识别";

    /// <summary>手动设置分区情况并立即保存配置。state=1 有分区 / 0 无分区 / null 恢复默认。</summary>
    public static void SetManualState(uint world, uint territory, int? state)
    {
        if (world == 0 || territory == 0) return;
        EnsureKnowledgeLoaded();
        try
        {
            P.Config.ManualInstanceState ??= new();
            if (state is 1 or 0)
            {
                // 重新指定了状态：撤销之前的「重置为未识别」标记
                forcedUnknown.Remove((world, territory));
                P.Config.ForcedUnknownMaps ??= new();
                if (P.Config.ForcedUnknownMaps.TryGetValue(world, out var fu))
                {
                    fu.Remove(territory);
                    if (fu.Count == 0) P.Config.ForcedUnknownMaps.Remove(world);
                }

                if (!P.Config.ManualInstanceState.TryGetValue(world, out var dict))
                    P.Config.ManualInstanceState[world] = dict = new();
                dict[territory] = state.Value;
                manualStates[(world, territory)] = state.Value;
                // 手动结论优先于旧的自动结论：清掉与它冲突的自动记录，避免之后解除手动时又跳回错误值
                if (state.Value == 1)
                {
                    nonInstancedTerritories.Remove((world, territory));
                    noResponseCount.Remove((world, territory));
                }
                else
                {
                    lineCapableTerritories.Remove((world, territory));
                    noResponseCount.Remove((world, territory));
                }
            }
            else
            {
                if (P.Config.ManualInstanceState.TryGetValue(world, out var dict))
                {
                    dict.Remove(territory);
                    if (dict.Count == 0) P.Config.ManualInstanceState.Remove(world);
                }
                manualStates.Remove((world, territory));
            }
            EzConfig.Save();
            var text = state switch { 1 => "有分区", 0 => "无分区", _ => "恢复默认" };
            PluginLog.Information($"[AutoHunt] 手动设置副本地图识别：{GetWorldNameById(world)} - 地图 {territory}"
                + $"（{GetMapName(territory)}）→ {text}");
        }
        catch (Exception e) { PluginLog.Warning($"[AutoHunt] 保存手动分区设置失败: {e.Message}"); }
    }

    /// <summary>把某张地图重置为「未识别」：清掉手动值、自动识别记录，并打上强制未识别标记
    /// （否则文档同步的快照会立刻把它算回「无分区」）。</summary>
    public static void SetStateToUnknown(uint world, uint territory)
    {
        if (world == 0 || territory == 0) return;
        EnsureKnowledgeLoaded();
        try
        {
            P.Config.ManualInstanceState ??= new();
            if (P.Config.ManualInstanceState.TryGetValue(world, out var dict))
            {
                dict.Remove(territory);
                if (dict.Count == 0) P.Config.ManualInstanceState.Remove(world);
            }
            manualStates.Remove((world, territory));

            var changed = lineCapableTerritories.Remove((world, territory));
            changed |= nonInstancedTerritories.Remove((world, territory));
            noResponseCount.Remove((world, territory));
            probeTimes.Remove((world, territory));

            P.Config.ForcedUnknownMaps ??= new();
            if (!P.Config.ForcedUnknownMaps.TryGetValue(world, out var fu))
                P.Config.ForcedUnknownMaps[world] = fu = new List<uint>();
            if (!fu.Contains(territory)) fu.Add(territory);
            forcedUnknown.Add((world, territory));

            if (changed) SaveKnowledge();
            EzConfig.Save();
            PluginLog.Information($"[AutoHunt] {GetWorldNameById(world)} - 地图 {territory}"
                + $"（{GetMapName(territory)}）已重置为未识别");
        }
        catch (Exception e) { PluginLog.Warning($"[AutoHunt] 重置地图分区状态失败: {e.Message}"); }
    }

    /// <summary>服务器 World RowId → 服务器名（Excel 未就绪时返回空串）。</summary>
    public static string GetWorldNameById(uint worldId)
    {
        if (worldId == 0) return "";
        if (worldNameCache.TryGetValue(worldId, out var cached)) return cached;
        try
        {
            var name = Svc.Data.GetExcelSheet<World>().GetRow(worldId).Name.ToString();
            if (!name.IsNullOrEmpty()) worldNameCache[worldId] = name;
            return name;
        }
        catch { return ""; }
    }

    /// <summary>地图名 → TerritoryType（0 = 客户端数据里没有这张图）。</summary>
    public static uint GetTerritoryIdByMapName(string mapName)
    {
        if (mapName.IsNullOrEmpty()) return 0;
        EnsureTerritoryNameMap();
        return territoryIdByName != null && territoryIdByName.TryGetValue(mapName, out var id) ? id : 0;
    }

    private static void EnsureTerritoryNameMap()
    {
        if (territoryIdByName != null) return;
        var map = new Dictionary<string, uint>(StringComparer.Ordinal);
        try
        {
            foreach (var t in Svc.Data.GetExcelSheet<TerritoryType>())
            {
                var name = t.PlaceName.ValueNullable?.Name.ToString();
                if (name.IsNullOrEmpty()) continue;
                if (!map.ContainsKey(name)) map[name] = t.RowId; // 同名取最小 RowId（主地图先于子区域）
            }
        }
        catch (Exception e) { PluginLog.Debug($"[AutoHunt] 读取地图名表失败: {e.Message}"); }
        territoryIdByName = map;
    }

    /// <summary>某服务器上「有分区 / 无分区」的地图数量（按生效值统计，供 UI 展示）。</summary>
    public static (int LineCapable, int NonInstanced) CountStates(uint world)
    {
        if (world == 0) return (0, 0);
        EnsureKnowledgeLoaded();
        var line = 0;
        var non = 0;
        foreach (var m in InstanceMapDefaults.Maps)
        {
            var t = ResolveTerritory(m);
            if (t == 0) continue;
            switch (GetEffectiveState(world, t))
            {
                case 1: line++; break;
                case 0: non++; break;
            }
        }
        return (line, non);
    }

    /// <summary>当前服务器上已识别为有分线 / 不分线的地图数量（供 UI 展示）。</summary>
    public static int KnownInstancedCount => CountStates(GetCurrentWorldId()).LineCapable;

    public static int KnownNonInstancedCount => CountStates(GetCurrentWorldId()).NonInstanced;

    /// <summary>已有分区状态记录的服务器数量（供 UI 展示）。</summary>
    public static int KnownWorldCount
    {
        get
        {
            EnsureKnowledgeLoaded();
            // 按「服务器名」去重统计，而不是按 World RowId：
            // 客户端 World 表里存在同一服务器多行的情况（同名不同 RowId，如豆豆柴 5 个服务器各有两行），
            // 按 RowId 算会把同一台服务器重复计数（28 个服务器显示成 33 个）。
            return lineCapableTerritories.Select(k => k.World)
                .Concat(nonInstancedTerritories.Select(k => k.World))
                .Concat(manualStates.Keys.Select(k => k.World))
                .Concat(syncedWorlds.Keys)
                .Where(w => w != 0)
                .Select(GetWorldNameById)
                .Where(InstanceMapDefaults.IsCoveredWorld)
                .Distinct(StringComparer.Ordinal)
                .Count();
        }
    }

    /// <summary>地图名 → 已解析的 TerritoryType（缓存；只在解析成功时写入，数据未就绪时下次重试）。</summary>
    private static readonly Dictionary<string, uint> resolvedTerritory = new(StringComparer.Ordinal);

    /// <summary>解析地图条目对应的 TerritoryType：优先用清单里记录的 RowId（需与客户端名字对得上），
    /// 否则按名字在 TerritoryType 表里查（同名取最小 RowId）。0 = 客户端还没有这张图。</summary>
    public static uint ResolveTerritory(InstanceMapDefaults.MapEntry entry)
    {
        if (entry.Name.IsNullOrEmpty()) return entry.Territory;
        if (resolvedTerritory.TryGetValue(entry.Name, out var cached)) return cached;

        uint tid = 0;
        if (entry.Territory != 0 && GetMapName(entry.Territory) == entry.Name)
            tid = entry.Territory;
        else
            tid = GetTerritoryIdByMapName(entry.Name);
        if (tid == 0) tid = entry.Territory;
        if (tid != 0) resolvedTerritory[entry.Name] = tid;
        return tid;
    }

    /// <summary>把配置中持久化的识别记录载入内存（进程内只执行一次）。</summary>
    private static void EnsureKnowledgeLoaded()
    {
        if (knowledgeLoaded) return;
        knowledgeLoaded = true;
        try
        {
            P.Config.KnownInstancedByWorld ??= new();
            P.Config.KnownNonInstancedByWorld ??= new();
            P.Config.ManualInstanceState ??= new();
            foreach (var (world, list) in P.Config.KnownInstancedByWorld)
            {
                if (world == 0 || list == null) continue;
                foreach (var t in list)
                    if (t != 0) lineCapableTerritories.Add((world, t));
            }
            foreach (var (world, list) in P.Config.KnownNonInstancedByWorld)
            {
                if (world == 0 || list == null) continue;
                foreach (var t in list)
                    if (t != 0 && !lineCapableTerritories.Contains((world, t))) nonInstancedTerritories.Add((world, t));
            }
            foreach (var (world, dict) in P.Config.ManualInstanceState)
            {
                if (world == 0 || dict == null) continue;
                foreach (var (t, v) in dict)
                {
                    if (t == 0 || (v != 0 && v != 1)) continue;
                    manualStates[(world, t)] = v;
                }
            }
            P.Config.SyncedLineCapableByWorld ??= new();
            foreach (var (world, list) in P.Config.SyncedLineCapableByWorld)
            {
                if (world == 0 || list == null) continue;
                syncedWorlds[world] = new HashSet<uint>(list.Where(t => t != 0));
            }
            P.Config.ForcedUnknownMaps ??= new();
            foreach (var (world, list) in P.Config.ForcedUnknownMaps)
            {
                if (world == 0 || list == null) continue;
                foreach (var t in list)
                    if (t != 0) forcedUnknown.Add((world, t));
            }
            PluginLog.Information($"[AutoHunt] 地图分区状态已载入：{KnownWorldCount} 个服务器，共 "
                + $"有分线 {lineCapableTerritories.Count} / 不分线 {nonInstancedTerritories.Count}"
                + $" / 手动 {manualStates.Count} / 同步 {syncedWorlds.Count} 服"
                + $"（当前服务器 {GetCurrentWorldName()}：有分线 {KnownInstancedCount} 张 / 不分线 {KnownNonInstancedCount} 张）");
        }
        catch (Exception e)
        {
            PluginLog.Warning($"[AutoHunt] 载入副本地图识别记录失败: {e.Message}");
        }
    }

    /// <summary>把内存中的识别集合同步回配置并保存。</summary>
    private static void SaveKnowledge()
    {
        try
        {
            P.Config.KnownInstancedByWorld = lineCapableTerritories
                .GroupBy(k => k.World)
                .ToDictionary(g => g.Key, g => g.Select(k => k.Territory).Distinct().OrderBy(t => t).ToList());
            P.Config.KnownNonInstancedByWorld = nonInstancedTerritories
                .GroupBy(k => k.World)
                .ToDictionary(g => g.Key, g => g.Select(k => k.Territory).Distinct().OrderBy(t => t).ToList());
            EzConfig.Save();
        }
        catch (Exception e) { PluginLog.Warning($"[AutoHunt] 保存副本地图识别失败: {e.Message}"); }
    }

    /// <summary>记录「该服务器 + 地图有分线」并持久化；若此前被误记为不分线则一并纠正。
    /// 用户手动标记为「无分区」的地图不会被自动识别改写。</summary>
    public static void MarkLineCapable(uint territory)
    {
        if (territory == 0) return;
        EnsureKnowledgeLoaded();
        var k = K(territory);
        if (k.World == 0)
        {
            // 服务器未就绪（跨大区/读图过渡）：不记录，避免把结论写到错误的世界名下
            Dbg.Log($" 服务器未就绪，暂不记录地图 {territory} 的分线能力");
            return;
        }
        if (forcedUnknown.Contains(k))
        {
            Dbg.Log($" {GetWorldNameById(k.World)} - 地图 {territory} 已被手动重置为未识别，忽略自动识别");
            return;
        }
        if (GetManualState(k.World, territory) == 0 || GetSyncedState(k.World, territory) == 0)
        {
            Dbg.Log($" {GetWorldNameById(k.World)} - 地图 {territory} 已标记为无分区，忽略自动识别");
            return;
        }
        var changed = lineCapableTerritories.Add(k);
        if (nonInstancedTerritories.Remove(k)) changed = true;
        if (noResponseCount.Remove(k)) changed = true;
        if (!changed) return;
        SaveKnowledge();
        PluginLog.Information($"[AutoHunt] {GetWorldNameById(k.World)} - 地图 {territory} 确认为「有分线」（已记录）");
    }

    /// <summary>记录「该服务器 + 地图不分线」并持久化（有分线证据 / 手动指定的地图不会被打标）。</summary>
    public static void MarkNonInstanced(uint territory)
    {
        if (territory == 0) return;
        EnsureKnowledgeLoaded();
        var k = K(territory);
        if (k.World == 0) return;
        if (forcedUnknown.Contains(k)) return; // 用户已重置为未识别，自动识别不再插手
        if (GetManualState(k.World, territory) >= 0) return; // 用户已手动指定，自动识别不再插手
        if (GetSyncedState(k.World, territory) >= 0) return; // 文档同步已给出结论，自动识别不再插手
        if (lineCapableTerritories.Contains(k)) return;
        if (!nonInstancedTerritories.Add(k)) return;
        SaveKnowledge();
        PluginLog.Information($"[AutoHunt] {GetWorldNameById(k.World)} - 地图 {territory} 确认为「不分线」（已记录）");
    }

    /// <summary>把全部服务器的全部地图分区状态重置为「未识别」（UI「重置全部地图分区」按钮）：
    /// 手动编辑、文档同步、自动识别三份记录一起清空。</summary>
    public static void ResetAllMapStates()
    {
        knowledgeLoaded = true;
        lineCapableTerritories.Clear();
        nonInstancedTerritories.Clear();
        manualStates.Clear();
        syncedWorlds.Clear();
        forcedUnknown.Clear();
        noResponseCount.Clear();
        lastKnownLineByTerritory.Clear();
        maxLineByTerritory.Clear();
        try
        {
            P.Config.KnownInstancedByWorld.Clear();
            P.Config.KnownNonInstancedByWorld.Clear();
            P.Config.ManualInstanceState.Clear();
            P.Config.SyncedLineCapableByWorld.Clear();
            P.Config.ForcedUnknownMaps.Clear();
            P.Config.InstanceMapSyncTime = "";
            EzConfig.Save();
        }
        catch { }
        PluginLog.Information("[AutoHunt] 已重置全部地图分区状态（手动 / 同步 / 自动识别），全部回到未识别");
        Notify.Info("已把全部地图分区状态重置为未识别。");
    }

    // ===== 分区数据同步（腾讯文档 → 云端 JSON → 插件） =====

    private static readonly JsonSerializerOptions syncJsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>下载完成、等待主循环套用的同步 JSON（网络线程只下载，解析与写配置统一在主线程做）。</summary>
    private static string pendingSyncJson;
    private static string pendingSyncError;
    private static Dictionary<string, List<uint>> worldIdsByName;

    // 套用重试：刚登录 / 过图时客户端 World 表可能还没就绪，此时匹配不到服务器，
    // 直接丢弃会让用户白点一次同步。保留数据每 5 秒重试，最多 6 次（30 秒）。
    private static long syncRetryAt;
    private static int syncRetryCount;
    private const int MaxSyncRetry = 6;

    /// <summary>服务器名 → 该名字对应的全部 World RowId（客户端表里同名多行时全部返回）。</summary>
    public static IReadOnlyList<uint> GetWorldIdsByName(string worldName)
    {
        if (worldName.IsNullOrEmpty()) return Array.Empty<uint>();
        if (worldIdsByName == null)
        {
            var map2 = new Dictionary<string, List<uint>>(StringComparer.Ordinal);
            try
            {
                foreach (var w in Svc.Data.GetExcelSheet<World>())
                {
                    try
                    {
                        var n = w.Name.ToString().Trim();
                        if (n.IsNullOrEmpty()) continue;
                        if (!map2.TryGetValue(n, out var list)) map2[n] = list = new List<uint>();
                        list.Add(w.RowId);
                    }
                    catch { }
                }
            }
            catch (Exception e) { PluginLog.Warning($"[AutoHunt] 读取服务器表失败: {e.Message}"); }
            if (map2.Count > 0) worldIdsByName = map2;
        }
        return worldIdsByName != null && worldIdsByName.TryGetValue(worldName, out var ids)
            ? ids : Array.Empty<uint>();
    }

    /// <summary>从云端拉取分区数据（UI「分区数据同步」按钮）。只负责发起下载，解析与套用交给主循环。</summary>
    public static void SyncFromCloud()
    {
        if (InstanceMapSyncService.Busy)
        {
            Notify.Info("分区数据同步正在进行中…");
            return;
        }
        var url = P.Config.InstanceMapSyncUrl;
        if (url.IsNullOrEmpty())
        {
            Notify.Error("分区数据同步失败：没有配置同步地址。");
            return;
        }
        Notify.Info("正在同步分区数据…");
        InstanceMapSyncService.Fetch(url,
            text => pendingSyncJson = text,
            err => pendingSyncError = err);
    }

    /// <summary>主线程：把下载好的同步数据整服覆盖写入状态。
    /// 由 Framework_Update 每帧<b>无条件</b>调用（早于总开关闸门）——同步是纯数据操作，
    /// 一旦挂在受总开关 / 暂停门控的控制器里，就会出现「提示正在同步、状态却永远不变」。</summary>
    public static void ApplyPendingSync()
    {
        if (pendingSyncError != null)
        {
            var err = pendingSyncError;
            pendingSyncError = null;
            pendingSyncJson = null;
            syncRetryAt = 0;
            syncRetryCount = 0;
            PluginLog.Warning($"[AutoHunt] 分区数据同步失败: {err}");
            Notify.Error($"分区数据同步失败：{err}");
            return;
        }
        var json = pendingSyncJson;
        if (json == null) return;
        if (syncRetryAt != 0)
        {
            if (Environment.TickCount64 < syncRetryAt) return;
            syncRetryAt = 0;
        }

        MapSyncPayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<MapSyncPayload>(json, syncJsonOpts);
        }
        catch (Exception e)
        {
            pendingSyncJson = null;
            syncRetryCount = 0;
            PluginLog.Warning($"[AutoHunt] 分区数据解析失败: {e.Message}");
            Notify.Error($"分区数据同步失败：数据格式不对（{e.Message}）");
            return;
        }
        if (payload?.Servers == null || payload.Servers.Count == 0)
        {
            pendingSyncJson = null;
            Notify.Error("分区数据同步失败：云端返回的数据为空。");
            return;
        }

        EnsureKnowledgeLoaded();
        P.Config.SyncedLineCapableByWorld ??= new();
        var applied = 0;
        var mapMissing = 0;
        var servers = new List<string>();
        var skipped = new List<string>();

        foreach (var s in payload.Servers)
        {
            var name = s.World?.Trim();
            if (name.IsNullOrEmpty()) continue;
            var ids = GetWorldIdsByName(name);
            if (ids.Count == 0)
            {
                skipped.Add(name);
                continue;
            }

            var territories = new HashSet<uint>();
            foreach (var rawMap in s.LineCapable ?? new List<string>())
            {
                // 兼容文档里带版本号前缀的写法（如「7.0 遗产之地」）
                var mapName = rawMap?.Trim() ?? "";
                var sp = mapName.IndexOf(' ');
                if (sp > 0) mapName = mapName[(sp + 1)..].Trim();
                if (mapName.IsNullOrEmpty()) continue;

                var entry = InstanceMapDefaults.FindMap(mapName);
                var tid = entry != null ? ResolveTerritory(entry) : GetTerritoryIdByMapName(mapName);
                if (tid == 0)
                {
                    mapMissing++;
                    PluginLog.Warning($"[AutoHunt] 分区同步：{name} 的地图「{mapName}」在客户端里找不到，已跳过");
                    continue;
                }
                territories.Add(tid);
            }

            var list = territories.OrderBy(t => t).ToList();
            foreach (var id in ids)
            {
                P.Config.SyncedLineCapableByWorld[id] = new List<uint>(list);
                syncedWorlds[id] = new HashSet<uint>(list);
                // 文档同步是整服覆盖，比单张「重置为未识别」更新：
                // 不清掉这些强制标记，同步结果会被它们整片压回「未识别」
                if (P.Config.ForcedUnknownMaps.TryGetValue(id, out var fu) && fu.Count > 0)
                {
                    foreach (var t in fu) forcedUnknown.Remove((id, t));
                    P.Config.ForcedUnknownMaps.Remove(id);
                }
            }
            servers.Add($"{name}({list.Count} 张)");
            applied++;
        }

        // 一台都没匹配上：多半是刚登录 / 过图时 World 表还没就绪，留着数据等会儿再试
        if (applied == 0 && skipped.Count > 0 && syncRetryCount < MaxSyncRetry)
        {
            syncRetryCount++;
            syncRetryAt = Environment.TickCount64 + 5000;
            PendingSyncRetryNote = $"分区数据暂缓套用（服务器表未就绪），第 {syncRetryCount}/{MaxSyncRetry} 次重试";
            PluginLog.Information($"[AutoHunt] {PendingSyncRetryNote}");
            return;
        }

        pendingSyncJson = null;
        syncRetryAt = 0;
        syncRetryCount = 0;
        PendingSyncRetryNote = "";
        P.Config.InstanceMapSyncTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        EzConfig.Save();

        PluginLog.Information($"[AutoHunt] 分区数据同步已套用：{applied} 个服务器"
            + (skipped.Count > 0 ? $"；服务器未匹配 {skipped.Count} 个（{string.Join("、", skipped)}）" : "")
            + (mapMissing > 0 ? $"；地图未匹配 {mapMissing} 条" : ""));
        if (applied == 0)
        {
            Notify.Error("分区数据同步未生效：服务器一个都没匹配上（请确认游戏数据已就绪后重试）。");
            return;
        }
        Notify.Info($"分区数据同步完成：{applied} 个服务器已更新"
            + (skipped.Count > 0 ? $"（{skipped.Count} 个服务器未匹配已跳过）" : "") + "。");
    }

    /// <summary>最近一次同步重试的说明文字（供 UI 显示，无重试时为空）。</summary>
    public static string PendingSyncRetryNote { get; private set; } = "";

    private sealed class MapSyncPayload
    {
        public string Updated { get; set; }
        public int Version { get; set; }
        public List<MapSyncServer> Servers { get; set; }
    }

    private sealed class MapSyncServer
    {
        public string World { get; set; }
        public string Dc { get; set; }
        public List<string> LineCapable { get; set; }
    }


    /// <summary>地图名称（TerritoryType → PlaceName，读取失败返回空串）。</summary>
    public static string GetMapName(uint territory)
    {
        try
        {
            return Svc.Data.GetExcelSheet<TerritoryType>().GetRow(territory)
                .PlaceName.ValueNullable?.Name.ToString() ?? "";
        }
        catch { return ""; }
    }

    /// <summary>主页「本区击杀」显示文本：地图名 + 副本区（如「遗产之地1线」）；不分线/区号未知时只显示地图名。</summary>
    public static string CurrentAreaLabel()
    {
        var name = GetMapName(Svc.ClientState.TerritoryType);
        if (name.IsNullOrEmpty()) return "";
        var line = GetBestKnownInstanceId();
        return line > 0 ? $"{name}{line}线" : name;
    }

    /// <summary>当前地图的分区状态：1=有分区，0=不分区，-1=未识别（供 UI 配色）。</summary>
    public static int CurrentLineState
    {
        get
        {
            var t = Svc.ClientState.TerritoryType;
            if (t == 0) return -1;
            return GetEffectiveState(GetCurrentWorldId(), t);
        }
    }

    /// <summary>主页「副本区」卡片文案：
    /// 未识别 → 「未识别」；不分区 → 「不分区」；有分区 → 「当前副本区 / 副本区总数」（如 1 / 2）。
    /// 副本区总数取自本图已确认到达过的最高区号（游戏不对外提供真实总数）。</summary>
    public static string CurrentLineLabel()
    {
        var state = CurrentLineState;
        if (state < 0) return "未识别";
        if (state == 0) return "不分区";
        var cur = CachedCurrentInstance > 0 ? CachedCurrentInstance : GetBestKnownInstanceId();
        if (cur <= 0) return "读取中";
        var total = Math.Max(CachedInstanceCount, cur);
        return $"{cur} / {total}";
    }

    /// <summary>记录一次已知区号（原生读到 / 我方切换目标）。</summary>
    public static void NoteKnownLine(int line, uint? territory = null)
    {
        if (line <= 0) return;
        var t = territory ?? Svc.ClientState.TerritoryType;
        if (t == 0) return;
        MarkLineCapable(t);
        var k = K(t);
        if (k.World != 0) lastKnownLineByTerritory[k] = line;
    }

    /// <summary>
    /// 标记一只怪为"插件主动选中过"：该怪死亡时即使狩猎怪数据库未收录
    /// （B 级被排除/新狩猎怪未收录）也照常计入击杀数。
    /// 由 HuntController.TrackTarget 调用——怪之后即使目标丢失、流程提前结束，
    /// 死亡时仍能被 ScanKills 识别并计数。
    /// </summary>
    public static void MarkEngaged(ulong mobId)
    {
        if (mobId != 0) markedMobIds.Add(mobId);
    }

    // ===== DR 副本区切换 =====

    /// <summary>
    /// 发起 DR 副本区切换：发送 /pdr insc N 并进入等待状态。
    /// 切换期间车头坐标由 P.HeldCoordinate 暂存，完成后由主循环重放。
    /// </summary>
    public static void BeginDrSwitch(int targetLine)
    {
        if (targetLine < 1)
        {
            PluginLog.Warning($"[AutoHunt] 收到非法副本区号 {targetLine}，跳过切区");
            return;
        }
        var here = Svc.ClientState.TerritoryType;
        if (IsKnownNonInstanced(here))
        {
            // 已记录为不分线：不发指令，直接续跑（否则暂存的车头坐标会一直卡在 HeldCoordinate）
            PluginLog.Information($"[AutoHunt] 地图 {here} 已记录为不分线，跳过 /pdr insc {targetLine}，直接继续流程");
            P.SwitchInProgress = false;
            var held0 = P.HeldCoordinate;
            P.HeldCoordinate = null;
            if (held0 != null) HuntController.OnNewCoordinate(held0);
            else if (HuntController.CurrentState == HuntController.State.Teleporting) HuntController.OnArrived();
            return;
        }
        switchTargetLine = targetLine;
        switchStartLine = GetBestKnownInstanceId();
        switchTerritory = here;
        switchStartedAt = DateTime.Now;
        switchSawBetweenAreas = false;
        transitionEndedAt = DateTime.MinValue;
        drSaidNoInstance = false;
        drConfirmedSwitch = false;
        P.SwitchInProgress = true;
        P.SwitchStartTime = DateTime.Now;
        Chat.ExecuteCommand($"/pdr insc {targetLine}");
        // 未知地图：这是一次"探测"，DR 若分线正常会在一两秒内反馈「当前所在副本区为…」
        if (GetEffectiveState(GetCurrentWorldId(), here) < 0)
            Notify.Info($"正在确认当前地图是否分线（约 {NoResponseSeconds:0} 秒）…");
        else
            Notify.Info($"正在切换到 {targetLine} 号副本区（DR 快捷副本区切换）…");
        PluginLog.Information($"[AutoHunt] 已发送 /pdr insc {targetLine}（地图 {here}），等待 DR 响应");
    }

    /// <summary>
    /// 切区等待推进。返回 true = 切换流程结束（成功 / 本图不分线 / 超时），可继续后续流程。
    /// 仅在 P.SwitchInProgress 为 true 时由主循环调用。
    ///
    /// 判定原则（v2.4.0.29 起，彻底去掉"过渡即成功"的投毒路径）：
    /// - 唯一的成功证据 = 原生副本区号变成目标值，或 DR 明确反馈「当前所在副本区为…」；
    /// - 读图过渡本身<b>不算</b>切区证据（传送水晶 / 上坐骑落地都会触发过渡）；
    /// - 只有"完全没有任何过渡、没有 DR 反馈、区号也没变"才推断本图不分线，且只在探测 1 号区时如此推断
    ///   （目标是 2 号及以后时，无响应只代表"已是最后一个副本区"）。
    /// </summary>
    public static bool UpdateSwitchProgress()
    {
        if (!P.SwitchInProgress) return true;
        EnsureKnowledgeLoaded();
        var here = Svc.ClientState.TerritoryType;
        var elapsed = (DateTime.Now - switchStartedAt).TotalSeconds;

        // 切区过程中地图都换了：只可能是异常（切区不会跨地图），直接放弃且不做任何识别记录
        if (switchTerritory != 0 && here != switchTerritory)
        {
            PluginLog.Warning($"[AutoHunt] 切区过程中地图变化 {switchTerritory} → {here}，放弃本次切区判定（不记录分区信息）");
            return true;
        }

        var key = K(here);
        var native = GetNativeInstanceId();

        // 读图过渡中（DR 切区会传送/换区）：记住见过过渡，等它结束
        if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
        {
            switchSawBetweenAreas = true;
            transitionEndedAt = DateTime.MinValue;
            return false;
        }
        if (switchSawBetweenAreas && transitionEndedAt == DateTime.MinValue)
        {
            transitionEndedAt = DateTime.Now;
            PluginLog.Information($"[AutoHunt] 切区等待：读图过渡结束，等待原生副本区号刷新（当前读数 {native}，目标 {switchTargetLine}）");
        }

        // DR 反馈本图不存在可切换的副本区
        if (drSaidNoInstance)
        {
            if (switchTargetLine <= 1)
            {
                MarkNonInstanced(here);
                PluginLog.Information($"[AutoHunt] DR 反馈地图 {here} 不存在可切换的副本区，判定不分线并继续流程");
            }
            else if (key.World != 0)
            {
                // 目标 > 1：说明这张图有分线，只是已经到最后一个区了
                maxLineByTerritory[key] = Math.Max(switchTargetLine - 1, switchStartLine);
                PluginLog.Information($"[AutoHunt] DR 反馈地图 {here} 没有 {switchTargetLine} 号区（已是最后一个副本区），继续流程");
            }
            return true;
        }

        // DR 通过聊天确认切换成功（"当前所在副本区为…"）——最可靠的信号，实测约 2 秒内到达。
        if (drConfirmedSwitch)
        {
            MarkLineCapable(here);
            NoteKnownLine(switchTargetLine, here);
            if (key.World != 0) maxLineByTerritory[key] = Math.Max(maxLineByTerritory.GetValueOrDefault(key), switchTargetLine);
            if (native == switchTargetLine || elapsed > 20)
            {
                PluginLog.Information($"[AutoHunt] 副本区切换完成（DR 已确认，原生区号 {native}，耗时 {elapsed:0}s）");
                return true;
            }
            return false;
        }

        // 原生区号已等于目标：唯一的"真切换"证据（已在目标区时也算完成，无需动作）
        if (native == switchTargetLine)
        {
            MarkLineCapable(here);
            NoteKnownLine(switchTargetLine, here);
            if (key.World != 0) maxLineByTerritory[key] = Math.Max(maxLineByTerritory.GetValueOrDefault(key), switchTargetLine);
            PluginLog.Information($"[AutoHunt] 副本区切换完成（原生区号 {switchTargetLine}，耗时 {elapsed:0}s）");
            return true;
        }

        // 观察到过渡但区号没变成目标：等它刷新。超时后放弃本次判定，**不写任何识别记录**
        // （过渡可能只是传送水晶/落地，不能当作"有分线"的证据；也不能当作"不分线"的证据）。
        if (switchSawBetweenAreas && transitionEndedAt != DateTime.MinValue)
        {
            var sinceEnd = (DateTime.Now - transitionEndedAt).TotalSeconds;
            if (sinceEnd < NativeRefreshGraceSeconds) return false;
            if (native == 0 && sinceEnd < NativeLoadingGraceSeconds) return false; // 分线数据还在加载
            PluginLog.Warning($"[AutoHunt] 副本区切换：观察到读图过渡但区号仍为 {native}（目标 {switchTargetLine}），"
                + "判定为传送/落地过渡而非切区，本次不记录分区信息，继续流程");
            return true;
        }

        // 完全无过渡 + 无 DR 反馈 + 区号未变
        if (elapsed > NoResponseSeconds)
        {
            // 已有分区状态（手动 / 自动识别 / 文档默认）：不需要自动识别，DR 没反应就照常继续，
            // 绝不再拿"无响应"去改写已有结论。
            var known = GetEffectiveState(key.World, here);
            if (known >= 0)
            {
                PluginLog.Information($"[AutoHunt] /pdr insc {switchTargetLine} 无响应，但地图 {here} 已有分区状态"
                    + $"（{SourceText(known)}），不再自动识别，继续流程");
                return true;
            }

            if (switchTargetLine > 1)
            {
                // 目标 > 1 却没有反应：这张图是分线的，只是没有下一个区
                if (key.World != 0) maxLineByTerritory[key] = Math.Max(switchStartLine, 1);
                PluginLog.Information($"[AutoHunt] /pdr insc {switchTargetLine} 无响应：地图 {here} 已是最后一个副本区（{switchStartLine}），继续流程");
                return true;
            }

            var n = noResponseCount.TryGetValue(key, out var c) ? c + 1 : 1;
            noResponseCount[key] = n;
            if (n >= NoResponseThreshold)
            {
                MarkNonInstanced(here);
                PluginLog.Information($"[AutoHunt] /pdr insc 1 无响应（第 {n} 次），地图 {here} 判定为不分线并已记录，继续流程");
                Notify.Info("当前地图不分副本区，直接前往车头坐标");
            }
            else
            {
                PluginLog.Information($"[AutoHunt] /pdr insc 1 无响应（第 {n}/{NoResponseThreshold} 次），地图 {here} 暂按不分线处理（再确认一次后永久记录）");
                Notify.Info("当前地图未检测到可切换的副本区，直接前往车头坐标");
            }
            return true;
        }

        if (elapsed > SwitchTimeoutSeconds)
        {
            PluginLog.Warning($"[AutoHunt] 副本区切换超过 {SwitchTimeoutSeconds:0} 秒未完成，放弃等待并继续流程;"
                + "请确认已安装 Daily Routines 并启用「快捷副本区切换」模块");
            Notify.Error("副本区切换超时，已跳过并继续流程。请确认 DR 插件已启用「快捷副本区切换」模块。");
            return true;
        }

        return false;
    }

    /// <summary>
    /// 监听 DR（Daily Routines）对 /pdr insc 的聊天反馈。
    /// 由 ChatMessageHandler 对每条聊天消息调用（不受车头过滤影响）。
    /// 实测 DR 成功切区时会输出「当前所在副本区为“遗产之地”。」——这是最可靠的切换成功信号。
    /// 注意：只有"我们自己发起的切区正在进行中"才采信，否则无法区分是别的插件/玩家触发
    /// 还是 DR 进图自动播报，会把任意地图误标成"有分线"（v2.4.0.28 前的投毒路径之一）。
    /// </summary>
    public static void OnChatFeedback(IHandleableChatMessage cm)
    {
        var text = string.Concat(cm.Message.Payloads.OfType<TextPayload>().Select(p => p.Text));
        if (text.IsNullOrEmpty()) return;
        if (!text.Contains("副本") && !text.Contains("insc") && !text.Contains("切换")) return;

        // 非调试模式下低频记录，便于从日志核对 DR 的实际反馈措辞
        if (!P.Config.Debug && EzThrottler.Throttle("WYDrFeedback", 5000))
            PluginLog.Information($"[AutoHunt] DR/切区相关反馈: {text}");
        Dbg.Log($" DR/切区相关反馈: {text}");

        if (!P.SwitchInProgress) return; // 不在切区流程中：只记录，不改识别
        var here = Svc.ClientState.TerritoryType;
        if (switchTerritory != 0 && here != switchTerritory) return;

        // 成功反馈（当前所在副本区为…）
        if (text.Contains("所在副本区") || text.Contains("当前副本区"))
        {
            if (!drConfirmedSwitch)
                PluginLog.Information($"[AutoHunt] DR 反馈已确认副本区（目标 {switchTargetLine}）: {text}");
            drConfirmedSwitch = true;
            return;
        }

        // 不存在可切换的副本区（本图不分线）。措辞按 DR 实际输出宽匹配。
        if (text.Contains("不存在") || text.Contains("不支持") || text.Contains("没有可") || text.Contains("无法切换"))
        {
            drSaidNoInstance = true;
        }
    }

    /// <summary>未识别地图的探测时间戳（同一「服务器+地图」60 秒内只探测一次，避免反复刷指令）。</summary>
    private static readonly Dictionary<(uint World, uint Territory), DateTime> probeTimes = new();

    /// <summary>是否允许对这张图发起探测（节流）。</summary>
    private static bool CanProbeNow(uint territory)
    {
        var k = K(territory);
        if (k.World == 0) return false;
        var now = DateTime.Now;
        if (probeTimes.TryGetValue(k, out var last) && (now - last).TotalSeconds < 60) return false;
        probeTimes[k] = now;
        return true;
    }

    /// <summary>
    /// 击杀已满且车头新坐标仍在本地图 → 安排「传送最近水晶 → /pdr insc 当前区号+1」。
    /// 条件满足时设置 TeleportTo 与 HeldCoordinate 并返回 true；否则返回 false 走普通坐标流程。
    /// </summary>
    public static bool TryBeginSameMapSwitch(TargetPosition tp)
    {
        if (!P.Config.Enabled || !P.Config.AutoInstance) return false;
        if (P.SwitchInProgress || (P.TeleportTo != null && P.TeleportTo.SwitchInstance > 0)) return false;
        if (tp == null || tp.TerritoryId != Svc.ClientState.TerritoryType) return false;
        if (!IsKillCountFull) return false;
        if (IsKnownNonInstanced(tp.TerritoryId)) return false;

        var cur = GetBestKnownInstanceId();
        if (cur < 1)
        {
            // 分区状态未识别：发一次 /pdr insc 1 探测——DR 有反馈「当前所在副本区」即判有分区，
            // 连续无响应则判不分线并记录（探测完由主循环重放 HeldCoordinate 继续流程）。
            var st = GetEffectiveState(K(tp.TerritoryId).World, tp.TerritoryId);
            if (st < 0 && CanProbeNow(tp.TerritoryId))
            {
                P.HeldCoordinate = tp;
                BeginDrSwitch(1);
                PluginLog.Information($"[AutoHunt] 地图 {tp.TerritoryId} 分区状态未识别：发起探测（/pdr insc 1）");
                return true;
            }
            Dbg.Log(" 击杀已满且车头坐标在本图，但读不到当前副本区号（原生=0 且无历史记录），无法安排切区");
            return false;
        }

        // 已确认本图最高副本区（DR 反馈过"No more instances"/切到顶）：
        // 不再切区——车头接下来大概率带去下一地图，直接前往坐标即可，
        // 也避免对不存在的「下一区」发 /pdr insc 空转
        // DR 已明确反馈过"没有下一个副本区"：同样不再重试，避免每个车头坐标都传送水晶空转
        if (maxLineByTerritory.TryGetValue(K(tp.TerritoryId), out var maxLine) && maxLine > 1 && cur >= maxLine)
        {
            Dbg.Log($" 已确认本图最高副本区为 {maxLine}（当前 {cur}），跳过切区，直接前往车头坐标");
            return false;
        }

        var next = cur + 1;
        P.HeldCoordinate = tp;
        P.TeleportTo = new ArrivalData
        {
            Aetheryte = tp.NearestAetheryte,
            Territory = tp.TerritoryId,
            SwitchInstance = next,
            FromTerritory = Svc.ClientState.TerritoryType,
        };
        HuntController.Reset();
        PluginLog.Information($"[AutoHunt] 击杀已满（{KillCount}/{P.Config.KillsPerInstance}）且车头新坐标仍在本地图："
            + $"先传送至 {tp.AetheryteName}，到达后 /pdr insc {next}（当前 {cur} 号区）");
        Notify.Info($"本区击杀已满，传送 {tp.AetheryteName} 后切换到 {next} 号副本区…");
        return true;
    }

    public static void Update()
    {
        EnsureKnowledgeLoaded();
        // 注意：分区数据同步的套用（ApplyPendingSync）不在这里——它由 Framework_Update
        // 在总开关闸门之前无条件调用，避免总开关关闭时点了同步却毫无反应。

        // 服务器变化检测：跨大区/跨服后，原生区号与识别记录都按新服务器重新计算
        var worldNow = GetCurrentWorldId();
        if (worldNow != 0 && worldNow != lastWorldId)
        {
            if (lastWorldId != 0)
                PluginLog.Information($"[AutoHunt] 服务器变更：{lastWorldId} → {worldNow}（{GetCurrentWorldName()}），"
                    + $"副本区识别按服务器隔离（本服务器：有分线 {KnownInstancedCount} 张 / 不分线 {KnownNonInstancedCount} 张）");
            lastWorldId = worldNow;
            lastInstanceId = 0;
        }

        // 副本区变化检测（只认非 0 读数变化；0 只是数据未就绪，不代表换区）。
        // 击杀数按「地图+副本区」分桶保存，换区不清零——仅清理对象去重集合
        //（换区后对象表已刷新，对象 ID 可能被复用）。
        var uiState = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance();
        if (uiState != null)
        {
            var instId = uiState->PublicInstance.InstanceId;
            if (instId != 0 && instId != lastInstanceId)
            {
                var prev = lastInstanceId;
                lastInstanceId = instId;
                var territory = Svc.ClientState.TerritoryType;
                // 读到非 0 区号 = 该「服务器 + 地图」确有分线（记录证据 + 记住当前区号，并持久化）
                MarkLineCapable(territory);
                var k = (worldNow, territory);
                if (worldNow != 0) lastKnownLineByTerritory[k] = (int)instId;
                engagedMobIds.Clear();
                countedMobIds.Clear();
                skippedMobIds.Clear();
                markedMobIds.Clear();
                if (prev != 0)
                    PluginLog.Information($"[AutoHunt] 副本区已切换：{prev} → {instId}"
                        + $"（当前桶击杀 {GetBucketCount(territory, (int)instId)}/{P.Config.KillsPerInstance}，计数分桶保留）");
                else
                    PluginLog.Information($"[AutoHunt] 进入副本区 {instId}（当前桶击杀 {GetBucketCount(territory, (int)instId)}/{P.Config.KillsPerInstance}）");
            }
        }

        // 扫描战斗对象，统计玩家参与击杀的怪物（250ms 一次足够）
        if (EzThrottler.Throttle("WYKillScan", 250))
        {
            ScanKills();
        }

        // 定期刷新副本区信息缓存（仅供 UI 显示）
        if (EzThrottler.Throttle("WYInstanceCache", 2000))
        {
            cachedCurrentInstance = GetBestKnownInstanceId();
            cachedInstanceCount = maxLineByTerritory.TryGetValue((worldNow, Svc.ClientState.TerritoryType), out var ml)
                ? ml : 0;
        }
    }

    private static int GetBucketCount(uint territory, int line)
        => killCounts.TryGetValue((territory, line), out var v) ? v : 0;

    /// <summary>
    /// 扫描周围战斗对象：标记玩家参与的怪物，检测其死亡并计数。
    /// 参与判定（满足任一）：
    ///  - 怪物是自己的当前目标（我们正在打它）；
    ///  - 怪物的目标是玩家自己 / 队友 / 玩家的宠物或陆行鸟。
    /// 计数规则：只有狩猎怪（HuntMobDatabase 判定）的击杀才计入副本区切换计数。
    /// </summary>
    private static void ScanKills()
    {
        if (!P.Config.Enabled || !Player.Available) return;

        var me = Player.Object;
        if (me == null) return;
        ulong myId = me.GameObjectId;

        // 收集「我方阵营」的对象 ID：自己 + 队友 + 自己的宠物/陆行鸟
        var allyIds = new HashSet<ulong> { myId };
        foreach (var member in Svc.Party)
        {
            if (member.GameObject != null)
            {
                allyIds.Add(member.GameObject.GameObjectId);
            }
        }
        foreach (var obj in Svc.Objects)
        {
            if (obj is IBattleNpc pet && pet.OwnerId == myId)
            {
                allyIds.Add(pet.GameObjectId);
            }
        }

        ulong myTargetId = Svc.Targets.Target?.GameObjectId ?? 0;

        foreach (var obj in Svc.Objects)
        {
            if (obj is not IBattleNpc npc) continue;

            if (!npc.IsDead)
            {
                // 存活：判断是否为玩家参与的战斗对象
                bool engaged = npc.GameObjectId == myTargetId
                    || allyIds.Contains(npc.TargetObjectId);
                if (engaged) engagedMobIds.Add(npc.GameObjectId);
            }
            else
            {
                // 死亡：若之前参与过且未评估 → 尝试计数。
                if (engagedMobIds.Contains(npc.GameObjectId)
                    && !countedMobIds.Contains(npc.GameObjectId)
                    && !skippedMobIds.Contains(npc.GameObjectId))
                {
                    // 插件主动选中过的怪（marked）即使数据库未收录也计数
                    OnMobKilled(npc.GameObjectId, npc.NameId, markedMobIds.Contains(npc.GameObjectId));
                }
            }
        }

        // 调试：每 3 秒汇总一次扫描结果，能直接区分「参与判定没命中」/「不是狩猎怪」/「区号读不到」。
        if (P.Config.Debug && EzThrottler.Throttle("WYScanDiag", 3000))
        {
            var aliveEngaged = 0;
            var huntAlive = 0;
            var deadPending = 0;
            foreach (var o in Svc.Objects)
            {
                if (o is not IBattleNpc b) continue;
                if (b.IsDead)
                {
                    if (engagedMobIds.Contains(b.GameObjectId)
                        && !countedMobIds.Contains(b.GameObjectId)
                        && !skippedMobIds.Contains(b.GameObjectId)) deadPending++;
                    continue;
                }
                if (engagedMobIds.Contains(b.GameObjectId)) aliveEngaged++;
                if (HuntMobDatabase.IsHuntMob(b.NameId, P.Config.IncludeBRank)) huntAlive++;
            }
            var territory = Svc.ClientState.TerritoryType;
            var line = GetBestKnownInstanceId();
            Dbg.Log($"击杀扫描汇总: 参与中存活 {aliveEngaged} 只 / 待计数尸体 {deadPending} 具 / 视野内狩猎怪 {huntAlive} 只"
                + $" | 本桶击杀 {GetBucketCount(territory, line)}/{P.Config.KillsPerInstance}（地图 {territory} {line}号区）"
                + $" | 原生副本区={GetNativeInstanceId()} | 区号={cachedCurrentInstance}/已知最多{cachedInstanceCount}区"
                + $" | 切区中={P.SwitchInProgress}（目标 {switchTargetLine}）"
                + $" | 当前目标={(Svc.Targets.Target?.Name.TextValue ?? "无")} | HuntState={HuntController.CurrentState}");
        }

        // 防止集合无限增长：定期清理已消失的对象
        if (countedMobIds.Count > 200)
        {
            countedMobIds.RemoveWhere(id => Svc.Objects.FirstOrDefault(o => o.GameObjectId == id) == null);
            skippedMobIds.RemoveWhere(id => Svc.Objects.FirstOrDefault(o => o.GameObjectId == id) == null);
            engagedMobIds.RemoveWhere(id => !Svc.Objects.Any(o => o.GameObjectId == id));
            markedMobIds.RemoveWhere(id => !Svc.Objects.Any(o => o.GameObjectId == id));
        }
    }

    /// <summary>
    /// 一只玩家参与的怪物被击杀后调用。
    /// 计入当前「地图 + 副本区」桶。击杀满后不再原地清零——等车头下一坐标：
    /// 坐标仍在本图 → 传送水晶后 /pdr insc 下一区；坐标在别的地图 → 正常传送，到达后 /pdr insc 1。
    /// </summary>
    public static void OnMobKilled(ulong mobId = 0, uint nameId = 0, bool forceCount = false)
    {
        // 去重：同一只怪不重复计数
        if (mobId != 0)
        {
            if (countedMobIds.Contains(mobId)) return;
            // 曾经被 ScanKills 评估为"不计数"的怪，若插件主动选中过（forceCount）则照常补计
            if (!forceCount && skippedMobIds.Contains(mobId)) return;
        }

        // 只有狩猎怪才计入副本区切换计数
        bool isHunt = nameId != 0 && HuntMobDatabase.IsHuntMob(nameId, P.Config.IncludeBRank);
        // nameId=0 时（HuntController 路径，目标已丢失无法获取 NameId）
        // 回退：假设是狩猎怪（HuntController 只会选中狩猎怪）
        bool countAsHunt = forceCount || isHunt || nameId == 0;

        if (!countAsHunt)
        {
            if (mobId != 0) skippedMobIds.Add(mobId);
            Dbg.Log($" 非狩猎怪击杀，不计入副本区计数 (NameId={nameId})");
            return;
        }

        if (mobId != 0) countedMobIds.Add(mobId);

        var territory = Svc.ClientState.TerritoryType;
        var line = GetBestKnownInstanceId();
        var key = (territory, line);
        var count = GetBucketCount(territory, line) + 1;
        killCounts[key] = count;

        // 击杀计数是低频且最关键的事件：无条件写 Information 级日志（不受 Dalamud 日志级别影响）
        var areaText = line > 0 ? $"{line}号区" : "区号未知";
        PluginLog.Information($"[AutoHunt] 击杀计数: {count}/{P.Config.KillsPerInstance}"
            + $" (地图 {territory} {areaText}, NameId={nameId}, forceCount={forceCount})");

        if (!P.Config.AutoInstance) return;
        if (count < P.Config.KillsPerInstance) return;

        // 只在恰好攒满那一刻提示一次（计数继续累积时不重复刷屏）
        if (count > P.Config.KillsPerInstance) return;

        Notify.Info($"本区击杀已满（{count}/{P.Config.KillsPerInstance}），等待车头下一坐标后切换副本区…");
        PluginLog.Information("[AutoHunt] 本区击杀已满：车头下一坐标仍在本图则传送水晶后 /pdr insc 下一区；坐标在其他地图则正常传送（到达后 /pdr insc 1）");
    }

    /// <summary>暂停恢复补偿：把暂停时长加到切区等待的计时起点上。</summary>
    public static void CompensatePause(long pauseMs)
    {
        if (switchStartedAt != DateTime.MinValue) switchStartedAt += TimeSpan.FromMilliseconds(pauseMs);
    }

    /// <summary>重置副本区记录（关闭总开关 / /ah reset）：清零所有击杀数与切区状态。
    /// 不清 lineCapableTerritories / nonInstancedTerritories——"哪些地图有分线"是游戏世界的事实。</summary>
    public static void Reset()
    {
        killCounts.Clear();
        lastInstanceId = 0;
        switchTargetLine = 0;
        switchTerritory = 0;
        switchStartedAt = DateTime.MinValue;
        switchSawBetweenAreas = false;
        transitionEndedAt = DateTime.MinValue;
        drSaidNoInstance = false;
        drConfirmedSwitch = false;
        lastKnownLineByTerritory.Clear();
        maxLineByTerritory.Clear();
        engagedMobIds.Clear();
        countedMobIds.Clear();
        skippedMobIds.Clear();
        markedMobIds.Clear();
    }
}
