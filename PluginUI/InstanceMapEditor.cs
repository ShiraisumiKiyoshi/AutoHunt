using ImGui = Dalamud.Bindings.ImGui.ImGui;
using Dalamud.Bindings.ImGui;

namespace AutoHunt.PluginUI;

/// <summary>
/// 「编辑地图分区状态」弹窗（狩猎页）：按「大区 → 服务器 → 版本号」浏览该版本号下的地图，
/// 逐张设置该服务器上是否有副本区（有 / 无 / 重置三选一）。
///
/// 地图清单来自腾讯文档《FF14 国服全量地图表》的「传送列表地图」工作表（游戏传送菜单里的 62 张图）。
/// 初始状态全部为「未识别」，由三条途径写入：
///   1) 本弹窗手动设置（优先级最高）
///   2) 「分区数据同步」按钮从云端拉取腾讯文档维护的结果（整服覆盖）
///   3) 未识别的地图进图后击杀满时自动探测一次
/// </summary>
public partial class MainWindow
{
    private const string EditMapPopupId = "编辑地图分区状态###autoHuntEditMap";

    private bool editMapOpen;
    private bool editMapRequested;
    private uint editWorldSel;
    private string editDcSel = "";
    private string editVersionSel = "";

    private static List<(string Dc, List<(uint Id, string Name)> Worlds)> editWorldTree;

    private static List<(string Dc, List<(uint Id, string Name)> Worlds)> GetWorldTree()
    {
        if (editWorldTree != null) return editWorldTree;

        // 构建规则：大区与服务器名单以 InstanceMapDefaults.DcServers 为准（固定名单）。
        // 不依赖 World 表的 DataCenter 字段——游戏更新后该字段已无法区分国服四大区，
        // 会导致弹窗里只剩「陆行鸟」一个大区；现在只按服务器名去 World 表里查 RowId
        //（手动设置按 RowId 保存，同名行取 RowId 最大的那一行，即当前在用的新行）。
        var byName = new Dictionary<string, uint>(StringComparer.Ordinal);
        var failed = 0;
        try
        {
            // 逐行容错：客户端数据里存在占位/损坏的世界行，单行读取异常不能让整张表报废
            foreach (var w in Svc.Data.GetExcelSheet<World>())
            {
                try
                {
                    var name = w.Name.ToString().Trim();
                    if (name.IsNullOrEmpty()) continue;
                    if (!byName.TryGetValue(name, out var old) || w.RowId > old)
                        byName[name] = w.RowId;
                }
                catch { failed++; }
            }
        }
        catch (Exception e)
        {
            PluginLog.Warning($"[AutoHunt] 读取服务器列表失败: {e.Message}");
        }
        if (failed > 0)
            PluginLog.Warning($"[AutoHunt] 读取服务器表时有 {failed} 行异常（已跳过，不影响其他服务器）");

        // 客户端数据还没就绪时不留空缓存，下次重试
        if (byName.Count == 0) return new List<(string Dc, List<(uint Id, string Name)> Worlds)>();

        var result = new List<(string Dc, List<(uint Id, string Name)> Worlds)>();
        var missing = new List<string>();
        var total = 0;
        foreach (var (dc, servers) in InstanceMapDefaults.DcServers)
        {
            var worlds = new List<(uint Id, string Name)>();
            foreach (var s in servers)
            {
                if (byName.TryGetValue(s, out var id)) worlds.Add((id, s));
                else missing.Add($"{dc}-{s}");
            }
            if (worlds.Count > 0)
            {
                result.Add((dc, worlds));
                total += worlds.Count;
            }
        }

        if (missing.Count > 0)
            PluginLog.Warning("[AutoHunt] 编辑地图分区状态：以下服务器未在游戏数据中找到，已跳过：" + string.Join("、", missing));

        if (total == 0)
        {
            PluginLog.Warning("[AutoHunt] 国服服务器名一个都没匹配上，编辑地图分区状态暂不可用");
            return new List<(string Dc, List<(uint Id, string Name)> Worlds)>();
        }

        PluginLog.Information("[AutoHunt] 编辑地图分区状态："
            + string.Join("，", result.Select(t => $"{t.Dc} {t.Worlds.Count} 服"))
            + $"（共 {total} 个服务器"
            + (missing.Count > 0 ? "；未匹配：" + string.Join("、", missing) : "")
            + "）");

        editWorldTree = result;
        return result;
    }

