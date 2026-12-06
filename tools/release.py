#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
AutoHunt 构建 / 发布脚本

对应的人工工作流：
  1) build    —— 用户提需求、改代码后，构建「本地验收版」放到 dist/，用户在游戏里用 /xldev 加载验收
                 （不动版本号、不动更新日志，可以反复构建）
  2) release  —— 验收通过、更新日志确认后，一次性完成：版本号 bump → 构建 → dist 同步 →
                 打成 repo/AutoHunt-<版本>.zip（UTF-8 文件名）→ 更新 repo/pluginmaster.json →（可选）推送

常用命令：
  python tools/release.py check
      查看当前状态：源码版本 / manifest 版本 / dist 产物 / 最新 zip 是否一致

  python tools/release.py build
      构建本地验收版（不改任何版本号），把 dll 和 manifest 复制进 dist/

  python tools/release.py release --version 2.4.0.36 --changelog-file CHANGELOG.txt
      正式发版（本地完成全部文件改动与打包，不推送）

  python tools/release.py release --version 2.4.0.36 --changelog-file CHANGELOG.txt --push
      正式发版并推送。设置了环境变量 GITHUB_TOKEN 时走 Git Data API（推荐，本机网络下
      github.com:443 不可达，只有 api.github.com 可用）；否则走 git push

  python tools/release.py release --version 2.4.0.36 --changelog "一句话更新内容" --dry-run
      演练：只打印将要做的改动，不写任何文件

约定：
  - 版本号 4 段（与 Dalamud 插件惯例一致），如 2.4.0.36
  - 更新日志正文支持多行 / 以 "-" 开头的列表；pluginmaster 的 Changelog 会加 "v<版本> " 前缀
  - zip 内固定 5 个条目：AutoHunt.dll、AutoHunt.json、ECommons.dll、images/icon.png、安装说明.md
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ = ROOT / "AutoHunt.csproj"
MANIFEST = ROOT / "AutoHunt.json"
PLUGINMASTER = ROOT / "repo" / "pluginmaster.json"
DIST = ROOT / "dist"
INSTALL_MD = DIST / "安装说明.md"
BUILD_OUT = ROOT / "bin" / "Release"

OWNER = "ShiraisumiKiyoshi"
REPO = "AutoHunt"
BRANCH = "main"

VERSION_RE = re.compile(r"^\d+\.\d+\.\d+\.\d+$")

# ---------------------------------------------------------------- 基础工具


class Fail(Exception):
    pass


def say(msg: str = "") -> None:
    print(msg, flush=True)


def step(msg: str) -> None:
    say(f"\n=== {msg} ===")


def rel(p: Path) -> str:
    try:
        return str(p.relative_to(ROOT))
    except ValueError:
        return str(p)


def read_text(p: Path) -> str:
    return p.read_text(encoding="utf-8")


def write_text(p: Path, text: str) -> None:
    p.write_text(text, encoding="utf-8", newline="")


