#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把腾讯文档《FF14 国服全量地图表》的「国服大区与服务器」工作表导出成插件用的分区数据 JSON。

输出：dashboard/instance-maps.json
结构：{"version":1,"updated":"...","source":"...","servers":[{"world":"拉诺西亚","dc":"陆行鸟","lineCapable":["遗产之地"]}]}

规则（与插件端一致）：
- 副本分区列填了地图名 → 该服这些地图「有分区」
- 副本分区列为空 → 该服全部地图「无分区」（lineCapable 为空数组）
- 单元格可能是多选值（逗号分隔），也可能带版本号前缀（如「7.0 遗产之地」），导出时统一剥离
"""

from __future__ import annotations

import glob
import json
import os
import re
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path

FILE_ID = "OWiSrfttNsqk"
SHEET_ID = "YKPZAX"
ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "dashboard" / "instance-maps.json"
TZ = timezone(timedelta(hours=8))


def find_tencentdocs() -> Path:
    pattern = os.path.expanduser(
        r"~/.workbuddy/plugins/cache/workbuddy-builtin/tencent-docs-plugin/*/skills/tencent-docs/tencentdocs.py"
    )
    hits = sorted(glob.glob(pattern))
    if not hits:
        raise SystemExit("找不到 tencentdocs.py，请确认腾讯文档插件已安装")
    return Path(hits[-1])


def strip_version(name: str) -> str:
    name = (name or "").strip()
    # 去掉「7.0 」「7.0」这类版本号前缀
    return re.sub(r"^\d+\.\d+\s*", "", name).strip()


def split_multi(cell: str) -> list[str]:
    if not cell:
        return []
    parts = re.split(r"[,，、;\n]", cell)
    return [p for p in (strip_version(x) for x in parts) if p]


def main() -> None:
    td = find_tencentdocs()
    sys.path.insert(0, str(td.parent))
    import tencentdocs as T  # noqa: E402

    r = T.call_tool(
        "sheet-mcp",
        "get_cell_data",
        {
            "file_id": FILE_ID,
            "sheet_id": SHEET_ID,
            "start_row": 0,
            "start_col": 0,
            "end_row": 40,
            "end_col": 4,
            "return_csv": True,
        },
    )
    sc = r[0]["result"].get("structuredContent") or {}
    csv_text = sc.get("csv_data", "")
    rows = [line for line in csv_text.splitlines() if line.strip()]
    if len(rows) < 2:
        raise SystemExit("腾讯文档返回的数据为空")

    servers = []
    for line in rows[1:]:
        cols = line.split(",")
        if len(cols) < 5:
            cols += [""] * (5 - len(cols))
        dc, world, cell = cols[1].strip(), cols[2].strip(), cols[4].strip()
        if not world:
            continue
        servers.append({"world": world, "dc": dc, "lineCapable": split_multi(cell)})

    payload = {
        "version": 1,
        "updated": datetime.now(TZ).isoformat(timespec="seconds"),
        "source": "腾讯文档《FF14 国服全量地图表》- 国服大区与服务器 / 副本分区列",
        "servers": servers,
    }
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
    filled = sum(1 for s in servers if s["lineCapable"])
    print(f"已导出 {len(servers)} 个服务器（其中 {filled} 个有分区地图）→ {OUT}")


if __name__ == "__main__":
    main()
