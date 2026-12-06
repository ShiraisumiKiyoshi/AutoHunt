namespace AutoHunt;

/// <summary>
/// 地图分区状态的地图清单（来源：腾讯文档《FF14 国服全量地图表》→「传送列表地图」工作表）：
/// 游戏「传送」菜单里可选的 62 张地图，按版本号 2.0 ~ 7.0 分组（顺序 = 传送列表顺序）。
///
/// 分区状态没有内置默认结论——全部从「未识别」起步，由三条途径写入：
///   1) 手动编辑（「编辑地图分区状态」弹窗，单张设置，优先级最高）
///   2) 分区数据同步（从云端拉取腾讯文档维护的分区结果，整服覆盖）
///   3) 自动探测（状态为未识别的地图，进图后击杀满时探测一次）
/// </summary>
internal static class InstanceMapDefaults
{
    public sealed record MapEntry(string Name, string Version, uint Territory);

    /// <summary>62 张传送列表地图（Name=地图名，Version=版本号，Territory=该图 TerritoryType RowId）。</summary>
    public static readonly MapEntry[] Maps =
    {
        new("利姆萨·罗敏萨下层甲板", "2.0", 129),
        new("乌尔达哈现世回廊", "2.0", 130),
        new("格里达尼亚新街", "2.0", 132),
        new("中拉诺西亚", "2.0", 134),
        new("拉诺西亚低地", "2.0", 135),
        new("东拉诺西亚", "2.0", 137),
        new("西拉诺西亚", "2.0", 138),
        new("拉诺西亚高地", "2.0", 139),
        new("西萨纳兰", "2.0", 140),
        new("中萨纳兰", "2.0", 141),
        new("金碟游乐场", "2.0", 144),
        new("东萨纳兰", "2.0", 145),
        new("南萨纳兰", "2.0", 146),
        new("北萨纳兰", "2.0", 147),
        new("黑衣森林中央林区", "2.0", 148),
        new("黑衣森林东部林区", "2.0", 152),
        new("黑衣森林南部林区", "2.0", 153),
        new("黑衣森林北部林区", "2.0", 154),
        new("库尔札斯中央高地", "2.0", 155),
        new("摩杜纳", "2.0", 156),
        new("拉诺西亚外地", "2.0", 180),
        new("狼狱停船场", "2.0", 250),
        new("库尔札斯西部高地", "3.0", 397),
        new("龙堡参天高地", "3.0", 398),
        new("翻云雾海", "3.0", 400),
        new("阿巴拉提亚云海", "3.0", 401),
        new("魔大陆阿济兹拉", "3.0", 402),
        new("伊修加德基础层", "3.0", 418),
        new("田园郡", "3.0", 478),
        new("基拉巴尼亚边区", "4.0", 612),
        new("红玉海", "4.0", 613),
        new("延夏", "4.0", 614),
        new("基拉巴尼亚山区", "4.0", 620),
        new("基拉巴尼亚湖区", "4.0", 621),
        new("太阳神草原", "4.0", 622),
        new("黄金港", "4.0", 628),
        new("神拳痕", "4.0", 635),
        new("多玛飞地", "4.0", 759),
        new("雷克兰德", "5.0", 813),
        new("珂露西亚岛", "5.0", 814),
        new("安穆·艾兰", "5.0", 815),
        new("伊尔美格", "5.0", 816),
        new("拉凯提卡大森林", "5.0", 817),
        new("黑风海", "5.0", 818),
        new("水晶都", "5.0", 819),
        new("游末邦", "5.0", 820),
        new("迷津", "6.0", 956),
        new("萨维奈岛", "6.0", 957),
        new("加雷马", "6.0", 958),
        new("叹息海", "6.0", 959),
        new("天外天垓", "6.0", 960),
        new("厄尔庇斯", "6.0", 961),
        new("旧萨雷安", "6.0", 962),
        new("拉札罕", "6.0", 963),
        new("图莱尤拉", "7.0", 1185),
        new("九号解决方案", "7.0", 1186),
        new("奥阔帕恰山", "7.0", 1187),
        new("克扎玛乌卡湿地", "7.0", 1188),
        new("亚克特尔树海", "7.0", 1189),
        new("夏劳尼荒野", "7.0", 1190),
        new("遗产之地", "7.0", 1191),
        new("活着的记忆", "7.0", 1192),
    };

    /// <summary>资料片版本号（弹窗筛选用，从旧到新）。</summary>
    public static readonly string[] Versions = { "2.0", "3.0", "4.0", "5.0", "6.0", "7.0" };

    /// <summary>国服大区 → 服务器名单。
    /// 顺序 = 游戏「跨界传送」窗口的排列顺序（大区从左到右，各区内服务器从上到下），
    /// 「跨区」时间表服务器下拉框与「编辑地图分区状态」都按本顺序展示。</summary>
    public static readonly (string Dc, string[] Servers)[] DcServers =
    {
        ("陆行鸟", new[] { "拉诺西亚", "幻影群岛", "神意之地", "萌芽池", "红玉海", "宇宙和音", "沃仙曦染", "晨曦王座" }),
        ("莫古力", new[] { "潮风亭", "神拳痕", "白银乡", "白金幻象", "旅人栈桥", "拂晓之间", "龙巢神殿", "梦羽宝境" }),
        ("猫小胖", new[] { "紫水栈桥", "延夏", "静语庄园", "摩杜纳", "海猫茶屋", "柔风海湾", "琥珀原" }),
        ("豆豆柴", new[] { "水晶塔", "银泪湖", "太阳海岸", "伊修加德", "红茶川" }),
    };

    /// <summary>国服全部服务器（4 个大区共 28 个）。</summary>
    public static readonly string[] Servers =
        DcServers.SelectMany(d => d.Servers).ToArray();

    private static readonly HashSet<string> coveredWorlds = new(Servers, StringComparer.Ordinal);

    /// <summary>地图名 → 条目（同名只保留第一条，传送列表里本来就没有重名）。</summary>
    private static readonly Dictionary<string, MapEntry> byName =
        Maps.GroupBy(m => m.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    /// <summary>该服务器是否为国服 28 个服务器之一。</summary>
    public static bool IsCoveredWorld(string worldName)
        => !worldName.IsNullOrEmpty() && coveredWorlds.Contains(worldName);

    /// <summary>按服务器名查所属大区；不在国服 28 服名单里返回 null（如国际服）。
    /// 统计上报用它而不是 World 表的 DataCenter 引用——后者在部分服务器行上失效，
    /// 会把豆豆柴 / 莫古力 / 猫小胖 的服务器错报成「陆行鸟」。</summary>
    public static string FindDataCenter(string worldName)
    {
        if (worldName.IsNullOrEmpty()) return null;
        foreach (var (dc, servers) in DcServers)
            if (servers.Contains(worldName, StringComparer.Ordinal))
                return dc;
        return null;
    }

    /// <summary>按地图名查条目（不存在返回 null）。</summary>
    public static MapEntry? FindMap(string mapName)
        => !mapName.IsNullOrEmpty() && byName.TryGetValue(mapName, out var e) ? e : null;

    /// <summary>地图名是否在本表内。</summary>
    public static bool IsKnownMap(string mapName)
        => !mapName.IsNullOrEmpty() && byName.ContainsKey(mapName);

    /// <summary>某版本号下的地图（按传送列表顺序）。</summary>
    public static IEnumerable<MapEntry> MapsOfVersion(string version)
        => Maps.Where(m => m.Version == version);
}