    private void ResetEditorSelection()
    {
        var tree = GetWorldTree();
        if (tree.Count == 0)
        {
            editWorldSel = 0;
            editDcSel = "";
            editVersionSel = InstanceMapDefaults.Versions[^1];
            return;
        }

        var curWorld = InstanceController.GetCurrentWorldId();
        var worldExists = tree.Any(d => d.Worlds.Any(w => w.Id == curWorld));
        editDcSel = worldExists
            ? tree.First(d => d.Worlds.Any(w => w.Id == curWorld)).Dc
            : tree[0].Dc;
        editWorldSel = worldExists
            ? curWorld
            : tree.First(d => d.Dc == editDcSel).Worlds.First().Id;

        // 默认定位到当前地图所属版本号
        var curMap = InstanceController.GetMapName(Svc.ClientState.TerritoryType);
        var entry = InstanceMapDefaults.FindMap(curMap);
        editVersionSel = entry != null ? entry.Version : InstanceMapDefaults.Versions[^1];
    }

    private void DrawInstanceMapEditor()
    {
        if (editMapRequested)
        {
            editMapRequested = false;
            ResetEditorSelection();
            ImGui.OpenPopup(EditMapPopupId);
        }
        if (!editMapOpen) return;

        ImGui.SetNextWindowSize(new Vector2(700, 540), ImGuiCond.Appearing);
        if (!ImGui.BeginPopupModal(EditMapPopupId, ref editMapOpen,
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse))
            return;

        var tree = GetWorldTree();
        if (tree.Count == 0)
        {
            ImGui.TextColored(ColAmber, "读不到客户端的大区/服务器数据，请登录角色后重试。");
            ImGui.Dummy(new Vector2(0, 8));
            ImGui.PushStyleColor(ImGuiCol.Button, ColAccent);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Rgba(ColAccent, 0.85f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, Rgba(ColAccent, 0.7f));
            ImGui.PushStyleColor(ImGuiCol.Text, C(10, 18, 26, 255));
            if (ImGui.Button("关闭", new Vector2(100, 0))) editMapOpen = false;
            ImGui.PopStyleColor(4);
            ImGui.EndPopup();
            return;
        }

        ImGui.TextColored(ColSub, "选择大区 / 服务器 / 版本号，逐张设置该服务器上是否有副本区。");
        ImGui.TextColored(ColSub, "地图清单来自腾讯文档的「传送列表地图」工作表；默认全部为「未识别」。");
        ImGui.Dummy(new Vector2(0, 4));

        // 与主窗口一致的控件配色（按钮不推色会走到 Dalamud 主题默认色，与改版窗口风格不符）
        ImGui.PushStyleColor(ImGuiCol.Button, C(255, 255, 255, 18));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, C(255, 255, 255, 31));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, C(255, 255, 255, 41));
        ImGui.PushStyleColor(ImGuiCol.TableHeaderBg, C(255, 255, 255, 14));
        ImGui.PushStyleColor(ImGuiCol.TableBorderStrong, C(255, 255, 255, 22));
        ImGui.PushStyleColor(ImGuiCol.TableBorderLight, C(255, 255, 255, 12));
        const int styledPops = 6;

        // ===== 大区 =====
        ImGui.SetNextItemWidth(150);
        if (ImGui.BeginCombo("##editDc", editDcSel))
        {
            foreach (var (dc, worlds) in tree)
            {
                if (ImGui.Selectable(dc, dc == editDcSel))
                {
                    editDcSel = dc;
                    editWorldSel = worlds.FirstOrDefault().Id;
                }
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("大区");

        // ===== 服务器 =====
        ImGui.SameLine(0, 8);
        var dcEntry = tree.FirstOrDefault(d => d.Dc == editDcSel);
        var dcWorlds = dcEntry.Worlds ?? new List<(uint Id, string Name)>();
        var worldName = dcWorlds.FirstOrDefault(w => w.Id == editWorldSel).Name ?? "（请选择）";
        ImGui.SetNextItemWidth(170);
        if (ImGui.BeginCombo("##editWorld", worldName))
        {
            foreach (var (id, name) in dcWorlds)
            {
                if (ImGui.Selectable(name, id == editWorldSel))
                    editWorldSel = id;
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("服务器（同一张图在不同服务器结论可以不同）");

        // ===== 版本号 =====
        ImGui.SameLine(0, 8);
        ImGui.SetNextItemWidth(110);
        if (ImGui.BeginCombo("##editVersion", editVersionSel))
        {
            foreach (var v in InstanceMapDefaults.Versions)
            {
                if (ImGui.Selectable(v, v == editVersionSel))
                    editVersionSel = v;
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("地图版本号");

        ImGui.Dummy(new Vector2(0, 6));

        // ===== 地图表 =====
        var maps = InstanceMapDefaults.MapsOfVersion(editVersionSel).ToList();
        ImGui.BeginChild("##editMapList", new Vector2(-1, -ImGui.GetFrameHeightWithSpacing() * 2.2f), true);
        var configured = 0;
        if (ImGui.BeginTable("##editMapTable", 3,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("地图", ImGuiTableColumnFlags.WidthFixed, 210);
            ImGui.TableSetupColumn("分区情况", ImGuiTableColumnFlags.WidthFixed, 130);
            ImGui.TableSetupColumn("操作");
            ImGui.TableHeadersRow();

            foreach (var m in maps)
            {
                var territory = InstanceController.ResolveTerritory(m);
                ImGui.TableNextRow();

                ImGui.TableSetColumnIndex(0);
                ImGui.TextUnformatted(m.Name);

                ImGui.TableSetColumnIndex(1);
                if (territory == 0)
                {
                    ImGui.TextColored(ColGray, "客户端未收录");
                }
                else
                {
                    var state = InstanceController.GetEffectiveState(editWorldSel, territory);
                    if (state >= 0) configured++;
                    var (text, col) = state switch
                    {
                        1 => ("有分区", ColGreen),
                        0 => ("无分区", ColSub),
                        _ => ("未识别", ColAmber),
                    };
                    ImGui.TextColored(col, text);
                }

                ImGui.TableSetColumnIndex(2);
                if (territory == 0) continue;
                if (ImGui.SmallButton($"有##set{territory}"))
                    InstanceController.SetManualState(editWorldSel, territory, 1);
                ImGui.SameLine(0, 6);
                if (ImGui.SmallButton($"无##set{territory}"))
                    InstanceController.SetManualState(editWorldSel, territory, 0);
                ImGui.SameLine(0, 6);
                if (ImGui.SmallButton($"重置##set{territory}"))
                    InstanceController.SetStateToUnknown(editWorldSel, territory);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("清除这张图的全部结论，回到「未识别」（之后进图会重新探测）");
            }
            ImGui.EndTable();
        }
        ImGui.EndChild();

        ImGui.TextColored(ColSub, $"{editVersionSel} 共 {maps.Count} 张地图，已确定状态 {configured} 张");
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetWindowWidth() - 130);

        ImGui.PopStyleColor(styledPops);

        // 主按钮：与主窗口强调色一致的实心按钮
        ImGui.PushStyleColor(ImGuiCol.Button, ColAccent);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Rgba(ColAccent, 0.85f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, Rgba(ColAccent, 0.7f));
        ImGui.PushStyleColor(ImGuiCol.Text, C(10, 18, 26, 255));
        if (ImGui.Button("关闭", new Vector2(110, 0)))
            editMapOpen = false;
        ImGui.PopStyleColor(4);

        ImGui.EndPopup();
    }
}