def sha256(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def find_dotnet() -> str:
    candidates = [Path.home() / ".dotnet" / "dotnet.exe", shutil.which("dotnet") or ""]
    for c in candidates:
        if c and Path(c).exists():
            try:
                out = subprocess.run([str(c), "--list-sdks"], capture_output=True, text=True, timeout=90)
            except Exception:
                continue
            if out.returncode == 0 and out.stdout.strip():
                return str(c)
    raise Fail(
        "找不到可用的 .NET SDK。\n"
        "  已尝试：%USERPROFILE%\\.dotnet\\dotnet.exe 与 PATH 中的 dotnet\n"
        "  本机 SDK 是用户级安装（无管理员权限），位于 C:\\Users\\fishb\\.dotnet"
    )


def run(cmd: list[str], cwd: Path = ROOT, check: bool = True) -> subprocess.CompletedProcess:
    say("$ " + " ".join(cmd))
    proc = subprocess.run(cmd, cwd=str(cwd), text=True, capture_output=True, encoding="utf-8", errors="replace")
    if proc.stdout:
        say(proc.stdout.rstrip())
    if proc.stderr:
        say(proc.stderr.rstrip())
    if check and proc.returncode != 0:
        raise Fail(f"命令失败（退出码 {proc.returncode}）：{' '.join(cmd)}")
    return proc


# ---------------------------------------------------------------- 版本读取 / 写入


def read_versions() -> dict:
    csproj_text = read_text(CSPROJ)
    m = re.search(r"<Version>([^<]+)</Version>", csproj_text)
    csproj_ver = m.group(1).strip() if m else "(缺失)"

    manifest_ver = json.loads(read_text(MANIFEST)).get("AssemblyVersion", "(缺失)")

    pm = json.loads(read_text(PLUGINMASTER))
    entry = pm[0] if isinstance(pm, list) else pm
    return {
        "csproj": csproj_ver,
        "manifest": manifest_ver,
        "pluginmaster": entry.get("AssemblyVersion", "(缺失)"),
        "zip_links": entry.get("DownloadLinkInstall", ""),
        "last_update": entry.get("LastUpdate", 0),
        "changelog": entry.get("Changelog", ""),
    }


def cmd_check(_args) -> int:
    v = read_versions()
    step("当前版本一致性")
    say(f"  AutoHunt.csproj <Version>      {v['csproj']}")
    say(f"  AutoHunt.json AssemblyVersion  {v['manifest']}")
    say(f"  repo/pluginmaster.json         {v['pluginmaster']}")
    same = len({v["csproj"], v["manifest"], v["pluginmaster"]}) == 1
    say(f"  → {'一致' if same else '不一致，发版前必须同步'}")

    step("产物状态")
    dist_dll = DIST / "AutoHunt.dll"
    if dist_dll.exists():
        say(f"  dist/AutoHunt.dll              {dist_dll.stat().st_size} 字节  sha256={sha256(dist_dll)[:16]}")
    else:
        say("  dist/AutoHunt.dll              不存在")
    build_dll = BUILD_OUT / "AutoHunt.dll"
    if build_dll.exists():
        same_dll = dist_dll.exists() and sha256(build_dll) == sha256(dist_dll)
        say(f"  bin/Release/AutoHunt.dll       {build_dll.stat().st_size} 字节  与 dist {'相同' if same_dll else '不同（dist 是旧的验收版）'}")
    else:
        say("  bin/Release/AutoHunt.dll       尚未构建")

    zips = sorted(
        ROOT.joinpath("repo").glob("AutoHunt-*.zip"),
        key=lambda p: [int(x) for x in re.findall(r"\d+", p.stem) if x.isdigit()] or [0],
    )
    say(f"  repo/ 下已有 {len(zips)} 个 zip，最新：{zips[-1].name if zips else '(无)'}")
    latest = ROOT / "repo" / "latest.zip"
    if latest.exists():
        say(f"  repo/latest.zip                {latest.stat().st_size} 字节（历史遗留，manifest 未引用）")
    return 0


def bump_versions(ver: str, changelog: str | None, dry: bool) -> list[str]:
    changed: list[str] = []

    # 1) csproj
    text = read_text(CSPROJ)
    new = re.sub(r"<Version>[^<]+</Version>", f"<Version>{ver}</Version>", text, count=1)
    if new != text:
        if not dry:
            write_text(CSPROJ, new)
        changed.append(rel(CSPROJ))

    # 2) manifest
    manifest = json.loads(read_text(MANIFEST))
    if manifest.get("AssemblyVersion") != ver:
        manifest["AssemblyVersion"] = ver
        if not dry:
            write_text(MANIFEST, json.dumps(manifest, ensure_ascii=False, indent=2) + "\n")
        changed.append(rel(MANIFEST))

    # 3) pluginmaster
    pm_raw = read_text(PLUGINMASTER)
    pm = json.loads(pm_raw)
    entry = pm[0] if isinstance(pm, list) else pm
    entry["AssemblyVersion"] = ver
    for key in ("DownloadLinkInstall", "DownloadLinkUpdate", "DownloadLinkTesting"):
        old = entry.get(key, "")
        entry[key] = re.sub(r"/repo/[^/]+\.zip$", f"/repo/AutoHunt-{ver}.zip", old)
    entry["LastUpdate"] = int(time.time())
    if changelog:
        entry["Changelog"] = f"v{ver} {changelog}".strip()
    new_pm = json.dumps(pm, ensure_ascii=False, indent=2) + "\n"
    if new_pm != pm_raw:
        if not dry:
            write_text(PLUGINMASTER, new_pm)
        changed.append(rel(PLUGINMASTER))
    return changed


def update_install_md(ver: str, changelog: str, dry: bool) -> bool:
    """把安装说明的标题改成当前版本，并把新更新内容插到历史记录最前面。"""
    if not INSTALL_MD.exists():
        say(f"  跳过：{rel(INSTALL_MD)} 不存在")
        return False
    lines = read_text(INSTALL_MD).splitlines()
    title = f"# AutoHunt v{ver} 安装说明"
    if lines and lines[0].startswith("# AutoHunt"):
        lines[0] = title
    else:
        lines.insert(0, title)
        lines.insert(1, "")
    body = changelog.strip()
    block = ["", f"## v{ver} 更新内容", ""] + [ln if ln.startswith("-") else f"- {ln}" for ln in body.splitlines() if ln.strip()] + [""]
    idx = next((i for i, ln in enumerate(lines) if ln.startswith("## v")), len(lines))
    lines[idx:idx] = block
    if not dry:
        write_text(INSTALL_MD, "\n".join(lines) + "\n")
    return True


# ---------------------------------------------------------------- 构建 / 打包


def build() -> Path:
    dotnet = find_dotnet()
    run([dotnet, "build", "-c", "Release", "-v", "minimal"])
    dll = BUILD_OUT / "AutoHunt.dll"
    if not dll.exists():
        raise Fail(f"构建结束但找不到产物：{rel(dll)}")
    return dll


def sync_dist() -> list[str]:
    DIST.mkdir(parents=True, exist_ok=True)
    copied = []
    for name in ("AutoHunt.dll", "AutoHunt.json"):
        src = BUILD_OUT / name
        dst = DIST / name
        if not src.exists():
            raise Fail(f"构建产物缺失：{rel(src)}")
        if dst.exists() and sha256(src) == sha256(dst):
            continue
        shutil.copy2(src, dst)
        copied.append(rel(dst))
    return copied


def make_zip(ver: str, dry: bool) -> Path:
    zip_path = ROOT / "repo" / f"AutoHunt-{ver}.zip"
    entries = ["AutoHunt.dll", "AutoHunt.json", "ECommons.dll", "images/icon.png", "安装说明.md"]
    missing = [e for e in entries if not (DIST / e).exists()]
    if missing:
        raise Fail("dist/ 缺少文件，无法打包：" + "、".join(missing))
    if zip_path.exists():
        say(f"  注意：{rel(zip_path)} 已存在，将被覆盖")
    if dry:
        say(f"  [dry-run] 将写入 {rel(zip_path)}")
        return zip_path
    tmp = zip_path.with_suffix(".zip.tmp")
    with zipfile.ZipFile(tmp, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for entry in entries:
            src = DIST / entry
            info = zipfile.ZipInfo(entry, date_time=time.localtime(src.stat().st_mtime)[:6])
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            zf.writestr(info, src.read_bytes())
    tmp.replace(zip_path)
    check_zip_names(zip_path)
    return zip_path


def check_zip_names(zip_path: Path) -> None:
    with zipfile.ZipFile(zip_path) as zf:
        names = zf.namelist()
    bad = [n for n in names if "\\" in n]
    if bad:
        raise Fail("zip 条目路径含反斜杠（Dalamud 无法识别）：" + "、".join(bad))
    for n in names:
        try:
            n.encode("utf-8")
        except UnicodeEncodeError:
            raise Fail(f"zip 条目名不是合法 UTF-8：{n!r}")
    say(f"  ✓ {zip_path.name}：{', '.join(names)}")


# ---------------------------------------------------------------- 推送


def git_status_paths() -> list[str]:
    out = run(["git", "status", "--porcelain"], check=False)
    paths = []
    for line in (out.stdout or "").splitlines():
        if len(line) < 4:
            continue
        path = line[3:].strip().strip('"')
        if " -> " in path:
            path = path.split(" -> ", 1)[1]
        paths.append(path.replace("\\", "/"))
    return paths


def gh_request(url: str, token: str, payload: dict | None = None, method: str | None = None) -> dict:
    data = json.dumps(payload).encode() if payload is not None else None
    req = urllib.request.Request(url, data=data, method=method or ("POST" if data else "GET"))
    req.add_header("Authorization", f"Bearer {token}")
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("X-GitHub-Api-Version", "2022-11-28")
    req.add_header("User-Agent", "AutoHunt-release-script")
    if data:
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=60) as resp:
            return json.loads(resp.read().decode())
    except urllib.error.HTTPError as e:
        detail = e.read().decode(errors="replace")[:800]
        raise Fail(f"GitHub API {e.code}：{url}\n{detail}")


def push_via_api(token: str, message: str) -> None:
    base = f"https://api.github.com/repos/{OWNER}/{REPO}"
    ref = gh_request(f"{base}/git/ref/heads/{BRANCH}", token)
    head_sha = ref["object"]["sha"]
    head_commit = gh_request(f"{base}/git/commits/{head_sha}", token)
    base_tree = head_commit["tree"]["sha"]
    say(f"  远端 HEAD = {head_sha[:10]}（{head_commit['message'].splitlines()[0]}），以此为基础叠加一个提交")

    paths = git_status_paths()
    if not paths:
        raise Fail("没有待提交的改动")
    tree_entries = []
    for p in paths:
        f = ROOT / p
        if not f.exists():
            say(f"  跳过（本地已删除，脚本不处理删除）：{p}")
            continue
        blob = gh_request(
            f"{base}/git/blobs",
            token,
            {"content": base64.b64encode(f.read_bytes()).decode(), "encoding": "base64"},
        )
        tree_entries.append({"path": p, "mode": "100644", "type": "blob", "sha": blob["sha"]})
        say(f"  上传 {p}（{f.stat().st_size} 字节）")
    if not tree_entries:
        raise Fail("没有可上传的文件")

    tree = gh_request(f"{base}/git/trees", token, {"base_tree": base_tree, "tree": tree_entries})
    commit = gh_request(f"{base}/git/commits", token, {"message": message, "tree": tree["sha"], "parents": [head_sha]})
    gh_request(f"{base}/git/refs/heads/{BRANCH}", token, {"sha": commit["sha"], "force": False}, method="PATCH")
    say(f"  ✓ 已推送，远端新提交 {commit['sha'][:10]}")
    say(f"    https://github.com/{OWNER}/{REPO}/commit/{commit['sha']}")


def push(message: str) -> None:
    token = os.environ.get("GITHUB_TOKEN") or os.environ.get("GH_TOKEN") or ""
    if token:
        push_via_api(token, message)
        return
    say("  未检测到 GITHUB_TOKEN，改用 git push（本机 github.com:443 可能不可达）")
    run(["git", "add", "-A"])
    run(["git", "commit", "-m", message], check=False)
    proc = run(["git", "push", "origin", f"HEAD:{BRANCH}"], check=False)
    if proc.returncode != 0:
        raise Fail(
            "git push 失败。可选方案：\n"
            "  A) 设置环境变量 GITHUB_TOKEN=<你的 PAT> 后重跑：--push 会自动改走 api.github.com\n"
            "  B) 在能直连 github.com 的网络下自行 git push\n"
            "  注意：本地仓库没有上游历史，直接 push 会被拒绝，需先 fetch/merge（A 方案无此问题）"
        )


# ---------------------------------------------------------------- 子命令


def cmd_build(args) -> int:
    step("构建本地验收版（不改版本号）")
    v = read_versions()
    say(f"  当前源码版本 {v['csproj']}")
    build()
    copied = sync_dist()
    step("完成")
    if copied:
        say("  已同步到 dist/：" + "、".join(copied))
    else:
        say("  dist/ 已是最新，无需覆盖")
    say("  验收方式：游戏内 /xldev → Load Dev Plugin → 选择 dist 文件夹 → /ah 打开界面")
    return 0


def cmd_release(args) -> int:
    ver = args.version.strip()
    if not VERSION_RE.match(ver):
        raise Fail(f"版本号格式应为四段数字（如 2.4.0.36），收到：{ver}")

    if args.changelog_file:
        changelog = Path(args.changelog_file).read_text(encoding="utf-8").strip()
    else:
        changelog = (args.changelog or "").strip()
    if not changelog and not args.dry_run:
        raise Fail("必须提供更新日志：--changelog \"...\" 或 --changelog-file CHANGELOG.txt")

    v = read_versions()
    step(f"发版 {v['csproj']} → {ver}" + ("（dry-run，不写文件）" if args.dry_run else ""))
    changed = bump_versions(ver, changelog, args.dry_run)
    say("  版本号 / manifest 改动：" + ("、".join(changed) if changed else "无"))
    if update_install_md(ver, changelog, args.dry_run):
        say(f"  {rel(INSTALL_MD)}：标题改为 v{ver}，插入「v{ver} 更新内容」")

    step("构建 Release")
    if args.dry_run:
        say("  [dry-run] 跳过构建")
        say(f"  [dry-run] 将打包 repo/AutoHunt-{ver}.zip")
    else:
        build()
        copied = sync_dist()
        say("  dist/ 同步：" + ("、".join(copied) if copied else "无需覆盖"))
        step("打包")
        zip_path = make_zip(ver, dry=False)
        say(f"  产物：{rel(zip_path)}（{zip_path.stat().st_size} 字节）")

    step("清单核对")
    say(f"  版本号        三处已同步为 {ver}")
    say(f"  下载链接      repo/AutoHunt-{ver}.zip")
    say(f"  LastUpdate    {int(time.time())}")
    say(f"  Changelog     v{ver} {changelog.splitlines()[0] if changelog else ''}")

    if args.push:
        step("推送")
        push(f"v{ver}: {changelog.splitlines()[0] if changelog else ''}")
        say("  提示：jsDelivr / testingcf 镜像有约 12 小时缓存，用户端更新会有延迟")
    else:
        say("\n未推送。确认无误后加 --push 重跑，或手动提交：")
        say(f"  git add -A && git commit -m \"v{ver}\" && git push origin HEAD:{BRANCH}")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="AutoHunt 构建 / 发布脚本")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_check = sub.add_parser("check", help="查看版本与产物状态")
    p_check.set_defaults(func=cmd_check)

    p_build = sub.add_parser("build", help="构建本地验收版（不改版本号）")
    p_build.set_defaults(func=cmd_build)

    p_rel = sub.add_parser("release", help="正式发版：bump 版本 + 构建 + 打包 + manifest +（可选）推送")
    p_rel.add_argument("--version", required=True, help="新版本号，四段，如 2.4.0.36")
    p_rel.add_argument("--changelog", help="更新日志正文（单行或含换行）")
    p_rel.add_argument("--changelog-file", help="从文件读取更新日志正文")
    p_rel.add_argument("--push", action="store_true", help="完成后推送到 GitHub")
    p_rel.add_argument("--dry-run", action="store_true", help="只打印计划，不写文件")
    p_rel.set_defaults(func=cmd_release)

    args = ap.parse_args()
    try:
        return args.func(args)
    except Fail as e:
        say(f"\n[失败] {e}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
